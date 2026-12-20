using System.Text.Json;

namespace Otomo.Core.Entities;

/// <summary>Table <c>usage_records</c>: tokens and cost of one model call.</summary>
public class UsageRecord : WorkspaceEntity
{
    public Guid? AgentId { get; set; }
    public Guid? RunId { get; set; }
    public Guid? StepId { get; set; }
    public Guid ConnectionId { get; set; }
    public string ModelId { get; set; } = "";
    public ModelPurpose Purpose { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public long CostMicroUsd { get; set; }

    /// <summary>The CLI account an external run used (spec 28 §6.9); <see cref="ConnectionId"/> is empty then.</summary>
    public Guid? CliAccountId { get; set; }

    /// <summary>Value at API prices of subscription usage; never counted as spend (spec 28 §6.9).</summary>
    public long ValueMicroUsd { get; set; }
}

/// <summary>Table <c>log_events</c>, long identity key; written in batches by the log sink (spec 18).</summary>
public class LogEvent
{
    public long Id { get; set; }
    public Guid? WorkspaceId { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public LogLevelName Level { get; set; }
    public string Category { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Exception { get; set; }
    public Guid? AgentId { get; set; }
    public Guid? RunId { get; set; }
    public Guid? SandboxId { get; set; }
    public string? TraceId { get; set; }
    public JsonElement? Properties { get; set; }
}
