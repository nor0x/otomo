using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using Otomo.Core;

namespace Otomo.Server.Auth;

/// <summary>
/// Fresh authentication (D35): sensitive actions, such as downloading a backup, need the password entered again within
/// <see cref="Window"/>. <c>POST /api/auth/confirm</c> records it — in the cookie as <see cref="ConfirmedAtClaim"/>, or for
/// a device token in memory by device ID (lost on restart, which only means asking again). The embedded owner is always
/// fresh: it is the desktop app on the same machine.
/// </summary>
public sealed class Reauthentication(TimeProvider time)
{
    public const string ConfirmedAtClaim = "otomo:auth_confirmed_at";
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _devices = new();

    public Claim ClaimForNow() =>
        new(ConfirmedAtClaim, time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    /// <summary>When a confirmation made now ends.</summary>
    public DateTimeOffset WindowFromNow() => time.GetUtcNow() + Window;

    public void ConfirmDevice(Guid deviceId)
    {
        _devices[deviceId] = time.GetUtcNow();
        foreach (var (id, at) in _devices)
        {
            if (time.GetUtcNow() - at > Window)
            {
                _devices.TryRemove(id, out _);
            }
        }
    }

    /// <summary>When the fresh authentication ends, or null when there is none.</summary>
    public DateTimeOffset? FreshUntil(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        DateTimeOffset? confirmed = user.GetAuthKind() switch
        {
            "embedded" => time.GetUtcNow(),
            "device" => user.GetDeviceId() is { } device && _devices.TryGetValue(device, out var at) ? at : null,
            _ => long.TryParse(user.FindFirstValue(ConfirmedAtClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null,
        };
        return confirmed is { } c && time.GetUtcNow() - c <= Window ? c + Window : null;
    }

    /// <summary>403 <c>reauthentication_required</c> unless the user confirmed the password within the window.</summary>
    public void Require(ClaimsPrincipal user)
    {
        if (FreshUntil(user) is null)
        {
            throw OtomoException.Forbidden("reauthentication_required", "Enter your password again to continue.");
        }
    }
}
