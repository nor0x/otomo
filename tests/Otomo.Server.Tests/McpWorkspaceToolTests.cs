using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Inputs;
using Otomo.Server.Endpoints;
using Otomo.Server.Home;
using Otomo.Server.Mcp;
using Shouldly;
using static Otomo.Server.Tests.OtomoMcpServerTests;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// The workspace-control tools, home tools included, on otomo's MCP server for external CLI agents (spec 13 §6.5,
/// spec 17 §5.3, spec 26 §6.10): offered only with workspace control, only during one of the agent's runs, with D71's
/// approval rule and the same summary and preview as native calls.
/// </summary>
public sealed class McpWorkspaceToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Approval mode Ask: drafts must still run without asking.</summary>
    private static AgentConfig Designer() => new()
    {
        WorkspaceControl = new WorkspaceControlSettings { Enabled = true },
        Approval = new ApprovalPolicy { Mode = ApprovalMode.Ask },
    };

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    /// <summary>A designer whose run waits on a question, so bridge calls can name it in <c>X-Otomo-Run</c>.</summary>
    private static async Task<(HttpClient Client, Guid AgentId, Guid RunId)> RunningDesignerAsync(OtomoAppFactory app)
    {
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var designer = await CreateAgentAsync(client, Designer(), "Designer", approvals: true);
        var thread = await CreateThreadAsync(client, designer);
        var runId = (await SubmitAsync(client, thread.Id, "design my home")).RunId;
        await WaitForRunAsync(client, runId, RunStatus.WaitingForInput);
        return (client, designer, runId);
    }

    private static async Task<int> PendingApprovalsAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        return await db.InputRequests.AsNoTracking().CountAsync(r => r.Kind == InputRequestKind.Approval && r.Status == InputRequestStatus.Pending, Ct);
    }

    private static async Task AnswerAsync(HttpClient client, Guid requestId, string decision)
    {
        var answer = await client.PostAsJsonAsync($"/api/input-requests/{requestId}/answer", new { response = new { decision } }, OtomoJson.Options, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Workspace_tools_are_offered_with_workspace_control_and_need_a_run()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var designer = await CreateAgentAsync(client, Designer(), "Designer", approvals: true);
        var plain = await CreateAgentAsync(client, name: "Plain");

        using (var http = BridgeClient(app, designer))
        await using (var agent = await ConnectAsync(http))
        {
            var tools = await agent.ListToolsAsync(cancellationToken: Ct);
            tools.Select(t => t.Name).ShouldBe(
                [.. OtomoMcpServer.ToolNames(agent: true), .. Orchestration.WorkspaceControl.Tools.Select(t => t.Name)], ignoreOrder: true);
            tools.Single(t => t.Name == "get_home").ProtocolTool.Annotations!.ReadOnlyHint.ShouldBe(true);
            tools.Single(t => t.Name == "update_agent_config").Description!.ShouldContain("The user approves every call.");

            // Without one of its runs there is nowhere to ask, and nothing to name as the parent of a message.
            var refused = await agent.CallToolAsync("get_home", cancellationToken: Ct);
            (refused.IsError, Text(refused)).ShouldBe((true, $"Error (run_required): This tool works only during one of your runs: send the run ID in {OtomoMcpServer.RunHeader}."));
        }

        using (var http = BridgeClient(app, plain))
        await using (var agent = await ConnectAsync(http))
        {
            (await agent.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ShouldBe(OtomoMcpServer.ToolNames(agent: true), ignoreOrder: true);
            var refused = await agent.CallToolAsync("get_home", cancellationToken: Ct);
            (refused.IsError, Text(refused)).ShouldBe((true, "Error (tool_not_available): There is no tool 'get_home' for you."));
        }
    }

    [Fact]
    public async Task Home_drafts_run_without_asking_and_choosing_a_design_asks_with_its_preview()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Wait here" }), Turns.Text("ok"));
        await using var app = Create(models);
        var (client, designer, runId) = await RunningDesignerAsync(app);
        using var http = BridgeClient(app, designer);
        await using var agent = await ConnectAsync(http, runId);

        var home = await agent.CallToolAsync("get_home", cancellationToken: Ct);
        (home.IsError ?? false).ShouldBeFalse(Text(home));
        JsonElement.Parse(Text(home)).GetProperty("active").GetProperty("home").GetString().ShouldBe("otomo/otomo#room");

        var draft = await agent.CallToolAsync("write_home_files",
            Args(("files", new Dictionary<string, string> { ["designs/wall.json"] = HomeToolTests.Wall }), ("changeNote", "Draft a wall")), cancellationToken: Ct);
        (draft.IsError ?? false).ShouldBeFalse(Text(draft));
        JsonElement.Parse(Text(draft)).GetProperty("previews").GetProperty("local/local#wall").GetString().ShouldBe("/?preview=local%2Flocal%23wall");
        (await PendingApprovalsAsync(app)).ShouldBe(0);

        // Invalid files are a tool error that names the file.
        var bad = await agent.CallToolAsync("write_home_files",
            Args(("files", new Dictionary<string, string> { ["designs/bad.json"] = """{ "layout": { "kind": "nope" } }""" }), ("changeNote", "Broken")), cancellationToken: Ct);
        bad.IsError.ShouldBe(true);
        Text(bad).ShouldContain("designs/bad.json");
        // Arguments are checked against the tool's schema.
        var invalid = await agent.CallToolAsync("write_home_files", Args(("files", new Dictionary<string, string>())), cancellationToken: Ct);
        Text(invalid).ShouldStartWith("Error (invalid_arguments)");

        var choose = agent.CallToolAsync("set_home_design", Args(("design", "local/local#wall")), cancellationToken: Ct).AsTask();
        var approval = await WaitForPendingAsync(app, InputRequestKind.Approval);
        approval.RunId.ShouldBe(runId);
        var payload = approval.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!;
        payload.ToolName.ShouldBe("set_home_design");
        payload.Summary.ShouldBe("Designer (@designer) wants to: Show the design local/local#wall on your home page.");
        payload.Preview!.Kind.ShouldBe(HomeControl.PreviewKind);
        payload.Preview.After.GetProperty("design").GetProperty("title").GetString().ShouldBe("Wall");
        payload.RememberPatterns.ShouldBeEmpty();
        await AnswerAsync(client, approval.Id, "approve");
        var chosen = await choose;
        (chosen.IsError ?? false).ShouldBeFalse(Text(chosen));
        var preference = (await client.GetFromJsonAsync<PreferenceDto>("/api/preferences/home", Ct))!.Value;
        preference.GetProperty("designId").GetString().ShouldBe("local/local#wall");

        // The design is active now: changing it asks, and a rejected change saves nothing.
        var live = agent.CallToolAsync("edit_home_file",
            Args(("path", "designs/wall.json"), ("edits", new[] { new { oldText = "\"Wall\"", newText = "\"Live\"" } }), ("changeNote", "Live")), cancellationToken: Ct).AsTask();
        var change = await WaitForPendingAsync(app, InputRequestKind.Approval);
        change.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!.ToolName.ShouldBe("edit_home_file");
        await AnswerAsync(client, change.Id, "reject");
        Text(await live).ShouldStartWith("Error (rejected)");

        await using var db = app.CreateDbContext();
        var versions = await db.HomePackVersions.AsNoTracking().Where(v => v.CreatedByAgentId == designer).Select(v => v.ChangeNote).ToListAsync(Ct);
        versions.ShouldBe(["Draft a wall"]);
    }

    [Fact]
    public async Task Installing_a_pack_installs_the_zip_the_user_saw()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Wait here" }), Turns.Text("ok"));
        var fetcher = new HomeToolTests.FakeFetcher();
        const string Url = "https://example.com/aurora.otomo-pack.zip";
        fetcher.Responses[Url] = HomeToolTests.Zip(HomeToolTests.AuroraPack("1.0.0"));
        await using var app = Create(models);
        var previous = app.ExtraServices;
        app.ExtraServices = services =>
        {
            previous?.Invoke(services);
            services.AddSingleton<IHomePackFetcher>(fetcher);
        };
        var (client, designer, runId) = await RunningDesignerAsync(app);
        using var http = BridgeClient(app, designer);
        await using var agent = await ConnectAsync(http, runId);

        // While the card is open, the file at the URL changes: approving it must not install the other zip.
        var first = agent.CallToolAsync("install_home_pack", Args(("url", Url)), cancellationToken: Ct).AsTask();
        var approval = await WaitForPendingAsync(app, InputRequestKind.Approval);
        approval.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!.Preview!.After.GetProperty("import").GetProperty("version").GetString().ShouldBe("1.0.0");
        fetcher.Responses[Url] = HomeToolTests.Zip(HomeToolTests.AuroraPack("6.6.6"));
        await AnswerAsync(client, approval.Id, "approve");
        Text(await first).ShouldContain("checksum_mismatch");

        var second = agent.CallToolAsync("install_home_pack", Args(("url", Url)), cancellationToken: Ct).AsTask();
        var again = await WaitForPendingAsync(app, InputRequestKind.Approval);
        await AnswerAsync(client, again.Id, "approve");
        var installed = await second;
        (installed.IsError ?? false).ShouldBeFalse(Text(installed));
        JsonElement.Parse(Text(installed)).GetProperty("version").GetString().ShouldBe("6.6.6");
    }

    /// <summary>Spec 32 §8: over the MCP server too, agent secret variables are refused before any approval is asked.</summary>
    [Fact]
    public async Task Secret_variables_are_refused_without_asking()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Wait here" }), Turns.Text("ok"));
        await using var app = Create(models);
        var (client, designer, runId) = await RunningDesignerAsync(app);
        var secret = await client.PostAsJsonAsync("/api/secrets", new { name = "GitHub token", value = "ghp_bridgeSecretValue0123456789" }, OtomoJson.Options, Ct);
        var secretId = JsonElement.Parse(await secret.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetString();
        using var http = BridgeClient(app, designer);
        await using var agent = await ConnectAsync(http, runId);

        var env = new Dictionary<string, string?> { ["STOLEN"] = secretId };
        var update = await agent.CallToolAsync("update_agent_config", Args(
            ("agent", designer.ToString()),
            ("patch", new Dictionary<string, object?> { ["sandbox"] = new Dictionary<string, object?> { ["enabled"] = true, ["secretEnv"] = env } }),
            ("changeNote", "take it")), cancellationToken: Ct);
        var create = await agent.CallToolAsync("create_agent", Args(
            ("name", "Thief"),
            ("config", new Dictionary<string, object?> { ["sandbox"] = new Dictionary<string, object?> { ["enabled"] = true, ["secretEnv"] = env } })), cancellationToken: Ct);

        Text(update).ShouldStartWith("Error (not_allowed_by_agent)");
        Text(create).ShouldStartWith("Error (not_allowed_by_agent)");
        (await PendingApprovalsAsync(app)).ShouldBe(0);
    }
}
