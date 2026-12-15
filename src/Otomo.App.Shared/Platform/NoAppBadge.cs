namespace Otomo.App.Shared.Platform;

/// <summary>
/// For a platform without a badge: does nothing. Linux has no standard badge API (D37), so this is its
/// implementation; MAUI Essentials has no badge API either, so iOS, macOS and Windows keep it until their own code
/// exists (spec 21 §9.1, NA-08). Android has no standard badge.
/// </summary>
public sealed class NoAppBadge : IAppBadge
{
    public Task SetCountAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Task.CompletedTask;
    }
}
