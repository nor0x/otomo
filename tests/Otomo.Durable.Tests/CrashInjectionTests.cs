using System.Text.Json.Nodes;
using Otomo.Persistence;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Durable.Tests;

/// <summary>
/// DH-10: a process dies at each hook point on a real database (SQLite); a second process takes over and the task finishes
/// with every invariant intact: one intent entry, a gapless sequence, one external call, one restart.
/// </summary>
public sealed class CrashInjectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum CrashPoint
    {
        BeforeIntentCommit,
        AfterIntentCommit,
        MidPhaseAfterMemo,
        BeforeFinalCommit,
        AfterFinalCommit,
    }

    private sealed class CrashOnce(Func<string, CommitBatch?, string?, bool> when) : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        private ValueTask Maybe(string hook, CommitBatch? batch, string? phase) =>
            when(hook, batch, phase) && Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new DurableCrashException($"crash at {hook}")
                : default;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => Maybe("before", batch, null);

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => Maybe("after", batch, null);

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => Maybe("mid", null, phase);
    }

    private static bool IsIntent(CommitBatch? b) => b is not null && b.Ops.Any(o => o is AppendEntryOp { Type: "intent" });

    private static bool IsFinal(CommitBatch? b) => b is not null && b.Ops.Any(o => o is UpdateTaskOp { Update.Status: DurableTaskStatus.Completed });

    private static Func<string, CommitBatch?, string?, bool> Trigger(CrashPoint point) => point switch
    {
        CrashPoint.BeforeIntentCommit => (hook, batch, _) => hook == "before" && IsIntent(batch),
        CrashPoint.AfterIntentCommit => (hook, batch, _) => hook == "after" && IsIntent(batch),
        CrashPoint.MidPhaseAfterMemo => (hook, _, phase) => hook == "mid" && phase == "act",
        CrashPoint.BeforeFinalCommit => (hook, batch, _) => hook == "before" && IsFinal(batch),
        CrashPoint.AfterFinalCommit => (hook, batch, _) => hook == "after" && IsFinal(batch),
        _ => throw new ArgumentOutOfRangeException(nameof(point)),
    };

    [Theory]
    [InlineData(CrashPoint.BeforeIntentCommit)]
    [InlineData(CrashPoint.AfterIntentCommit)]
    [InlineData(CrashPoint.MidPhaseAfterMemo)]
    [InlineData(CrashPoint.BeforeFinalCommit)]
    [InlineData(CrashPoint.AfterFinalCommit)]
    public async Task A_crash_at_any_hook_point_recovers_on_another_process(CrashPoint point)
    {
        var clock = TestClock.Create();
        await using var db = await EfStorageDatabase.CreateAsync(DatabaseProvider.Sqlite, clock);
        var external = 0;
        var conversation = Guid.CreateVersion7();
        var def = new TestTask<Counter>("crashy", "prepare", new Dictionary<string, PhaseHandler<Counter>>
        {
            ["prepare"] = async (ctx, ct) =>
            {
                if (!ctx.State.Intent)
                {
                    await ctx.CommitNowAsync(tx => tx.AppendEntry(conversation, "intent", new JsonObject()), ctx.State with { Intent = true }, ct);
                }
                return PhaseOutcome<Counter>.Next("act", ctx.State);
            },
            ["act"] = async (ctx, ct) =>
            {
                var value = await ctx.MemoAsync("external", _ =>
                {
                    Interlocked.Increment(ref external);
                    return Task.FromResult(42);
                }, ct);
                ctx.Tx.AppendEntry(conversation, "result", new JsonObject { ["value"] = value });
                return PhaseOutcome<Counter>.Complete(ctx.State with { N = value });
            },
        });
        var faults = new CrashOnce(Trigger(point));

        Guid id;
        await using (var first = new TestHarness(new TaskRegistry().Register(def), db.Storage, clock, faults: faults))
        {
            await first.Harness.CreateConversationAsync(conversation, null, Ct);
            id = await first.Harness.StartTaskAsync(def, new Counter(), new StartTaskOptions(ConversationId: conversation), Ct);
            await first.StartAsync();
            await TestHarness.WaitUntilAsync(() => Task.FromResult(faults.Fired && !first.Harness.IsRunning), "the simulated crash");
        }

        // The dead process's lease runs out; another process takes over.
        clock.Advance(TimeSpan.FromMinutes(2));
        await using var second = new TestHarness(new TaskRegistry().Register(def), db.Storage, clock);
        await second.StartAsync();
        var done = await second.WaitForAsync(id, DurableTaskStatus.Completed);

        done.State["n"]!.GetValue<int>().ShouldBe(42);
        done.RestartCount.ShouldBe(point == CrashPoint.AfterFinalCommit ? 0 : 1);
        external.ShouldBe(1);
        var entries = await second.Harness.ReadEntriesAsync(conversation, 0, 100, Ct);
        entries.Select(e => e.Type).ShouldBe(["intent", "result"]);
        entries.Select(e => e.Seq).ShouldBe([1L, 2L]);
        (await db.Storage.GetConversationAsync(conversation, Ct))!.NextSeq.ShouldBe(3);
    }

    [Fact]
    public async Task A_crashed_harness_writes_nothing_more()
    {
        var clock = TestClock.Create();
        await using var db = await EfStorageDatabase.CreateAsync(DatabaseProvider.Sqlite, clock);
        var faults = new CrashOnce((hook, batch, _) => hook == "before" && batch!.Ops.Any(o => o is EmitOp));
        await using var h = new TestHarness(new TaskRegistry(), db.Storage, clock, faults: faults);
        await h.StartAsync();

        await Should.ThrowAsync<DurableCrashException>(() => h.Harness.CommitAsync(tx => tx.Emit("w", "first", new { }), Ct));
        await Should.ThrowAsync<DurableCrashException>(() => h.Harness.CommitAsync(tx => tx.Emit("w", "second", new { }), Ct));

        (await db.Storage.ReadOutboxAsync(0, 10, Ct)).ShouldBeEmpty();
        await TestHarness.WaitUntilAsync(() => Task.FromResult(!h.Harness.IsRunning), "the scheduler to stop");
    }
}
