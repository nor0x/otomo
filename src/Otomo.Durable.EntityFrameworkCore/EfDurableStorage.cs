using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Otomo.Durable.EntityFrameworkCore;

/// <summary>
/// <see cref="IDurableStorage"/> on any EF Core context that called <see cref="DurableModelBuilderExtensions.ApplyDurableModel"/>
/// (spec 07 §5.8). Each call uses its own scope and context; each commit is one transaction. Writes from this process are
/// serialized; writers in other processes are caught by the concurrency tokens (<c>next_seq</c>, <c>row_version</c>,
/// <c>version</c>) and unique indexes, and the commit is retried from the start.
/// </summary>
public sealed class EfDurableStorage<TContext> : IDurableStorage, IDisposable where TContext : DbContext
{
    private const int MaxAttempts = 5;
    private const int ClaimPageSize = 100;

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _writes = new(1, 1);

    public EfDurableStorage(IServiceScopeFactory scopes, TimeProvider time, ILogger<EfDurableStorage<TContext>>? log = null)
    {
        _scopes = scopes;
        _time = time;
        _log = log ?? (ILogger)NullLogger.Instance;
    }

    public void Dispose() => _writes.Dispose();

    // ---------------- writes ----------------

    public Task<ClaimBatch> ClaimRunnableAsync(string owner, int max, DateTimeOffset now, CancellationToken ct)
    {
        if (max <= 0)
        {
            return Task.FromResult(ClaimBatch.Empty);
        }
        return WriteAsync(async (db, ct) =>
        {
            var tasks = db.Set<DurableTaskRow>();
            var signals = db.Set<DurableSignalRow>();
            var query = tasks
                .Where(t => t.Status == DurableTaskStatus.Pending
                    || (t.Status == DurableTaskStatus.Running && (t.LeaseExpiresAt == null || t.LeaseExpiresAt < now))
                    || (t.Status == DurableTaskStatus.Sleeping && (t.CancelRequested
                        || t.WakeAt <= now
                        || (t.Error == null && signals.Any(s => s.TaskId == t.Id && s.ConsumedAt == null)))))
                .OrderBy(t => t.Priority).ThenBy(t => t.CreatedAt).ThenBy(t => t.Id);

            var claimed = new List<ClaimedTask>();
            for (var page = 0; claimed.Count < max; page++)
            {
                var rows = await query.Skip(page * ClaimPageSize).Take(ClaimPageSize).ToListAsync(ct);
                if (rows.Count == 0)
                {
                    break;
                }
                var ids = rows.Select(r => r.Id).ToList();
                var unconsumed = (await signals.AsNoTracking().Where(s => ids.Contains(s.TaskId) && s.ConsumedAt == null).ToListAsync(ct))
                    .Select(ToRecord).ToLookup(s => s.TaskId);
                foreach (var row in rows)
                {
                    var task = ToRecord(row);
                    var pending = unconsumed[task.Id].ToList();
                    if (!Scheduling.IsRunnable(task, now, pending))
                    {
                        continue;
                    }
                    var updated = Scheduling.Claim(task, owner, now);
                    CopyTo(updated, row);
                    claimed.Add(new ClaimedTask(
                        updated,
                        task.Status == DurableTaskStatus.Running,
                        Scheduling.WakeSignals(task.Waits, pending),
                        await ChildResultsAsync(db, task.Waits, ct)));
                    if (claimed.Count == max)
                    {
                        break;
                    }
                }
                if (rows.Count < ClaimPageSize)
                {
                    break;
                }
            }
            await db.SaveChangesAsync(ct);
            return new ClaimBatch(claimed);
        }, ct);
    }

    public async Task<bool> RenewLeaseAsync(Guid taskId, string owner, DateTimeOffset until, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var updated = await db.Set<DurableTaskRow>()
            .Where(t => t.Id == taskId && t.Status == DurableTaskStatus.Running && t.LeaseOwner == owner)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.LeaseExpiresAt, until), ct);
        return updated > 0;
    }

    public Task<CommitResult> CommitAsync(CommitBatch batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return WriteAsync<CommitResult>(async (db, scope, ct) =>
        {
            var tx = new Tx(db, _time.GetUtcNow(), batch.Guard);
            var result = await tx.ApplyAsync(batch, ct);
            if (!result.Succeeded)
            {
                return (result, false);
            }
            if (tx.Projections.Count > 0)
            {
                var handler = scope.GetService<IProjectionHandler<TContext>>()
                    ?? throw new InvalidOperationException($"A commit has projections, but no IProjectionHandler<{typeof(TContext).Name}> is registered.");
                await handler.ApplyAsync(tx.Projections, db, ct);
                await db.SaveChangesAsync(ct);
            }
            return (result, true);
        }, ct);
    }

    public async Task MarkPublishedAsync(IReadOnlyList<long> ids, DateTimeOffset publishedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return;
        }
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var list = ids.ToList();
        await db.Set<DurableOutboxRow>().Where(o => list.Contains(o.Id)).ExecuteUpdateAsync(u => u.SetProperty(o => o.PublishedAt, publishedAt), ct);
    }

    public Task<CleanupResult> CleanupAsync(DateTimeOffset terminalBefore, DateTimeOffset outboxPublishedBefore, CancellationToken ct) =>
        WriteAsync(async (db, ct) =>
        {
            var old = db.Set<DurableTaskRow>()
                .Where(t => (t.Status == DurableTaskStatus.Completed || t.Status == DurableTaskStatus.Failed || t.Status == DurableTaskStatus.Cancelled)
                    && t.CompletedAt < terminalBefore)
                .Select(t => t.Id);
            var memos = await db.Set<DurableMemoRow>().Where(m => old.Contains(m.TaskId)).ExecuteDeleteAsync(ct);
            var signals = await db.Set<DurableSignalRow>().Where(s => s.ConsumedAt != null && old.Contains(s.TaskId)).ExecuteDeleteAsync(ct);
            var outbox = await db.Set<DurableOutboxRow>().Where(o => o.PublishedAt < outboxPublishedBefore).ExecuteDeleteAsync(ct);
            return new CleanupResult(memos, signals, outbox);
        }, ct);

    public Task<bool> DeleteConversationAsync(Guid conversationId, CancellationToken ct) =>
        WriteAsync<bool>(async (db, _, ct) =>
        {
            var tasks = db.Set<DurableTaskRow>().Where(t => t.ConversationId == conversationId);
            if (await tasks.AnyAsync(t => t.Status != DurableTaskStatus.Completed && t.Status != DurableTaskStatus.Failed && t.Status != DurableTaskStatus.Cancelled, ct))
            {
                return (false, false);
            }
            var taskIds = tasks.Select(t => t.Id);
            await db.Set<DurableEntryRow>().Where(e => e.ConversationId == conversationId).ExecuteDeleteAsync(ct);
            await db.Set<DurableStateDocRow>().Where(d => d.ScopeId == conversationId).ExecuteDeleteAsync(ct);
            await db.Set<DurableSubmissionRow>().Where(s => s.ConversationId == conversationId).ExecuteDeleteAsync(ct);
            await db.Set<DurableSignalRow>().Where(s => taskIds.Contains(s.TaskId)).ExecuteDeleteAsync(ct);
            await db.Set<DurableMemoRow>().Where(m => taskIds.Contains(m.TaskId)).ExecuteDeleteAsync(ct);
            await tasks.ExecuteDeleteAsync(ct);
            await db.Set<DurableConversationRow>().Where(c => c.Id == conversationId).ExecuteDeleteAsync(ct);
            return (true, true);
        }, ct);

    private Task<T> WriteAsync<T>(Func<TContext, CancellationToken, Task<T>> work, CancellationToken ct) =>
        WriteAsync<T>(async (db, _, ct) => (await work(db, ct), true), ct);

    /// <summary>Runs <paramref name="work"/> in a transaction, committed when it returns true; retried on write conflicts.</summary>
    private async Task<T> WriteAsync<T>(Func<TContext, IServiceProvider, CancellationToken, Task<(T Result, bool Commit)>> work, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                await using var scope = _scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TContext>();
                try
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    var (result, commit) = await work(db, scope.ServiceProvider, ct);
                    if (commit)
                    {
                        await transaction.CommitAsync(ct);
                    }
                    else
                    {
                        await transaction.RollbackAsync(ct);
                    }
                    return result;
                }
                catch (DbUpdateException ex) when (attempt < MaxAttempts)
                {
                    // Another process wrote the same rows (concurrency token or unique index): start over on fresh data.
                    _log.LogDebug(ex, "Durable write conflict, attempt {Attempt}; retrying", attempt);
                    // A pause between database attempts, in real time: on the injected clock a test clock that stands
                    // still would hold the write lock forever (shutdown commits pass no cancellation token).
                    await Task.Delay(TimeSpan.FromMilliseconds(10 * attempt), ct);
                }
            }
        }
        finally
        {
            _writes.Release();
        }
    }

    // ---------------- reads ----------------

    public async Task<DateTimeOffset?> NextWakeAtAsync(CancellationToken ct) => await ReadAsync(db => db.Set<DurableTaskRow>()
        .Where(t => t.Status == DurableTaskStatus.Sleeping && t.WakeAt != null)
        .OrderBy(t => t.WakeAt)
        .Select(t => t.WakeAt)
        .FirstOrDefaultAsync(ct));

    public async Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct)
    {
        var row = await ReadAsync(db => db.Set<DurableTaskRow>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct));
        return row is null ? null : ToRecord(row);
    }

    public async Task<IReadOnlyList<TaskRecord>> ListTasksAsync(TaskQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var rows = await ReadAsync(db =>
        {
            var tasks = db.Set<DurableTaskRow>().AsNoTracking();
            if (query.NonTerminalOnly)
            {
                tasks = tasks.Where(t => t.Status != DurableTaskStatus.Completed && t.Status != DurableTaskStatus.Failed && t.Status != DurableTaskStatus.Cancelled);
            }
            if (query.ConversationId is { } conversation)
            {
                tasks = tasks.Where(t => t.ConversationId == conversation);
            }
            if (query.ParentTaskId is { } parent)
            {
                tasks = tasks.Where(t => t.ParentTaskId == parent);
            }
            if (query.AfterCreatedAt is { } afterTime && query.AfterId is { } afterId)
            {
                tasks = tasks.Where(t => t.CreatedAt > afterTime || (t.CreatedAt == afterTime && t.Id.CompareTo(afterId) > 0));
            }
            return tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).Take(query.Limit).ToListAsync(ct);
        });
        return [.. rows.Select(ToRecord)];
    }

    public async Task<IReadOnlyDictionary<DurableTaskStatus, int>> CountTasksAsync(CancellationToken ct)
    {
        var counts = await ReadAsync(db => db.Set<DurableTaskRow>().GroupBy(t => t.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct));
        return counts.ToDictionary(c => c.Key, c => c.Count);
    }

    public async Task<ConversationRecord?> GetConversationAsync(Guid id, CancellationToken ct)
    {
        var row = await ReadAsync(db => db.Set<DurableConversationRow>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct));
        return row is null ? null : new ConversationRecord(row.Id, row.NextSeq, row.Metadata is null ? null : ParseObject(row.Metadata), row.CreatedAt, row.ClosedAt);
    }

    public async Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct)
    {
        var rows = await ReadAsync(db => db.Set<DurableEntryRow>().AsNoTracking()
            .Where(e => e.ConversationId == conversationId && e.Seq > afterSeq)
            .OrderBy(e => e.Seq)
            .Take(limit)
            .ToListAsync(ct));
        return [.. rows.Select(e => new EntryRecord(e.ConversationId, e.Seq, e.Id, e.Type, Parse(e.Payload), e.RunId, e.State, e.TaskId, e.CreatedAt, e.UpdatedAt))];
    }

    public async Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct)
    {
        var row = await ReadAsync(db => db.Set<DurableStateDocRow>().AsNoTracking().FirstOrDefaultAsync(d => d.ScopeId == scopeId && d.Name == name, ct));
        return row is null ? null : new StateDocRecord(row.ScopeId, row.Name, row.Version, Parse(row.Value), row.UpdatedAt);
    }

    public async Task<SubmissionRecord?> GetSubmissionAsync(Guid conversationId, string requestId, CancellationToken ct)
    {
        var row = await ReadAsync(db => db.Set<DurableSubmissionRow>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConversationId == conversationId && s.RequestId == requestId, ct));
        return row is null ? null : ToRecord(row);
    }

    public async Task<IReadOnlyList<SignalRecord>> GetSignalsAsync(Guid taskId, CancellationToken ct)
    {
        var rows = await ReadAsync(db => db.Set<DurableSignalRow>().AsNoTracking()
            .Where(s => s.TaskId == taskId)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .ToListAsync(ct));
        return [.. rows.Select(ToRecord)];
    }

    public async Task<MemoRecord?> GetMemoAsync(Guid taskId, string key, CancellationToken ct)
    {
        var row = await ReadAsync(db => db.Set<DurableMemoRow>().AsNoTracking().FirstOrDefaultAsync(m => m.TaskId == taskId && m.Key == key, ct));
        return row is null ? null : new MemoRecord(row.TaskId, row.Key, Parse(row.Value), row.CreatedAt);
    }

    public async Task<IReadOnlyList<OutboxRecord>> ReadOutboxAsync(long afterId, int limit, CancellationToken ct)
    {
        var rows = await ReadAsync(db => db.Set<DurableOutboxRow>().AsNoTracking()
            .Where(o => o.Id > afterId && o.PublishedAt == null)
            .OrderBy(o => o.Id)
            .Take(limit)
            .ToListAsync(ct));
        return [.. rows.Select(o => new OutboxRecord(o.Id, o.Topic, o.Type, Parse(o.Data), o.CreatedAt, o.PublishedAt))];
    }

    private async Task<T> ReadAsync<T>(Func<TContext, Task<T>> read)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    private static async Task<IReadOnlyList<ChildTaskResult>> ChildResultsAsync(TContext db, TaskWaits? waits, CancellationToken ct)
    {
        var ids = Scheduling.AwaitedChildren(waits);
        if (ids.Count == 0)
        {
            return [];
        }
        var list = ids.ToList();
        var children = await db.Set<DurableTaskRow>().AsNoTracking()
            .Where(t => list.Contains(t.Id) && (t.Status == DurableTaskStatus.Completed || t.Status == DurableTaskStatus.Failed || t.Status == DurableTaskStatus.Cancelled))
            .ToListAsync(ct);
        return [.. children.OrderBy(c => list.IndexOf(c.Id)).Select(c => new ChildTaskResult(c.Id, c.Status, ParseOrNull(c.Result), Deserialize<TaskError>(c.Error)))];
    }

    // ---------------- mapping ----------------

    private static JsonNode Parse(string json) => JsonNode.Parse(json) ?? throw new InvalidDataException("Stored JSON is null.");

    private static JsonNode? ParseOrNull(string? json) => json is null ? null : JsonNode.Parse(json);

    private static JsonObject ParseObject(string json) => Parse(json).AsObject();

    private static string? Serialize<T>(T? value) where T : class => value is null ? null : JsonSerializer.Serialize(value, DurableJson.Options);

    private static T? Deserialize<T>(string? json) where T : class => json is null ? null : JsonSerializer.Deserialize<T>(json, DurableJson.Options);

    private static TaskRecord ToRecord(DurableTaskRow r) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        KindVersion = r.KindVersion,
        ConversationId = r.ConversationId,
        ParentTaskId = r.ParentTaskId,
        Status = r.Status,
        Phase = r.Phase,
        State = Parse(r.State),
        RestartCount = r.RestartCount,
        PhaseAttempt = r.PhaseAttempt,
        WakeAt = r.WakeAt,
        Waits = Deserialize<TaskWaits>(r.Waits),
        CancelRequested = r.CancelRequested,
        CancelReason = r.CancelReason,
        LeaseOwner = r.LeaseOwner,
        LeaseExpiresAt = r.LeaseExpiresAt,
        Priority = r.Priority,
        Result = ParseOrNull(r.Result),
        Error = Deserialize<TaskError>(r.Error),
        RowVersion = r.RowVersion,
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
        CompletedAt = r.CompletedAt,
    };

    private static void CopyTo(TaskRecord t, DurableTaskRow r)
    {
        r.Id = t.Id;
        r.Kind = t.Kind;
        r.KindVersion = t.KindVersion;
        r.ConversationId = t.ConversationId;
        r.ParentTaskId = t.ParentTaskId;
        r.Status = t.Status;
        r.Phase = t.Phase;
        r.State = t.State.ToJsonString();
        r.RestartCount = t.RestartCount;
        r.PhaseAttempt = t.PhaseAttempt;
        r.WakeAt = t.WakeAt;
        r.Waits = Serialize(t.Waits);
        r.CancelRequested = t.CancelRequested;
        r.CancelReason = t.CancelReason;
        r.LeaseOwner = t.LeaseOwner;
        r.LeaseExpiresAt = t.LeaseExpiresAt;
        r.Priority = t.Priority;
        r.Result = t.Result?.ToJsonString();
        r.Error = Serialize(t.Error);
        r.RowVersion = t.RowVersion;
        r.CreatedAt = t.CreatedAt;
        r.UpdatedAt = t.UpdatedAt;
        r.CompletedAt = t.CompletedAt;
    }

    private static SignalRecord ToRecord(DurableSignalRow s) => new(s.Id, s.TaskId, s.Name, s.Key, ParseOrNull(s.Value), s.ConsumedAt, s.CreatedAt);

    private static SubmissionRecord ToRecord(DurableSubmissionRow s) => new(
        s.Id, s.ConversationId, s.RequestId, s.Type, ParseObject(s.Payload), s.Status, s.TaskId, s.Result is null ? null : ParseObject(s.Result), s.CreatedAt);

    /// <summary>One commit's operations, saved one by one inside the transaction so later operations see earlier ones.</summary>
    private sealed class Tx(TContext db, DateTimeOffset now, TaskGuard? guard)
    {
        private readonly Dictionary<Guid, long> _appended = [];

        public List<object> Projections { get; } = [];

        public async Task<CommitResult> ApplyAsync(CommitBatch batch, CancellationToken ct)
        {
            if (guard is not null)
            {
                var task = await db.Set<DurableTaskRow>().FindAsync([guard.TaskId], ct);
                if (task is null)
                {
                    return CommitResult.Fail(CommitFailure.TaskNotFound);
                }
                if (!Scheduling.GuardHolds(ToRecord(task), guard))
                {
                    return CommitResult.Fail(CommitFailure.LeaseLost);
                }
            }
            var seqs = new List<long>();
            foreach (var op in batch.Ops)
            {
                var failure = op switch
                {
                    CreateConversationOp c => await CreateConversationAsync(c, ct),
                    AppendEntryOp a => await AppendEntryAsync(a, seqs, ct),
                    UpdateStreamingEntryOp u => await UpdateEntryAsync(u, ct),
                    SetStateDocOp d => await SetDocAsync(d, ct),
                    DeleteStateDocOp d => await DeleteDocAsync(d, ct),
                    InsertTaskOp t => await InsertTaskAsync(t, ct),
                    UpdateTaskOp u => await UpdateTaskAsync(u, ct),
                    InsertSignalOp s => await InsertSignalAsync(s, ct),
                    RequestCancelOp r => await RequestCancelAsync(r, ct),
                    InsertSubmissionOp s => await InsertSubmissionAsync(s, ct),
                    SetMemoOp m => await SetMemoAsync(m, ct),
                    EmitOp e => await EmitAsync(e, ct),
                    ProjectOp p => Project(p),
                    _ => throw new NotSupportedException($"Unknown commit operation {op.GetType().Name}."),
                };
                if (failure != CommitFailure.None)
                {
                    return CommitResult.Fail(failure);
                }
            }
            return CommitResult.Ok(seqs);
        }

        private async Task<CommitFailure> SavedAsync(CancellationToken ct)
        {
            await db.SaveChangesAsync(ct);
            return CommitFailure.None;
        }

        private async Task<CommitFailure> CreateConversationAsync(CreateConversationOp op, CancellationToken ct)
        {
            if (await db.Set<DurableConversationRow>().FindAsync([op.ConversationId], ct) is not null)
            {
                return CommitFailure.None;
            }
            db.Add(new DurableConversationRow { Id = op.ConversationId, NextSeq = 1, Metadata = op.Metadata?.ToJsonString(), CreatedAt = now });
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> AppendEntryAsync(AppendEntryOp op, List<long> seqs, CancellationToken ct)
        {
            if (await db.Set<DurableConversationRow>().FindAsync([op.ConversationId], ct) is not { } conversation)
            {
                return CommitFailure.ConversationNotFound;
            }
            var seq = conversation.NextSeq;
            conversation.NextSeq = seq + 1;
            db.Add(new DurableEntryRow
            {
                ConversationId = op.ConversationId,
                Seq = seq,
                Id = op.EntryId,
                Type = op.Type,
                Payload = op.Payload.ToJsonString(),
                RunId = op.RunId,
                State = op.Streaming ? EntryState.Streaming : EntryState.Sealed,
                TaskId = guard?.TaskId,
                CreatedAt = now,
                UpdatedAt = now,
            });
            seqs.Add(seq);
            _appended[op.EntryId] = seq;
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> UpdateEntryAsync(UpdateStreamingEntryOp op, CancellationToken ct)
        {
            var entry = await db.Set<DurableEntryRow>().FindAsync([op.ConversationId, op.Seq], ct);
            if (entry is null || entry.State != EntryState.Streaming || entry.TaskId != guard?.TaskId)
            {
                return CommitFailure.EntryNotWritable;
            }
            entry.Payload = op.Payload.ToJsonString();
            entry.State = op.Seal ? EntryState.Sealed : EntryState.Streaming;
            entry.UpdatedAt = now;
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> SetDocAsync(SetStateDocOp op, CancellationToken ct)
        {
            var doc = await db.Set<DurableStateDocRow>().FindAsync([op.ScopeId, op.Name], ct);
            if (op.ExpectedVersion is { } expected && (doc?.Version ?? 0) != expected)
            {
                return CommitFailure.StateDocConflict;
            }
            if (doc is null)
            {
                db.Add(new DurableStateDocRow { ScopeId = op.ScopeId, Name = op.Name, Version = 1, Value = op.Value.ToJsonString(), UpdatedAt = now });
            }
            else
            {
                doc.Version++;
                doc.Value = op.Value.ToJsonString();
                doc.UpdatedAt = now;
            }
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> DeleteDocAsync(DeleteStateDocOp op, CancellationToken ct)
        {
            if (await db.Set<DurableStateDocRow>().FindAsync([op.ScopeId, op.Name], ct) is { } doc)
            {
                db.Remove(doc);
                return await SavedAsync(ct);
            }
            return CommitFailure.None;
        }

        private async Task<CommitFailure> InsertTaskAsync(InsertTaskOp op, CancellationToken ct)
        {
            if (await db.Set<DurableTaskRow>().FindAsync([op.Task.Id], ct) is not null)
            {
                return CommitFailure.DuplicateTask;
            }
            var row = new DurableTaskRow();
            CopyTo(op.Task with { RowVersion = 1 }, row);
            db.Add(row);
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> UpdateTaskAsync(UpdateTaskOp op, CancellationToken ct)
        {
            if (guard is null || await db.Set<DurableTaskRow>().FindAsync([guard.TaskId], ct) is not { } row)
            {
                return CommitFailure.TaskNotFound;
            }
            var updated = Scheduling.Apply(ToRecord(row), op.Update, now);
            CopyTo(updated, row);
            if (op.Update.ConsumeSignals.Count > 0)
            {
                var ids = op.Update.ConsumeSignals.ToList();
                foreach (var signal in await db.Set<DurableSignalRow>().Where(s => ids.Contains(s.Id) && s.TaskId == row.Id).ToListAsync(ct))
                {
                    signal.ConsumedAt = now;
                }
            }
            await db.SaveChangesAsync(ct);
            if (updated.Status.IsTerminal())
            {
                if (updated.ParentTaskId is { } parent)
                {
                    await InsertSignalAsync(new InsertSignalOp(parent, BuiltinSignals.Child, updated.Id.ToString(),
                        new JsonObject { ["status"] = updated.Status.ToString() }, Strict: false), ct);
                }
                var open = await db.Set<DurableSubmissionRow>()
                    .Where(s => s.TaskId == updated.Id && (s.Status == SubmissionStatus.Accepted || s.Status == SubmissionStatus.Processing))
                    .ToListAsync(ct);
                if (open.Count > 0)
                {
                    var result = Scheduling.SubmissionResult(updated).ToJsonString();
                    foreach (var submission in open)
                    {
                        submission.Status = SubmissionStatus.Done;
                        submission.Result = result;
                    }
                    await db.SaveChangesAsync(ct);
                }
            }
            return CommitFailure.None;
        }

        private async Task<CommitFailure> InsertSignalAsync(InsertSignalOp op, CancellationToken ct)
        {
            var task = await db.Set<DurableTaskRow>().FindAsync([op.TaskId], ct);
            var failure = task is null ? CommitFailure.TaskNotFound
                : task.Status.IsTerminal() ? CommitFailure.TaskClosed
                : await db.Set<DurableSignalRow>().AnyAsync(s => s.TaskId == op.TaskId && s.Name == op.Name && s.Key == op.Key, ct) ? CommitFailure.DuplicateSignal
                : CommitFailure.None;
            if (failure != CommitFailure.None)
            {
                return op.Strict ? failure : CommitFailure.None;
            }
            db.Add(new DurableSignalRow
            {
                Id = Guid.CreateVersion7(now),
                TaskId = op.TaskId,
                Name = op.Name,
                Key = op.Key,
                Value = op.Value?.ToJsonString(),
                CreatedAt = now,
            });
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> RequestCancelAsync(RequestCancelOp op, CancellationToken ct)
        {
            if (await db.Set<DurableTaskRow>().FindAsync([op.TaskId], ct) is { } task && !task.Status.IsTerminal())
            {
                task.CancelRequested = true;
                task.CancelReason ??= op.Reason;
                task.UpdatedAt = now;
                return await SavedAsync(ct);
            }
            return CommitFailure.None;
        }

        private async Task<CommitFailure> InsertSubmissionAsync(InsertSubmissionOp op, CancellationToken ct)
        {
            var s = op.Submission;
            if (await db.Set<DurableSubmissionRow>().AnyAsync(x => x.ConversationId == s.ConversationId && x.RequestId == s.RequestId, ct))
            {
                return CommitFailure.DuplicateSubmission;
            }
            db.Add(new DurableSubmissionRow
            {
                Id = s.Id,
                ConversationId = s.ConversationId,
                RequestId = s.RequestId,
                Type = s.Type,
                Payload = s.Payload.ToJsonString(),
                Status = s.Status,
                TaskId = s.TaskId,
                Result = s.Result?.ToJsonString(),
                CreatedAt = s.CreatedAt,
            });
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> SetMemoAsync(SetMemoOp op, CancellationToken ct)
        {
            if (await db.Set<DurableMemoRow>().FindAsync([op.TaskId, op.Key], ct) is not null)
            {
                return CommitFailure.None;
            }
            db.Add(new DurableMemoRow { TaskId = op.TaskId, Key = op.Key, Value = op.Value.ToJsonString(), CreatedAt = now });
            return await SavedAsync(ct);
        }

        private async Task<CommitFailure> EmitAsync(EmitOp op, CancellationToken ct)
        {
            db.Add(new DurableOutboxRow { Topic = op.Topic, Type = op.Type, Data = op.DataFor(new EntrySeqs(_appended)).ToJsonString(), CreatedAt = now });
            return await SavedAsync(ct);
        }

        private CommitFailure Project(ProjectOp op)
        {
            Projections.Add(op.ChangeFor(new EntrySeqs(_appended)));
            return CommitFailure.None;
        }
    }
}

public static class EfDurableStorageServiceCollectionExtensions
{
    /// <summary>Uses <typeparamref name="TContext"/>'s <c>durable_*</c> tables as the harness storage.</summary>
    public static IServiceCollection AddEfDurableStorage<TContext>(this IServiceCollection services) where TContext : DbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton<IDurableStorage, EfDurableStorage<TContext>>());
        return services;
    }
}
