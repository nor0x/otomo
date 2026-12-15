using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// Stands in for a head's <see cref="ILocalNotifications"/> until NA-08: it shows nothing and logs that (never the
/// title, text or route).
/// </summary>
public sealed partial class LocalNotificationsStub(ILogger<LocalNotificationsStub> logger) : ILocalNotifications
{
    public Task ShowAsync(LocalNotification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        LogNotShown(logger);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Notify is not implemented yet (NA-08); no notification shown")]
    private static partial void LogNotShown(ILogger logger);
}
