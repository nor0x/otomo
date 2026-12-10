namespace Otomo.Core;

/// <summary>Has a creation timestamp that the save interceptor stamps on insert.</summary>
public interface ICreatedAt
{
    DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Edited by users; the stamp is a concurrency token exposed as an ETag (spec 03 §5.2).</summary>
public interface IConcurrencyStamped
{
    int ConcurrencyStamp { get; set; }
}

/// <summary>Hidden from lists when archived; hard delete exists only for archived rows (spec 02 §4.1).</summary>
public interface IArchivable
{
    DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>
/// Base class of every workspace-owned entity. <see cref="WorkspaceId"/>, the timestamps and
/// <see cref="CreatedByUserId"/> are stamped by the save interceptor; application code never sets them.
/// </summary>
public abstract class WorkspaceEntity : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid WorkspaceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Null when created by the system or an agent.</summary>
    public Guid? CreatedByUserId { get; set; }
}
