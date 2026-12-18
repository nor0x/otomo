using System.Security.Cryptography;
using System.Text;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// The ID a head gives a local notification (spec 21 §6.4): one per route, so a newer notification for the same thread
/// replaces the older one instead of filling the list, and a new one for each notification without a route. Linux uses it
/// as the <c>GApplication</c> notification ID, Android as the notification's tag. The route itself never appears in it.
/// </summary>
public static class LocalNotificationIds
{
    public static string For(string? route) => route is null
        ? "otomo-" + Guid.CreateVersion7().ToString("N")
        : "otomo-route-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(route)))[..32];
}
