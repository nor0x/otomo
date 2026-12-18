using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.Durable;

/// <summary>
/// Collects the changes of one atomic commit (spec 07 §5.3). Nothing is written until the commit runs;
/// a phase's builder is committed together with its outcome.
/// </summary>
public sealed class CommitBuilder
{
    private readonly List<CommitOp> _ops = [];
    private readonly List<SeqSlot> _entrySlots = [];
    private readonly JsonSerializerOptions _json;
    private readonly TimeProvider _time;
    private readonly Guid? _currentTaskId;

    internal CommitBuilder(JsonSerializerOptions json, TimeProvider time, Guid? currentTaskId)
    {
        _json = json;
        _time = time;
        _currentTaskId = currentTaskId;
    }

    internal IReadOnlyList<CommitOp> Ops => _ops;

    public bool IsEmpty => _ops.Count == 0;

    public void CreateConversation(Guid conversationId, JsonObject? metadata = null) =>
        _ops.Add(new CreateConversationOp(conversationId, (JsonObject?)metadata?.DeepClone()));

    public EntryHandle AppendEntry(Guid conversationId, string type, JsonNode payload, Guid? runId = null, bool streaming = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(payload);
        var id = Guid.CreateVersion7(_time.GetUtcNow());
        var slot = new SeqSlot();
        _entrySlots.Add(slot);
        _ops.Add(new AppendEntryOp(conversationId, id, type, payload.DeepClone(), runId, streaming));
        return new EntryHandle(id, slot.Get);
    }

    public void UpdateStreamingEntry(Guid conversationId, long seq, JsonNode payload, bool seal)
    {
        ArgumentNullException.ThrowIfNull(payload);
        _ops.Add(new UpdateStreamingEntryOp(conversationId, seq, payload.DeepClone(), seal));
    }

    public void SetStateDoc<T>(Guid scopeId, string name, T value, long? expectedVersion = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _ops.Add(new SetStateDocOp(scopeId, name, DurableJson.ToRequiredNode(value, _json), expectedVersion));
    }

    public void DeleteStateDoc(Guid scopeId, string name) => _ops.Add(new DeleteStateDocOp(scopeId, name));

    public Guid StartTask<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options = null) where TState : class =>
        AddTask(def, state, options, parent: null);

    /// <summary>Starts a task whose parent is the task this commit belongs to.</summary>
    public Guid StartChildTask<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options = null) where TState : class =>
        AddTask(def, state, options, _currentTaskId ?? throw new InvalidOperationException("Child tasks can only be started from a task's commit."));

    private Guid AddTask<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options, Guid? parent) where TState : class
    {
        ArgumentNullException.ThrowIfNull(def);
        ArgumentNullException.ThrowIfNull(state);
        var now = _time.GetUtcNow();
        var id = options?.TaskId ?? Guid.CreateVersion7(now);
        _ops.Add(new InsertTaskOp(new TaskRecord
        {
            Id = id,
            Kind = def.Name,
            KindVersion = def.Version,
            ConversationId = options?.ConversationId,
            ParentTaskId = parent ?? options?.ParentTaskId,
            Status = DurableTaskStatus.Pending,
            Phase = def.InitialPhase,
            State = DurableJson.ToRequiredNode(state, _json),
            Priority = options?.Priority ?? 100,
            CreatedAt = now,
            UpdatedAt = now,
        }));
        return id;
    }

    /// <summary>
    /// Delivers a signal with the commit. A missing or finished task, or a duplicate key, is skipped; with
    /// <paramref name="strict"/> it fails the whole commit instead (<see cref="CommitFailure.TaskNotFound"/>,
    /// <see cref="CommitFailure.TaskClosed"/>, <see cref="CommitFailure.DuplicateSignal"/>).
    /// </summary>
    public void Signal<T>(Guid taskId, SignalDefinition<T> signal, string key, T value, bool strict = false)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!signal.IsValid(value))
        {
            throw new ArgumentException($"The value is not valid for signal '{signal.Name}'.", nameof(value));
        }
        _ops.Add(new InsertSignalOp(taskId, signal.Name, key, DurableJson.ToNode(value, _json), strict));
    }

    /// <summary>Queues a realtime event in the outbox; it is sent only after the commit succeeds (spec 07 §5.7).</summary>
    public void Emit(string topic, string type, object data)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentException.ThrowIfNullOrEmpty(type);
        _ops.Add(new EmitOp(topic, type, DurableJson.ToNode(data, _json) ?? new JsonObject()));
    }

    /// <summary>
    /// Like <see cref="Emit(string, string, object)"/>, but the data is built while the commit is applied, so it can use the
    /// sequence numbers of entries appended earlier in this commit (<see cref="EntrySeqs.Of(EntryHandle)"/>).
    /// </summary>
    public void Emit(string topic, string type, Func<EntrySeqs, object> data)
    {
        ArgumentException.ThrowIfNullOrEmpty(topic);
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(data);
        var json = _json;
        _ops.Add(new EmitOp(topic, type, new JsonObject(), seqs => DurableJson.ToNode(data(seqs), json) ?? new JsonObject()));
    }

    /// <summary>A domain projection change applied in the same transaction (spec 07 §5.6).</summary>
    public void Project(object change)
    {
        ArgumentNullException.ThrowIfNull(change);
        _ops.Add(new ProjectOp(change));
    }

    /// <summary>
    /// A projection change built while the commit is applied, so it can use the sequence numbers of entries appended
    /// earlier in this commit.
    /// </summary>
    public void Project(Func<EntrySeqs, object> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        _ops.Add(new ProjectOp(change, change));
    }

    internal void Add(CommitOp op) => _ops.Add(op);

    internal void AddRange(CommitBuilder other)
    {
        _ops.AddRange(other._ops);
        _entrySlots.AddRange(other._entrySlots);
    }

    /// <summary>Hands out the sequence numbers the storage assigned, in append order.</summary>
    internal void Completed(IReadOnlyList<long> seqs)
    {
        for (var i = 0; i < _entrySlots.Count && i < seqs.Count; i++)
        {
            _entrySlots[i].Value = seqs[i];
        }
    }

    private sealed class SeqSlot
    {
        public long? Value { get; set; }

        public long Get() => Value ?? throw new InvalidOperationException("The sequence number is known after the commit.");
    }
}

/// <summary>An appended entry; <see cref="Seq"/> can be read after the commit.</summary>
public readonly record struct EntryHandle(Guid EntryId, Func<long> Seq);
