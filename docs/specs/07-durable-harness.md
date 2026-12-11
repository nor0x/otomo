# 07 — Durable harness

## 1. Goal & scope

Build `Otomo.Durable`: a small durable-execution engine so that agent runs, tool calls, human-in-the-loop waits, jobs and ingestion survive crashes and restarts without losing work or silently repeating side effects. It is a .NET port of the ideas in pi's `@earendil-works/pi-durable` package, adapted to EF Core storage (D3).

**In scope:** the storage abstraction and its schema, conversations and entries, atomic commits, state docs, durable tasks with phases and checkpoints, child tasks, submissions with idempotency, signals, sleep and timers, the scheduler with leases, cancellation, restart limits, streaming entry writes, projections into domain tables, the outbox for realtime events, an in-memory storage, an EF Core storage, a storage conformance suite, crash-injection tests, telemetry.

**Out of scope:** otomo-specific task definitions (the run task, tool task, ingestion task, job tasks live in the specs that own them). `Otomo.Durable` must not reference `Otomo.Core`.

## 2. Depends on

- 01. For the EF storage: 02 (`DM-03`, `DM-04`), since the durable tables live in `OtomoDbContext`.

## 3. Concepts

All defined in the [glossary](../glossary.md#durable-execution-spec-07): harness, conversation, entry, commit, state doc, durable task, task definition, phase, checkpoint, signal, sleep, lease, replay.

The core rule, taken from pi-durable: **every state change goes through an atomic commit, and is committed before anyone sees it.** A crash can lose at most the work of the phase that was running; that phase then reruns from its beginning.

Writing phases correctly (the "phase contract"):
1. A phase may run more than once (crash, lease loss). It must be safe to rerun from the top.
2. Before a side effect that must not repeat (tool execution, sending a message), commit an **intent** (`ctx.CommitNowAsync`). On rerun, check the intent and decide (rerun if safe, otherwise report interrupted).
3. Anything that waits (approval, timer, child task) ends the phase. Work after the wait goes in the next phase.
4. Use `ctx.MemoAsync(key, ...)` for external calls whose result must be reused on rerun.

## 4. Data model

Tables (configured by `modelBuilder.ApplyDurableModel()` in `Otomo.Durable.EntityFrameworkCore`; snake_case like the rest):

**durable_conversations**: `id` Guid PK, `next_seq` long (default 1), `metadata` JSON, `created_at`, `closed_at?`.

**durable_entries**: PK `(conversation_id, seq)`; `id` Guid (unique), `type` string(64), `payload` JSON, `run_id` Guid?, `state` enum (`Sealed`, `Streaming`), `created_at`, `updated_at`. Entries are immutable once `Sealed`. Only `Streaming` entries can be updated, and only by the task that created them.

**durable_state_docs**: PK `(scope_id, name)`; `scope_id` Guid (a conversation ID, or `Guid.Empty` for global docs), `name` string(64), `version` long, `value` JSON, `updated_at`.

**durable_tasks**:

| Column | Type | Notes |
|---|---|---|
| id | Guid PK | |
| kind | string(64) | task definition name, e.g. `otomo.run` |
| kind_version | int | definition version that created it |
| conversation_id | Guid? | |
| parent_task_id | Guid? | |
| status | enum | `Pending`, `Running`, `Sleeping`, `Completed`, `Failed`, `Cancelled` |
| phase | string(64) | current phase name |
| state | JSON | the task's `TState` |
| restart_count | int | times a claim found it `Running` with an expired lease |
| wake_at | DateTimeOffset? | timer wake-up |
| waits | JSON | `[{ name, key }]` signals it sleeps on; or `{ children: [ids] }` |
| cancel_requested | bool | |
| lease_owner | string(64)? | scheduler instance ID |
| lease_expires_at | DateTimeOffset? | |
| priority | int | lower runs first, default 100 |
| result, error | JSON? | |
| row_version | long | optimistic concurrency |
| created_at, updated_at, completed_at | | |

Indexes: `(status, wake_at)`, `(status, lease_expires_at)`, `(parent_task_id)`, `(conversation_id)`.

**durable_submissions**: `id` Guid PK, `conversation_id`, `request_id` string(64), `type` string(32), `payload` JSON, `status` (`Accepted`, `Processing`, `Done`, `Rejected`), `task_id?`, `result` JSON?, `created_at`. Unique `(conversation_id, request_id)`.

**durable_signals**: `id` Guid PK, `task_id`, `name` string(64), `key` string(128), `value` JSON, `consumed_at?`, `created_at`. Unique `(task_id, name, key)`.

**durable_memos**: PK `(task_id, key)`; `value` JSON, `created_at`.

**durable_outbox**: `id` long identity PK, `topic` string(128), `type` string(64), `data` JSON, `created_at`, `published_at?`. Rows older than 1 hour and published are deleted by a cleanup loop.

## 5. Contracts

All public types are in namespace `Otomo.Durable`.

### 5.1 Harness

```csharp
public sealed class DurableHarness : IAsyncDisposable
{
    public DurableHarness(IDurableStorage storage, TaskRegistry registry, DurableHarnessOptions options,
                          IServiceScopeFactory scopes, TimeProvider time, ILogger<DurableHarness> log);

    // Conversations
    public Task CreateConversationAsync(Guid conversationId, JsonObject? metadata, CancellationToken ct);
    public Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct);
    public Task<T?> ReadStateDocAsync<T>(Guid scopeId, string name, CancellationToken ct);

    // Input
    public Task<SubmitResult> SubmitAsync(Guid conversationId, SubmissionRequest request, CancellationToken ct);

    // Tasks
    public Task<Guid> StartTaskAsync<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options, CancellationToken ct);
    public Task<SignalResult> SignalAsync<T>(Guid taskId, SignalDefinition<T> signal, string key, T value, CancellationToken ct);
    public Task<CancelResult> CancelTaskAsync(Guid taskId, string reason, CancellationToken ct);  // recursive for children
    public Task<TaskSnapshot?> GetTaskAsync(Guid taskId, CancellationToken ct);

    // Ad-hoc commit outside any task (API handlers, e.g. renaming a thread doc)
    public Task CommitAsync(Action<CommitBuilder> build, CancellationToken ct);

    // Scheduler
    public Task ResumeAsync(CancellationToken ct);   // starts claiming work; idempotent
    public Task StopAsync(CancellationToken ct);     // stops claiming, cancels running phases, waits for them to end
}

public sealed record SubmissionRequest(string RequestId, string Type, JsonObject Payload);
public sealed record SubmitResult(Guid SubmissionId, SubmissionStatus Status, Guid? TaskId, bool Duplicate, JsonObject? Result);
public enum SignalResult { Delivered, Duplicate, Invalid, Closed, NotFound }
```

Registration: `services.AddOtomoDurable(o => ...)` registers `DurableHarness` as a singleton, a `DurableSchedulerHostedService` that calls `ResumeAsync`/`StopAsync`, and the `TaskRegistry`. Applications register definitions with `services.AddDurableTask<RunTaskDefinition, RunState>()` and the submission router with `services.AddSubmissionRouter<TRouter>()`.

### 5.2 Submissions and routing

```csharp
public interface ISubmissionRouter
{
    /// Runs inside the submission's commit. Decides what the submission does:
    /// start a task, append to a running task (steer), or reject.
    ValueTask<RouteDecision> RouteAsync(SubmissionContext ctx, CancellationToken ct);
}
public sealed class SubmissionContext
{
    public Guid ConversationId { get; }
    public SubmissionRecord Submission { get; }
    public CommitBuilder Tx { get; }                            // same transaction as the submission insert
    public IDurableReader Reader { get; }                       // read tasks/docs consistently
}
public abstract record RouteDecision
{
    public sealed record StartTask(Guid TaskId) : RouteDecision;       // task created via Tx.StartTask
    public sealed record Attached(Guid TaskId) : RouteDecision;        // e.g. steering into an active run
    public sealed record Rejected(string Code, string Message) : RouteDecision;
}
```

`SubmitAsync` is idempotent: if `(conversationId, requestId)` exists, it returns the stored result with `Duplicate = true` and does nothing else.

### 5.3 Commits

```csharp
public sealed class CommitBuilder
{
    public EntryHandle AppendEntry(Guid conversationId, string type, JsonNode payload, Guid? runId = null, bool streaming = false);
    public void UpdateStreamingEntry(Guid conversationId, long seq, JsonNode payload, bool seal);
    public void SetStateDoc<T>(Guid scopeId, string name, T value, long? expectedVersion = null);
    public void DeleteStateDoc(Guid scopeId, string name);
    public Guid StartTask<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options = null);
    public Guid StartChildTask<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options = null); // parent = current task
    public void Signal<T>(Guid taskId, SignalDefinition<T> signal, string key, T value);
    public void Emit(string topic, string type, object data);   // outbox → SignalR after commit
    public void Project(object change);                          // domain projection, applied in the same transaction (§5.6)
}
public readonly record struct EntryHandle(Guid EntryId, Func<long> Seq); // Seq is known after commit
```

A commit is all-or-nothing. Sequence numbers are assigned inside the transaction from `durable_conversations.next_seq` (incremented in the same transaction), so they are gapless per conversation.

### 5.4 Task definitions and phases

```csharp
public abstract class TaskDefinition<TState> where TState : class
{
    public abstract string Name { get; }                 // "otomo.run"
    public virtual int Version => 1;
    public abstract string InitialPhase { get; }
    public abstract IReadOnlyDictionary<string, PhaseHandler<TState>> Phases { get; }
    public virtual int RestartLimit => 5;
    public virtual TimeSpan LeaseDuration => TimeSpan.FromSeconds(30);
    /// Called once when the task is cancelled or fails, inside a final commit.
    public virtual ValueTask OnAbortAsync(TaskContext<TState> ctx, AbortReason reason, CancellationToken ct) => default;
}

public delegate Task<PhaseOutcome<TState>> PhaseHandler<TState>(TaskContext<TState> ctx, CancellationToken ct) where TState : class;

public abstract record PhaseOutcome<TState>
{
    public static PhaseOutcome<TState> Next(string phase, TState state);
    public static PhaseOutcome<TState> Sleep(string nextPhase, TState state, DateTimeOffset? until = null, params SignalWait[] waits);
    public static PhaseOutcome<TState> WaitForChildren(string nextPhase, TState state, params Guid[] childTaskIds);
    public static PhaseOutcome<TState> Complete(TState state, JsonNode? result = null);
    public static PhaseOutcome<TState> Fail(TState state, string code, string message);
}
public sealed record SignalWait(string SignalName, string Key);

public sealed class TaskContext<TState> where TState : class
{
    public Guid TaskId { get; }
    public Guid? ConversationId { get; }
    public Guid? ParentTaskId { get; }
    public string Phase { get; }
    public TState State { get; }                   // deserialized from the last checkpoint
    public int RestartCount { get; }
    public bool IsRerun { get; }                   // true if this phase already started before (crash/lease loss)
    public IReadOnlyList<SignalRecord> WakeSignals { get; }  // signals that woke this phase (consumed on phase commit)
    public IReadOnlyList<ChildTaskResult> ChildResults { get; } // after WaitForChildren
    public CommitBuilder Tx { get; }               // buffered; committed together with the PhaseOutcome
    public IServiceProvider Services { get; }      // scoped per phase execution
    public TimeProvider Time { get; }

    public Task CommitNowAsync(Action<CommitBuilder> build, TState? newState = null, CancellationToken ct = default);
    public Task<T> MemoAsync<T>(string key, Func<CancellationToken, Task<T>> compute, CancellationToken ct);
    public Task<StreamingEntryWriter> BeginStreamingEntryAsync(string type, JsonNode initialPayload, Guid? runId, CancellationToken ct);
}

public sealed class SignalDefinition<T>
{
    public SignalDefinition(string name, Func<T, bool>? validate = null);
    public string Name { get; }
}
```

`IsRerun` is derived from a `phase_started` marker the scheduler writes when it claims the task (part of the claim update).

### 5.5 Streaming entries

```csharp
public sealed class StreamingEntryWriter : IAsyncDisposable
{
    public long Seq { get; }
    public void Update(JsonNode payload);                       // buffers; flushed at most every FlushInterval
    public void OnDelta(object delta);                          // forwarded immediately to IEphemeralSink (UI deltas)
    public Task SealAsync(JsonNode finalPayload, CancellationToken ct); // final commit; entry becomes immutable
}
```

- The entry is appended with `state = Streaming` when the writer is created.
- `Update` coalesces; a background flush commits the latest payload every `Options.StreamFlushInterval` (default 100 ms).
- `OnDelta` calls `IEphemeralSink.PublishDeltaAsync(conversationId, seq, delta)`; otomo implements the sink with `IEventPublisher` (`entry.delta`).
- After a crash, an entry left `Streaming` is visible with its last flushed content. The owning task's rerun is responsible for sealing it as aborted (spec 06 does this).

### 5.6 Projections

Domain tables such as `runs`, `tool_calls` and `agent_runtime_states` (spec 02) must change in the same transaction as the durable state they describe.

```csharp
public interface IProjectionHandler<TContext>   // TContext = the storage's transaction context, e.g. OtomoDbContext
{
    ValueTask ApplyAsync(IReadOnlyList<object> changes, TContext context, CancellationToken ct);
}
```

`CommitBuilder.Project(change)` collects plain records (e.g. `RunStatusChanged`, `ToolCallStatusChanged`, `RunStepCompleted`). `EfDurableStorage<OtomoDbContext>` calls the registered handler inside its transaction, before `SaveChanges`. `InMemoryDurableStorage` passes the changes to an optional in-memory handler (tests can assert on them).

### 5.7 Outbox and events

`CommitBuilder.Emit` writes `durable_outbox` rows in the commit. After a successful commit the harness notifies `IOutboxListener`s in process. otomo's `EventBroadcaster` (spec 03) reads unpublished rows in ID order, sends them to SignalR, and sets `published_at`. On startup it publishes leftovers first. Delivery to clients stays best-effort (spec 03 §5.7); the outbox guarantees that an event is never sent for a state that was not committed.

### 5.8 Storage abstraction

```csharp
public interface IDurableStorage
{
    Task<ClaimBatch> ClaimRunnableAsync(string owner, int max, DateTimeOffset now, CancellationToken ct);
    Task<bool> RenewLeaseAsync(Guid taskId, string owner, DateTimeOffset until, CancellationToken ct);
    Task<CommitResult> CommitAsync(CommitBatch batch, CancellationToken ct);  // atomic; checks lease ownership and row_version
    Task<DateTimeOffset?> NextWakeAtAsync(CancellationToken ct);
    // reads
    Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct);
    Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct);
    Task<SubmissionRecord?> GetSubmissionAsync(Guid conversationId, string requestId, CancellationToken ct);
    Task<MemoRecord?> GetMemoAsync(Guid taskId, string key, CancellationToken ct);
    Task<IReadOnlyList<OutboxRecord>> ReadOutboxAsync(long afterId, int limit, CancellationToken ct);
    Task MarkPublishedAsync(IReadOnlyList<long> ids, CancellationToken ct);
}
```

Implementations: `InMemoryDurableStorage` (tests, single process) and `EfDurableStorage<TContext>` (SQLite and PostgreSQL). Both must pass `DurableStorageConformanceTests` (§10).

## 6. Behavior

### 6.1 Scheduler loop
1. Each harness instance has an owner ID (`<machine>-<pid>-<random>`).
2. Loop: compute free slots (`MaxConcurrency − running`). If any, `ClaimRunnableAsync(owner, slots, now)`. A task is runnable when:
   - `status = Pending`, or
   - `status = Sleeping` and (`wake_at <= now`, or one of its `waits` has a matching unconsumed signal, or all awaited children are terminal), or
   - `status = Running` and `lease_expires_at < now` (crashed owner) → `restart_count + 1`.
   Claim = conditional update (`row_version` match) setting `status = Running`, `lease_owner`, `lease_expires_at = now + LeaseDuration`, and the phase-started marker. Ordering: `priority`, then `created_at`.
3. If a claimed task's `restart_count > RestartLimit`, fail it with `restart_limit_exceeded` (calls `OnAbortAsync`) instead of running.
4. Each claimed task runs its current phase on the worker pool with a `CancellationToken` linked to: harness stop, task cancellation, lease loss.
5. A lease renewer extends `lease_expires_at` every `LeaseDuration / 3`. If renewal fails (someone else owns it), the phase's token is cancelled and its final commit will be rejected.
6. The phase's outcome is committed together with `ctx.Tx` and the new state in one `CommitAsync`, which also clears the lease and consumes `WakeSignals`.
7. Idle wait: sleep until `min(PollInterval (1 s), next wake_at)`, or until an in-process notification (new task, signal, child completed) arrives.

### 6.2 Sleep and signals
- `Sleep(until, waits)` sets `status = Sleeping`, `wake_at`, `waits`.
- `SignalAsync`: task missing → `NotFound`; terminal → `Closed`; `validate` fails → `Invalid`; `(task, name, key)` exists → `Duplicate`; else insert → `Delivered`, and notify the scheduler. Signals may arrive **before** the task sleeps on them; they are kept and wake the task as soon as it sleeps (no lost wake-ups).
- When a phase is woken, `WakeSignals` contains the matching signals; they are marked consumed in the phase's final commit.

### 6.3 Children
- `Tx.StartChildTask` creates a task with `parent_task_id`.
- When a child reaches a terminal status, the same commit inserts the built-in signal `durable.child` with `key = childId` for the parent.
- `WaitForChildren(ids)` sleeps until all listed children are terminal; `ctx.ChildResults` exposes their status, result and error.

### 6.4 Cancellation
`CancelTaskAsync` sets `cancel_requested` and delivers the built-in signal `durable.cancel`. A running phase's token is cancelled in process; a sleeping task is woken. Before running any phase, the scheduler checks `cancel_requested`: if set, it calls `OnAbortAsync(Cancelled)`, cancels children recursively, and commits `status = Cancelled`.

### 6.5 Failures
- An unhandled exception in a phase: log it, commit nothing from that phase, increment an in-state failure counter kept in the task row (`error` JSON with `attempts`), and retry the phase with backoff (1 s, 5 s, 30 s). After `Options.MaxPhaseAttempts` (default 3) → `Fail(phase_failed)` with `OnAbortAsync(Failed)`.
- `PhaseOutcome.Fail` fails immediately without retries.
- A storage error during commit stops the harness (as in pi-durable) after logging — the process must restart. `/health/ready` reports unhealthy.

### 6.6 Versioning task definitions
Tasks record `kind_version`. When a definition's `Version` increases, the definition may implement `IMigratingTaskDefinition<TState>.Migrate(fromVersion, JsonNode oldState)`. Unknown kinds or versions without migration fail the task with `unknown_task_version` (never crash the scheduler).

### 6.7 Retention
Terminal tasks keep their row. A daily cleanup deletes `durable_memos` and consumed `durable_signals` of tasks terminal for more than 7 days, and published outbox rows older than 1 hour. Entries and state docs are deleted only when their conversation is deleted (`DeleteConversationAsync`, which requires all its tasks to be terminal).

### 6.8 Telemetry
`ActivitySource("Otomo.Durable")`: span per phase execution (`durable.phase` with `task.kind`, `task.id`, `phase`, `rerun`). `Meter("Otomo.Durable")`: `durable.tasks.running`, `durable.tasks.sleeping`, `durable.phase.duration`, `durable.task.restarts`, `durable.commit.duration`.

## 7. UI

No direct UI. Spec 18's run trace view shows durable task status, phases and restarts for debugging. An admin page `Settings → Diagnostics → Tasks` lists non-terminal tasks with status, phase, wake time, and a "Cancel" action.

## 8. Configuration & security

| Key | Default |
|---|---|
| `Otomo:Scheduler:MaxConcurrency` | 16 |
| `Otomo:Scheduler:PollIntervalMs` | 1000 |
| `Otomo:Scheduler:StreamFlushIntervalMs` | 100 |
| `Otomo:Scheduler:MaxPhaseAttempts` | 3 |

Task state may contain user content; it is stored in the same database with the same protection. Never put secrets into task state — store a secret ID and resolve it at use.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| DH-01 ✅ | Records and public API skeleton (§5), `TaskRegistry`, options | Compiles; API reviewed against §5 |
| DH-02 ✅ | `InMemoryDurableStorage` with full semantics | Passes the conformance suite (DH-03) |
| DH-03 ✅ | `DurableStorageConformanceTests` (abstract xUnit class): atomic commit, gapless seq under concurrent commits, submission idempotency, signal duplicate/closed/not-found, early signal kept, lease exclusivity with two owners, expired lease reclaim + restart count, timers, child completion signal, cancellation, outbox ordering, streaming entry update rules | Suite exists; in-memory passes |
| DH-04 ✅ | Scheduler: claim loop, worker pool, lease renewal, in-process notifications, stop/resume | Test: 100 tasks with random phase durations all complete exactly once with concurrency 8 |
| DH-05 ✅ | Commits from phases, `CommitNowAsync`, `MemoAsync`, `IsRerun` marker | Test: a phase that commits an intent and then crashes reruns with `IsRerun = true` and sees the intent |
| DH-06 ✅ | Outbox + `IOutboxListener` notifications | Test: emitted events are delivered in commit order, never for rolled-back commits |
| DH-07 ✅ | Signals, sleep, timers, children, cancellation (recursive), `OnAbortAsync` | Conformance + behavior tests with `FakeTimeProvider` |
| DH-08 ✅ | `StreamingEntryWriter` with throttled flush and ephemeral sink | Test: 1,000 updates within 1 s produce ≤ 11 commits and one seal |
| DH-09 ✅ | `Otomo.Durable.EntityFrameworkCore`: model configuration, `EfDurableStorage<TContext>`, projection handler hook; SQLite and PostgreSQL | Passes the conformance suite on both providers |
| DH-10 ✅ | Crash-injection harness: `IDurableFaultInjector` hooks (before commit, after commit, mid-phase) used by tests to kill and reopen the harness on the same storage | Tests: for each hook point, a two-phase task with an external side-effect counter ends with the documented outcome (side effect once for `Safe`-style memo, interrupted otherwise) |
| DH-11 ✅ | Failure handling, phase retries, restart limit, definition versioning | Tests for each rule in §6.5–§6.6 |
| DH-12 ✅ | Telemetry, retention cleanup, diagnostics endpoint `GET /api/diagnostics/tasks` + cancel | Spans visible in tests with an in-memory exporter |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- **Extra columns:**
  - `durable_tasks.phase_attempt` int: the phase-started marker. A claim increments it, and a phase is a rerun when it is above 1. A sleep resets it to 0; an inline continuation to the next phase sets it to 1.
  - `durable_tasks.cancel_reason` string(512)?: the first reason given, reported as the `cancelled` error message.
  - `durable_entries.task_id` Guid?: the task that appended the entry. It enforces "only the task that created a streaming entry may update it".
- **`waits` JSON** is `{ "signals": [{ "signalName", "key" }], "all": bool }`. A children wait is a list of `durable.child` signals (key = child ID) with `all = true`: a child that reaches a terminal status inserts that signal for its parent in the same commit.
- **Built-in signals:** `durable.child` (child finished), `durable.cancel` (cancel requested) and `durable.submission` (key = submission ID). A submission routed as `Attached` commits a strict `durable.submission` signal. If the task ended before that commit, the commit is rejected and the submission is routed again, so it can never wait on a task that is gone. The property test found this race.
- **Commit guard:** a phase's commits carry `(task, lease owner, row_version)`. A claim and every task update bump `row_version`; lease renewals and cancel requests do not.
- **Leases:** a claim takes a 30 s lease. The worker renews it every `LeaseDuration / 3` with its definition's lease. `Next` outcomes continue in the same worker without a new claim.
- **Phase failures:** the retry backoff is a `Sleeping` status with `wake_at` and an `error` (`phase_exception`, attempts). A sleeping task with an error wakes only on its timer or a cancel, not on its waits, which are kept so the rerun sees the same wake signals.
- **Stop:** `StopAsync` gives running tasks back as `Pending`, keeping the phase attempt, so the next run is a rerun.
- **Submissions:** when a task reaches a terminal status, its `Processing` submissions become `Done` with `result = { status, result, error }`. A rejection is stored as `{ code, message }`.
- **Memos** are stored wrapped as `{ "v": value }`, so `null` results are memoized too.
- **Outbox:** `ReadOutboxAsync` returns unpublished rows only, so a row committed after a higher ID is never skipped. `OutboxDispatcher` drains in ID order. On the server, `EventBroadcaster` publishes on every commit notification, every 5 s, and once on start for rows left over.
- **Extra storage methods:**
  - `ListTasksAsync`, `CountTasksAsync`, `GetConversationAsync`, `GetSignalsAsync`.
  - `CleanupAsync` (§6.7): runs daily, configured by `TaskRetention`, `OutboxRetention` and `CleanupInterval`.
  - `DeleteConversationAsync`: returns false while a task of the conversation is open.
  - `MarkPublishedAsync` also takes the publish time.
- **`EfDurableStorage`:** it serializes this process's writes and runs each commit in one transaction, saving operation by operation. Writers in other processes are caught by the concurrency tokens (`next_seq`, `row_version`, `version`) and the unique indexes; the commit then retries up to 5 times. JSON columns are `jsonb` on PostgreSQL and `TEXT` on SQLite.
- **Crash simulation (DH-10):** a `DurableCrashException` from a fault hook marks the harness crashed: it cancels its workers and writes nothing more. A storage exception during a commit stops the harness and is reported by `/health/ready` (`DurableHarnessReadyCheck`).
- **Diagnostics:**
  - `GET /api/diagnostics/tasks` (cursor page of non-terminal tasks, oldest first; task state is not returned).
  - `POST /api/diagnostics/tasks/{id}/cancel` (optional `{ reason }`; `202`, or `404 task_not_found`, `409 task_finished`).
  - The UI is `Settings → Diagnostics`.
- **Late-bound events and projections:** `CommitBuilder.Emit(topic, type, Func<EntrySeqs, object>)` and `Project(Func<EntrySeqs, object>)` build their data when the commit is applied. Through `EntrySeqs`, the data can contain the sequence numbers of entries appended earlier in the same commit (e.g. `entry.appended` with `seq`, `RunStepStarted.AssistantEntrySeq`). Both storages support it.
- **Ephemeral deltas:** `HubEphemeralSink` sends `entry.delta` to `thread:<conversationId>` with `threadId` and `seq` added to the delta.

## 10. Tests

- **Conformance suite** runs against in-memory, SQLite (temp file) and PostgreSQL (Testcontainers).
- **Crash tests** (DH-10) run against SQLite to prove durability on disk.
- **Property-style test**: random interleavings of submissions, signals and cancellations; invariants: every submission processed once, no task both completed and cancelled, entry seq gapless.

## 11. Open questions / later

- Multi-node scheduling with PostgreSQL (`FOR UPDATE SKIP LOCKED` claims) — the lease design already allows it.
- Exporting a conversation as JSONL (pi-durable has a JSONL storage) for debugging and backups.
