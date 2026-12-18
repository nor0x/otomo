using Otomo.Core;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tasks;

namespace Otomo.Runtime.Notifications;

/// <summary>Creates an in-app notification in a commit: the projection and the <c>notification.created</c> event.</summary>
public static class NotificationCommits
{
    public static Guid Request(CommitBuilder tx, NotificationKind kind, string title, string body, Guid agentId, Guid threadId, DateTimeOffset now) =>
        Request(tx, kind, title, body, $"/agents/{agentId}/threads/{threadId}", now);

    public static Guid Request(CommitBuilder tx, NotificationKind kind, string title, string body, string route, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var notification = new NotificationRequested(Guid.CreateVersion7(now), kind, title, body, route);
        tx.Project(notification);
        tx.Emit(RuntimeTopics.Workspace, RuntimeEvents.NotificationCreated, new NotificationEventData(
            notification.NotificationId, notification.Kind, notification.Title, notification.Body, notification.Route, now, null));
        return notification.NotificationId;
    }
}
