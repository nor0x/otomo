using System.Collections.Concurrent;

namespace Otomo.Server.Notifications;

/// <summary>
/// Which thread each realtime connection is viewing (hub method <c>SetPresence</c>, spec 15 §5.2). A notification about
/// a thread the user is looking at is not sent to external channels.
/// </summary>
public sealed class PresenceTracker
{
    private readonly ConcurrentDictionary<string, (Guid UserId, Guid? ThreadId)> _connections = new(StringComparer.Ordinal);

    public void Set(string connectionId, Guid userId, Guid? threadId) => _connections[connectionId] = (userId, threadId);

    public void Remove(string connectionId) => _connections.TryRemove(connectionId, out _);

    public bool IsViewing(Guid userId, Guid threadId) => _connections.Values.Any(c => c.UserId == userId && c.ThreadId == threadId);

    /// <summary>The thread of a route such as <c>/agents/{id}/threads/{id}</c>.</summary>
    public static Guid? ThreadOf(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.IndexOf(parts, "threads");
        return index >= 0 && index + 1 < parts.Length && Guid.TryParse(parts[index + 1], out var id) ? id : null;
    }
}
