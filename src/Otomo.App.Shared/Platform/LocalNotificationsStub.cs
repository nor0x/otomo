using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// The default <see cref="ILocalNotifications"/> for heads without their own: it shows nothing and logs that (never the
/// title, text or route). MAUI Essentials has no local notifications, so Android, iOS, Windows and macOS keep it until
/// their own code exists (spec 21 §9.1, NA-08); Linux registers <c>Gio.Notification</c>.
/// </summary>
public sealed partial class LocalNotificationsStub(ILogger<LocalNotificationsStub> logger) : ILocalNotifications
{
    public Task ShowAsync(LocalNotification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        LogNotShown(logger);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Local notifications are not implemented on this platform yet; no notification shown")]
    private static partial void LogNotShown(ILogger logger);
}
