namespace Otomo.App.Shared.Platform;

/// <summary>A local OS notification (<c>NativeBridge.notify</c>, spec 21 §6.4), checked by the bridge.</summary>
/// <param name="Title">The title: 1–200 characters, one line.</param>
/// <param name="Body">The text: up to 2,000 characters, may be empty.</param>
/// <param name="Route">The SPA route a click opens (<see cref="WebHost.SpaRoute"/>), or null.</param>
public sealed record LocalNotification(string Title, string Body, string? Route);

/// <summary>
/// Shows local notifications (spec 21 §6.4). A click opens the route through the deep-link path
/// (<see cref="WebHost.DeepLink.OpenLink"/>, <see cref="WebHost.DeepLinkRouter"/>; D42).
/// </summary>
public interface ILocalNotifications
{
    /// <summary>Shows <paramref name="notification"/>; a click sends its route to the SPA as a deep link.</summary>
    Task ShowAsync(LocalNotification notification, CancellationToken ct);
}
