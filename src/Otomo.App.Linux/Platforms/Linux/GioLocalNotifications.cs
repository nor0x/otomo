using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Linux;

/// <summary>
/// Local notifications on Linux (spec 21 §6.4, D37, D42): a <c>Gio.Notification</c> sent through the app's
/// <c>GApplication</c>, so GLib chooses the backend (freedesktop notifications, GNOME's, or the portal in a sandbox).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A click activates <c>app.deep-link</c> with <c>otomo://open?route=…</c>: the same path as a deep link, checked
/// again there (<see cref="LinuxDeepLinks"/>). Without a route the click only brings the window forward (<c>app.show</c>).</item>
/// <item>A notification for the same route replaces the previous one, so a thread does not fill the list.</item>
/// <item>GLib sends it without waiting for an answer: without a notification server nothing shows, and the call still
/// succeeds (the in-app notification list has it anyway).</item>
/// <item>The log says that a notification was sent, never its title, text or route.</item>
/// </list>
/// </remarks>
internal sealed partial class GioLocalNotifications(ILogger<GioLocalNotifications> logger) : ILocalNotifications
{
    public Task ShowAsync(LocalNotification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ct.ThrowIfCancellationRequested();
        return GtkThread.RunAsync(() =>
        {
            if (GtkThread.Application is not { } app)
            {
                LogNoApplication(logger);
                return;
            }
            var gio = Gio.Notification.New(notification.Title);
            if (notification.Body.Length > 0)
            {
                gio.SetBody(notification.Body);
            }
            gio.SetPriority(Gio.NotificationPriority.Normal);
            if (DeepLink.OpenLink(notification.Route) is { } link)
            {
                gio.SetDefaultActionAndTarget($"app.{LinuxDeepLinks.DeepLinkAction}", GLib.Variant.NewString(link));
            }
            else
            {
                gio.SetDefaultAction($"app.{LinuxDeepLinks.ShowAction}");
            }
            app.SendNotification(Id(notification.Route), gio);
            LogSent(logger);
        });
    }

    /// <summary>One ID per route (a newer notification replaces the older one); a new one for each notification without a route.</summary>
    internal static string Id(string? route) => route is null
        ? "otomo-" + Guid.CreateVersion7().ToString("N")
        : "otomo-route-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(route)))[..32];

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent a notification")]
    private static partial void LogSent(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No notification sent: the GTK application is not running")]
    private static partial void LogNoApplication(ILogger logger);
}
