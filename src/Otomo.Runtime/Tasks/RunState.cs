using Otomo.Core;

namespace Otomo.Runtime.Tasks;

/// <summary>Durable state of a <see cref="RunTaskDefinition"/> (spec 06 §4). The run's ID is also its task's ID.</summary>
public sealed class RunState
{
    public Guid RunId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid AgentId { get; set; }
    public Guid AgentVersionId { get; set; }
    public int StepIndex { get; set; }
    public Guid? CurrentStepId { get; set; }

    /// <summary>The assistant entry being streamed in this step.</summary>
    public long? StreamingEntrySeq { get; set; }

    /// <summary>
    /// The thread's newest entry when the run first loaded its context (spec 23 §6.6): user messages for guests and guest
    /// answers appended after it are not this run's to see.
    /// </summary>
    public long? StartSeq { get; set; }

    /// <summary>Tool tasks of the current step that have not been started yet, in the model's order.</summary>
    public List<Guid> PendingToolTaskIds { get; set; } = [];

    /// <summary>Index into <c>[primary, ...fallbacks]</c>.</summary>
    public int ModelAttempt { get; set; }

    public int OutputValidationAttempts { get; set; }

    /// <summary>Feedback loops for invalid <c>openui</c> blocks in the final answer so far (spec 27 §6.5).</summary>
    public int UiRepairAttempts { get; set; }

    /// <summary>Time spent in the run's phases and its tools; sleeping and waiting are excluded.</summary>
    public TimeSpan ActiveDuration { get; set; }

    public long CostMicroUsd { get; set; }

    // ---- beyond spec 06 §4 (see §9.1) ----

    public Guid SubmissionId { get; set; }
    public RunOrigin Origin { get; set; }
    public Guid? ParentRunId { get; set; }

    /// <summary>The user whose message started the run; null for jobs and other system origins.</summary>
    public Guid? UserId { get; set; }

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }

    /// <summary>The tool calls of the current step, in the model's order.</summary>
    public List<StepToolCall> StepToolCalls { get; set; } = [];

    /// <summary>The <c>compact</c> phase ran for the current step (context-too-long compacts once per step).</summary>
    public bool CompactedInStep { get; set; }

    /// <summary>The model rejected the context as too long: <c>compact</c> must cut something.</summary>
    public bool ForceCompact { get; set; }

    /// <summary>Entries above this sequence number may belong to this run's steps; scans for abandoned streaming entries start here.</summary>
    public long ScanFromSeq { get; set; }

    /// <summary>How the run ends; set before <c>finish</c>. Null means completed.</summary>
    public RunOutcome? Outcome { get; set; }

    /// <summary>The run was ended by <c>finish</c>; <c>OnAbortAsync</c> has nothing left to do.</summary>
    public bool Finalized { get; set; }

    /// <summary>When the <c>start</c> phase ran (spec 18: run duration).</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>The job run this run belongs to (spec 16).</summary>
    public Guid? JobRunId { get; set; }

    /// <summary>A job's output type override; the run uses it instead of the agent's (spec 16 §6.4, D26).</summary>
    public Guid? OutputTypeId { get; set; }

    /// <summary>W3C trace ID of the run's root activity <c>otomo.run</c> (spec 18 §3); also <c>Run.TraceId</c>.</summary>
    public string? TraceId { get; set; }

    /// <summary>Span ID of the root activity; the parent of the run's step and tool spans.</summary>
    public string? SpanId { get; set; }
}

/// <summary>A tool call of the current step; <c>Parallel</c> calls (read-only, safe to rerun) start together with their neighbours (spec 06 §6.1).</summary>
public sealed record StepToolCall(Guid ToolCallId, Guid TaskId, string ProviderCallId, string Name, string ArgumentsJson, bool Parallel, bool Started);

public sealed record RunOutcome(RunStatus Status, string? ErrorCode = null, string? ErrorMessage = null);

/// <summary>What a finished tool task reports to its run.</summary>
public sealed record ToolTaskResult(ToolResultStatus Status, long ActiveMs);

/// <summary>Error codes of runs (spec 06 §6).</summary>
public static class RunErrors
{
    public const string NoModel = "no_model";
    public const string ContextTooLong = "context_too_long";
    public const string ProviderUnavailable = "provider_unavailable";
    public const string ProviderAuthFailed = "provider_auth_failed";
    public const string ProviderQuotaExceeded = "provider_quota_exceeded";
    public const string ModelError = "model_error";
    public const string StepLimit = "step_limit";
    public const string DurationLimit = "duration_limit";
    public const string CostLimit = "cost_limit";
    public const string AgentNotFound = "agent_not_found";
    public const string Interrupted = "interrupted";
}
