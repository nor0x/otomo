namespace Otomo.Core.Entities;

/// <summary>Table <c>slash_commands</c>; Name is unique per workspace and matches <c>[a-z0-9-]+</c>.</summary>
public class SlashCommand : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string PromptTemplate { get; set; } = "";

    /// <summary>Null means all agents.</summary>
    public Guid? AgentId { get; set; }
    public bool Enabled { get; set; } = true;
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>notifications</c>.</summary>
public class Notification : WorkspaceEntity
{
    public Guid UserId { get; set; }
    public NotificationKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>SPA route, e.g. <c>/agents/{id}/threads/{id}</c>.</summary>
    public string Route { get; set; } = "";
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>When the external channels (Web Push, webhooks) handled it; null while it waits (spec 15 §6.5).</summary>
    public DateTimeOffset? DispatchedAt { get; set; }
}

/// <summary>Table <c>push_subscriptions</c>.</summary>
public class PushSubscription : WorkspaceEntity
{
    public Guid UserId { get; set; }
    public Guid? DeviceId { get; set; }
    public PushSubscriptionKind Kind { get; set; }
    public string Endpoint { get; set; } = "";
    public string? P256dh { get; set; }
    public string? Auth { get; set; }
    public string? NativeToken { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}
