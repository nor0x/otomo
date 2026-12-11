using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Otomo.Durable.Tests;

/// <summary>A harness on a storage, with helpers to wait for tasks.</summary>
internal sealed class TestHarness : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    public TestHarness(
        TaskRegistry registry,
        IDurableStorage? storage = null,
        TimeProvider? time = null,
        Action<DurableHarnessOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        IDurableFaultInjector? faults = null,
        IOutboxListener? listener = null,
        IEphemeralSink? sink = null)
    {
        Time = time ?? TimeProvider.System;
        Storage = storage ?? new InMemoryDurableStorage(Time);
        var options = new DurableHarnessOptions { PollIntervalMs = 20, PhaseRetryDelays = [TimeSpan.FromMilliseconds(10)] };
        configure?.Invoke(options);
        var collection = new ServiceCollection();
        services?.Invoke(collection);
        _services = collection.BuildServiceProvider();
        Harness = new DurableHarness(Storage, registry, options, _services.GetRequiredService<IServiceScopeFactory>(), Time,
            NullLogger<DurableHarness>.Instance, listener is null ? null : [listener], sink, faults);
    }

    public DurableHarness Harness { get; }

    public IDurableStorage Storage { get; }

    public TimeProvider Time { get; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public Task StartAsync() => Harness.ResumeAsync(Ct);

    public async Task<TaskSnapshot> WaitForAsync(Guid taskId, params DurableTaskStatus[] statuses)
    {
        TaskSnapshot? last = null;
        await WaitUntilAsync(async () =>
        {
            last = await Harness.GetTaskAsync(taskId, Ct);
            return last is not null && statuses.Contains(last.Status);
        }, $"task {taskId} to reach {string.Join("/", statuses)}", () => $"last: {last?.Status} {last?.Phase} {last?.Error}");
        return last!;
    }

    public Task<TaskSnapshot> WaitForEndAsync(Guid taskId) =>
        WaitForAsync(taskId, DurableTaskStatus.Completed, DurableTaskStatus.Failed, DurableTaskStatus.Cancelled);

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, Func<string>? describe = null, int timeoutMs = 15_000)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Timed out waiting for {what}. {describe?.Invoke()}");
            }
            await Task.Delay(10, Ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Harness.DisposeAsync();
        await _services.DisposeAsync();
    }
}

/// <summary>A task definition built from lambdas.</summary>
internal sealed class TestTask<TState>(
    string name,
    string initialPhase,
    IReadOnlyDictionary<string, PhaseHandler<TState>> phases,
    int version = 1,
    int restartLimit = 5,
    TimeSpan? lease = null,
    Func<TaskContext<TState>, AbortReason, ValueTask>? onAbort = null) : TaskDefinition<TState> where TState : class
{
    public override string Name => name;
    public override int Version => version;
    public override string InitialPhase => initialPhase;
    public override IReadOnlyDictionary<string, PhaseHandler<TState>> Phases => phases;
    public override int RestartLimit => restartLimit;
    public override TimeSpan LeaseDuration => lease ?? base.LeaseDuration;

    public override ValueTask OnAbortAsync(TaskContext<TState> ctx, AbortReason reason, CancellationToken ct) =>
        onAbort?.Invoke(ctx, reason) ?? default;
}

internal sealed class TestTask<TState, TMigrate>(
    string name,
    string initialPhase,
    IReadOnlyDictionary<string, PhaseHandler<TState>> phases,
    int version,
    Func<int, JsonNode, TState> migrate) : TaskDefinition<TState>, IMigratingTaskDefinition<TState> where TState : class
{
    public override string Name => name;
    public override int Version => version;
    public override string InitialPhase => initialPhase;
    public override IReadOnlyDictionary<string, PhaseHandler<TState>> Phases => phases;

    public TState Migrate(int fromVersion, JsonNode oldState) => migrate(fromVersion, oldState);
}

public sealed record Counter(int N = 0, bool Intent = false, string? Note = null, List<Guid>? Children = null);

/// <summary>Delegates to another storage; tests hook commits.</summary>
internal sealed class ProxyStorage(IDurableStorage inner) : IDurableStorage
{
    public Func<CommitBatch, Task>? BeforeCommit { get; set; }

    public int Commits;

    public Task<ClaimBatch> ClaimRunnableAsync(string owner, int max, DateTimeOffset now, CancellationToken ct) => inner.ClaimRunnableAsync(owner, max, now, ct);
    public Task<bool> RenewLeaseAsync(Guid taskId, string owner, DateTimeOffset until, CancellationToken ct) => inner.RenewLeaseAsync(taskId, owner, until, ct);

    public async Task<CommitResult> CommitAsync(CommitBatch batch, CancellationToken ct)
    {
        if (BeforeCommit is not null)
        {
            await BeforeCommit(batch);
        }
        Interlocked.Increment(ref Commits);
        return await inner.CommitAsync(batch, ct);
    }

    public Task<DateTimeOffset?> NextWakeAtAsync(CancellationToken ct) => inner.NextWakeAtAsync(ct);
    public Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct) => inner.GetTaskAsync(id, ct);
    public Task<IReadOnlyList<TaskRecord>> ListTasksAsync(TaskQuery query, CancellationToken ct) => inner.ListTasksAsync(query, ct);
    public Task<IReadOnlyDictionary<DurableTaskStatus, int>> CountTasksAsync(CancellationToken ct) => inner.CountTasksAsync(ct);
    public Task<ConversationRecord?> GetConversationAsync(Guid id, CancellationToken ct) => inner.GetConversationAsync(id, ct);
    public Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct) => inner.ReadEntriesAsync(conversationId, afterSeq, limit, ct);
    public Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct) => inner.GetStateDocAsync(scopeId, name, ct);
    public Task<SubmissionRecord?> GetSubmissionAsync(Guid conversationId, string requestId, CancellationToken ct) => inner.GetSubmissionAsync(conversationId, requestId, ct);
    public Task<IReadOnlyList<SignalRecord>> GetSignalsAsync(Guid taskId, CancellationToken ct) => inner.GetSignalsAsync(taskId, ct);
    public Task<MemoRecord?> GetMemoAsync(Guid taskId, string key, CancellationToken ct) => inner.GetMemoAsync(taskId, key, ct);
    public Task<IReadOnlyList<OutboxRecord>> ReadOutboxAsync(long afterId, int limit, CancellationToken ct) => inner.ReadOutboxAsync(afterId, limit, ct);
    public Task MarkPublishedAsync(IReadOnlyList<long> ids, DateTimeOffset publishedAt, CancellationToken ct) => inner.MarkPublishedAsync(ids, publishedAt, ct);
    public Task<CleanupResult> CleanupAsync(DateTimeOffset terminalBefore, DateTimeOffset outboxPublishedBefore, CancellationToken ct) => inner.CleanupAsync(terminalBefore, outboxPublishedBefore, ct);
    public Task<bool> DeleteConversationAsync(Guid conversationId, CancellationToken ct) => inner.DeleteConversationAsync(conversationId, ct);
}
