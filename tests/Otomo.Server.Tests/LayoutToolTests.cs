using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Agents;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 20 ST-05: <c>get_layout</c> and <c>update_layout</c>. An agent's calls ask even in mode Never and show the layout
/// before and after on the approval (D34); an approved patch changes the workspace owner's layout; a patch that does not
/// match the schema is a tool error with its schema paths; a user on <c>/mcp</c> changes their own layout without approval.
/// </summary>
public sealed class LayoutToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool HasPreview(JsonElement approval) =>
        approval.TryGetProperty("preview", out var preview) && preview.ValueKind != JsonValueKind.Null;

    private static async Task<JsonElement> LayoutAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/preferences/layout", Ct)).GetProperty("value");

    [Fact]
    public async Task An_agents_patch_asks_shows_before_and_after_and_applies_after_approval()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        // Approval mode Never: workspace-control calls still ask.
        var designer = await AgentScripts.CreateAgentAsync(client, "designer", "Designer",
            new AgentConfig { WorkspaceControl = new WorkspaceControlSettings { Enabled = true } });
        var notes = new { id = "notes", type = "markdown", size = "md", options = new { content = "## Today" } };
        scripts.Script("designer",
            Turns.Tool("get_layout", new { }),
            Turns.Tool("update_layout", new { patch = new { sidebar = new { collapsed = true }, home = new { widgets = new[] { notes } } } }),
            Turns.Tool("update_layout", new { patch = new { home = new { widgets = new[] { new { id = "x", type = "inbox", size = "huge" } } } } }),
            Turns.Tool("update_layout", new { patch = "collapse it" }),
            Turns.Text("done"));

        var thread = await CreateThreadAsync(client, designer.Id);
        var runId = (await SubmitAsync(client, thread.Id, "tidy my dashboard")).RunId;
        var approvals = new List<JsonElement>();
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            var pending = await db.InputRequests.AsNoTracking()
                .Where(r => r.AgentId == designer.Id && r.Status == InputRequestStatus.Pending && r.Kind == InputRequestKind.Approval).ToListAsync(Ct);
            foreach (var request in pending)
            {
                approvals.Add(request.Payload);
                var answer = await client.PostAsJsonAsync($"/api/input-requests/{request.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
                answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
            }
            return (await db.Runs.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).Status is RunStatus.Completed or RunStatus.Failed;
        }, "the run to end");

        approvals.Count.ShouldBe(4);
        approvals.ShouldAllBe(a => a.GetProperty("toolSource").GetString() == "Workspace" && a.GetProperty("rememberPatterns").GetArrayLength() == 0);
        HasPreview(approvals[0]).ShouldBeFalse();
        var update = approvals[1];
        update.GetProperty("summary").GetString().ShouldBe("Designer (@designer) wants to: Change the layout (sidebar and overview dashboard) of Owner.");
        var preview = update.GetProperty("preview");
        preview.GetProperty("kind").GetString().ShouldBe("layout");
        preview.GetProperty("before").GetProperty("sidebar").GetProperty("collapsed").GetBoolean().ShouldBeFalse();
        preview.GetProperty("before").GetProperty("home").GetProperty("widgets").GetArrayLength().ShouldBe(4);
        preview.GetProperty("after").GetProperty("sidebar").GetProperty("collapsed").GetBoolean().ShouldBeTrue();
        preview.GetProperty("after").GetProperty("home").GetProperty("widgets")[0].GetProperty("id").GetString().ShouldBe("notes");
        // A patch that will not work says so before the user approves it.
        approvals[2].GetProperty("summary").GetString()!.ShouldContain("will fail");
        approvals[2].GetProperty("summary").GetString()!.ShouldContain("/home/widgets/0/size");
        HasPreview(approvals[3]).ShouldBeFalse();

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results[0].Status.ShouldBe("Ok", results[0].Text);
        var read = JsonElement.Parse(results[0].Text);
        read.GetProperty("layout").GetProperty("version").GetInt32().ShouldBe(1);
        read.GetProperty("schema").GetProperty("$schema").GetString()!.ShouldContain("json-schema.org");
        results[1].Status.ShouldBe("Ok", results[1].Text);
        results[2].Status.ShouldBe("Error");
        results[2].Text.ShouldContain("invalid_preference");
        results[2].Text.ShouldContain("/home/widgets/0/size");
        // The runtime checks the arguments against the tool schema first.
        (results[3].Status, results[3].Text.Contains("invalid_arguments", StringComparison.Ordinal)).ShouldBe(("Error", true), results[3].Text);

        // The owner's layout has the approved patch, not the refused ones.
        var layout = await LayoutAsync(client);
        layout.GetProperty("sidebar").GetProperty("collapsed").GetBoolean().ShouldBeTrue();
        layout.GetProperty("sidebar").GetProperty("items").GetArrayLength().ShouldBe(9);
        var widgets = layout.GetProperty("home").GetProperty("widgets");
        (widgets.GetArrayLength(), widgets[0].GetProperty("id").GetString()).ShouldBe((1, "notes"));
    }

    [Fact]
    public async Task A_user_on_mcp_changes_their_own_layout_without_approval()
    {
        var models = new ScriptedModels();
        await using var app = Create(models);
        var (client, _) = await SetUpAsync(app);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, client, loggerFactory: null, ownsHttpClient: false);
        await using var user = await McpClient.CreateAsync(transport, cancellationToken: Ct);
        var tools = await user.ListToolsAsync(cancellationToken: Ct);
        tools.Select(t => t.Name).ShouldContain("get_layout");
        tools.Single(t => t.Name == "update_layout").Description!.ShouldContain("\"pinnedAgentIds\"");

        static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        var changed = await user.CallToolAsync("update_layout", new Dictionary<string, object?>
        {
            ["patch"] = new Dictionary<string, object?> { ["sidebar"] = new Dictionary<string, object?> { ["items"] = new[] { "agents", "inbox" } } },
        }, cancellationToken: Ct);
        (changed.IsError ?? false).ShouldBeFalse(Text(changed));
        var invalid = await user.CallToolAsync("update_layout", new Dictionary<string, object?>
        {
            ["patch"] = new Dictionary<string, object?> { ["version"] = 2 },
        }, cancellationToken: Ct);
        (invalid.IsError ?? false).ShouldBeTrue();
        Text(invalid).ShouldContain("/version");

        (await LayoutAsync(client)).GetProperty("sidebar").GetProperty("items").EnumerateArray().Select(i => i.GetString()).ShouldBe(["agents", "inbox"]);
        var read = await user.CallToolAsync("get_layout", new Dictionary<string, object?>(), cancellationToken: Ct);
        JsonElement.Parse(Text(read)).GetProperty("layout").GetProperty("sidebar").GetProperty("items").GetArrayLength().ShouldBe(2);
        await using var db = app.CreateDbContext();
        (await db.InputRequests.CountAsync(Ct)).ShouldBe(0);
    }
}
