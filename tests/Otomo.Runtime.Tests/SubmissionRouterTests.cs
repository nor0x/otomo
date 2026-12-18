using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Threads;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-03: the thread submission router (the HTTP side is covered by the server tests).</summary>
public sealed class SubmissionRouterTests
{
    private static Task<SubmitResult> SubmitAsync(RuntimeFixture f, Guid thread, string type, string text, SubmissionMode? mode = null) =>
        f.Harness.SubmitAsync(thread, new SubmissionRequest(Guid.NewGuid().ToString("N"), type,
            new ThreadSubmission { Text = text, Mode = mode, RunId = Guid.CreateVersion7() }.ToJson()), RuntimeFixture.Ct);

    [Fact]
    public async Task A_job_prompt_queues_behind_the_active_run_and_notifies_when_done()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = new TestTool("block", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return ToolResult.Text("ok");
        });
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(block)));
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("block", new { })), Turns.Text("user run done"), Turns.Text("job done"));
        await f.StartAsync();

        var userRun = (await f.SubmitAsync(thread, "work")).TaskId!.Value;
        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ToolCallChanged>().Any(c => c.Status == ToolCallStatus.Running), "the tool");
        var job = await SubmitAsync(f, thread, SubmissionTypes.JobPrompt, "nightly report");
        job.TaskId.ShouldBe(userRun); // attached: queued, not steered
        var queued = (await f.DocAsync<QueueDoc>(thread, ThreadDocs.Queue))!.Items.Single();
        queued.Origin.ShouldBe(RunOrigin.Job);

        release.SetResult();
        (await f.WaitForEndAsync(userRun)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.WaitForEndAsync(queued.RunId)).Status.ShouldBe(DurableTaskStatus.Completed);

        var jobMessage = (await f.EntriesAsync(thread)).OfType(EntryTypes.UserMessage).Single(e => e.RunId == queued.RunId).Payload<UserMessagePayload>();
        jobMessage.SubmittedBy.ShouldBe(SubmissionSource.Job);
        f.Projected<RunCreated>().Single(r => r.RunId == queued.RunId).Origin.ShouldBe(RunOrigin.Job);
        // A non-user run notifies on completion; the quick user run does not.
        f.Projected<NotificationRequested>().Single().Kind.ShouldBe(NotificationKind.RunCompleted);
    }

    [Fact]
    public async Task Unknown_types_disabled_agents_external_harnesses_and_missing_threads_are_rejected()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();

        static string? Code(SubmitResult r) => r.Status == SubmissionStatus.Rejected ? r.Result?["code"]?.GetValue<string>() : null;

        Code(await SubmitAsync(f, thread, "made.up", "x")).ShouldBe("unknown_submission_type");
        Code(await SubmitAsync(f, Guid.CreateVersion7(), SubmissionTypes.UserMessage, "x")).ShouldBe("thread_not_found");

        agent.Enabled = false;
        Code(await SubmitAsync(f, thread, SubmissionTypes.UserMessage, "x")).ShouldBe("agent_disabled");
        agent.Enabled = true;
        agent.ArchivedAt = f.Clock.GetUtcNow();
        Code(await SubmitAsync(f, thread, SubmissionTypes.UserMessage, "x")).ShouldBe("agent_disabled");
        agent.ArchivedAt = null;

        // Without Otomo.ExternalHarness there is no task for external CLI agents.
        var external = f.CreateAgent(new AgentConfig { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli } }, "Cli");
        external.HarnessKind = HarnessKind.ExternalCli;
        var cliThread = await f.CreateThreadAsync(external);
        Code(await SubmitAsync(f, cliThread, SubmissionTypes.UserMessage, "x")).ShouldBe("harness_not_supported");

        (await f.EntriesAsync(thread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_request_id_is_routed_once()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("once"));
        await f.StartAsync();

        var first = await f.SubmitAsync(thread, "hi", requestId: "same");
        var second = await f.SubmitAsync(thread, "hi", requestId: "same");
        second.Duplicate.ShouldBeTrue();
        second.SubmissionId.ShouldBe(first.SubmissionId);
        (await f.WaitForEndAsync(first.TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.UserMessage).Count().ShouldBe(1);
        f.Projected<RunCreated>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task External_agents_start_their_own_task_and_queue_every_message_sent_during_a_run()
    {
        var starter = new HoldRunStarter();
        await using var f = new RuntimeFixture(s =>
        {
            s.AddSingleton<IExternalRunStarter>(starter);
            s.AddDurableTask<HoldRunStarter.Task, HoldRunStarter.State>();
        });
        starter.Definition = f.Services.GetRequiredService<HoldRunStarter.Task>();
        var agent = f.CreateAgent(new AgentConfig { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli } }, "Cli");
        agent.HarnessKind = HarnessKind.ExternalCli;
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();

        var first = await f.SubmitAsync(thread, "first");
        var runId = first.TaskId!.Value;
        starter.Started.ShouldHaveSingleItem().RunId.ShouldBe(runId);
        (await f.Harness.GetTaskAsync(runId, RuntimeFixture.Ct))!.Kind.ShouldBe(HoldRunStarter.Task.KindName);
        (await f.DocAsync<ActiveRunDoc>(thread, ThreadDocs.ActiveRun))!.RunId.ShouldBe(runId);

        // Steering is asked for, but external CLIs only queue.
        var second = await f.SubmitAsync(thread, "second", SubmissionMode.Steer);
        second.TaskId.ShouldBe(runId);
        (await f.DocAsync<InboxDoc>(thread, ThreadDocs.Inbox)).ShouldBeNull();
        var queued = (await f.DocAsync<QueueDoc>(thread, ThreadDocs.Queue))!.Items.ShouldHaveSingleItem();
        starter.Started.Count.ShouldBe(1);
        f.Projected<RunCreated>().Select(r => r.RunId).ShouldBe([runId, queued.RunId]);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.UserMessage).Select(e => e.Payload<UserMessagePayload>().Text).ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task A_native_run_that_ends_starts_a_queued_run_with_the_agents_current_harness()
    {
        var starter = new HoldRunStarter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = new TestTool("block", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return ToolResult.Text("ok");
        });
        await using var f = new RuntimeFixture(s =>
        {
            s.AddSingleton<IToolProvider>(new TestToolProvider(block));
            s.AddSingleton<IExternalRunStarter>(starter);
            s.AddDurableTask<HoldRunStarter.Task, HoldRunStarter.State>();
        });
        starter.Definition = f.Services.GetRequiredService<HoldRunStarter.Task>();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("block", new { })), Turns.Text("done"));
        await f.StartAsync();

        var native = (await f.SubmitAsync(thread, "work")).TaskId!.Value;
        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ToolCallChanged>().Any(c => c.Status == ToolCallStatus.Running), "the tool");
        await f.SubmitAsync(thread, "next", SubmissionMode.Queue);
        var queued = (await f.DocAsync<QueueDoc>(thread, ThreadDocs.Queue))!.Items.Single();

        // The agent became an external CLI agent while its native run was active.
        f.NewVersion(agent, new AgentConfig { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli } });
        agent.HarnessKind = HarnessKind.ExternalCli;
        release.SetResult();
        (await f.WaitForEndAsync(native)).Status.ShouldBe(DurableTaskStatus.Completed);

        await RuntimeFixture.WaitUntilAsync(() => Task.FromResult(!starter.Started.IsEmpty), "the external run");
        starter.Started.Single().RunId.ShouldBe(queued.RunId);
        (await f.Harness.GetTaskAsync(queued.RunId, RuntimeFixture.Ct))!.Kind.ShouldBe(HoldRunStarter.Task.KindName);
        (await f.DocAsync<QueueDoc>(thread, ThreadDocs.Queue))!.Items.ShouldBeEmpty();
        (await f.DocAsync<ActiveRunDoc>(thread, ThreadDocs.ActiveRun))!.RunId.ShouldBe(queued.RunId);
    }

    /// <summary>An external run starter whose task waits until cancelled.</summary>
    private sealed class HoldRunStarter : IExternalRunStarter
    {
        public System.Collections.Concurrent.ConcurrentQueue<RunStartArgs> Started { get; } = new();

        public Task? Definition { get; set; }

        public void Start(CommitBuilder tx, RunStartArgs args)
        {
            Started.Enqueue(args);
            tx.StartTask(Definition!, new State(), new StartTaskOptions(TaskId: args.RunId, ConversationId: args.ThreadId, ParentTaskId: args.ParentTaskId));
        }

        public sealed class State
        {
            public int Ticks { get; set; }
        }

        public sealed class Task : TaskDefinition<State>
        {
            public const string KindName = "test.external-run";

            public override string Name => KindName;

            public override string InitialPhase => "hold";

            public override IReadOnlyDictionary<string, PhaseHandler<State>> Phases => new Dictionary<string, PhaseHandler<State>>
            {
                ["hold"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<State>.Sleep("hold", ctx.State, null, new SignalWait("test.never", "x"))),
            };
        }
    }
}
