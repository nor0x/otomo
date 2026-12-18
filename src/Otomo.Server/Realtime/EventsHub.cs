using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence;
using Otomo.Server.Auth;

namespace Otomo.Server.Realtime;

/// <summary>Realtime envelope pushed with the client method <c>event</c> (spec 03 §5.7).</summary>
public sealed record OtomoEvent(Guid Id, string Type, DateTimeOffset Ts, string Topic, object Data);

public sealed record SubscribeResult(string[] Accepted, string[] Rejected);

/// <summary>
/// <c>/hubs/events</c>. Every connection joins its workspace topic; other topics need <see cref="Subscribe"/>,
/// which checks that the resource belongs to the caller's workspace.
/// </summary>
[Authorize]
public sealed class EventsHub(TopicAuthorizer authorizer, Otomo.Server.Notifications.PresenceTracker presence) : Hub
{
    public const string Path = "/hubs/events";
    public const string ClientMethod = "event";

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, Topics.GroupFor(Topics.Workspace, WellKnownIds.DefaultWorkspace));
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        presence.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>The thread this connection shows (null: none); notifications about it skip external channels (spec 15 §5.2).</summary>
    public void SetPresence(Guid? threadId)
    {
        if (Context.User?.GetUserId() is { } userId)
        {
            presence.Set(Context.ConnectionId, userId, threadId);
        }
    }

    public async Task<SubscribeResult> Subscribe(string[] topics)
    {
        ArgumentNullException.ThrowIfNull(topics);
        var accepted = new List<string>();
        var rejected = new List<string>();
        foreach (var topic in topics.Distinct(StringComparer.Ordinal).Take(100))
        {
            if (topic == Topics.Workspace || await authorizer.CanSubscribeAsync(topic, Context.ConnectionAborted))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, Topics.GroupFor(topic, WellKnownIds.DefaultWorkspace));
                accepted.Add(topic);
            }
            else
            {
                rejected.Add(topic);
            }
        }
        return new SubscribeResult([.. accepted], [.. rejected]);
    }

    public async Task Unsubscribe(string[] topics)
    {
        ArgumentNullException.ThrowIfNull(topics);
        foreach (var topic in topics.Where(t => t != Topics.Workspace))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, Topics.GroupFor(topic, WellKnownIds.DefaultWorkspace));
        }
    }
}

public static class Topics
{
    public const string Workspace = "workspace";

    public static string Thread(Guid id) => $"thread:{id}";
    public static string Run(Guid id) => $"run:{id}";
    public static string Agent(Guid id) => $"agent:{id}";
    public static string Knowledge(Guid id) => $"knowledge:{id}";

    /// <summary>
    /// SignalR group of a topic. The workspace topic is per workspace; resource topics contain globally unique IDs,
    /// and joining them is authorized at subscribe time.
    /// </summary>
    public static string GroupFor(string topic, Guid workspaceId) =>
        topic == Workspace ? $"workspace:{workspaceId}" : topic;
}

/// <summary>Checks that a topic's resource exists in the caller's workspace (query filters do the scoping).</summary>
public sealed class TopicAuthorizer(OtomoDbContext db)
{
    public async Task<bool> CanSubscribeAsync(string topic, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(topic);
        var separator = topic.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0 || !Guid.TryParse(topic.AsSpan(separator + 1), out var id))
        {
            return false;
        }
        return topic[..separator] switch
        {
            "thread" => await db.Threads.AnyAsync(t => t.Id == id, ct),
            "run" => await db.Runs.AnyAsync(r => r.Id == id, ct),
            "agent" => await db.Agents.AnyAsync(a => a.Id == id, ct),
            "knowledge" => await db.KnowledgeBases.AnyAsync(k => k.Id == id, ct),
            _ => false,
        };
    }
}

/// <summary>Ephemeral events straight to SignalR (spec 03 §5.7). Durable events come from the outbox (spec 07).</summary>
public sealed class HubEventPublisher(IHubContext<EventsHub> hub, TimeProvider time, IWorkspaceContext workspace) : IEventPublisher
{
    public async ValueTask PublishAsync(string topic, string type, object data, CancellationToken ct)
    {
        var envelope = new OtomoEvent(Guid.CreateVersion7(), type, time.GetUtcNow(), topic, data);
        await hub.Clients.Group(Topics.GroupFor(topic, workspace.WorkspaceId)).SendAsync(EventsHub.ClientMethod, envelope, ct);
    }
}
