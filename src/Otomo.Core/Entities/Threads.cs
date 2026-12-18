using System.Text.Json;

namespace Otomo.Core.Entities;

/// <summary>Table <c>threads</c>. Its durable conversation has the same ID.</summary>
public class AgentThread : WorkspaceEntity, IArchivable
{
    public Guid AgentId { get; set; }
    public string Title { get; set; } = "";
    public ThreadOrigin Origin { get; set; }
    public Guid? ParentThreadId { get; set; }
    public Guid? JobId { get; set; }
    public bool Pinned { get; set; }
    public DateTimeOffset? LastEntryAt { get; set; }

    /// <summary>Vendor CLI session ID for external-CLI agents (spec 08).</summary>
    public string? ExternalSessionId { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>
/// Table <c>thread_guests</c> (spec 23 §4.2): an agent mentioned in a host thread, with its guest thread for that host
/// thread. Keyed by <c>(ThreadId, AgentId)</c>; the inherited <see cref="WorkspaceEntity.Id"/> is not mapped.
/// </summary>
public class ThreadGuest : WorkspaceEntity
{
    /// <summary>The host thread.</summary>
    public Guid ThreadId { get; set; }

    /// <summary>The guest agent.</summary>
    public Guid AgentId { get; set; }

    /// <summary>The guest's thread for this host thread (<see cref="ThreadOrigin.Mention"/>).</summary>
    public Guid GuestThreadId { get; set; }
    public DateTimeOffset FirstMentionedAt { get; set; }

    /// <summary>When the guest's latest turn ended.</summary>
    public DateTimeOffset? LastTurnAt { get; set; }

    /// <summary>The host thread's last entry seq the guest has seen; the next turn's context starts after it.</summary>
    public long LastContextSeq { get; set; }
    public int TurnCount { get; set; }
}

/// <summary>Table <c>runs</c>.</summary>
public class Run : WorkspaceEntity
{
    public Guid AgentId { get; set; }
    public Guid AgentVersionId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid SubmissionId { get; set; }
    public RunOrigin Origin { get; set; }
    public Guid? ParentRunId { get; set; }
    public Guid? JobRunId { get; set; }
    public RunStatus Status { get; set; } = RunStatus.Queued;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int StepCount { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CostMicroUsd { get; set; }
    public Guid DurableTaskId { get; set; }

    /// <summary>OpenTelemetry trace ID of the run's root activity (spec 18).</summary>
    public string? TraceId { get; set; }
}

/// <summary>Table <c>run_steps</c>: one model call within a run.</summary>
public class RunStep : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RunId { get; set; }
    public int Index { get; set; }
    public Guid ConnectionId { get; set; }
    public string ModelId { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CostMicroUsd { get; set; }
    public string? FinishReason { get; set; }
    public long? AssistantEntrySeq { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Table <c>tool_calls</c>. A child of its run.</summary>
public class ToolCall : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>The model's tool-call ID.</summary>
    public string ProviderCallId { get; set; } = "";
    public Guid RunId { get; set; }
    public Guid StepId { get; set; }

    /// <summary>As exposed to the model, e.g. <c>shell</c> or <c>mcp__github__create_issue</c>.</summary>
    public string ToolName { get; set; } = "";
    public ToolSource Source { get; set; }
    public JsonElement ArgumentsJson { get; set; }
    public ToolCallStatus Status { get; set; } = ToolCallStatus.Pending;
    public Guid? ApprovalRequestId { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ResultPreview { get; set; }
    public long? ResultEntrySeq { get; set; }
    public Guid DurableTaskId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Table <c>input_requests</c>: a question or approval waiting for the user.</summary>
public class InputRequest : WorkspaceEntity
{
    public Guid AgentId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RunId { get; set; }
    public Guid? ToolCallId { get; set; }
    public InputRequestKind Kind { get; set; }
    public InputRequestStatus Status { get; set; } = InputRequestStatus.Pending;

    /// <summary>Question or approval payload; shape defined by spec 15 §4.</summary>
    public JsonElement Payload { get; set; }
    public JsonElement? Response { get; set; }
    public Guid? AnsweredByUserId { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>
    /// The durable task that sleeps on the answer (signal <c>input.answer</c>, spec 15 §5); null when the asker waits in
    /// process (MCP elicitation, <c>otomo ask</c>), which a server restart ends.
    /// </summary>
    public Guid? DurableTaskId { get; set; }
}
