using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Sandbox;

namespace Otomo.Runtime.Tools;

// Tool contracts (spec 06 §5.3). Tools are declared to the model; the runtime executes them as durable tool tasks (D3).

/// <summary>How dangerous a tool is; the approval gate decides with it (spec 15 §6.1).</summary>
public enum ToolRisk { ReadOnly, Write, External, Destructive }

/// <summary>What a rerun after a crash does with a call that had started (glossary: Replay).</summary>
public enum ToolReplay { Safe, Interrupted }

/// <summary>What a tool needs from the agent's environment; tools whose needs are not met are hidden.</summary>
[Flags]
public enum ToolNeeds
{
    None = 0,
    Sandbox = 1,
    Browser = 2,
    Knowledge = 4,
}

public interface IAgentTool
{
    ToolDescriptor Descriptor { get; }

    ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct);
}

/// <summary>
/// A tool as the model and the runtime see it. <c>Name</c> matches <c>[a-z0-9_]{1,64}</c> (MCP tools:
/// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>); <c>InputSchema</c> is a JSON Schema object; <c>ApprovalKey</c> picks the part of a
/// call that approval patterns match, e.g. the shell command (spec 15 §6.2); <c>Timeout</c> null means
/// <c>Otomo:Runtime:DefaultToolTimeoutMinutes</c>.
/// </summary>
public sealed record ToolDescriptor(
    string Name,
    string Description,
    JsonElement InputSchema,
    ToolSource Source,
    ToolRisk Risk,
    ToolReplay Replay,
    ToolNeeds Needs,
    Func<JsonElement, string?>? ApprovalKey = null,
    TimeSpan? Timeout = null)
{
    /// <summary>Shell commands are split before allow and block patterns match them (spec 15 §6.2).</summary>
    public ApprovalKeyKind KeyKind { get; init; } = ApprovalKeyKind.Value;

    /// <summary>The approval default of the tool's source, e.g. <c>McpServer.DefaultApproval</c> (spec 15 §6.1 rule 3).</summary>
    public ToolApprovalOverride DefaultApproval { get; init; } = ToolApprovalOverride.Inherit;

    /// <summary>
    /// Agents' calls always ask, in every approval mode and over allow lists and overrides, like workspace-control tools
    /// (spec 15 §6.1 rule 2; <c>exec_in_agent_sandbox</c>, spec 17 §5.2). Block lists still deny first.
    /// </summary>
    public bool AlwaysAsk { get; init; }

    /// <summary>The approval key of a call (null when the tool has none or the arguments do not give one).</summary>
    public string? KeyOf(JsonElement arguments)
    {
        if (ApprovalKey is null || arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        try
        {
            return ApprovalKey(arguments);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Read-only tools that are safe to rerun may run in parallel within a step (spec 06 §6.1).</summary>
    public bool CanRunInParallel => Risk == ToolRisk.ReadOnly && Replay == ToolReplay.Safe;
}

public sealed record ToolInvocation(
    Guid ToolCallId,
    Guid RunId,
    Guid ThreadId,
    Guid AgentId,
    AgentConfig Config,
    JsonElement Arguments,
    IToolHost Host);

/// <summary>What a tool may use while it runs.</summary>
public interface IToolHost
{
    /// <summary>Scoped to the tool task's phase.</summary>
    IServiceProvider Services { get; }

    /// <summary>The tool task: the task a sleeping tool's signals (e.g. <c>input.answer</c>) are sent to.</summary>
    Guid TaskId { get; }

    TimeProvider Time { get; }

    /// <summary>Changes committed together with the tool's result (e.g. a state doc the tool updates).</summary>
    CommitBuilder Tx { get; }

    /// <summary>
    /// The agent's sandbox session (spec 09); provisions and starts the sandbox when needed and copies the thread's
    /// attachments to <c>uploads/</c>. Throws <see cref="OtomoException"/> <c>sandbox_unavailable</c> when it cannot.
    /// </summary>
    Task<ISandboxSession> GetSandboxAsync(CancellationToken ct);

    /// <summary>Runs <paramref name="compute"/> once per tool call and key; a rerun gets the stored value (spec 07 §3).</summary>
    Task<T> MemoAsync<T>(string key, Func<CancellationToken, Task<T>> compute, CancellationToken ct);

    /// <summary>An ephemeral progress note for the UI (<c>toolCall.progress</c>); never persisted.</summary>
    void ReportProgress(string message);
}

public sealed record ToolResult(ToolResultStatus Status, IReadOnlyList<ToolContent> Content)
{
    /// <summary>Set by <see cref="Error"/>.</summary>
    public string? ErrorCode { get; init; }

    public static ToolResult Text(string text) => new(ToolResultStatus.Ok, [ToolContent.FromText(text)]);

    public static ToolResult Json(object value) =>
        new(ToolResultStatus.Ok, [ToolContent.FromJson(JsonSerializer.SerializeToElement(value, OtomoJson.Options))]);

    public static ToolResult Error(string code, string message) =>
        new(ToolResultStatus.Error, [ToolContent.FromText($"Error ({code}): {message}")]) { ErrorCode = code };
}

/// <summary>
/// A tool that waits (e.g. <c>wait</c>, <c>ask_user</c>): instead of a result it asks the tool task to sleep, and produces the
/// result when it wakes (spec 06 §6.2). <see cref="IAgentTool.ExecuteAsync"/> is not called for it.
/// </summary>
public interface ISleepingTool : IAgentTool
{
    ValueTask<ToolSleep> BeginAsync(ToolInvocation invocation, CancellationToken ct);

    ValueTask<ToolResult> ResumeAsync(ToolInvocation invocation, ToolWake wake, CancellationToken ct);
}

/// <summary>
/// A sleep request; <c>Data</c> is kept in the tool task's state and handed back to <see cref="ISleepingTool.ResumeAsync"/>.
/// <c>InputRequestId</c> names the input request the tool waits on, which is cancelled when the call is.
/// </summary>
public sealed record ToolSleep(DateTimeOffset? Until, IReadOnlyList<SignalWait> Waits, JsonElement? Data = null, Guid? InputRequestId = null)
{
    /// <summary>Set by <see cref="Finished"/>: the tool does not sleep after all (e.g. its arguments are unusable).</summary>
    public ToolResult? Result { get; init; }

    public static ToolSleep Finished(ToolResult result) => new(null, []) { Result = result };
}

/// <summary>
/// A tool that explains its calls on the approval card (<c>ApprovalPayload.Summary</c>), e.g. which agents a call involves
/// (spec 17 §6.3). Null leaves the card to the tool name and arguments.
/// </summary>
public interface IApprovalSummary
{
    ValueTask<string?> SummarizeAsync(ToolInvocation invocation, CancellationToken ct);
}

/// <summary>
/// A tool that changes one document can show it before and after the call on its approval card (D34); null when it cannot
/// tell (e.g. the arguments do not apply).
/// </summary>
public interface IApprovalPreview
{
    ValueTask<ApprovalPreview?> PreviewAsync(ToolInvocation invocation, CancellationToken ct);
}

/// <summary>
/// A workspace-control tool whose call may run without the approval workspace-control tools otherwise always need
/// (D71: an agent's home drafts). Returns the reason shown in the trace when this call is exempt, or null when it asks.
/// The block list and a per-tool "always ask" still apply.
/// </summary>
public interface IApprovalExemption
{
    ValueTask<string?> ExemptAsync(ToolInvocation invocation, CancellationToken ct);
}

/// <summary>
/// A tool that refuses some calls outright, before the approval gate, so the user is never asked to approve them (spec 32
/// §8: workspace-control tools and agent secret variables). Null lets the call go on to the gate.
/// </summary>
public interface IApprovalRefusal
{
    ValueTask<ToolResult?> RefuseAsync(ToolInvocation invocation, CancellationToken ct);
}

/// <summary>Why a sleeping tool woke: <c>Signals</c> are the signals that woke it, empty when its timer did.</summary>
public sealed record ToolWake(JsonElement? Data, IReadOnlyList<SignalRecord> Signals);

/// <summary>Contributes tools for an agent; one per area (built-in, MCP, skills, ...).</summary>
public interface IToolProvider
{
    ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct);
}

public sealed record ToolProviderContext(Guid AgentId, AgentConfig Config, IRuntimeEnvironment Environment);

public interface IToolRegistry
{
    /// <summary>Merges all <see cref="IToolProvider"/>s, filters by config, environment (sandbox available?) and overrides.</summary>
    ValueTask<ToolSet> ResolveAsync(Guid agentId, AgentConfig config, CancellationToken ct);
}
