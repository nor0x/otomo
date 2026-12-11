using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Durable.Tests;

/// <summary>A storage under test and what it needs to be cleaned up.</summary>
public sealed class StorageHandle(IDurableStorage storage, Func<ValueTask>? dispose = null) : IAsyncDisposable
{
    public IDurableStorage Storage { get; } = storage;

    public ValueTask DisposeAsync() => dispose?.Invoke() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Semantics every <see cref="IDurableStorage"/> must have (spec 07 DH-03). Subclasses create the storage;
/// the in-memory storage, SQLite and PostgreSQL all run this suite.
/// </summary>
public abstract class DurableStorageConformanceTests
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected FakeTimeProvider Clock { get; } = TestClock.Create();

    protected abstract Task<StorageHandle> CreateAsync(FakeTimeProvider clock);

    private Task<StorageHandle> NewAsync() => CreateAsync(Clock);

    private TaskRecord NewTask(string kind = "test", Guid? parent = null, int priority = 100, Guid? conversation = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Kind = kind,
        Phase = "start",
        State = new JsonObject { ["n"] = 1 },
        ParentTaskId = parent,
        ConversationId = conversation,
        Priority = priority,
        CreatedAt = Clock.GetUtcNow(),
        UpdatedAt = Clock.GetUtcNow(),
    };

    private static async Task<CommitResult> CommitAsync(IDurableStorage s, params CommitOp[] ops) =>
        await s.CommitAsync(new CommitBatch(null, ops), Ct);

    private static async Task<CommitResult> CommitAsync(IDurableStorage s, TaskGuard guard, params CommitOp[] ops) =>
        await s.CommitAsync(new CommitBatch(guard, ops), Ct);

    private async Task<TaskRecord> InsertAsync(IDurableStorage s, TaskRecord task)
    {
        (await CommitAsync(s, new InsertTaskOp(task))).Succeeded.ShouldBeTrue();
        return (await s.GetTaskAsync(task.Id, Ct))!;
    }

    private async Task<ClaimedTask> ClaimOneAsync(IDurableStorage s, string owner = "a")
    {
        var batch = await s.ClaimRunnableAsync(owner, 1, Clock.GetUtcNow(), Ct);
        batch.Tasks.Count.ShouldBe(1);
        return batch.Tasks[0];
    }

    private static TaskGuard GuardOf(ClaimedTask claim) => new(claim.Task.Id, claim.Task.LeaseOwner!, claim.Task.RowVersion);

    private static UpdateTaskOp Update(DurableTaskStatus status, string phase = "next", DateTimeOffset? wakeAt = null, TaskWaits? waits = null,
        IReadOnlyList<Guid>? consume = null, JsonNode? result = null, bool keepLease = false) =>
        new(new TaskUpdate
        {
            Status = status,
            Phase = phase,
            State = new JsonObject { ["n"] = 2 },
            WakeAt = wakeAt,
            Waits = waits,
            Result = result,
            ConsumeSignals = consume ?? [],
            KeepLease = keepLease,
            PhaseAttempt = status == DurableTaskStatus.Sleeping ? 0 : null, // as the runner does: the next phase has not started
        });

    [Fact]
    public async Task Commits_are_atomic()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        (await CommitAsync(s, new CreateConversationOp(conversation, null))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, new SetStateDocOp(conversation, "doc", new JsonObject { ["v"] = 1 }, null))).Succeeded.ShouldBeTrue();

        var task = NewTask();
        var result = await CommitAsync(s,
            new AppendEntryOp(conversation, Guid.CreateVersion7(), "message", new JsonObject { ["text"] = "hi" }, null, false),
            new InsertTaskOp(task),
            new EmitOp("thread:x", "entry.appended", new JsonObject()),
            new SetStateDocOp(conversation, "doc", new JsonObject { ["v"] = 2 }, ExpectedVersion: 7));

        result.Failure.ShouldBe(CommitFailure.StateDocConflict);
        (await s.ReadEntriesAsync(conversation, 0, 10, Ct)).ShouldBeEmpty();
        (await s.GetTaskAsync(task.Id, Ct)).ShouldBeNull();
        (await s.ReadOutboxAsync(0, 10, Ct)).ShouldBeEmpty();
        (await s.GetStateDocAsync(conversation, "doc", Ct))!.Value["v"]!.GetValue<int>().ShouldBe(1);
        (await s.GetConversationAsync(conversation, Ct))!.NextSeq.ShouldBe(1);

        // The same commit without the stale version goes through, with a gapless sequence.
        var ok = await CommitAsync(s,
            new AppendEntryOp(conversation, Guid.CreateVersion7(), "message", new JsonObject { ["text"] = "hi" }, null, false),
            new AppendEntryOp(conversation, Guid.CreateVersion7(), "message", new JsonObject { ["text"] = "again" }, null, false),
            new SetStateDocOp(conversation, "doc", new JsonObject { ["v"] = 2 }, ExpectedVersion: 1));
        ok.Seqs.ShouldBe([1L, 2L]);
        (await s.GetStateDocAsync(conversation, "doc", Ct))!.Version.ShouldBe(2);
    }

    [Fact]
    public async Task Appending_to_a_missing_conversation_fails()
    {
        await using var h = await NewAsync();
        (await CommitAsync(h.Storage, new AppendEntryOp(Guid.CreateVersion7(), Guid.CreateVersion7(), "x", new JsonObject(), null, false)))
            .Failure.ShouldBe(CommitFailure.ConversationNotFound);
    }

    [Fact]
    public async Task Sequence_numbers_are_gapless_under_concurrent_commits()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        await CommitAsync(s, new CreateConversationOp(conversation, null));

        var commits = Enumerable.Range(0, 40).Select(i => Task.Run(() => CommitAsync(s,
            new AppendEntryOp(conversation, Guid.CreateVersion7(), "m", new JsonObject { ["i"] = i }, null, false),
            new AppendEntryOp(conversation, Guid.CreateVersion7(), "m", new JsonObject { ["i"] = i }, null, false))));
        var results = await Task.WhenAll(commits);

        results.ShouldAllBe(r => r.Succeeded);
        results.ShouldAllBe(r => r.Seqs[1] == r.Seqs[0] + 1);
        var entries = await s.ReadEntriesAsync(conversation, 0, 1000, Ct);
        entries.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, 80).Select(i => (long)i));
        (await s.ReadEntriesAsync(conversation, 78, 10, Ct)).Select(e => e.Seq).ShouldBe([79L, 80L]);
    }

    [Fact]
    public async Task Submissions_are_unique_per_conversation_and_request()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        SubmissionRecord Submission(string requestId, Guid conv) => new(Guid.CreateVersion7(), conv, requestId, "message",
            new JsonObject { ["text"] = requestId }, SubmissionStatus.Processing, null, null, Clock.GetUtcNow());

        var first = Submission("r1", conversation);
        (await CommitAsync(s, new InsertSubmissionOp(first))).Succeeded.ShouldBeTrue();
        var task = NewTask();
        (await CommitAsync(s, new InsertSubmissionOp(Submission("r1", conversation)), new InsertTaskOp(task)))
            .Failure.ShouldBe(CommitFailure.DuplicateSubmission);
        (await s.GetTaskAsync(task.Id, Ct)).ShouldBeNull();
        (await CommitAsync(s, new InsertSubmissionOp(Submission("r1", Guid.CreateVersion7())))).Succeeded.ShouldBeTrue();

        var stored = await s.GetSubmissionAsync(conversation, "r1", Ct);
        stored!.Id.ShouldBe(first.Id);
        stored.Payload["text"]!.GetValue<string>().ShouldBe("r1");
    }

    [Fact]
    public async Task Signals_report_not_found_closed_and_duplicate()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());

        (await CommitAsync(s, new InsertSignalOp(Guid.CreateVersion7(), "answer", "k", null, Strict: true))).Failure.ShouldBe(CommitFailure.TaskNotFound);
        (await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "k", new JsonObject { ["v"] = 1 }, Strict: true))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "k", new JsonObject { ["v"] = 2 }, Strict: true))).Failure.ShouldBe(CommitFailure.DuplicateSignal);
        (await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "k", null, Strict: false))).Succeeded.ShouldBeTrue(); // skipped
        (await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "other", null, Strict: true))).Succeeded.ShouldBeTrue();

        var signals = await s.GetSignalsAsync(task.Id, Ct);
        signals.Count.ShouldBe(2);
        signals.Single(x => x.Key == "k").Value!["v"]!.GetValue<int>().ShouldBe(1);

        var claim = await ClaimOneAsync(s);
        (await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Completed))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "late", null, Strict: true))).Failure.ShouldBe(CommitFailure.TaskClosed);
    }

    [Fact]
    public async Task A_signal_sent_before_the_task_sleeps_wakes_it_when_it_sleeps()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());
        var claim = await ClaimOneAsync(s);

        // Arrives while the task is still running its phase.
        (await CommitAsync(s, new InsertSignalOp(task.Id, "approval", "call-1", new JsonObject { ["ok"] = true }, Strict: true))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Sleeping, "after", waits: new TaskWaits([new SignalWait("approval", "call-1")]))))
            .Succeeded.ShouldBeTrue();

        var woken = await ClaimOneAsync(s);
        woken.Task.Phase.ShouldBe("after");
        woken.Task.PhaseAttempt.ShouldBe(1);
        woken.WakeSignals.Single().Value!["ok"]!.GetValue<bool>().ShouldBeTrue();

        // Consumed by the woken phase's commit; it does not wake the task again.
        (await CommitAsync(s, GuardOf(woken), Update(DurableTaskStatus.Sleeping, "again",
            waits: new TaskWaits([new SignalWait("approval", "call-1")]), consume: [woken.WakeSignals[0].Id]))).Succeeded.ShouldBeTrue();
        (await s.ClaimRunnableAsync("a", 10, Clock.GetUtcNow(), Ct)).Tasks.ShouldBeEmpty();
        (await s.GetSignalsAsync(task.Id, Ct)).Single().ConsumedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_sleeping_task_ignores_signals_it_does_not_wait_for()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());
        var claim = await ClaimOneAsync(s);
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Sleeping, waits: new TaskWaits([new SignalWait("answer", "q1")])));

        await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "q2", null, Strict: true));
        (await s.ClaimRunnableAsync("a", 10, Clock.GetUtcNow(), Ct)).Tasks.ShouldBeEmpty();

        await CommitAsync(s, new InsertSignalOp(task.Id, "answer", "q1", null, Strict: true));
        (await ClaimOneAsync(s)).WakeSignals.Select(x => x.Key).ShouldBe(["q1"]);
    }

    [Fact]
    public async Task Only_one_owner_holds_a_lease()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());

        var claims = await Task.WhenAll(
            Task.Run(() => s.ClaimRunnableAsync("a", 5, Clock.GetUtcNow(), Ct)),
            Task.Run(() => s.ClaimRunnableAsync("b", 5, Clock.GetUtcNow(), Ct)));
        claims.Sum(c => c.Tasks.Count).ShouldBe(1);
        var winner = claims.Single(c => c.Tasks.Count == 1).Tasks[0];
        var loser = winner.Task.LeaseOwner == "a" ? "b" : "a";

        (await s.RenewLeaseAsync(task.Id, loser, Clock.GetUtcNow().AddMinutes(1), Ct)).ShouldBeFalse();
        (await s.RenewLeaseAsync(task.Id, winner.Task.LeaseOwner!, Clock.GetUtcNow().AddMinutes(1), Ct)).ShouldBeTrue();
        (await CommitAsync(s, new TaskGuard(task.Id, loser, winner.Task.RowVersion), Update(DurableTaskStatus.Completed)))
            .Failure.ShouldBe(CommitFailure.LeaseLost);
        (await CommitAsync(s, GuardOf(winner), Update(DurableTaskStatus.Completed))).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task An_expired_lease_is_reclaimed_and_counts_a_restart()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());
        var first = await ClaimOneAsync(s, "a");
        first.Restarted.ShouldBeFalse();
        first.Task.RestartCount.ShouldBe(0);
        first.Task.PhaseAttempt.ShouldBe(1);
        (await s.ClaimRunnableAsync("b", 5, Clock.GetUtcNow(), Ct)).Tasks.ShouldBeEmpty();

        Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await ClaimOneAsync(s, "b");

        second.Restarted.ShouldBeTrue();
        second.Task.RestartCount.ShouldBe(1);
        second.Task.PhaseAttempt.ShouldBe(2); // the phase reruns
        (await CommitAsync(s, GuardOf(first), Update(DurableTaskStatus.Completed))).Failure.ShouldBe(CommitFailure.LeaseLost);
        (await s.RenewLeaseAsync(task.Id, "a", Clock.GetUtcNow().AddMinutes(1), Ct)).ShouldBeFalse();
        (await CommitAsync(s, GuardOf(second), Update(DurableTaskStatus.Completed))).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task Timers_wake_sleeping_tasks_when_due()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        await InsertAsync(s, NewTask());
        var claim = await ClaimOneAsync(s);
        var wakeAt = Clock.GetUtcNow().AddMinutes(5);
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Sleeping, "later", wakeAt: wakeAt));

        (await s.NextWakeAtAsync(Ct)).ShouldBe(wakeAt);
        (await s.ClaimRunnableAsync("a", 5, Clock.GetUtcNow(), Ct)).Tasks.ShouldBeEmpty();
        Clock.Advance(TimeSpan.FromMinutes(5));
        var woken = await ClaimOneAsync(s);
        woken.Task.Phase.ShouldBe("later");
        woken.WakeSignals.ShouldBeEmpty();
        (await s.NextWakeAtAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_finished_child_signals_its_parent()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var parent = await InsertAsync(s, NewTask("parent", priority: 1));
        var parentClaim = await ClaimOneAsync(s);
        var childA = NewTask("child", parent.Id, priority: 2);
        var childB = NewTask("child", parent.Id, priority: 3);
        var waits = new TaskWaits([new SignalWait(BuiltinSignals.Child, childA.Id.ToString()), new SignalWait(BuiltinSignals.Child, childB.Id.ToString())], All: true);
        (await CommitAsync(s, GuardOf(parentClaim), new InsertTaskOp(childA), new InsertTaskOp(childB),
            Update(DurableTaskStatus.Sleeping, "join", waits: waits))).Succeeded.ShouldBeTrue();

        var a = await ClaimOneAsync(s);
        a.Task.Id.ShouldBe(childA.Id);
        await CommitAsync(s, GuardOf(a), Update(DurableTaskStatus.Completed, result: new JsonObject { ["answer"] = 42 }));
        var b = await ClaimOneAsync(s);
        b.Task.Id.ShouldBe(childB.Id);

        // One of two children done: the parent still sleeps.
        await CommitAsync(s, GuardOf(b), new UpdateTaskOp(new TaskUpdate
        {
            Status = DurableTaskStatus.Failed,
            Phase = "start",
            State = new JsonObject(),
            Error = new TaskError("boom", "It broke."),
        }));
        var woken = await ClaimOneAsync(s);
        woken.Task.Id.ShouldBe(parent.Id);
        woken.WakeSignals.Select(x => x.Key).ShouldBe([childA.Id.ToString(), childB.Id.ToString()], ignoreOrder: true);
        woken.ChildResults.Single(c => c.TaskId == childA.Id).Result!["answer"]!.GetValue<int>().ShouldBe(42);
        woken.ChildResults.Single(c => c.TaskId == childB.Id).Error!.Code.ShouldBe("boom");
        (await s.GetTaskAsync(childA.Id, Ct))!.CompletedAt.ShouldBe(Clock.GetUtcNow());
    }

    [Fact]
    public async Task Cancel_requests_wake_sleeping_tasks_and_leave_terminal_ones_alone()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var sleeping = await InsertAsync(s, NewTask());
        var claim = await ClaimOneAsync(s);
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Sleeping, wakeAt: Clock.GetUtcNow().AddDays(1)));
        var done = await InsertAsync(s, NewTask());
        var doneClaim = await ClaimOneAsync(s);
        await CommitAsync(s, GuardOf(doneClaim), Update(DurableTaskStatus.Completed));

        (await CommitAsync(s, new RequestCancelOp(sleeping.Id, "user"), new RequestCancelOp(done.Id, "user"))).Succeeded.ShouldBeTrue();

        var woken = await ClaimOneAsync(s);
        woken.Task.Id.ShouldBe(sleeping.Id);
        woken.Task.CancelRequested.ShouldBeTrue();
        woken.Task.CancelReason.ShouldBe("user");
        var finished = (await s.GetTaskAsync(done.Id, Ct))!;
        finished.CancelRequested.ShouldBeFalse();
        finished.Status.ShouldBe(DurableTaskStatus.Completed);
    }

    [Fact]
    public async Task Claims_follow_priority_then_age()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var low = await InsertAsync(s, NewTask(priority: 200));
        Clock.Advance(TimeSpan.FromSeconds(1));
        var older = await InsertAsync(s, NewTask(priority: 50));
        Clock.Advance(TimeSpan.FromSeconds(1));
        var newer = await InsertAsync(s, NewTask(priority: 50));

        var batch = await s.ClaimRunnableAsync("a", 2, Clock.GetUtcNow(), Ct);
        batch.Tasks.Select(t => t.Task.Id).ShouldBe([older.Id, newer.Id]);
        (await ClaimOneAsync(s)).Task.Id.ShouldBe(low.Id);
    }

    [Fact]
    public async Task Outbox_rows_come_out_in_commit_order_and_only_once_published()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        await CommitAsync(s, new EmitOp("workspace", "a", new JsonObject { ["n"] = 1 }), new EmitOp("workspace", "b", new JsonObject { ["n"] = 2 }));
        await CommitAsync(s, new EmitOp("thread:1", "c", new JsonObject { ["n"] = 3 }));
        (await CommitAsync(s, new EmitOp("thread:1", "never", new JsonObject()), new SetStateDocOp(Guid.Empty, "d", new JsonObject(), 5)))
            .Succeeded.ShouldBeFalse();

        var rows = await s.ReadOutboxAsync(0, 10, Ct);
        rows.Select(r => r.Type).ShouldBe(["a", "b", "c"]);
        rows.Select(r => r.Id).ShouldBeInOrder();
        rows[2].Topic.ShouldBe("thread:1");
        rows[2].Data["n"]!.GetValue<int>().ShouldBe(3);

        await s.MarkPublishedAsync([rows[0].Id, rows[1].Id], Clock.GetUtcNow(), Ct);
        (await s.ReadOutboxAsync(0, 10, Ct)).Select(r => r.Type).ShouldBe(["c"]);
        (await s.ReadOutboxAsync(rows[2].Id, 10, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Bound_events_see_the_sequence_numbers_of_entries_appended_earlier_in_the_commit()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        await CommitAsync(s, new CreateConversationOp(conversation, null), new AppendEntryOp(conversation, Guid.CreateVersion7(), "first", new JsonObject(), null, false));
        var entry = Guid.CreateVersion7();
        var result = await CommitAsync(s,
            new AppendEntryOp(conversation, entry, "second", new JsonObject(), null, false),
            new EmitOp("thread:1", "entry.appended", new JsonObject(), seqs => new JsonObject { ["seq"] = seqs.Of(entry) }));
        result.Succeeded.ShouldBeTrue();
        result.Seqs.ShouldBe([2L]);
        (await s.ReadOutboxAsync(0, 10, Ct)).Single().Data["seq"]!.GetValue<long>().ShouldBe(2);
    }

    [Fact]
    public async Task Streaming_entries_are_updated_only_by_their_task_until_sealed()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        await CommitAsync(s, new CreateConversationOp(conversation, new JsonObject { ["title"] = "t" }));
        await InsertAsync(s, NewTask(conversation: conversation));
        await InsertAsync(s, NewTask(conversation: conversation));
        var batch = await s.ClaimRunnableAsync("a", 2, Clock.GetUtcNow(), Ct);
        var owner = GuardOf(batch.Tasks[0]);
        var other = GuardOf(batch.Tasks[1]);

        var appended = await CommitAsync(s, owner, new AppendEntryOp(conversation, Guid.CreateVersion7(), "assistant", new JsonObject { ["text"] = "" }, null, true));
        var seq = appended.Seqs.Single();
        (await s.ReadEntriesAsync(conversation, 0, 10, Ct)).Single().State.ShouldBe(EntryState.Streaming);

        (await CommitAsync(s, owner, new UpdateStreamingEntryOp(conversation, seq, new JsonObject { ["text"] = "Hel" }, false))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, other, new UpdateStreamingEntryOp(conversation, seq, new JsonObject { ["text"] = "X" }, false))).Failure.ShouldBe(CommitFailure.EntryNotWritable);
        (await CommitAsync(s, new UpdateStreamingEntryOp(conversation, seq, new JsonObject { ["text"] = "X" }, false))).Failure.ShouldBe(CommitFailure.EntryNotWritable);
        (await CommitAsync(s, owner, new UpdateStreamingEntryOp(conversation, seq, new JsonObject { ["text"] = "Hello" }, true))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, owner, new UpdateStreamingEntryOp(conversation, seq, new JsonObject { ["text"] = "Changed" }, true))).Failure.ShouldBe(CommitFailure.EntryNotWritable);

        var entry = (await s.ReadEntriesAsync(conversation, 0, 10, Ct)).Single();
        (entry.State, entry.Payload["text"]!.GetValue<string>(), entry.TaskId).ShouldBe((EntryState.Sealed, "Hello", owner.TaskId));

        // Sealed entries (appended without streaming) cannot be updated at all.
        var sealedSeq = (await CommitAsync(s, owner, new AppendEntryOp(conversation, Guid.CreateVersion7(), "user", new JsonObject(), null, false))).Seqs.Single();
        (await CommitAsync(s, owner, new UpdateStreamingEntryOp(conversation, sealedSeq, new JsonObject(), true))).Failure.ShouldBe(CommitFailure.EntryNotWritable);
    }

    [Fact]
    public async Task State_docs_are_versioned_and_deletable()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var scope = Guid.CreateVersion7();
        (await CommitAsync(s, new SetStateDocOp(scope, "live", new JsonObject { ["a"] = 1 }, ExpectedVersion: 0))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, new SetStateDocOp(scope, "live", new JsonObject { ["a"] = 2 }, ExpectedVersion: 0))).Failure.ShouldBe(CommitFailure.StateDocConflict);
        (await CommitAsync(s, new SetStateDocOp(scope, "live", new JsonObject { ["a"] = 3 }, null))).Succeeded.ShouldBeTrue();
        var doc = (await s.GetStateDocAsync(scope, "live", Ct))!;
        (doc.Version, doc.Value["a"]!.GetValue<int>()).ShouldBe((2L, 3));
        (await s.GetStateDocAsync(Guid.Empty, "live", Ct)).ShouldBeNull();

        await CommitAsync(s, new DeleteStateDocOp(scope, "live"));
        (await s.GetStateDocAsync(scope, "live", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Memos_keep_the_first_value()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());
        await CommitAsync(s, new SetMemoOp(task.Id, "fetch", new JsonObject { ["v"] = "first" }));
        await CommitAsync(s, new SetMemoOp(task.Id, "fetch", new JsonObject { ["v"] = "second" }));
        (await s.GetMemoAsync(task.Id, "fetch", Ct))!.Value["v"]!.GetValue<string>().ShouldBe("first");
        (await s.GetMemoAsync(task.Id, "other", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_finished_task_marks_its_submissions_done()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        var task = NewTask(conversation: conversation);
        var submission = new SubmissionRecord(Guid.CreateVersion7(), conversation, "r1", "message", new JsonObject(),
            SubmissionStatus.Processing, task.Id, null, Clock.GetUtcNow());
        await CommitAsync(s, new InsertSubmissionOp(submission), new InsertTaskOp(task));
        var claim = await ClaimOneAsync(s);
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Completed, result: new JsonObject { ["ok"] = true }));

        var done = (await s.GetSubmissionAsync(conversation, "r1", Ct))!;
        done.Status.ShouldBe(SubmissionStatus.Done);
        done.Result!["status"]!.GetValue<string>().ShouldBe("Completed");
        done.Result["result"]!["ok"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task Guarded_updates_bump_the_row_version_and_keep_or_clear_the_lease()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());
        var claim = await ClaimOneAsync(s);
        var guard = GuardOf(claim);

        (await CommitAsync(s, guard, Update(DurableTaskStatus.Running, "start", keepLease: true))).Succeeded.ShouldBeTrue();
        (await CommitAsync(s, guard, Update(DurableTaskStatus.Running, "start", keepLease: true))).Failure.ShouldBe(CommitFailure.LeaseLost);
        var next = guard with { RowVersion = guard.RowVersion + 1 };
        var running = (await s.GetTaskAsync(task.Id, Ct))!;
        (running.LeaseOwner, running.Status, running.State["n"]!.GetValue<int>()).ShouldBe(("a", DurableTaskStatus.Running, 2));

        (await CommitAsync(s, next, Update(DurableTaskStatus.Pending, "start"))).Succeeded.ShouldBeTrue();
        var released = (await s.GetTaskAsync(task.Id, Ct))!;
        (released.LeaseOwner, released.LeaseExpiresAt, released.Status).ShouldBe((null, null, DurableTaskStatus.Pending));
    }

    [Fact]
    public async Task Tasks_can_be_listed_and_counted()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        var a = await InsertAsync(s, NewTask(conversation: conversation));
        Clock.Advance(TimeSpan.FromSeconds(1));
        var b = await InsertAsync(s, NewTask(parent: a.Id));
        Clock.Advance(TimeSpan.FromSeconds(1));
        var c = await InsertAsync(s, NewTask(priority: 1));
        var claim = await ClaimOneAsync(s);
        claim.Task.Id.ShouldBe(c.Id);
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Completed));

        (await s.ListTasksAsync(new TaskQuery(), Ct)).Select(t => t.Id).ShouldBe([a.Id, b.Id, c.Id]);
        (await s.ListTasksAsync(new TaskQuery(NonTerminalOnly: true), Ct)).Select(t => t.Id).ShouldBe([a.Id, b.Id]);
        (await s.ListTasksAsync(new TaskQuery(ConversationId: conversation), Ct)).Select(t => t.Id).ShouldBe([a.Id]);
        (await s.ListTasksAsync(new TaskQuery(ParentTaskId: a.Id), Ct)).Select(t => t.Id).ShouldBe([b.Id]);
        (await s.ListTasksAsync(new TaskQuery(AfterCreatedAt: a.CreatedAt, AfterId: a.Id, Limit: 1), Ct)).Select(t => t.Id).ShouldBe([b.Id]);

        var counts = await s.CountTasksAsync(Ct);
        counts[DurableTaskStatus.Pending].ShouldBe(2);
        counts[DurableTaskStatus.Completed].ShouldBe(1);
    }

    [Fact]
    public async Task Cleanup_removes_old_memos_signals_and_published_events()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var task = await InsertAsync(s, NewTask());
        await CommitAsync(s, new SetMemoOp(task.Id, "m", new JsonObject()), new InsertSignalOp(task.Id, "x", "1", null, true), new EmitOp("w", "e", new JsonObject()));
        var claim = await ClaimOneAsync(s);
        var signal = (await s.GetSignalsAsync(task.Id, Ct)).Single();
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Completed, consume: [signal.Id]));
        var outbox = await s.ReadOutboxAsync(0, 10, Ct);
        await s.MarkPublishedAsync([outbox[0].Id], Clock.GetUtcNow(), Ct);

        var early = await s.CleanupAsync(Clock.GetUtcNow().AddDays(-7), Clock.GetUtcNow().AddHours(-1), Ct);
        early.ShouldBe(new CleanupResult(0, 0, 0));

        Clock.Advance(TimeSpan.FromDays(8));
        var result = await s.CleanupAsync(Clock.GetUtcNow().AddDays(-7), Clock.GetUtcNow().AddHours(-1), Ct);
        result.ShouldBe(new CleanupResult(1, 1, 1));
        (await s.GetMemoAsync(task.Id, "m", Ct)).ShouldBeNull();
        (await s.GetTaskAsync(task.Id, Ct)).ShouldNotBeNull(); // terminal tasks keep their row
    }

    [Fact]
    public async Task Conversations_are_deleted_only_when_their_tasks_are_done()
    {
        await using var h = await NewAsync();
        var s = h.Storage;
        var conversation = Guid.CreateVersion7();
        await CommitAsync(s, new CreateConversationOp(conversation, null),
            new AppendEntryOp(conversation, Guid.CreateVersion7(), "m", new JsonObject(), null, false),
            new SetStateDocOp(conversation, "doc", new JsonObject(), null));
        var task = await InsertAsync(s, NewTask(conversation: conversation));

        (await s.DeleteConversationAsync(conversation, Ct)).ShouldBeFalse();
        var claim = await ClaimOneAsync(s);
        await CommitAsync(s, GuardOf(claim), Update(DurableTaskStatus.Completed));

        (await s.DeleteConversationAsync(conversation, Ct)).ShouldBeTrue();
        (await s.GetConversationAsync(conversation, Ct)).ShouldBeNull();
        (await s.ReadEntriesAsync(conversation, 0, 10, Ct)).ShouldBeEmpty();
        (await s.GetStateDocAsync(conversation, "doc", Ct)).ShouldBeNull();
        (await s.GetTaskAsync(task.Id, Ct)).ShouldBeNull();
    }
}

public sealed class InMemoryDurableStorageTests : DurableStorageConformanceTests
{
    protected override Task<StorageHandle> CreateAsync(FakeTimeProvider clock) =>
        Task.FromResult(new StorageHandle(new InMemoryDurableStorage(clock)));
}
