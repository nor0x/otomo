using System.Text.Json.Nodes;

namespace Otomo.Durable;

/// <summary>
/// Storage in process memory, for tests and single-process tools (spec 07 §5.8). One lock makes every commit atomic.
/// Records are copied in and out, so callers never share mutable JSON with the store.
/// </summary>
public sealed class InMemoryDurableStorage(TimeProvider? time = null, Action<IReadOnlyList<object>>? projections = null) : IDurableStorage
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, ConversationRecord> _conversations = [];
    private readonly Dictionary<(Guid, long), EntryRecord> _entries = [];
    private readonly Dictionary<(Guid, string), StateDocRecord> _docs = [];
    private readonly Dictionary<Guid, TaskRecord> _tasks = [];
    private readonly Dictionary<Guid, SubmissionRecord> _submissions = [];
    private readonly Dictionary<Guid, SignalRecord> _signals = [];
    private readonly Dictionary<(Guid, string), MemoRecord> _memos = [];
    private readonly SortedDictionary<long, OutboxRecord> _outbox = [];
    private long _nextOutboxId = 1;

    public Task<ClaimBatch> ClaimRunnableAsync(string owner, int max, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var claimed = new List<ClaimedTask>();
            var candidates = Scheduling.Order(_tasks.Values.Where(t => Scheduling.IsRunnable(t, now, Unconsumed(t.Id)))).Take(max).ToList();
            foreach (var task in candidates)
            {
                var updated = Scheduling.Claim(task, owner, now);
                _tasks[task.Id] = updated;
                claimed.Add(new ClaimedTask(
                    Copy(updated),
                    task.Status == DurableTaskStatus.Running,
                    [.. Scheduling.WakeSignals(task.Waits, Unconsumed(task.Id)).Select(Copy)],
                    ChildResults(task.Waits)));
            }
            return Task.FromResult(new ClaimBatch(claimed));
        }
    }

    public Task<bool> RenewLeaseAsync(Guid taskId, string owner, DateTimeOffset until, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_tasks.TryGetValue(taskId, out var task) && task.Status == DurableTaskStatus.Running && task.LeaseOwner == owner)
            {
                _tasks[taskId] = task with { LeaseExpiresAt = until };
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
    }

    public Task<CommitResult> CommitAsync(CommitBatch batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            // Work on copies; publish them only if every operation succeeds.
            var tx = new Tx(this);
            var result = tx.Apply(batch, _time.GetUtcNow());
            if (result.Succeeded)
            {
                tx.Publish();
                if (tx.Projections.Count > 0)
                {
                    projections?.Invoke(tx.Projections);
                }
            }
            return Task.FromResult(result);
        }
    }

    public Task<DateTimeOffset?> NextWakeAtAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_tasks.Values.Where(t => t.Status == DurableTaskStatus.Sleeping && t.WakeAt is not null).Min(t => t.WakeAt));
        }
    }

    public Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_tasks.TryGetValue(id, out var task) ? Copy(task) : null);
        }
    }

    public Task<IReadOnlyList<TaskRecord>> ListTasksAsync(TaskQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate)
        {
            IEnumerable<TaskRecord> tasks = _tasks.Values;
            if (query.NonTerminalOnly)
            {
                tasks = tasks.Where(t => !t.Status.IsTerminal());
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
            IReadOnlyList<TaskRecord> list = [.. tasks.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).Take(query.Limit).Select(Copy)];
            return Task.FromResult(list);
        }
    }

    public Task<IReadOnlyDictionary<DurableTaskStatus, int>> CountTasksAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyDictionary<DurableTaskStatus, int> counts = _tasks.Values.GroupBy(t => t.Status).ToDictionary(g => g.Key, g => g.Count());
            return Task.FromResult(counts);
        }
    }

    public Task<ConversationRecord?> GetConversationAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_conversations.TryGetValue(id, out var c) ? c with { Metadata = (JsonObject?)c.Metadata?.DeepClone() } : null);
        }
    }

    public Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<EntryRecord> entries = [.. _entries.Values
                .Where(e => e.ConversationId == conversationId && e.Seq > afterSeq)
                .OrderBy(e => e.Seq)
                .Take(limit)
                .Select(e => e with { Payload = e.Payload.DeepClone() })];
            return Task.FromResult(entries);
        }
    }

    public Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_docs.TryGetValue((scopeId, name), out var doc) ? doc with { Value = doc.Value.DeepClone() } : null);
        }
    }

    public Task<SubmissionRecord?> GetSubmissionAsync(Guid conversationId, string requestId, CancellationToken ct)
    {
        lock (_gate)
        {
            var found = _submissions.Values.FirstOrDefault(s => s.ConversationId == conversationId && s.RequestId == requestId);
            return Task.FromResult(found is null ? null : Copy(found));
        }
    }

    public Task<IReadOnlyList<SignalRecord>> GetSignalsAsync(Guid taskId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<SignalRecord> signals = [.. _signals.Values.Where(s => s.TaskId == taskId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).Select(Copy)];
            return Task.FromResult(signals);
        }
    }

    public Task<MemoRecord?> GetMemoAsync(Guid taskId, string key, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_memos.TryGetValue((taskId, key), out var memo) ? memo with { Value = memo.Value.DeepClone() } : null);
        }
    }

    public Task<IReadOnlyList<OutboxRecord>> ReadOutboxAsync(long afterId, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<OutboxRecord> rows = [.. _outbox.Values
                .Where(o => o.Id > afterId && o.PublishedAt is null)
                .Take(limit)
                .Select(o => o with { Data = o.Data.DeepClone() })];
            return Task.FromResult(rows);
        }
    }

    public Task MarkPublishedAsync(IReadOnlyList<long> ids, DateTimeOffset publishedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_gate)
        {
            foreach (var id in ids)
            {
                if (_outbox.TryGetValue(id, out var row))
                {
                    _outbox[id] = row with { PublishedAt = publishedAt };
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<CleanupResult> CleanupAsync(DateTimeOffset terminalBefore, DateTimeOffset outboxPublishedBefore, CancellationToken ct)
    {
        lock (_gate)
        {
            var old = _tasks.Values.Where(t => t.Status.IsTerminal() && t.CompletedAt < terminalBefore).Select(t => t.Id).ToHashSet();
            var memos = _memos.Where(m => old.Contains(m.Key.Item1)).Select(m => m.Key).ToList();
            memos.ForEach(k => _memos.Remove(k));
            var signals = _signals.Values.Where(s => old.Contains(s.TaskId) && s.ConsumedAt is not null).Select(s => s.Id).ToList();
            signals.ForEach(id => _signals.Remove(id));
            var outbox = _outbox.Values.Where(o => o.PublishedAt < outboxPublishedBefore).Select(o => o.Id).ToList();
            outbox.ForEach(id => _outbox.Remove(id));
            return Task.FromResult(new CleanupResult(memos.Count, signals.Count, outbox.Count));
        }
    }

    public Task<bool> DeleteConversationAsync(Guid conversationId, CancellationToken ct)
    {
        lock (_gate)
        {
            var tasks = _tasks.Values.Where(t => t.ConversationId == conversationId).ToList();
            if (tasks.Any(t => !t.Status.IsTerminal()))
            {
                return Task.FromResult(false);
            }
            var taskIds = tasks.Select(t => t.Id).ToHashSet();
            foreach (var key in _entries.Keys.Where(k => k.Item1 == conversationId).ToList())
            {
                _entries.Remove(key);
            }
            foreach (var key in _docs.Keys.Where(k => k.Item1 == conversationId).ToList())
            {
                _docs.Remove(key);
            }
            foreach (var id in _submissions.Values.Where(s => s.ConversationId == conversationId).Select(s => s.Id).ToList())
            {
                _submissions.Remove(id);
            }
            foreach (var id in _signals.Values.Where(s => taskIds.Contains(s.TaskId)).Select(s => s.Id).ToList())
            {
                _signals.Remove(id);
            }
            foreach (var key in _memos.Keys.Where(k => taskIds.Contains(k.Item1)).ToList())
            {
                _memos.Remove(key);
            }
            foreach (var id in taskIds)
            {
                _tasks.Remove(id);
            }
            _conversations.Remove(conversationId);
            return Task.FromResult(true);
        }
    }

    private List<SignalRecord> Unconsumed(Guid taskId) => [.. _signals.Values.Where(s => s.TaskId == taskId && s.ConsumedAt is null)];

    private List<ChildTaskResult> ChildResults(TaskWaits? waits) =>
        [.. Scheduling.AwaitedChildren(waits)
            .Select(id => _tasks.GetValueOrDefault(id))
            .OfType<TaskRecord>()
            .Where(c => c.Status.IsTerminal())
            .Select(c => new ChildTaskResult(c.Id, c.Status, c.Result?.DeepClone(), c.Error))];

    private static TaskRecord Copy(TaskRecord t) => t with { State = t.State.DeepClone(), Result = t.Result?.DeepClone() };

    private static SignalRecord Copy(SignalRecord s) => s with { Value = s.Value?.DeepClone() };

    private static SubmissionRecord Copy(SubmissionRecord s) =>
        s with { Payload = (JsonObject)s.Payload.DeepClone(), Result = (JsonObject?)s.Result?.DeepClone() };

    /// <summary>A commit's pending changes, applied to the store only when all operations succeed.</summary>
    private sealed class Tx(InMemoryDurableStorage store)
    {
        private readonly Dictionary<Guid, ConversationRecord> _conversations = [];
        private readonly Dictionary<(Guid, long), EntryRecord> _entries = [];
        private readonly Dictionary<(Guid, string), StateDocRecord?> _docs = [];
        private readonly Dictionary<Guid, TaskRecord> _tasks = [];
        private readonly Dictionary<Guid, SubmissionRecord> _submissions = [];
        private readonly Dictionary<Guid, SignalRecord> _signals = [];
        private readonly Dictionary<(Guid, string), MemoRecord> _memos = [];
        private readonly List<OutboxRecord> _outbox = [];

        private readonly Dictionary<Guid, long> _appended = [];

        public List<object> Projections { get; } = [];

        public CommitResult Apply(CommitBatch batch, DateTimeOffset now)
        {
            if (batch.Guard is { } guard)
            {
                var task = Task(guard.TaskId);
                if (task is null)
                {
                    return CommitResult.Fail(CommitFailure.TaskNotFound);
                }
                if (!Scheduling.GuardHolds(task, guard))
                {
                    return CommitResult.Fail(CommitFailure.LeaseLost);
                }
            }
            var seqs = new List<long>();
            foreach (var op in batch.Ops)
            {
                var failure = op switch
                {
                    CreateConversationOp c => CreateConversation(c, now),
                    AppendEntryOp a => AppendEntry(a, batch.Guard, now, seqs),
                    UpdateStreamingEntryOp u => UpdateEntry(u, batch.Guard, now),
                    SetStateDocOp d => SetDoc(d, now),
                    DeleteStateDocOp d => DeleteDoc(d),
                    InsertTaskOp t => InsertTask(t),
                    UpdateTaskOp u => UpdateTask(u, batch.Guard, now),
                    InsertSignalOp s => InsertSignal(s, now),
                    RequestCancelOp r => RequestCancel(r, now),
                    InsertSubmissionOp s => InsertSubmission(s),
                    SetMemoOp m => SetMemo(m, now),
                    EmitOp e => Emit(e, now),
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

        public void Publish()
        {
            foreach (var (k, v) in _conversations)
            {
                store._conversations[k] = v;
            }
            foreach (var (k, v) in _entries)
            {
                store._entries[k] = v;
            }
            foreach (var (k, v) in _docs)
            {
                if (v is null)
                {
                    store._docs.Remove(k);
                }
                else
                {
                    store._docs[k] = v;
                }
            }
            foreach (var (k, v) in _tasks)
            {
                store._tasks[k] = v;
            }
            foreach (var (k, v) in _submissions)
            {
                store._submissions[k] = v;
            }
            foreach (var (k, v) in _signals)
            {
                store._signals[k] = v;
            }
            foreach (var (k, v) in _memos)
            {
                store._memos[k] = v;
            }
            foreach (var row in _outbox)
            {
                var id = store._nextOutboxId++;
                store._outbox[id] = row with { Id = id };
            }
        }

        private TaskRecord? Task(Guid id) => _tasks.GetValueOrDefault(id) ?? store._tasks.GetValueOrDefault(id);

        private ConversationRecord? Conversation(Guid id) => _conversations.GetValueOrDefault(id) ?? store._conversations.GetValueOrDefault(id);

        private IEnumerable<SignalRecord> Signals() => _signals.Values.Concat(store._signals.Values.Where(s => !_signals.ContainsKey(s.Id)));

        private CommitFailure CreateConversation(CreateConversationOp op, DateTimeOffset now)
        {
            if (Conversation(op.ConversationId) is null)
            {
                _conversations[op.ConversationId] = new ConversationRecord(op.ConversationId, 1, (JsonObject?)op.Metadata?.DeepClone(), now, null);
            }
            return CommitFailure.None;
        }

        private CommitFailure AppendEntry(AppendEntryOp op, TaskGuard? guard, DateTimeOffset now, List<long> seqs)
        {
            if (Conversation(op.ConversationId) is not { } conversation)
            {
                return CommitFailure.ConversationNotFound;
            }
            var seq = conversation.NextSeq;
            _conversations[op.ConversationId] = conversation with { NextSeq = seq + 1 };
            _entries[(op.ConversationId, seq)] = new EntryRecord(
                op.ConversationId, seq, op.EntryId, op.Type, op.Payload.DeepClone(), op.RunId,
                op.Streaming ? EntryState.Streaming : EntryState.Sealed, guard?.TaskId, now, now);
            seqs.Add(seq);
            _appended[op.EntryId] = seq;
            return CommitFailure.None;
        }

        private CommitFailure UpdateEntry(UpdateStreamingEntryOp op, TaskGuard? guard, DateTimeOffset now)
        {
            var key = (op.ConversationId, op.Seq);
            var entry = _entries.GetValueOrDefault(key) ?? store._entries.GetValueOrDefault(key);
            if (entry is null || entry.State != EntryState.Streaming || entry.TaskId != guard?.TaskId)
            {
                return CommitFailure.EntryNotWritable;
            }
            _entries[key] = entry with
            {
                Payload = op.Payload.DeepClone(),
                State = op.Seal ? EntryState.Sealed : EntryState.Streaming,
                UpdatedAt = now,
            };
            return CommitFailure.None;
        }

        private CommitFailure SetDoc(SetStateDocOp op, DateTimeOffset now)
        {
            var key = (op.ScopeId, op.Name);
            var existing = _docs.TryGetValue(key, out var pending) ? pending : store._docs.GetValueOrDefault(key);
            if (op.ExpectedVersion is { } expected && (existing?.Version ?? 0) != expected)
            {
                return CommitFailure.StateDocConflict;
            }
            _docs[key] = new StateDocRecord(op.ScopeId, op.Name, (existing?.Version ?? 0) + 1, op.Value.DeepClone(), now);
            return CommitFailure.None;
        }

        private CommitFailure DeleteDoc(DeleteStateDocOp op)
        {
            _docs[(op.ScopeId, op.Name)] = null;
            return CommitFailure.None;
        }

        private CommitFailure InsertTask(InsertTaskOp op)
        {
            if (Task(op.Task.Id) is not null)
            {
                return CommitFailure.DuplicateTask;
            }
            _tasks[op.Task.Id] = Copy(op.Task) with { RowVersion = 1 };
            return CommitFailure.None;
        }

        private CommitFailure UpdateTask(UpdateTaskOp op, TaskGuard? guard, DateTimeOffset now)
        {
            if (guard is null || Task(guard.TaskId) is not { } task)
            {
                return CommitFailure.TaskNotFound;
            }
            var updated = Scheduling.Apply(task, op.Update, now);
            _tasks[task.Id] = updated;
            foreach (var id in op.Update.ConsumeSignals)
            {
                if ((_signals.GetValueOrDefault(id) ?? store._signals.GetValueOrDefault(id)) is { } signal && signal.TaskId == task.Id)
                {
                    _signals[id] = signal with { ConsumedAt = now };
                }
            }
            if (updated.Status.IsTerminal())
            {
                if (updated.ParentTaskId is { } parent)
                {
                    InsertSignal(new InsertSignalOp(parent, BuiltinSignals.Child, updated.Id.ToString(),
                        new JsonObject { ["status"] = updated.Status.ToString() }, Strict: false), now);
                }
                var open = store._submissions.Values.Concat(_submissions.Values)
                    .Where(s => s.TaskId == updated.Id && s.Status is SubmissionStatus.Accepted or SubmissionStatus.Processing)
                    .DistinctBy(s => s.Id)
                    .ToList();
                foreach (var submission in open)
                {
                    _submissions[submission.Id] = submission with { Status = SubmissionStatus.Done, Result = Scheduling.SubmissionResult(updated) };
                }
            }
            return CommitFailure.None;
        }

        private CommitFailure InsertSignal(InsertSignalOp op, DateTimeOffset now)
        {
            var task = Task(op.TaskId);
            var failure = task is null ? CommitFailure.TaskNotFound
                : task.Status.IsTerminal() ? CommitFailure.TaskClosed
                : Signals().Any(s => s.TaskId == op.TaskId && s.Name == op.Name && s.Key == op.Key) ? CommitFailure.DuplicateSignal
                : CommitFailure.None;
            if (failure != CommitFailure.None)
            {
                return op.Strict ? failure : CommitFailure.None;
            }
            var id = Guid.CreateVersion7(now);
            _signals[id] = new SignalRecord(id, op.TaskId, op.Name, op.Key, op.Value?.DeepClone(), null, now);
            return CommitFailure.None;
        }

        private CommitFailure RequestCancel(RequestCancelOp op, DateTimeOffset now)
        {
            if (Task(op.TaskId) is { } task && !task.Status.IsTerminal())
            {
                _tasks[task.Id] = task with { CancelRequested = true, CancelReason = task.CancelReason ?? op.Reason, UpdatedAt = now };
            }
            return CommitFailure.None;
        }

        private CommitFailure InsertSubmission(InsertSubmissionOp op)
        {
            var s = op.Submission;
            if (_submissions.Values.Concat(store._submissions.Values).Any(x => x.ConversationId == s.ConversationId && x.RequestId == s.RequestId))
            {
                return CommitFailure.DuplicateSubmission;
            }
            _submissions[s.Id] = Copy(s);
            return CommitFailure.None;
        }

        private CommitFailure SetMemo(SetMemoOp op, DateTimeOffset now)
        {
            var key = (op.TaskId, op.Key);
            if (!_memos.ContainsKey(key) && !store._memos.ContainsKey(key))
            {
                _memos[key] = new MemoRecord(op.TaskId, op.Key, op.Value.DeepClone(), now);
            }
            return CommitFailure.None;
        }

        private CommitFailure Emit(EmitOp op, DateTimeOffset now)
        {
            _outbox.Add(new OutboxRecord(0, op.Topic, op.Type, op.DataFor(new EntrySeqs(_appended)).DeepClone(), now, null));
            return CommitFailure.None;
        }

        private CommitFailure Project(ProjectOp op)
        {
            Projections.Add(op.ChangeFor(new EntrySeqs(_appended)));
            return CommitFailure.None;
        }
    }
}
