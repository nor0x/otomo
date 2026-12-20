using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Durable.Tests;

using Phases = Dictionary<string, PhaseHandler<Counter>>;

public sealed class HarnessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TestTask<Counter> Task(string name, Phases phases, Func<TaskContext<Counter>, AbortReason, ValueTask>? onAbort = null, int restartLimit = 5) =>
        new(name, phases.Keys.First(), phases, restartLimit: restartLimit, onAbort: onAbort);

    // ---------- entry sequence numbers in emits and projections (spec 06 §9.1) ----------

    [Fact]
    public async Task A_phase_can_announce_entries_it_appends_with_their_sequence_numbers()
    {
        var projected = new ConcurrentQueue<object>();
        var clock = TestClock.Create();
        var storage = new InMemoryDurableStorage(clock, changes => { foreach (var c in changes) { projected.Enqueue(c); } });
        var conversation = Guid.CreateVersion7();
        var def = Task("announce", new Phases
        {
            ["stream"] = async (ctx, ct) =>
            {
                await using var writer = await ctx.BeginStreamingEntryAsync("live", new JsonObject(), null,
                    (tx, entry) => tx.Emit("thread:x", "entry.appended", seqs => new { seq = seqs.Of(entry) }), ct);
                var handle = ctx.Tx.AppendEntry(conversation, "done", new JsonObject());
                ctx.Tx.Project(seqs => $"projected {seqs.Of(handle)}");
                ctx.Tx.Emit("thread:x", "entry.appended", seqs => new { seq = seqs.Of(handle) });
                return PhaseOutcome<Counter>.Complete(ctx.State);
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), storage, clock);
        await h.Harness.CreateConversationAsync(conversation, null, Ct);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), new StartTaskOptions(ConversationId: conversation), Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Completed);

        (await storage.ReadOutboxAsync(0, 10, Ct)).Select(r => r.Data["seq"]!.GetValue<long>()).ShouldBe([1L, 2L]);
        projected.ShouldBe(["projected 2"]);
    }

    // ---------- DH-04 scheduler ----------

    [Fact]
    public async Task Hundred_tasks_complete_exactly_once_with_concurrency_eight()
    {
        var runs = new ConcurrentDictionary<(Guid, string), int>();
        var active = 0;
        var maxActive = 0;
        async Task<PhaseOutcome<Counter>> Work(TaskContext<Counter> ctx, string next, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            runs.AddOrUpdate((ctx.TaskId, ctx.Phase), 1, (_, n) => n + 1);
            await System.Threading.Tasks.Task.Delay(Random.Shared.Next(0, 15), ct);
            Interlocked.Decrement(ref active);
            return next == "" ? PhaseOutcome<Counter>.Complete(ctx.State with { N = ctx.State.N + 1 }) : PhaseOutcome<Counter>.Next(next, ctx.State with { N = ctx.State.N + 1 });
        }
        var def = Task("work", new Phases
        {
            ["one"] = (ctx, ct) => Work(ctx, "two", ct),
            ["two"] = (ctx, ct) => Work(ctx, "", ct),
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), configure: o => o.MaxConcurrency = 8);
        var ids = new List<Guid>();
        for (var i = 0; i < 100; i++)
        {
            ids.Add(await h.Harness.StartTaskAsync(def, new Counter(), null, Ct));
        }

        await h.StartAsync();
        foreach (var id in ids)
        {
            var done = await h.WaitForAsync(id, DurableTaskStatus.Completed);
            done.State["n"]!.GetValue<int>().ShouldBe(2);
        }

        runs.Count.ShouldBe(200);
        runs.Values.ShouldAllBe(n => n == 1);
        maxActive.ShouldBeLessThanOrEqualTo(8);
        maxActive.ShouldBeGreaterThan(1);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact]
    public async Task Stop_gives_running_phases_back_and_resume_reruns_them()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reruns = new ConcurrentBag<bool>();
        var def = Task("slow", new Phases
        {
            ["wait"] = async (ctx, ct) =>
            {
                reruns.Add(ctx.IsRerun);
                if (!ctx.IsRerun)
                {
                    started.TrySetResult();
                    await System.Threading.Tasks.Task.Delay(Timeout.Infinite, ct);
                }
                return PhaseOutcome<Counter>.Complete(ctx.State);
            },
        });
        var storage = new InMemoryDurableStorage();
        Guid id;
        await using (var first = new TestHarness(new TaskRegistry().Register(def), storage))
        {
            id = await first.Harness.StartTaskAsync(def, new Counter(), null, Ct);
            await first.StartAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await first.Harness.StopAsync(Ct);
            var released = (await storage.GetTaskAsync(id, Ct))!;
            (released.Status, released.LeaseOwner).ShouldBe((DurableTaskStatus.Pending, null));
        }

        await using var second = new TestHarness(new TaskRegistry().Register(def), storage);
        await second.StartAsync();
        await second.WaitForAsync(id, DurableTaskStatus.Completed);
        reruns.OrderBy(r => r).ShouldBe([false, true]);
    }

    [Fact]
    public async Task A_second_stop_waits_until_the_running_phases_have_ended()
    {
        // The host stops its services twice under WebApplicationFactory (its own StopAsync and the app's RunAsync); a
        // second stop that returned at once let the host dispose the storage while a phase still gave its task back.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var def = Task("slow-stop", new Phases
        {
            ["wait"] = async (ctx, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await System.Threading.Tasks.Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    await release.Task;
                    throw;
                }
                return PhaseOutcome<Counter>.Complete(ctx.State);
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var first = h.Harness.StopAsync(Ct);
        var second = h.Harness.StopAsync(Ct);
        await System.Threading.Tasks.Task.Delay(200, Ct);
        (first.IsCompleted, second.IsCompleted).ShouldBe((false, false));

        release.SetResult();
        await System.Threading.Tasks.Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    // ---------- DH-05 commits, intents, memos ----------

    [Fact]
    public async Task A_phase_that_committed_an_intent_and_then_failed_reruns_and_sees_the_intent()
    {
        var sideEffects = 0;
        var seen = new ConcurrentQueue<(bool Rerun, bool Intent)>();
        var conversation = Guid.CreateVersion7();
        var def = Task("intent", new Phases
        {
            ["act"] = async (ctx, ct) =>
            {
                seen.Enqueue((ctx.IsRerun, ctx.State.Intent));
                if (ctx.State.Intent)
                {
                    // Rule 2: the side effect may have happened; report it instead of repeating it.
                    return PhaseOutcome<Counter>.Complete(ctx.State with { Note = "interrupted" });
                }
                await ctx.CommitNowAsync(tx => tx.AppendEntry(conversation, "tool_call", new JsonObject { ["status"] = "started" }), ctx.State with { Intent = true }, ct);
                Interlocked.Increment(ref sideEffects);
                throw new InvalidOperationException("crash after the side effect");
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        await h.Harness.CreateConversationAsync(conversation, null, Ct);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), new StartTaskOptions(ConversationId: conversation), Ct);
        await h.StartAsync();

        var done = await h.WaitForAsync(id, DurableTaskStatus.Completed);

        done.State["note"]!.GetValue<string>().ShouldBe("interrupted");
        seen.ShouldBe([(false, false), (true, true)]);
        sideEffects.ShouldBe(1);
        (await h.Harness.ReadEntriesAsync(conversation, 0, 10, Ct)).Single().Type.ShouldBe("tool_call");
    }

    [Fact]
    public async Task Memos_are_computed_once_across_reruns()
    {
        var calls = 0;
        var attempts = 0;
        var def = Task("memo", new Phases
        {
            ["fetch"] = async (ctx, ct) =>
            {
                var value = await ctx.MemoAsync("http", _ => System.Threading.Tasks.Task.FromResult(Interlocked.Increment(ref calls) * 10), ct);
                var none = await ctx.MemoAsync<string?>("nothing", _ => System.Threading.Tasks.Task.FromResult<string?>(null), ct);
                none.ShouldBeNull();
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new TimeoutException("flaky");
                }
                return PhaseOutcome<Counter>.Complete(ctx.State with { N = value });
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();

        (await h.WaitForAsync(id, DurableTaskStatus.Completed)).State["n"]!.GetValue<int>().ShouldBe(10);
        calls.ShouldBe(1);
        attempts.ShouldBe(2);
    }

    // ---------- Submissions ----------

    private sealed class Router(TestTask<Counter> def) : ISubmissionRouter
    {
        public async ValueTask<RouteDecision> RouteAsync(SubmissionContext ctx, CancellationToken ct)
        {
            if (ctx.Submission.Type == "spam")
            {
                return new RouteDecision.Rejected("rejected", "No spam.");
            }
            var active = await ctx.Reader.ListTasksAsync(new TaskQuery(NonTerminalOnly: true, ConversationId: ctx.ConversationId), ct);
            if (active.Count > 0)
            {
                ctx.Tx.Signal(active[0].Id, Steer, ctx.Submission.Id.ToString(), ctx.Submission.Payload["text"]!.GetValue<string>());
                return new RouteDecision.Attached(active[0].Id);
            }
            ctx.Tx.AppendEntry(ctx.ConversationId, "user", ctx.Submission.Payload);
            var id = ctx.Tx.StartTask(def, new Counter(Note: ctx.Submission.Payload["text"]!.GetValue<string>()), new StartTaskOptions(ConversationId: ctx.ConversationId));
            return new RouteDecision.StartTask(id);
        }
    }

    private static readonly SignalDefinition<string> Steer = new("steer");

    [Fact]
    public async Task Submissions_are_routed_once_per_request_id()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var def = Task("chat", new Phases
        {
            ["run"] = async (ctx, ct) =>
            {
                await release.Task.WaitAsync(ct);
                return PhaseOutcome<Counter>.Complete(ctx.State, new JsonObject { ["reply"] = "done" });
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), services: s => s.AddSingleton<ISubmissionRouter>(new Router(def)));
        var conversation = Guid.CreateVersion7();
        await h.Harness.CreateConversationAsync(conversation, null, Ct);
        await h.StartAsync();

        var first = await h.Harness.SubmitAsync(conversation, new SubmissionRequest("r1", "message", new JsonObject { ["text"] = "hi" }), Ct);
        var again = await h.Harness.SubmitAsync(conversation, new SubmissionRequest("r1", "message", new JsonObject { ["text"] = "hi" }), Ct);
        var steer = await h.Harness.SubmitAsync(conversation, new SubmissionRequest("r2", "message", new JsonObject { ["text"] = "also" }), Ct);
        var spam = await h.Harness.SubmitAsync(conversation, new SubmissionRequest("r3", "spam", new JsonObject()), Ct);

        (first.Duplicate, first.Status, first.TaskId is not null).ShouldBe((false, SubmissionStatus.Processing, true));
        (again.Duplicate, again.SubmissionId, again.TaskId).ShouldBe((true, first.SubmissionId, first.TaskId));
        (steer.Duplicate, steer.TaskId).ShouldBe((false, first.TaskId));
        (spam.Status, spam.Result!["code"]!.GetValue<string>()).ShouldBe((SubmissionStatus.Rejected, "rejected"));
        (await h.Harness.ListTasksAsync(new TaskQuery(ConversationId: conversation), Ct)).Count.ShouldBe(1);
        (await h.Harness.ReadEntriesAsync(conversation, 0, 10, Ct)).Count.ShouldBe(1);
        var signals = await h.Storage.GetSignalsAsync(first.TaskId!.Value, Ct);
        signals.Single(s => s.Name == "steer").ValueAs<string>().ShouldBe("also");
        signals.Single(s => s.Name == BuiltinSignals.Submission).Key.ShouldBe(steer.SubmissionId.ToString());

        release.SetResult();
        await h.WaitForAsync(first.TaskId!.Value, DurableTaskStatus.Completed);
        var done = await h.Harness.SubmitAsync(conversation, new SubmissionRequest("r1", "message", new JsonObject()), Ct);
        (done.Duplicate, done.Status, done.Result!["result"]!["reply"]!.GetValue<string>()).ShouldBe((true, SubmissionStatus.Done, "done"));
    }

    [Fact]
    public async Task Concurrent_duplicate_submissions_start_one_task()
    {
        var def = Task("chat", new Phases { ["run"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)) });
        await using var h = new TestHarness(new TaskRegistry().Register(def), services: s => s.AddSingleton<ISubmissionRouter>(new Router(def)));
        var conversation = Guid.CreateVersion7();
        await h.Harness.CreateConversationAsync(conversation, null, Ct);

        var results = await System.Threading.Tasks.Task.WhenAll(Enumerable.Range(0, 20).Select(_ => System.Threading.Tasks.Task.Run(() =>
            h.Harness.SubmitAsync(conversation, new SubmissionRequest("same", "message", new JsonObject { ["text"] = "x" }), Ct))));

        results.Count(r => !r.Duplicate).ShouldBe(1);
        results.Select(r => r.TaskId).Distinct().Count().ShouldBe(1);
        (await h.Harness.ListTasksAsync(new TaskQuery(ConversationId: conversation), Ct)).Count.ShouldBe(1);
    }

    // ---------- DH-06 outbox ----------

    private sealed class RecordingListener : IOutboxListener
    {
        public int Notifications;

        public void OnOutboxWritten() => Interlocked.Increment(ref Notifications);
    }

    [Fact]
    public async Task Events_are_delivered_in_commit_order_and_never_for_rejected_commits()
    {
        var listener = new RecordingListener();
        await using var h = new TestHarness(new TaskRegistry(), listener: listener);
        var scope = Guid.CreateVersion7();

        await h.Harness.CommitAsync(tx => { tx.Emit("workspace", "first", new { n = 1 }); tx.Emit("workspace", "second", new { n = 2 }); }, Ct);
        await Should.ThrowAsync<DurableCommitException>(() => h.Harness.CommitAsync(tx =>
        {
            tx.Emit("workspace", "rolled-back", new { n = 0 });
            tx.SetStateDoc(scope, "doc", new { v = 1 }, expectedVersion: 3);
        }, Ct));
        await h.Harness.CommitAsync(tx => tx.Emit("thread:1", "third", new { n = 3 }), Ct);

        listener.Notifications.ShouldBe(2);
        using var dispatcher = new OutboxDispatcher(h.Storage, TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);
        var sent = new List<string>();
        (await dispatcher.DrainAsync((row, _) => { sent.Add($"{row.Topic}/{row.Type}/{row.Data["n"]}"); return default; }, Ct)).ShouldBe(3);
        sent.ShouldBe(["workspace/first/1", "workspace/second/2", "thread:1/third/3"]);
        (await dispatcher.DrainAsync((_, _) => throw new InvalidOperationException("nothing left"), Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_publish_is_retried_on_the_next_drain()
    {
        await using var h = new TestHarness(new TaskRegistry());
        await h.Harness.CommitAsync(tx => { tx.Emit("w", "a", new { }); tx.Emit("w", "b", new { }); }, Ct);
        using var dispatcher = new OutboxDispatcher(h.Storage, TimeProvider.System, NullLogger<OutboxDispatcher>.Instance);

        var sent = new List<string>();
        (await dispatcher.DrainAsync((row, _) => row.Type == "b" ? throw new IOException("hub down") : Record(row), Ct)).ShouldBe(1);
        (await dispatcher.DrainAsync((row, _) => Record(row), Ct)).ShouldBe(1);
        sent.ShouldBe(["a", "b"]);

        ValueTask Record(OutboxRecord row)
        {
            sent.Add(row.Type);
            return default;
        }
    }

    // ---------- DH-07 signals, sleep, timers, children, cancellation ----------

    private static readonly SignalDefinition<string> Answer = new("answer", v => v.Length > 0);

    [Fact]
    public async Task Signals_wake_a_sleeping_task_and_report_their_outcome()
    {
        // The woken phase waits until the duplicate has been sent: a task that completed first answers Closed, which
        // spec 07 §6.3 checks before Duplicate.
        var duplicateSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var def = Task("ask", new Phases
        {
            ["ask"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Sleep("answered", ctx.State, null, Answer.Wait("q1"))),
            ["answered"] = async (ctx, ct) =>
            {
                await duplicateSent.Task.WaitAsync(ct);
                return PhaseOutcome<Counter>.Complete(ctx.State with { Note = ctx.ReadSignal(Answer, "q1") });
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Sleeping);

        (await h.Harness.SignalAsync(Guid.CreateVersion7(), Answer, "q1", "x", Ct)).ShouldBe(SignalResult.NotFound);
        (await h.Harness.SignalAsync(id, Answer, "q1", "", Ct)).ShouldBe(SignalResult.Invalid);
        (await h.Harness.SignalAsync(id, Answer, "q1", "blue", Ct)).ShouldBe(SignalResult.Delivered);
        (await h.Harness.SignalAsync(id, Answer, "q1", "red", Ct)).ShouldBe(SignalResult.Duplicate);
        duplicateSent.SetResult();

        (await h.WaitForAsync(id, DurableTaskStatus.Completed)).State["note"]!.GetValue<string>().ShouldBe("blue");
        (await h.Harness.SignalAsync(id, Answer, "q2", "late", Ct)).ShouldBe(SignalResult.Closed);
        (await h.Storage.GetSignalsAsync(id, Ct)).Single().ConsumedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Timers_wake_sleeping_tasks_when_the_clock_reaches_them()
    {
        var clock = TestClock.Create();
        var def = Task("timer", new Phases
        {
            ["sleep"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Sleep("wake", ctx.State, ctx.Time.GetUtcNow().AddMinutes(10))),
            ["wake"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State with { Note = ctx.Time.GetUtcNow().ToString("O") })),
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), time: clock);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        var sleeping = await h.WaitForAsync(id, DurableTaskStatus.Sleeping);
        sleeping.WakeAt.ShouldBe(TestClock.Start.AddMinutes(10));

        clock.Advance(TimeSpan.FromMinutes(9));
        await System.Threading.Tasks.Task.Delay(100, Ct);
        (await h.Harness.GetTaskAsync(id, Ct))!.Status.ShouldBe(DurableTaskStatus.Sleeping);

        clock.Advance(TimeSpan.FromMinutes(1));
        (await h.WaitForAsync(id, DurableTaskStatus.Completed)).State["note"]!.GetValue<string>().ShouldBe(TestClock.Start.AddMinutes(10).ToString("O"));
    }

    [Fact]
    public async Task A_clock_that_moves_while_the_scheduler_sets_up_its_sleep_still_wakes_the_task()
    {
        // The clock jumps past the wake time after the scheduler has worked out how long to sleep but before its timer
        // exists, as a test clock advanced from another thread can; that timer then waits for a time already gone.
        var clock = new JumpingClock(TestClock.Start);
        var def = Task("jump", new Phases
        {
            ["sleep"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Sleep("wake", ctx.State, ctx.Time.GetUtcNow().AddMinutes(10))),
            ["wake"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), time: clock);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Sleeping);

        clock.JumpBeforeNextTimer = TimeSpan.FromMinutes(10);
        clock.Advance(TimeSpan.FromSeconds(1)); // the scheduler's poll: it goes round and sets up its next sleep
        await h.WaitForAsync(id, DurableTaskStatus.Completed);
    }

    /// <summary>A fake clock that moves on by <see cref="JumpBeforeNextTimer"/> just before it creates the next timer.</summary>
    private sealed class JumpingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private long _jumpTicks;

        public TimeSpan JumpBeforeNextTimer
        {
            set => Interlocked.Exchange(ref _jumpTicks, value.Ticks);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var jump = Interlocked.Exchange(ref _jumpTicks, 0);
            if (jump > 0)
            {
                Advance(TimeSpan.FromTicks(jump));
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task A_parent_waits_for_its_children_and_reads_their_results()
    {
        var child = Task("child", new Phases
        {
            ["work"] = async (ctx, ct) =>
            {
                await System.Threading.Tasks.Task.Delay(ctx.State.N * 5, ct);
                return ctx.State.N == 3
                    ? PhaseOutcome<Counter>.Fail(ctx.State, "odd", "Three is not allowed.")
                    : PhaseOutcome<Counter>.Complete(ctx.State, ctx.State.N * 10);
            },
        });
        var parent = Task("parent", new Phases
        {
            ["fork"] = (ctx, _) =>
            {
                List<Guid> ids = [.. Enumerable.Range(1, 3).Select(n => ctx.Tx.StartChildTask(child, new Counter(n)))];
                return System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.WaitForChildren("join", ctx.State with { Children = ids }, [.. ids]));
            },
            ["join"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State with
            {
                N = ctx.ChildResults.Where(r => r.Status == DurableTaskStatus.Completed).Sum(r => r.Result!.GetValue<int>()),
                Note = string.Join(",", ctx.ChildResults.Where(r => r.Error is not null).Select(r => r.Error!.Code)),
            })),
        });
        await using var h = new TestHarness(new TaskRegistry().Register(child).Register(parent));
        var id = await h.Harness.StartTaskAsync(parent, new Counter(), null, Ct);
        await h.StartAsync();

        var done = await h.WaitForAsync(id, DurableTaskStatus.Completed);
        (done.State["n"]!.GetValue<int>(), done.State["note"]!.GetValue<string>()).ShouldBe((30, "odd"));
        var children = await h.Harness.ListTasksAsync(new TaskQuery(ParentTaskId: id), Ct);
        children.Count.ShouldBe(3);
        children.ShouldAllBe(c => c.ParentTaskId == id && c.Status.IsTerminal());
    }

    [Fact]
    public async Task An_abort_whose_commit_meets_a_concurrent_state_doc_write_runs_again_on_fresh_state()
    {
        // A run's abort reads the thread's docs and writes them with their versions; a message submitted in between
        // (steer or queue while the user stops the run) must not leave the task running until its lease expires.
        var scope = Guid.CreateVersion7();
        TestHarness? harness = null;
        var aborts = 0;
        async ValueTask OnAbort(TaskContext<Counter> ctx, AbortReason reason)
        {
            aborts++;
            var inbox = await harness!.Storage.GetStateDocAsync(scope, "inbox", CancellationToken.None);
            if (aborts == 1)
            {
                await harness.Harness.CommitAsync(tx => tx.SetStateDoc(scope, "inbox", new { n = 2 }), CancellationToken.None);
            }
            ctx.State.Children!.Add(Guid.CreateVersion7());
            ctx.Tx.SetStateDoc(scope, "inbox", new { n = 0 }, expectedVersion: inbox?.Version ?? 0);
        }
        var def = Task("stoppable", new Phases
        {
            ["wait"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Sleep("never", ctx.State, null, Answer.Wait("forever"))),
            ["never"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        }, OnAbort);
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        harness = h;
        await h.Harness.CommitAsync(tx => tx.SetStateDoc(scope, "inbox", new { n = 1 }), Ct);
        var id = await h.Harness.StartTaskAsync(def, new Counter(Children: []), null, Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Sleeping);

        (await h.Harness.CancelTaskAsync(id, "The user stopped it.", Ct)).ShouldBe(CancelResult.Requested);

        var done = await h.WaitForAsync(id, DurableTaskStatus.Cancelled);
        aborts.ShouldBe(2);
        done.State["children"]!.AsArray().Count.ShouldBe(1);
        (await h.Harness.ReadStateDocAsync<JsonObject>(scope, "inbox", Ct))!["n"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public async Task Cancelling_a_parent_cancels_its_children_and_calls_OnAbort_once_each()
    {
        var aborts = new ConcurrentQueue<(string Kind, AbortReason Reason)>();
        ValueTask OnAbort(TaskContext<Counter> ctx, AbortReason reason)
        {
            aborts.Enqueue((ctx.State.Note!, reason));
            ctx.Tx.SetStateDoc(Guid.Empty, $"aborted-{ctx.TaskId}", new { reason });
            return default;
        }
        var child = Task("child", new Phases
        {
            ["wait"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Sleep("never", ctx.State, null, Answer.Wait("forever"))),
            ["never"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        }, OnAbort);
        var parent = Task("parent", new Phases
        {
            ["fork"] = (ctx, _) =>
            {
                var id = ctx.Tx.StartChildTask(child, new Counter(Note: "child"));
                return System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.WaitForChildren("join", ctx.State, id));
            },
            ["join"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        }, OnAbort);
        await using var h = new TestHarness(new TaskRegistry().Register(child).Register(parent));
        var parentId = await h.Harness.StartTaskAsync(parent, new Counter(Note: "parent"), null, Ct);
        await h.StartAsync();
        await h.WaitForAsync(parentId, DurableTaskStatus.Sleeping);
        var childId = (await h.Harness.ListTasksAsync(new TaskQuery(ParentTaskId: parentId), Ct)).Single().Id;
        await h.WaitForAsync(childId, DurableTaskStatus.Sleeping);

        (await h.Harness.CancelTaskAsync(parentId, "The user stopped it.", Ct)).ShouldBe(CancelResult.Requested);

        var p = await h.WaitForAsync(parentId, DurableTaskStatus.Cancelled);
        var c = await h.WaitForAsync(childId, DurableTaskStatus.Cancelled);
        (p.Error!.Code, p.Error.Message).ShouldBe(("cancelled", "The user stopped it."));
        c.Error!.Code.ShouldBe("cancelled");
        aborts.OrderBy(a => a.Kind).ShouldBe([("child", AbortReason.Cancelled), ("parent", AbortReason.Cancelled)]);
        (await h.Harness.ReadStateDocAsync<JsonObject>(Guid.Empty, $"aborted-{childId}", Ct)).ShouldNotBeNull();
        (await h.Harness.CancelTaskAsync(parentId, "again", Ct)).ShouldBe(CancelResult.AlreadyTerminal);
        (await h.Harness.CancelTaskAsync(Guid.CreateVersion7(), "x", Ct)).ShouldBe(CancelResult.NotFound);
    }

    [Fact]
    public async Task Cancelling_a_running_phase_stops_it_in_process()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = 0;
        var def = Task("busy", new Phases
        {
            ["spin"] = async (ctx, ct) =>
            {
                started.TrySetResult();
                await System.Threading.Tasks.Task.Delay(Timeout.Infinite, ct);
                return PhaseOutcome<Counter>.Complete(ctx.State);
            },
        }, (_, reason) => { Interlocked.Increment(ref aborted); return default; });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await h.Harness.CancelTaskAsync(id, "stop", Ct);

        (await h.WaitForAsync(id, DurableTaskStatus.Cancelled)).Error!.Message.ShouldBe("stop");
        aborted.ShouldBe(1);
    }

    // ---------- DH-08 streaming ----------

    private sealed class RecordingSink : IEphemeralSink
    {
        public ConcurrentQueue<(long Seq, object Delta)> Deltas { get; } = new();

        public ValueTask PublishDeltaAsync(Guid conversationId, long seq, object delta, CancellationToken ct)
        {
            Deltas.Enqueue((seq, delta));
            return default;
        }
    }

    [Fact]
    public async Task A_thousand_streaming_updates_in_a_second_take_at_most_eleven_commits_and_one_seal()
    {
        var storage = new ProxyStorage(new InMemoryDurableStorage());
        var streamCommits = 0;
        var seals = 0;
        storage.BeforeCommit = batch =>
        {
            if (batch.Ops.Any(o => o is AppendEntryOp { Streaming: true } or UpdateStreamingEntryOp { Seal: false }))
            {
                Interlocked.Increment(ref streamCommits);
            }
            if (batch.Ops.Any(o => o is UpdateStreamingEntryOp { Seal: true }))
            {
                Interlocked.Increment(ref seals);
            }
            return System.Threading.Tasks.Task.CompletedTask;
        };
        var sink = new RecordingSink();
        var conversation = Guid.CreateVersion7();
        var elapsed = TimeSpan.Zero;
        var def = Task("stream", new Phases
        {
            ["generate"] = async (ctx, ct) =>
            {
                await using var writer = await ctx.BeginStreamingEntryAsync("assistant", new JsonObject { ["text"] = "" }, null, ct);
                var watch = Stopwatch.StartNew();
                var text = "";
                for (var batch = 0; batch < 10; batch++)
                {
                    for (var i = 0; i < 100; i++)
                    {
                        text += "x";
                        writer.Update(new JsonObject { ["text"] = text });
                        writer.OnDelta(new { text = "x" });
                    }
                    await System.Threading.Tasks.Task.Delay(80, ct);
                }
                elapsed = watch.Elapsed;
                await writer.SealAsync(new JsonObject { ["text"] = text, ["done"] = true }, ct);
                return PhaseOutcome<Counter>.Complete(ctx.State);
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), storage, sink: sink);
        await h.Harness.CreateConversationAsync(conversation, null, Ct);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), new StartTaskOptions(ConversationId: conversation), Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Completed);

        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5));
        streamCommits.ShouldBeLessThanOrEqualTo(11);
        streamCommits.ShouldBeGreaterThan(2);
        seals.ShouldBe(1);
        await TestHarness.WaitUntilAsync(() => System.Threading.Tasks.Task.FromResult(sink.Deltas.Count == 1000), "1000 deltas");
        var entry = (await h.Harness.ReadEntriesAsync(conversation, 0, 10, Ct)).Single();
        (entry.State, entry.Payload["text"]!.GetValue<string>().Length, entry.Payload["done"]!.GetValue<bool>()).ShouldBe((EntryState.Sealed, 1000, true));
        sink.Deltas.ShouldAllBe(d => d.Seq == entry.Seq);
    }

    // ---------- DH-11 failures, restart limit, versions ----------

    [Fact]
    public async Task A_phase_that_keeps_throwing_fails_after_three_attempts()
    {
        var attempts = new ConcurrentQueue<bool>();
        var aborts = new ConcurrentQueue<AbortReason>();
        var def = Task("broken", new Phases
        {
            ["boom"] = (ctx, _) =>
            {
                attempts.Enqueue(ctx.IsRerun);
                throw new InvalidOperationException("always");
            },
        }, (_, reason) => { aborts.Enqueue(reason); return default; });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();

        var failed = await h.WaitForAsync(id, DurableTaskStatus.Failed);
        (failed.Error!.Code, failed.Error.Message, failed.Error.Attempts).ShouldBe(("phase_failed", "always", 3));
        attempts.ShouldBe([false, true, true]);
        aborts.ShouldBe([AbortReason.Failed]);
    }

    [Fact]
    public async Task Failed_phases_back_off_before_the_retry()
    {
        var clock = TestClock.Create();
        var attempts = 0;
        var def = Task("flaky", new Phases
        {
            ["try"] = (ctx, _) => Interlocked.Increment(ref attempts) == 1
                ? throw new IOException("flaky")
                : System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), time: clock, configure: o => o.PhaseRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)]);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();

        var waiting = await h.WaitForAsync(id, DurableTaskStatus.Sleeping);
        (waiting.WakeAt, waiting.Error!.Code, waiting.Error.Attempts).ShouldBe((TestClock.Start.AddSeconds(1), "phase_exception", 1));
        clock.Advance(TimeSpan.FromSeconds(1));
        var done = await h.WaitForAsync(id, DurableTaskStatus.Completed);
        done.Error.ShouldBeNull();
        attempts.ShouldBe(2);
    }

    [Fact]
    public async Task PhaseOutcome_Fail_ends_the_task_without_retries()
    {
        var runs = 0;
        var aborts = 0;
        var def = Task("refuse", new Phases
        {
            ["check"] = (ctx, _) =>
            {
                Interlocked.Increment(ref runs);
                ctx.Tx.SetStateDoc(Guid.Empty, "refused", new { yes = true });
                return System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Fail(ctx.State with { N = 9 }, "invalid_input", "Nope."));
            },
        }, (_, _) => { Interlocked.Increment(ref aborts); return default; });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();

        var failed = await h.WaitForAsync(id, DurableTaskStatus.Failed);
        (failed.Error!.Code, failed.State["n"]!.GetValue<int>(), runs, aborts).ShouldBe(("invalid_input", 9, 1, 1));
        (await h.Harness.ReadStateDocAsync<JsonObject>(Guid.Empty, "refused", Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_task_that_keeps_crashing_fails_at_the_restart_limit()
    {
        var clock = TestClock.Create();
        var storage = new InMemoryDurableStorage(clock);
        var ran = 0;
        var def = Task("crashy", new Phases { ["run"] = (ctx, _) => { Interlocked.Increment(ref ran); return System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)); } }, restartLimit: 2);
        var id = Guid.CreateVersion7();
        await storage.CommitAsync(new CommitBatch(null, [new InsertTaskOp(new TaskRecord
        {
            Id = id, Kind = "crashy", Phase = "run", State = new JsonObject(), CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow(),
        })]), Ct);
        // Three owners claim it and die without committing.
        for (var i = 0; i < 3; i++)
        {
            (await storage.ClaimRunnableAsync($"dead-{i}", 1, clock.GetUtcNow(), Ct)).Tasks.Count.ShouldBe(1);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        await using var h = new TestHarness(new TaskRegistry().Register(def), storage, clock);
        await h.StartAsync();

        var failed = await h.WaitForAsync(id, DurableTaskStatus.Failed);
        (failed.Error!.Code, failed.RestartCount, ran).ShouldBe(("restart_limit_exceeded", 3, 0));
    }

    [Fact]
    public async Task Old_task_versions_are_migrated_or_failed_and_never_stop_the_scheduler()
    {
        var storage = new InMemoryDurableStorage();
        async Task<Guid> SeedAsync(string kind, int version)
        {
            var id = Guid.CreateVersion7();
            await storage.CommitAsync(new CommitBatch(null, [new InsertTaskOp(new TaskRecord
            {
                Id = id, Kind = kind, KindVersion = version, Phase = "run", State = new JsonObject { ["count"] = 4 },
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            })]), Ct);
            return id;
        }
        PhaseHandler<Counter> run = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State));
        var migrating = new TestTask<Counter, object>("migrating", "run", new Phases { ["run"] = run }, 2, (from, old) => new Counter(old["count"]!.GetValue<int>() * 10, Note: $"from {from}"));
        var strict = new TestTask<Counter>("strict", "run", new Phases { ["run"] = run }, version: 2);
        var fine = Task("fine", new Phases { ["run"] = run });
        var migrated = await SeedAsync("migrating", 1);
        var unmigratable = await SeedAsync("strict", 1);
        var newer = await SeedAsync("fine", 5);
        var unknown = await SeedAsync("ghost", 1);
        var ok = await SeedAsync("fine", 1);

        await using var h = new TestHarness(new TaskRegistry().Register(migrating).Register(strict).Register(fine), storage);
        await h.StartAsync();

        var m = await h.WaitForAsync(migrated, DurableTaskStatus.Completed);
        (m.State["n"]!.GetValue<int>(), m.State["note"]!.GetValue<string>(), m.KindVersion).ShouldBe((40, "from 1", 2));
        (await h.WaitForEndAsync(unmigratable)).Error!.Code.ShouldBe("unknown_task_version");
        (await h.WaitForEndAsync(newer)).Error!.Code.ShouldBe("unknown_task_version");
        (await h.WaitForEndAsync(unknown)).Error!.Code.ShouldBe("unknown_task_version");
        await h.WaitForAsync(ok, DurableTaskStatus.Completed);
        h.Harness.IsRunning.ShouldBeTrue();
    }

    [Fact]
    public async Task A_storage_error_during_a_commit_stops_the_harness()
    {
        var storage = new ProxyStorage(new InMemoryDurableStorage());
        var def = Task("x", new Phases { ["run"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)) });
        await using var h = new TestHarness(new TaskRegistry().Register(def), storage);
        await h.StartAsync();
        storage.BeforeCommit = _ => throw new IOException("disk full");

        await Should.ThrowAsync<IOException>(() => h.Harness.StartTaskAsync(def, new Counter(), null, Ct));

        h.Harness.Fault.ShouldBeOfType<IOException>();
        await TestHarness.WaitUntilAsync(() => System.Threading.Tasks.Task.FromResult(!h.Harness.IsRunning), "the scheduler to stop");
    }

    // ---------- DH-12 telemetry, retention ----------

    [Fact]
    public async Task Phases_produce_spans()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == DurableTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        var def = Task("traced", new Phases
        {
            ["a"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Next("b", ctx.State)),
            ["b"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def));
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Completed);

        var mine = spans.Where(s => Equals(s.GetTagItem("task.id"), id)).ToList();
        mine.Select(s => s.OperationName).ShouldBe(["durable.phase", "durable.phase"]);
        mine.Select(s => s.GetTagItem("phase")).ShouldBe(["a", "b"]);
        mine.ShouldAllBe(s => (string?)s.GetTagItem("task.kind") == "traced" && Equals(s.GetTagItem("rerun"), false));
    }

    [Fact]
    public async Task Cleanup_uses_the_retention_settings()
    {
        var clock = TestClock.Create();
        var def = Task("m", new Phases
        {
            ["run"] = async (ctx, ct) =>
            {
                await ctx.MemoAsync("k", _ => System.Threading.Tasks.Task.FromResult(1), ct);
                return PhaseOutcome<Counter>.Complete(ctx.State);
            },
        });
        await using var h = new TestHarness(new TaskRegistry().Register(def), time: clock);
        var id = await h.Harness.StartTaskAsync(def, new Counter(), null, Ct);
        await h.StartAsync();
        await h.WaitForAsync(id, DurableTaskStatus.Completed);

        (await h.Harness.RunCleanupAsync(Ct)).Memos.ShouldBe(0);
        (await h.Storage.GetMemoAsync(id, "k", Ct)).ShouldNotBeNull();

        // The scheduler's cleanup loop runs daily and removes memos of tasks finished over 7 days ago.
        clock.Advance(TimeSpan.FromDays(8));
        await TestHarness.WaitUntilAsync(async () => await h.Storage.GetMemoAsync(id, "k", Ct) is null, "the cleanup loop");
    }

    [Fact]
    public async Task Services_resolve_registered_definitions_and_the_storage()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddInMemoryDurableStorage()
            .AddOtomoDurable(o => o.MaxConcurrency = 2)
            .AddDurableTask<RegisteredTask, Counter>()
            .BuildServiceProvider();
        await using var _ = services;
        var harness = services.GetRequiredService<DurableHarness>();
        services.GetRequiredService<TaskRegistry>().Kinds.ShouldBe(["registered"]);
        harness.Options.MaxConcurrency.ShouldBe(2);

        await harness.ResumeAsync(Ct);
        var id = await harness.StartTaskAsync(services.GetRequiredService<RegisteredTask>(), new Counter(), null, Ct);
        await TestHarness.WaitUntilAsync(async () => (await harness.GetTaskAsync(id, Ct))!.Status == DurableTaskStatus.Completed, "the task");
        await harness.StopAsync(Ct);
    }

    private sealed class RegisteredTask : TaskDefinition<Counter>
    {
        public override string Name => "registered";
        public override string InitialPhase => "run";
        public override IReadOnlyDictionary<string, PhaseHandler<Counter>> Phases { get; } = new Phases
        {
            ["run"] = (ctx, _) => System.Threading.Tasks.Task.FromResult(PhaseOutcome<Counter>.Complete(ctx.State)),
        };
    }
}
