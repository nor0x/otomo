using System.Text.Json;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OU-07: the "Interactive UI" section and the repair loop for invalid blocks in the final answer (spec 27 §6.5).</summary>
public sealed class UiRepairTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Invalid = "Here:\n\n```openui\nroot = Stack([chart])\nchart = Chartt(\"SECRET-LABEL\")\n```";
    private const string Valid = "Here:\n\n```openui\nroot = Stack([title])\ntitle = Heading(\"Fixed\")\n```";

    private static async Task<List<NoticePayload>> NoticesAsync(HttpClient client, Guid threadId) =>
        [.. (await EntriesAsync(client, threadId)).Items.Where(e => e.Type == EntryTypes.Notice)
            .Select(e => e.Payload.Deserialize<NoticePayload>(OtomoJson.Options)!)];

    [Fact]
    public async Task An_invalid_block_gets_feedback_and_the_second_answer_passes()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text(Invalid), Turns.Text(Valid));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, new AgentConfig { Ui = new UiSettings { Inline = true } });
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Show me a chart")).RunId, RunStatus.Completed);

        var requests = models.For(ModelId).Requests;
        requests.Count.ShouldBe(2);
        requests[0].Messages[0].Text.ShouldContain("# Interactive UI\n\n");
        var feedback = requests[1].Messages[^1].Text;
        feedback.ShouldStartWith("[otomo] Your answer has interactive UI that cannot be shown.");
        feedback.ShouldContain("Block 1: `unknown-component` `Chartt` in statement `chart`. Use only the components listed in Interactive UI.");
        feedback.ShouldNotContain("SECRET-LABEL");
        (await NoticesAsync(client, thread.Id)).Select(n => n.Code).ShouldBe(["ui_invalid"]);
    }

    [Fact]
    public async Task Without_repairs_the_run_completes_with_the_invalid_block()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text(Invalid), Turns.Text(Valid));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, new AgentConfig { Ui = new UiSettings { Inline = true, MaxRepairs = 0 } });
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Show me a chart")).RunId, RunStatus.Completed);

        models.For(ModelId).Requests.Count.ShouldBe(1);
        (await NoticesAsync(client, thread.Id)).ShouldBeEmpty();
        var last = (await EntriesAsync(client, thread.Id)).Items.Last(e => e.Type == EntryTypes.AssistantMessage);
        last.Payload.GetProperty("text").GetString().ShouldBe(Invalid);
    }

    [Fact]
    public async Task Without_inline_ui_blocks_are_not_checked_and_the_section_is_absent()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text(Invalid));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Show me a chart")).RunId, RunStatus.Completed);

        var requests = models.For(ModelId).Requests;
        requests.Count.ShouldBe(1);
        requests[0].Messages[0].Role.ShouldBe(ChatRole.System);
        requests[0].Messages[0].Text.ShouldNotContain("# Interactive UI");
        (await NoticesAsync(client, thread.Id)).ShouldBeEmpty();
    }
}

/// <summary>OU-07: the library endpoint the agent editor reads the section's size from.</summary>
public sealed class OpenUiLibraryEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_library_has_its_versions_and_the_prompt_size()
    {
        await using var app = Create(new ScriptedModels());
        using var client = await app.AuthenticatedClientAsync();
        var library = (await client.GetFromJsonAsync<JsonElement>("/api/openui/library", OtomoJson.Options, Ct))!;
        library.GetProperty("libraryVersion").GetInt32().ShouldBe(1);
        library.GetProperty("langVersion").GetString().ShouldBe("1.0");
        library.GetProperty("library").GetProperty("root").GetString().ShouldBe("Stack");
        library.GetProperty("promptTokens").GetInt32().ShouldBeInRange(3000, 6000);

        using var anonymous = app.CreateClient();
        (await anonymous.GetAsync("/api/openui/library", Ct)).StatusCode.ShouldBe(System.Net.HttpStatusCode.Unauthorized);
    }
}
