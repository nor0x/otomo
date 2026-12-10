namespace Otomo.Core.Abstractions;

/// <summary>The workspace (and user) the current operation runs for (spec 02 §5.2).</summary>
public interface IWorkspaceContext
{
    Guid WorkspaceId { get; }

    /// <summary>Null for system work (scheduler, jobs).</summary>
    Guid? UserId { get; }
}

/// <summary>A fixed workspace context, used for system work and tests.</summary>
public sealed record FixedWorkspaceContext(Guid WorkspaceId, Guid? UserId = null) : IWorkspaceContext
{
    /// <summary>The default workspace with no user (system work).</summary>
    public static FixedWorkspaceContext System { get; } = new(WellKnownIds.DefaultWorkspace);
}
