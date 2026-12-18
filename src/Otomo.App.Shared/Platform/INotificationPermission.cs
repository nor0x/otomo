namespace Otomo.App.Shared.Platform;

/// <summary>
/// The OS permission to show notifications, where the OS asks the user for one at run time (Android 13+:
/// <c>POST_NOTIFICATIONS</c>). <see cref="NotificationPermissionGate"/> decides when to ask.
/// </summary>
public interface INotificationPermission
{
    /// <summary>Whether notifications may be shown now.</summary>
    Task<bool> IsGrantedAsync(CancellationToken ct);

    /// <summary>Shows the OS's question; true when the user allowed notifications.</summary>
    Task<bool> RequestAsync(CancellationToken ct);
}
