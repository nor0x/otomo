using System.Text.Json;
using Otomo.Core;

namespace Otomo.Runtime.Projections;

// Domain changes the runtime commits with its durable state (spec 07 §5.6). The server's projection handler applies them
// to threads, runs, run_steps, tool_calls, agent_runtime_states and notifications in the same transaction (spec 06 RT-02).

/// <summary>A new thread; its durable conversation is created in the same commit.</summary>
public sealed record ThreadCreated(Guid ThreadId, Guid AgentId, string Title, ThreadOrigin Origin, Guid? CreatedByUserId, Guid? ParentThreadId = null, Guid? JobId = null);

/// <summary>Changes the given fields; null leaves a field as it is.</summary>
public sealed record ThreadChanged(Guid ThreadId, string? Title = null, bool? Pinned = null, bool? Archived = null, DateTimeOffset? At = null);

/// <summary>An entry was appended to the thread (sets <c>LastEntryAt</c>).</summary>
public sealed record ThreadActivity(Guid ThreadId, DateTimeOffset At);

/// <summary>
/// A guest joined a host thread (spec 23 §4.2): inserts its <c>thread_guests</c> row unless one exists (the row is read back,
/// so a racing mention task uses the first guest thread).
/// </summary>
public sealed record ThreadGuestAdded(Guid ThreadId, Guid AgentId, Guid GuestThreadId, DateTimeOffset At);

/// <summary>A guest turn ended: its time, one more turn, and the host thread's last seq the guest has seen.</summary>
public sealed record GuestTurnEnded(Guid ThreadId, Guid AgentId, DateTimeOffset At, long LastContextSeq);

public sealed record RunCreated(Guid RunId, Guid AgentId, Guid AgentVersionId, Guid ThreadId, Guid SubmissionId, RunOrigin Origin, Guid? ParentRunId, Guid? JobRunId = null);

/// <summary>The run task's <c>start</c> phase ran: status <c>Running</c>, one more active run for the agent.</summary>
public sealed record RunStarted(Guid RunId, Guid AgentVersionId, DateTimeOffset At, string? TraceId = null);

/// <summary>A non-terminal status change (<c>Running</c> ↔ <c>WaitingForInput</c>).</summary>
public sealed record RunStatusChanged(Guid RunId, RunStatus Status);

/// <summary>A terminal status with the run's totals; one active run less if it had started.</summary>
public sealed record RunFinished(
    Guid RunId,
    RunStatus Status,
    DateTimeOffset At,
    string? ErrorCode,
    string? ErrorMessage,
    int StepCount,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd);

public sealed record RunStepStarted(Guid StepId, Guid RunId, int Index, ModelRef Model, DateTimeOffset At, long AssistantEntrySeq);

public sealed record RunStepCompleted(
    Guid StepId,
    DateTimeOffset At,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd,
    string? FinishReason);

public sealed record ToolCallCreated(
    Guid ToolCallId,
    string ProviderCallId,
    Guid RunId,
    Guid StepId,
    string ToolName,
    ToolSource Source,
    JsonElement Arguments,
    Guid TaskId);

public sealed record ToolCallChanged(Guid ToolCallId, ToolCallStatus Status, DateTimeOffset At, string? ResultPreview = null, long? ResultEntrySeq = null);

/// <summary>A notification for the workspace owner (spec 15 §6.5; the projection creates the row).</summary>
public sealed record NotificationRequested(Guid NotificationId, NotificationKind Kind, string Title, string Body, string Route);

/// <summary>A generated title; applied only while the thread has no title (the user's own title wins).</summary>
public sealed record ThreadTitleGenerated(Guid ThreadId, string Title);

/// <summary>A new pending input request (spec 15): one more pending input for the agent; an approval also marks its tool call.</summary>
public sealed record InputRequestCreated(
    Guid InputRequestId,
    Guid AgentId,
    Guid ThreadId,
    Guid RunId,
    Guid? ToolCallId,
    InputRequestKind Kind,
    JsonElement Payload,
    DateTimeOffset? ExpiresAt,
    Guid? DurableTaskId);

/// <summary>A pending request was answered, expired or cancelled; applied only while it is still pending.</summary>
public sealed record InputRequestResolved(Guid InputRequestId, InputRequestStatus Status, JsonElement? Response, Guid? AnsweredByUserId, DateTimeOffset At);

/// <summary>An external CLI reported its session ID (spec 08 §3): <c>AgentThread.ExternalSessionId</c>, used to resume it.</summary>
public sealed record ExternalSessionSaved(Guid ThreadId, string SessionId);

/// <summary>
/// Plan-limit windows an external run saw (spec 28 §6.7): merged into the account's snapshot window by window, a window
/// only by a newer report, so a rerun of a phase changes nothing.
/// </summary>
public sealed record CliLimitsObserved(Guid AccountId, IReadOnlyList<Otomo.Core.Entities.LimitWindow> Windows);

/// <summary>A run's CLI rejected the account's credential (spec 28 §6.11 step 5): the account becomes <c>Expired</c>.</summary>
public sealed record CliAccountExpired(Guid AccountId, DateTimeOffset At);

/// <summary>
/// An external CLI run's usage (spec 08 §6.2 <c>finish</c>): a <c>UsageRecord</c> with <c>Purpose = Chat</c>, no connection
/// (<c>Guid.Empty</c>) and <c>ModelId = "&lt;cli&gt;:&lt;model&gt;"</c>; the cost is what the CLI reported, or zero.
/// </summary>
public sealed record ExternalUsageRecorded(
    Guid RunId,
    Guid AgentId,
    Guid? StepId,
    string ModelId,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd,
    Guid? CliAccountId = null,
    long ValueMicroUsd = 0);
