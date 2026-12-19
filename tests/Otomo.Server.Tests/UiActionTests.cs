using System.Net;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Runtime.Tools;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OU-06: messages that are clicks in a UI of the thread (spec 27 §4.1, §5.7, §6.3, §6.4).</summary>
public sealed class UiActionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Answer = "Pick one:\n\n```openui\nroot = Stack([b])\nb = Button(\"Go\", @ToAssistant(\"Go on\"))\n```\n\nOr type.";

    private static object Action(long seq, int block, string label = "Go", object? formState = null, string action = "continue_conversation") => new
    {
        source = new { kind = "Message", entrySeq = seq, blockIndex = block },
        action,
        label,
        formName = formState is null ? null : "f",
        formState,
        context = new { orderId = 42 },
    };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid threadId, string text, object uiAction, object[]? attachments = null) =>
        client.PostAsJsonAsync($"/api/threads/{threadId}/submissions",
            new { requestId = Guid.NewGuid().ToString("N"), text, uiAction, attachments }, OtomoJson.Options, Ct);

    [Fact]
    public async Task A_click_is_stored_with_its_action_and_queued_behind_the_active_run()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var models = new ScriptedModels();
        models.Script(Turns.Text(Answer), Turns.Tool("block"), Turns.Text("working"), Turns.Text("going on"));
        await using var app = Create(models, [new LambdaTool("block", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return ToolResult.Text("released");
        })]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Offer a choice")).RunId, RunStatus.Completed);

        // A second run is busy; the click waits for it instead of steering it.
        var busy = await SubmitAsync(client, thread.Id, "Do something long");
        await WaitForRunAsync(client, busy.RunId, RunStatus.Running);
        var response = await PostAsync(client, thread.Id, "Go on", Action(2, 0, formState: new { name = new { value = "Ada" } }), null);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var click = (await response.Content.ReadFromJsonAsync<SubmittedRun>(OtomoJson.Options, Ct))!;
        click.RunId.ShouldNotBe(busy.RunId);
        (await WaitForRunAsync(client, click.RunId, RunStatus.Queued)).Status.ShouldBe(RunStatus.Queued);

        release.SetResult();
        await WaitForRunAsync(client, click.RunId, RunStatus.Completed);

        var entries = await EntriesAsync(client, thread.Id, "?limit=50");
        var message = entries.Items.Last(e => e.Type == EntryTypes.UserMessage).Payload;
        message.GetProperty("text").GetString().ShouldBe("Go on");
        var ui = message.GetProperty("uiAction");
        ui.GetProperty("label").GetString().ShouldBe("Go");
        ui.GetProperty("source").GetProperty("entrySeq").GetInt64().ShouldBe(2);
        ui.GetProperty("formState").GetProperty("name").GetProperty("value").GetString().ShouldBe("Ada");

        // The model reads it as a reminder of the control, not as the user's words.
        var last = models.For(ModelId).Requests[^1].Messages.Last(m => m.Role.Value == "user").Text;
        last.ShouldStartWith("<ui_action label=\"Go\" form=\"f\">");
        last.ShouldContain("<message>Go on</message>");
    }

    [Fact]
    public async Task The_source_must_be_a_ui_of_this_thread()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text(Answer), Turns.Text("plain answer"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Offer a choice")).RunId, RunStatus.Completed);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Just talk")).RunId, RunStatus.Completed);
        var other = await CreateThreadAsync(client, agentId);

        // Seq 2 has one block: index 1 does not exist; seq 1 is the user's message; seq 4 has no block; seq 99 does not exist.
        foreach (var (seq, block) in new[] { (2L, 1), (1L, 0), (4L, 0), (99L, 0), (2L, -1) })
        {
            await (await PostAsync(client, thread.Id, "Go on", Action(seq, block))).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_source_invalid");
        }
        // The block is in another thread.
        await (await PostAsync(client, other.Id, "Go on", Action(2, 0))).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_source_invalid");
        // An artifact that is not this thread's.
        var artifact = new { source = new { kind = "Artifact", artifactId = Guid.CreateVersion7(), versionNumber = 1 }, action = "continue_conversation", label = "Go" };
        await (await PostAsync(client, thread.Id, "Go on", artifact)).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_source_invalid");

        (await PostAsync(client, thread.Id, "Go on", Action(2, 0))).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Shape_and_sizes_are_checked()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text(Answer));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Offer a choice")).RunId, RunStatus.Completed);

        async Task RejectedAsync(string text, object action) =>
            await (await PostAsync(client, thread.Id, text, action)).ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "ui_action_invalid");

        await RejectedAsync("", Action(2, 0));
        await RejectedAsync(new string('x', UiActionPayload.MaxMessage + 1), Action(2, 0));
        await RejectedAsync("Go on", Action(2, 0, label: ""));
        await RejectedAsync("Go on", Action(2, 0, label: new string('x', UiActionPayload.MaxLabel + 1)));
        await RejectedAsync("Go on", Action(2, 0, action: "custom_action"));
        await RejectedAsync("Go on", Action(2, 0, formState: new { big = new string('x', UiActionPayload.MaxJsonBytes) }));
    }
}
