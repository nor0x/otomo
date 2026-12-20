using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Runtime.Tools.Builtin;
using Shouldly;
using static Otomo.Server.Tests.PublishArtifactToolTests;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OU-08: <c>openui</c> artifacts: publishing with validation, the "Interactive UI" output type, "Save as artifact".</summary>
public sealed class OpenUiArtifactTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Program = "root = Stack([title, table])\ntitle = Heading(\"Sales\")\ndata = Query(\"file\", {path: \"data/sales.csv\"}, {rows: []})\ntable = Table([Column(\"region\", \"Region\"), Column(\"total\", \"Total\", \"currency\")], data.rows)";
    private const string Broken = "root = Stack([chart])\nchart = Chartt(\"x\")";

    private static async Task<Guid> RunAsync(HttpClient client, Guid agentId, string text = "Publish it.")
    {
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, text)).RunId, RunStatus.Completed);
        return thread.Id;
    }

    [Fact]
    public async Task Content_is_published_as_index_oui_with_the_library_version()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Sales", kind = "openui", content = Program, entryPath = "other.oui" }), Turns.Text("Done."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var threadId = await RunAsync(client, agentId);

        var result = (await ResultsAsync(client, threadId)).Single();
        result.Status.ShouldBe("Ok", result.Text);
        await using var db = app.CreateDbContext();
        (await db.Artifacts.SingleAsync(Ct)).Kind.ShouldBe(OutputKind.OpenUi);
        var version = await db.ArtifactVersions.SingleAsync(Ct);
        var file = version.Files.ShouldHaveSingleItem();
        (file.Path, file.MimeType, version.EntryPath).ShouldBe(("index.oui", "text/x-openui; charset=utf-8", "index.oui"));
        var info = version.Metadata!.Value.GetProperty("openUi");
        (info.GetProperty("library").GetString(), info.GetProperty("libraryVersion").GetInt32(), info.GetProperty("langVersion").GetString())
            .ShouldBe(("otomo", 1, "1.0"));
    }

    [Fact]
    public async Task An_invalid_program_fails_the_tool_and_publishes_nothing()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool(PublishArtifactTool.Name, new { title = "Broken", kind = "openui", content = Broken }), Turns.Text("Done."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var threadId = await RunAsync(client, agentId);

        var result = (await ResultsAsync(client, threadId)).Single();
        result.Status.ShouldBe("Error");
        result.Text.ShouldContain("ui_invalid");
        result.Text.ShouldContain("Block 1: `unknown-component` `Chartt` in statement `chart`.");
        await using var db = app.CreateDbContext();
        (await db.Artifacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_folder_with_data_files_is_published_and_other_files_are_refused()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models);
        var (client, agentId, session) = await SandboxAgentAsync(app);
        session.AddFile("dash/index.oui", Program);
        session.AddFile("dash/data/sales.csv", "region,total\nNorth,1200\nSouth,800\n");
        session.AddFile("bad/index.oui", Program);
        session.AddFile("bad/notes.md", "# not data");
        session.AddFile("nofile/data/x.json", "{}");
        models.Script(
            Turns.Tool(PublishArtifactTool.Name, new { title = "Sales", kind = "openui", paths = new[] { "dash" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "Bad", kind = "openui", paths = new[] { "bad" } }),
            Turns.Tool(PublishArtifactTool.Name, new { title = "None", kind = "openui", paths = new[] { "nofile" } }),
            Turns.Text("Done."));
        var threadId = await RunAsync(client, agentId);

        var results = await ResultsAsync(client, threadId);
        results[0].Status.ShouldBe("Ok", results[0].Text);
        results[1].Status.ShouldBe("Error");
        results[1].Text.ShouldContain("'notes.md' is neither");
        results[2].Status.ShouldBe("Error");
        results[2].Text.ShouldContain("needs the program in index.oui");
        await using var db = app.CreateDbContext();
        var version = await db.ArtifactVersions.SingleAsync(Ct);
        version.Files.Select(f => f.Path).ShouldBe(["data/sales.csv", "index.oui"]);
        version.EntryPath.ShouldBe("index.oui");

        // The data file is served as text, never as active content.
        var artifact = await db.Artifacts.SingleAsync(Ct);
        var response = await client.GetAsync($"/api/artifacts/{artifact.Id}/versions/1/files/data/sales.csv", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("X-Content-Type-Options").ShouldContain("nosniff");
        (await response.Content.ReadAsStringAsync(Ct)).ShouldStartWith("region,total");
    }

    [Fact]
    public async Task The_interactive_ui_output_type_publishes_the_last_block_and_retries_invalid_ones()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Text("No UI here."),
            Turns.Text($"Draft:\n\n```openui\n{Broken}\n```"),
            Turns.Text($"Old:\n\n```openui\nroot = Heading(\"old\")\n```\n\nNew:\n\n```openui\nroot = Stack([Heading(\"Plans\")])\n```"));
        await using var app = Create(models);
        var config = new AgentConfig { OutputTypeId = WellKnownIds.BuiltInOutputTypes["openui"], Ui = new UiSettings { Inline = false } };
        var (client, agentId) = await SetUpAsync(app, config);
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Compare the plans")).RunId, RunStatus.Completed);

        var requests = models.For(ModelId).Requests;
        requests.Count.ShouldBe(3);
        requests[0].Messages[0].Text.ShouldContain("# Interactive UI\n\n");
        requests[1].Messages[^1].Text.ShouldStartWith("[otomo] Your final answer must contain the deliverable as one ```openui block");
        requests[2].Messages[^1].Text.ShouldContain("Block 1: `unknown-component` `Chartt` in statement `chart`.");
        var notices = (await EntriesAsync(client, thread.Id)).Items.Where(e => e.Type == EntryTypes.Notice)
            .Select(e => e.Payload.Deserialize<NoticePayload>(OtomoJson.Options)!.Code).ToList();
        notices.ShouldBe(["output_invalid", "output_invalid"]);

        await using var db = app.CreateDbContext();
        var artifact = await db.Artifacts.SingleAsync(Ct);
        (artifact.Kind, artifact.OutputTypeId).ShouldBe((OutputKind.OpenUi, WellKnownIds.BuiltInOutputTypes["openui"]));
        var version = await db.ArtifactVersions.SingleAsync(Ct);
        version.EntryPath.ShouldBe("index.oui");
    }

    [Fact]
    public async Task A_block_can_be_saved_as_an_artifact()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text($"Here:\n\n```openui\nroot = Stack([Heading(\"Saved\")])\n```\n\n```openui\n{Broken}\n```"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId, "Plans");
        var run = await SubmitAsync(client, thread.Id, "Show it");
        await WaitForRunAsync(client, run.RunId, RunStatus.Completed);

        var response = await client.PostAsJsonAsync($"/api/threads/{thread.Id}/entries/2/ui-blocks/0/artifact", new { }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var saved = (await response.Content.ReadFromJsonAsync<JsonElement>(OtomoJson.Options, Ct))!;
        saved.GetProperty("kind").GetString().ShouldBe("OpenUi");
        saved.GetProperty("title").GetString().ShouldBe("Plans");
        saved.GetProperty("agentId").GetGuid().ShouldBe(agentId);
        saved.GetProperty("threadId").GetGuid().ShouldBe(thread.Id);
        saved.GetProperty("runId").GetGuid().ShouldBe(run.RunId);
        (await EntriesAsync(client, thread.Id)).Items.ShouldContain(e => e.Type == EntryTypes.ArtifactPublished);

        var invalid = await client.PostAsJsonAsync($"/api/threads/{thread.Id}/entries/2/ui-blocks/1/artifact", new { title = "Broken" }, OtomoJson.Options, Ct);
        var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>(OtomoJson.Options, Ct);
        invalid.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        problem.GetProperty("errorCode").GetString().ShouldBe("ui_invalid");
        problem.GetProperty("issues").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ShouldContain("unknown-component");
        await (await client.PostAsJsonAsync($"/api/threads/{thread.Id}/entries/2/ui-blocks/2/artifact", new { }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "ui_block_not_found");
        await (await client.PostAsJsonAsync($"/api/threads/{thread.Id}/entries/1/ui-blocks/0/artifact", new { }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "ui_block_not_found");
    }

    [Fact]
    public async Task Programs_can_be_validated()
    {
        await using var app = Create(new ScriptedModels());
        using var client = await app.AuthenticatedClientAsync();
        var ok = await (await client.PostAsJsonAsync("/api/openui/validate", new { program = Program, context = "Artifact" }, OtomoJson.Options, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(OtomoJson.Options, Ct);
        ok.GetProperty("valid").GetBoolean().ShouldBeTrue();
        var message = await (await client.PostAsJsonAsync("/api/openui/validate", new { program = Program, context = "Message" }, OtomoJson.Options, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(OtomoJson.Options, Ct);
        message.GetProperty("valid").GetBoolean().ShouldBeFalse();
        message.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ShouldContain("query-unavailable");
    }
}
