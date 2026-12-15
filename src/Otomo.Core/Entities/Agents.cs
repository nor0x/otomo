using Otomo.Core.Agents;

namespace Otomo.Core.Entities;

/// <summary>Table <c>agents</c>.</summary>
public class Agent : WorkspaceEntity, IConcurrencyStamped, IArchivable
{
    public string Name { get; set; } = "";

    /// <summary>Unique per workspace; used in <c>@mentions</c> and URLs.</summary>
    public string Slug { get; set; } = "";
    public string Description { get; set; } = "";
    public AgentAppearance Appearance { get; set; } = new();
    public HarnessKind HarnessKind { get; set; }
    public Guid CurrentVersionId { get; set; }
    public Guid? SandboxId { get; set; }
    public bool Enabled { get; set; } = true;
    public string? SourceTemplateKey { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }

    /// <summary>When a user acknowledged the terms-of-service notice of an external CLI agent (spec 08 §8); null = not yet.</summary>
    public DateTimeOffset? ExternalCliTermsAcknowledgedAt { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>agent_versions</c>. Immutable once written.</summary>
public class AgentVersion : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid AgentId { get; set; }
    public int Number { get; set; }
    public AgentConfig Config { get; set; } = new();
    public string? ChangeNote { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
}

/// <summary>Table <c>agent_runtime_states</c>, primary key AgentId. Written by commit projections.</summary>
public class AgentRuntimeState
{
    public Guid AgentId { get; set; }
    public AgentStatus Status { get; set; } = AgentStatus.Idle;
    public int ActiveRunCount { get; set; }
    public int PendingInputCount { get; set; }
    public string? CurrentActivity { get; set; }
    public DateTimeOffset? LastActivityAt { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastErrorMessage { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
