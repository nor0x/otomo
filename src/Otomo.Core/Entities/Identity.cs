using Microsoft.AspNetCore.Identity;

namespace Otomo.Core.Entities;

/// <summary>Table <c>workspaces</c>. Not a <see cref="WorkspaceEntity"/>.</summary>
public class Workspace : ICreatedAt, IConcurrencyStamped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = "My workspace";
    public string Slug { get; set; } = "default";
    public WorkspaceSettings Settings { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>users</c>: an ASP.NET Core Identity user.</summary>
public class User : IdentityUser<Guid>, ICreatedAt
{
    public User()
    {
        Id = Guid.CreateVersion7();
        SecurityStamp = Guid.NewGuid().ToString();
    }

    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

/// <summary>Table <c>workspace_members</c>, primary key (WorkspaceId, UserId).</summary>
public class WorkspaceMember : ICreatedAt
{
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public WorkspaceRole Role { get; set; } = WorkspaceRole.Owner;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Table <c>devices</c>: a paired client that authenticates with a device token.</summary>
public class Device : WorkspaceEntity
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = "";
    public DevicePlatform Platform { get; set; }

    /// <summary>SHA-256 (hex) of the device token; the token itself is shown once.</summary>
    public string TokenHash { get; set; } = "";
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>Table <c>user_preferences</c>; unique (WorkspaceId, UserId, Key).</summary>
public class UserPreference : WorkspaceEntity, IConcurrencyStamped
{
    public Guid UserId { get; set; }
    public string Key { get; set; } = "";
    public System.Text.Json.JsonElement Value { get; set; }
    public int ConcurrencyStamp { get; set; }
}
