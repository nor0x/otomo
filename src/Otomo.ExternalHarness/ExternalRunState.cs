using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Runtime.Tasks;

namespace Otomo.ExternalHarness;

/// <summary>
/// Durable state of an <see cref="ExternalCliRunTaskDefinition"/> (spec 08 §4). The run's ID is also its task's ID.
/// <see cref="OutputOffset"/> and everything mapped from the output before it are committed together.
/// </summary>
public sealed class ExternalRunState
{
    public Guid RunId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid AgentId { get; set; }
    public Guid AgentVersionId { get; set; }
    public Guid SubmissionId { get; set; }
    public RunOrigin Origin { get; set; }
    public Guid? UserId { get; set; }
    public Guid? ParentRunId { get; set; }
    public Guid? JobRunId { get; set; }

    public ExternalCliKind Cli { get; set; }

    /// <summary>The CLI account the run resolved to in <c>start</c> (spec 28 §6.11); null without one.</summary>
    public Guid? AccountId { get; set; }

    /// <summary>The account's auth (spec 28 §6.9): a subscription's usage is value, not cost.</summary>
    public CliAccountAuth? AccountAuth { get; set; }

    /// <summary>The agent runs with its own API key (spec 08 <c>Auth = ApiKey</c>).</summary>
    public bool ApiKeyAuth { get; set; }

    /// <summary>The CLI reported a cost (Claude Code's <c>total_cost_usd</c>); without one the catalog prices the tokens.</summary>
    public bool CostReported { get; set; }

    /// <summary>The value at API prices of a subscription account's usage (spec 28 §6.9); its cost is zero.</summary>
    public long ValueMicroUsd { get; set; }

    /// <summary>Cost and value were settled at the end of the step (once).</summary>
    public bool Priced { get; set; }

    /// <summary>When the window the CLI reported as reached resets (spec 28 §6.8).</summary>
    public DateTimeOffset? LimitResetsAt { get; set; }

    /// <summary>The CLI ended the turn because a plan limit was reached.</summary>
    public bool LimitHit { get; set; }

    /// <summary>The CLI rejected its credential (spec 28 §6.11 step 5).</summary>
    public bool AuthRejected { get; set; }

    /// <summary>The account was set to <c>Expired</c> for <see cref="AuthRejected"/> (once).</summary>
    public bool ExpiredReported { get; set; }

    /// <summary>The limits the CLI left outside its output were read in <c>finish</c> (spec 28 §6.7), once.</summary>
    public bool LimitsRead { get; set; }

    /// <summary>The <c>launch</c> phase is about to start the process: a rerun looks for it by name before starting one.</summary>
    public bool LaunchIntent { get; set; }

    /// <summary>The sandboxd process of this turn; set once, never started twice.</summary>
    public string? ProcessId { get; set; }

    /// <summary>Bytes of stdout already mapped (complete lines only).</summary>
    public long OutputOffset { get; set; }

    /// <summary>The vendor session (resumed from the thread, or reported by the CLI).</summary>
    public string? SessionId { get; set; }

    /// <summary>The model the CLI reported (or the configured one); the step's and usage's model is <c>&lt;cli&gt;:&lt;model&gt;</c>.</summary>
    public string? Model { get; set; }

    /// <summary>The assistant entry that collects the current CLI message (at most one is open).</summary>
    public OpenExternalEntry? Open { get; set; }

    /// <summary>CLI tool call ID → otomo <c>ToolCall</c> ID.</summary>
    public Dictionary<string, Guid> ToolCalls { get; set; } = [];

    /// <summary>CLI tool call IDs whose result was mapped.</summary>
    public HashSet<string> CompletedToolCalls { get; set; } = [];

    /// <summary>The run's one step (created with its first assistant entry); external runs have no model steps of their own.</summary>
    public Guid? StepId { get; set; }

    public bool StepCompleted { get; set; }

    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CostMicroUsd { get; set; }
    public bool UsageReported { get; set; }
    public bool UsageRecorded { get; set; }

    /// <summary>The CLI reported the end of the turn.</summary>
    public bool TurnCompleted { get; set; }

    /// <summary>The last error the CLI reported, for the run's error message.</summary>
    public string? LastError { get; set; }

    /// <summary>Entries above this sequence number may belong to this run.</summary>
    public long ScanFromSeq { get; set; }

    /// <summary>How the run ends; set before <c>finish</c>. Null means completed.</summary>
    public RunOutcome? Outcome { get; set; }

    public bool Finalized { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>Time spent in the run's phases.</summary>
    public TimeSpan ActiveDuration { get; set; }

    public string? TraceId { get; set; }
    public string? SpanId { get; set; }

    /// <summary>The model ID of the run's step and usage record.</summary>
    public string ModelId => $"{ExternalCliNames.Of(Cli)}:{(string.IsNullOrWhiteSpace(Model) ? "default" : Model)}";

    public RunTotals Totals() => new(RunId, ThreadId, AgentId, AgentVersionId, Origin, StartedAt, ActiveDuration, StepId is null ? 0 : 1,
        InputTokens, OutputTokens, CachedInputTokens, CostMicroUsd);
}

/// <summary>
/// An assistant entry being filled from one CLI message. <see cref="EntryId"/> is set by the commit that appends it;
/// <see cref="Seq"/> is known after that commit (a rerun before the next commit finds the entry by its ID).
/// </summary>
public sealed class OpenExternalEntry
{
    public string MessageId { get; set; } = "";
    public Guid EntryId { get; set; }
    public long? Seq { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Text { get; set; } = "";
    public string? Reasoning { get; set; }
    public List<ToolCallRef> ToolCalls { get; set; } = [];
}

/// <summary>The names of the CLIs in model IDs, logs and <c>external.event</c> sources.</summary>
public static class ExternalCliNames
{
    public static string Of(ExternalCliKind cli) => cli == ExternalCliKind.Codex ? CodexAdapter.Source : ClaudeCodeAdapter.Source;
}
