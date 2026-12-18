using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Runtime.Tools.Builtin;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 14 in real runs: the output contract in the context, the output type's skill, validation and publishing.</summary>
public sealed class OutputRuntimeServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_output_contract_and_the_output_types_skill_reach_the_model()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("Done."), Turns.Text("Done."), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var config = SandboxTestApp.SandboxConfig() with { OutputTypeId = WellKnownIds.BuiltInOutputTypes["docx"] };
        var agentId = await CreateAgentAsync(client, config, "Writer");
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Write the report.")).RunId, RunStatus.Completed);

        var request = models.For(ModelId).Requests[0];
        var system = request.Messages[0];
        system.Role.ShouldBe(ChatRole.System);
        system.Text.ShouldContain("# Output contract\n\nProduce: Word document (docx), delivered as a published artifact.\n\nUse the docx skill; publish the .docx.");
        system.Text.ShouldContain("call publish_artifact with kind \"docx\"");
        system.Text.ShouldContain("# Skills");
        system.Text.ShouldContain("\n- docx: ");
        request.Options!.Tools!.Select(t => t.Name).ShouldContain(LoadSkillTool.Name);

        // Nothing was published: two retries with feedback, then the run completes with a warning.
        models.For(ModelId).Requests.Count.ShouldBe(3);
        models.For(ModelId).Requests[1].Messages[^1].Text.ShouldBe(
            "[otomo] Your output must include a published .docx artifact. Use the docx skill, then call publish_artifact with kind 'docx'.");
        var notices = (await EntriesAsync(client, thread.Id)).Items.Where(e => e.Type == EntryTypes.Notice)
            .Select(e => e.Payload.Deserialize<NoticePayload>(OtomoJson.Options)!).ToList();
        notices.Select(n => n.Code).ShouldBe(["output_invalid", "output_invalid", "output_invalid_final"]);
        notices[^1].Text.ShouldStartWith("The output did not pass the checks of the output type \"Word document\" after 3 attempt(s).");
    }

    private const string Schema = """{ "type": "object", "required": ["version", "changes"], "properties": { "version": { "type": "string" }, "changes": { "type": "array" } } }""";

    private static async Task<Guid> JsonTypeAsync(HttpClient client, int maxRetries = 2)
    {
        var response = await client.PostAsJsonAsync("/api/output-types", new
        {
            name = "Release notes",
            kind = "json",
            contract = "Release notes as JSON.",
            jsonSchema = Schema,
            validation = new { delivery = "message", validateJsonSchema = true, autoPublishMessage = true, maxRetries },
        }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_message_without_the_json_block_gets_feedback_and_the_second_answer_is_published()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Text("Version 2 adds dark mode."),
            Turns.Text("Here you go:\n```json\n{ \"version\": \"2.0\", \"changes\": [\"dark mode\"] }\n```"),
            Turns.Text("```json\n{ \"version\": \"2.1\", \"changes\": [] }\n```"));
        await using var app = Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var typeId = await JsonTypeAsync(client);
        var agentId = await CreateAgentAsync(client, new AgentConfig { OutputTypeId = typeId }, "Notes");
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Release notes for 2.0")).RunId, RunStatus.Completed);

        var requests = models.For(ModelId).Requests;
        requests.Count.ShouldBe(2);
        requests[1].Messages[^1].Text.ShouldBe(
            "[otomo] Your final answer must end with exactly one ```json block that holds the result. Add the block and nothing after it.");
        var entries = (await EntriesAsync(client, thread.Id)).Items;
        entries.Count(e => e.Type == EntryTypes.Notice).ShouldBe(1);
        var published = entries.Single(e => e.Type == "artifact.published");
        await using (var db = app.CreateDbContext())
        {
            var artifact = await db.Artifacts.SingleAsync(Ct);
            (artifact.Title, artifact.Kind, artifact.OutputTypeId, artifact.ThreadId).ShouldBe((thread.Title, OutputKind.Json, (Guid?)typeId, (Guid?)thread.Id));
            (await db.ArtifactVersions.SingleAsync(v => v.ArtifactId == artifact.Id, Ct)).EntryPath.ShouldBe("data.json");
            published.RunId.ShouldBe(artifact.RunId);
        }

        // The next run in the thread publishes a new version of the same artifact.
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "And 2.1")).RunId, RunStatus.Completed);
        await using (var db = app.CreateDbContext())
        {
            var artifact = await db.Artifacts.SingleAsync(Ct);
            (await db.ArtifactVersions.Where(v => v.ArtifactId == artifact.Id).Select(v => v.Number).OrderBy(n => n).ToListAsync(Ct)).ShouldBe([1, 2]);
            artifact.Title.ShouldBe(thread.Title);
        }
    }

    [Fact]
    public async Task When_the_retries_are_used_up_the_run_completes_with_a_warning_and_nothing_is_published()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("```json\n{ \"version\": 2 }\n```"), Turns.Text("```json\n{ \"version\": 3 }\n```"));
        await using var app = Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, new AgentConfig { OutputTypeId = await JsonTypeAsync(client, maxRetries: 1) }, "Notes");
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Notes")).RunId, RunStatus.Completed);

        models.For(ModelId).Requests.Count.ShouldBe(2);
        models.For(ModelId).Requests[1].Messages[^1].Text.ShouldStartWith("[otomo] The JSON in your final answer does not validate against its schema:\n");
        var codes = (await EntriesAsync(client, thread.Id)).Items.Where(e => e.Type == EntryTypes.Notice)
            .Select(e => e.Payload.Deserialize<NoticePayload>(OtomoJson.Options)!.Code);
        codes.ShouldBe(["output_invalid", "output_invalid_final"]);
        await using var db = app.CreateDbContext();
        (await db.Artifacts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task The_output_types_template_is_in_the_sandbox_before_the_run()
    {
        var models = new ScriptedModels();
        // Nothing is published, so the code output type's two retries follow.
        models.Script(Turns.Tool("read_file", new { path = "~/.otomo/templates/svelte-app/README.md" }), Turns.Text("Done."), Turns.Text("Done."), Turns.Text("Done."));
        await using var app = SandboxTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var copy = await client.PostAsJsonAsync($"/api/output-types/{WellKnownIds.BuiltInOutputTypes["code"]}/copy", new { name = "Svelte app" }, OtomoJson.Options, Ct);
        copy.StatusCode.ShouldBe(HttpStatusCode.Created, await copy.Content.ReadAsStringAsync(Ct));
        var type = await OutputTypeEndpointTests.ReadAsync(copy);
        using var upload = new HttpRequestMessage(HttpMethod.Post, $"/api/output-types/{type.Id}/template")
        {
            Content = OutputTypeEndpointTests.ZipForm(OutputTypeEndpointTests.Zip(("README.md", "# Starter"), ("src/main.ts", "export {};"))),
        };
        upload.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue($"\"{OutputTypeEndpointTests.Stamp(copy)}\""));
        var uploaded = await client.SendAsync(upload, Ct);
        uploaded.StatusCode.ShouldBe(HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync(Ct));
        (await OutputTypeEndpointTests.ReadAsync(uploaded)).Template!.Path.ShouldBe("~/.otomo/templates/svelte-app");

        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with { OutputTypeId = type.Id }, "Builder");
        var session = (Otomo.Sandbox.Fake.FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        session.ReadText("~/.otomo/templates/svelte-app/src/main.ts").ShouldBe("export {};");

        // Gone from the sandbox (a reset, say): the run's first sandbox tool puts it back.
        await session.DeleteFileAsync("~/.otomo/templates", recursive: true, Ct);
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Build it.")).RunId, RunStatus.Completed);
        var result = (await EntriesAsync(client, thread.Id)).Items.Single(e => e.Type == EntryTypes.ToolResult);
        result.Payload.GetRawText().ShouldContain("# Starter");
        system(models).ShouldContain("~/.otomo/templates/svelte-app");

        static string system(ScriptedModels models) => models.For(ModelId).Requests[0].Messages[0].Text;
    }
}
