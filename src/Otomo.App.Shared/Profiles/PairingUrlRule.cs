using System.Net;
using System.Net.Sockets;

namespace Otomo.App.Shared.Profiles;

/// <summary>How a pairing URL may be used (spec 21 §6.3, §9.1 NA-07).</summary>
public enum PairingUrlKind
{
    /// <summary><c>https</c>: always allowed.</summary>
    Https,

    /// <summary><c>http</c> to the device itself (<c>localhost</c>, 127.0.0.0/8, ::1): allowed.</summary>
    LoopbackHttp,

    /// <summary><c>http</c> to a private address literal: allowed only after the user confirmed the warning.</summary>
    PrivateHttp,

    /// <summary>Any other <c>http</c> URL (a public address or a host name) or another scheme: refused.</summary>
    Refused,
}

/// <summary>
/// The rule for the servers a native app pairs with (spec 21 §6.3): <c>https</c> always; <c>http</c> to loopback; <c>http</c>
/// to a private address only when the user confirmed that the connection is not encrypted. "Private" is an IP literal in
/// 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10 (carrier-grade NAT, used by Tailscale), 169.254.0.0/16,
/// fc00::/7 or fe80::/10; a host name is never private here, because what it resolves to can change after the user
/// confirmed it. The device token travels in every request, so a public <c>http</c> server is never allowed.
/// </summary>
public static class PairingUrlRule
{
    public static PairingUrlKind Classify(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
        {
            return PairingUrlKind.Refused;
        }
        if (url.Scheme == Uri.UriSchemeHttps)
        {
            return PairingUrlKind.Https;
        }
        if (url.Scheme != Uri.UriSchemeHttp)
        {
            return PairingUrlKind.Refused;
        }
        if (url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            && IPAddress.TryParse(url.Host.Trim('[', ']'), out var address))
        {
            if (IPAddress.IsLoopback(address))
            {
                return PairingUrlKind.LoopbackHttp;
            }
            return IsPrivate(address) ? PairingUrlKind.PrivateHttp : PairingUrlKind.Refused;
        }
        return url.HostNameType == UriHostNameType.Dns && string.Equals(url.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            ? PairingUrlKind.LoopbackHttp
            : PairingUrlKind.Refused;
    }

    /// <summary>The URL the profile keeps: scheme, host, port and path, without a trailing slash, query or fragment.</summary>
    public static string BaseUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);
        }
        return false;
    }
}
