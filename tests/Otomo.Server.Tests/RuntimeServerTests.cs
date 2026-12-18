using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers.Fake;
using Otomo.Runtime.Tools;
using Otomo.Server.Endpoints;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>RT-02 (projections) and RT-03 (submissions) against the real server and SQLite.</summary>
public sealed class RuntimeServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string AllText(FakeChatRequest request) =>
        string.Join("\n", request.Messages.SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text));

    [Fact]
    public async Task Projected_rows_match_the_durable_state_after_a_scripted_run()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("lookup", new { q = "x" }), Turns.Text("All ", "done."));
        var tool = new LambdaTool("lookup", (_, _) => ValueTask.FromResult(ToolResult.Text("found it")));
        await using var app = Create(models, [tool]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        var submitted = await SubmitAsync(client, thread.Id, "look it up");
        submitted.AttachedToActiveRun.ShouldBeFalse();
        var run = await WaitForRunAsync(client, submitted.RunId, RunStatus.Completed);

        var entries = (await EntriesAsync(client, thread.Id)).Items;
        entries.Select(e => e.Type).ShouldBe([EntryTypes.UserMessage, EntryTypes.AssistantMessage, EntryTypes.ToolResult, EntryTypes.AssistantMessage]);
        entries.ShouldAllBe(e => e.State == EntryState.Sealed && e.RunId == run.Id);

        run.StartedAt.ShouldNotBeNull();
        run.CompletedAt.ShouldNotBeNull();
        run.StepCount.ShouldBe(2);
        run.InputTokens.ShouldBe(220);
        run.OutputTokens.ShouldBe(40);
        run.CachedInputTokens.ShouldBe(20);
        run.CostMicroUsd.ShouldBeGreaterThan(0);
        run.Steps!.Select(s => s.Index).ShouldBe([0, 1]);
        run.Steps!.Select(s => s.AssistantEntrySeq).ShouldBe([2L, 4L]);
        run.Steps!.ShouldAllBe(s => s.CompletedAt != null && s.ModelId == ModelId);
        var call = run.ToolCalls!.Single();
        call.ToolName.ShouldBe("lookup");
        call.Status.ShouldBe(ToolCallStatus.Succeeded);
        call.ResultEntrySeq.ShouldBe(3L);
        call.ResultPreview.ShouldBe("found it");
        call.StepId.ShouldBe(run.Steps![0].Id);
        call.Arguments.GetProperty("q").GetString().ShouldBe("x");

        await using var db = app.CreateDbContext();
        var state = await db.AgentRuntimeStates.IgnoreQueryFilters().SingleAsync(s => s.AgentId == agentId, Ct);
        state.Status.ShouldBe(AgentStatus.Idle);
        state.ActiveRunCount.ShouldBe(0);
        state.LastActivityAt.ShouldNotBeNull();
        var row = await db.Threads.IgnoreQueryFilters().SingleAsync(t => t.Id == thread.Id, Ct);
        row.LastEntryAt.ShouldBe(entries[^1].CreatedAt);
    }

    [Fact]
    public async Task A_failed_run_marks_the_agent_as_error_and_notifies_the_owner()
    {
        var models = new ScriptedModels();
        models.Script(new ScriptedTurn { Error = new ScriptedError(Otomo.Providers.ModelCallErrorKind.AuthFailed) });
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        var run = await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "hi")).RunId, RunStatus.Failed);
        run.ErrorCode.ShouldBe("provider_auth_failed");

        await using var db = app.CreateDbContext();
        var state = await db.AgentRuntimeStates.IgnoreQueryFilters().SingleAsync(s => s.AgentId == agentId, Ct);
        state.Status.ShouldBe(AgentStatus.Error);
        state.LastErrorCode.ShouldBe("provider_auth_failed");
        var notification = await db.Notifications.IgnoreQueryFilters().SingleAsync(Ct);
        notification.Kind.ShouldBe(NotificationKind.RunFailed);
        notification.Route.ShouldBe($"/agents/{agentId}/threads/{thread.Id}");
    }

    [Fact]
    public async Task The_same_request_id_twice_creates_one_entry_and_one_run()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("hello"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        var first = await SubmitAsync(client, thread.Id, "hi", requestId: "req-1");
        var second = await SubmitAsync(client, thread.Id, "hi", requestId: "req-1");
        second.ShouldBe(first);
        await WaitForRunAsync(client, first.RunId, RunStatus.Completed);

        (await EntriesAsync(client, thread.Id)).Items.Count(e => e.Type == EntryTypes.UserMessage).ShouldBe(1);
        (await client.GetFromJsonAsync<Otomo.Server.Api.CursorPage<RunDto>>($"/api/agents/{agentId}/runs", OtomoJson.Options, Ct))!.Items.Count.ShouldBe(1);
        models.For(ModelId).Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Creating_a_thread_with_a_message_is_idempotent()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("hello"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);

        async Task<NewThreadSubmissionDto> PostAsync()
        {
            var response = await client.PostAsJsonAsync($"/api/agents/{agentId}/submissions", new { requestId = "new-1", text = "start", title = "Kickoff" }, OtomoJson.Options, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
            return (await response.Content.ReadFromJsonAsync<NewThreadSubmissionDto>(OtomoJson.Options, Ct))!;
        }

        var first = await PostAsync();
        var second = await PostAsync();
        second.ShouldBe(first);
        await WaitForRunAsync(client, first.RunId!.Value, RunStatus.Completed);
        var threads = (await client.GetFromJsonAsync<Otomo.Server.Api.CursorPage<ThreadDto>>($"/api/agents/{agentId}/threads", OtomoJson.Options, Ct))!;
        threads.Items.Single().Title.ShouldBe("Kickoff");
    }

    [Fact]
    public async Task Steer_during_a_run_reaches_the_next_model_call_and_queue_waits_for_the_run()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var models = new ScriptedModels();
        models.Script(Turns.Tool("block"), Turns.Text("noted"), Turns.Text("queued answer"));
        var tool = new LambdaTool("block", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return ToolResult.Text("released");
        });
        await using var app = Create(models, [tool]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        var started = await SubmitAsync(client, thread.Id, "go");
        await WaitForRunAsync(client, started.RunId, r => r.ToolCalls?.Any(c => c.Status == ToolCallStatus.Running) == true);

        var steer = await SubmitAsync(client, thread.Id, "also mention cats");
        steer.AttachedToActiveRun.ShouldBeTrue();
        steer.RunId.ShouldBe(started.RunId);
        var queued = await SubmitAsync(client, thread.Id, "afterwards: dogs", mode: "queue");
        queued.AttachedToActiveRun.ShouldBeTrue();
        queued.RunId.ShouldNotBe(started.RunId);
        (await WaitForRunAsync(client, queued.RunId, RunStatus.Queued)).StartedAt.ShouldBeNull();

        release.SetResult(true);
        await WaitForRunAsync(client, started.RunId, RunStatus.Completed);
        await WaitForRunAsync(client, queued.RunId, RunStatus.Completed);

        var requests = models.For(ModelId).Requests;
        requests.Count.ShouldBe(3);
        AllText(requests[0]).ShouldNotContain("cats");
        AllText(requests[1]).ShouldContain("also mention cats");
        AllText(requests[1]).ShouldNotContain("dogs");
        AllText(requests[2]).ShouldContain("afterwards: dogs");
    }

    [Fact]
    public async Task Submissions_to_a_disabled_agent_are_rejected()
    {
        await using var app = Create(new ScriptedModels());
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        (await client.PutAsJsonAsync($"/api/agents/{agentId}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync($"/api/threads/{thread.Id}/submissions", new { requestId = "r", text = "hi" }, OtomoJson.Options, Ct);
        await response.ShouldBeProblemAsync(HttpStatusCode.Conflict, "agent_disabled");
        await (await client.PostAsJsonAsync($"/api/threads/{thread.Id}/submissions", new { requestId = "r2", text = "" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "empty_message");
    }
}
