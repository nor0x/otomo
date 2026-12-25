namespace Otomo.Core.Entities;

// Agent memory (spec 31 §4, D88).

/// <summary>
/// Table <c>memory_items</c>: one short statement an agent remembers. Unique (AgentId, IdempotencyKey) where the key is set.
/// </summary>
public class MemoryItem : WorkspaceEntity, IConcurrencyStamped
{
    public const int MaxTextLength = 300;
    public const int MaxProvenance = 20;

    public Guid AgentId { get; set; }

    /// <summary>The user a <see cref="MemoryScope.User"/> item belongs to; null for <see cref="MemoryScope.Agent"/> items.</summary>
    public Guid? UserId { get; set; }
    public MemoryScope Scope { get; set; }
    public MemoryType Type { get; set; }

    /// <summary>At most <see cref="MaxTextLength"/> characters, one statement, no secrets (spec 31 §6.2).</summary>
    public string Text { get; set; } = "";
    public MemoryStatus Status { get; set; }
    public MemorySource Source { get; set; }
    public MemoryTrust Trust { get; set; }

    /// <summary>Always in the memory block, within its budget.</summary>
    public bool Pinned { get; set; }

    /// <summary>Where the item came from, newest last, at most <see cref="MaxProvenance"/> entries.</summary>
    public List<MemoryProvenance> Provenance { get; set; } = [];

    /// <summary>The tool call or task step that wrote the item, so a rerun writes nothing twice.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>The last time the item was in a memory block or a recall result.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
    public int UseCount { get; set; }

    /// <summary>Vector of <see cref="Text"/> made with <see cref="EmbeddingModel"/>; null without an embedding model.</summary>
    public float[]? Embedding { get; set; }

    /// <summary><c>connectionId/modelId</c> of the model that made <see cref="Embedding"/>.</summary>
    public string? EmbeddingModel { get; set; }

    /// <summary>Why reflection marked the item <see cref="MemoryStatus.Stale"/>.</summary>
    public string? StaleReason { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>A thread (and optionally an entry and a run) a memory item came from.</summary>
public sealed record MemoryProvenance(Guid ThreadId, long? EntrySeq, Guid? RunId, DateTimeOffset At);

/// <summary>Table <c>memory_reflections</c>: one reflection pass of an agent. Unique (AgentId, OccurrenceKey).</summary>
public class MemoryReflection : WorkspaceEntity
{
    public Guid AgentId { get; set; }

    /// <summary><c>yyyy-MM-dd</c> in the workspace time zone, or <c>manual-&lt;guid&gt;</c> for "Reflect now".</summary>
    public string OccurrenceKey { get; set; } = "";
    public MemoryReflectionStatus Status { get; set; }

    /// <summary>Thread entries up to this time were read.</summary>
    public DateTimeOffset Watermark { get; set; }
    public MemoryReflectionReport? Report { get; set; }
    public string? ErrorCode { get; set; }
}

/// <summary>What a reflection changed (spec 31 §6.6 step 5).</summary>
public sealed record MemoryReflectionReport
{
    public MemoryReportChange[] Added { get; init; } = [];
    public MemoryReportChange[] Updated { get; init; } = [];
    public MemoryReportChange[] Merged { get; init; } = [];
    public MemoryReportChange[] Staled { get; init; } = [];
    public MemoryReportChange[] Forgotten { get; init; } = [];
}

/// <summary>One change in a <see cref="MemoryReflectionReport"/>: the item, its text after the change, and its source threads.</summary>
public sealed record MemoryReportChange(Guid ItemId, string Text, Guid[] ThreadIds);
