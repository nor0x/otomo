namespace Otomo.App.Shared.Platform;

/// <summary>The number on the app's icon: pending input requests (spec 21 §6.4, <c>NativeBridge.setBadgeCount</c>).</summary>
public interface IAppBadge
{
    /// <summary>Shows <paramref name="count"/> (0 or more) on the app's icon; 0 removes the badge.</summary>
    Task SetCountAsync(int count, CancellationToken ct);
}
