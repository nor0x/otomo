namespace Otomo.App.Shared.Platform;

/// <summary>
/// For a platform without a badge: does nothing. Linux has no standard badge API (D37), so this is its
/// implementation; on the other platforms it stands in until NA-08.
/// </summary>
public sealed class NoAppBadge : IAppBadge
{
    public Task SetCountAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Task.CompletedTask;
    }
}
