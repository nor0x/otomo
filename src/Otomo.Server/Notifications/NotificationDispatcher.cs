using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Persistence;

namespace Otomo.Server.Notifications;

/// <summary>
/// Sends new notifications to external channels (spec 15 §6.5). Woken after each durable commit and every few seconds; a
/// notification is claimed (<c>DispatchedAt</c>) before it is sent, so a crash never sends it twice. Skips kinds the user
/// turned off and threads the user is viewing.
/// </summary>
internal sealed class NotificationDispatcher(
    IServiceScopeFactory scopes,
    PresenceTracker presence,
    IOptions<NotificationOptions> options,
    TimeProvider time,
    ILogger<NotificationDispatcher> log) : BackgroundService, IOutboxListener
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void OnOutboxWritten() => Wake();

    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(10), stoppingToken);
                await DispatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning(ex, "Notification dispatch failed");
            }
        }
    }

    /// <summary>Handles every notification that is waiting; returns how many were looked at.</summary>
    public async Task<int> DispatchAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        var now = time.GetUtcNow();
        var waiting = await db.Notifications.Where(n => n.DispatchedAt == null).OrderBy(n => n.CreatedAt).Take(100).ToListAsync(ct);
        if (waiting.Count == 0)
        {
            return 0;
        }
        // Decide first (presence, the user's settings, age), then claim, then send: what is claimed was decided.
        var settings = scope.ServiceProvider.GetRequiredService<NotificationSettingsStore>();
        var sender = scope.ServiceProvider.GetRequiredService<NotificationSender>();
        var maxAge = TimeSpan.FromMinutes(options.Value.MaxAgeMinutes);
        var send = new List<(Notification Row, StoredNotificationSettings Settings)>();
        foreach (var n in waiting)
        {
            n.DispatchedAt = now;
            if (now - n.CreatedAt > maxAge || (PresenceTracker.ThreadOf(n.Route) is { } thread && presence.IsViewing(n.UserId, thread)))
            {
                continue;
            }
            var (preferences, _) = await settings.LoadAsync(n.UserId, ct);
            if (preferences.Sends(n.Kind))
            {
                send.Add((n, preferences));
            }
        }
        await db.SaveChangesAsync(ct);

        foreach (var (n, preferences) in send)
        {
            var results = await sender.SendAsync(n.UserId, preferences, sender.Outgoing(n), ct);
            foreach (var failed in results.Where(r => !r.Ok))
            {
                log.LogInformation("Notification {NotificationId} not delivered to {Channel}: {Error}", n.Id, failed.Channel, failed.Error);
            }
        }
        return waiting.Count;
    }
}
