using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Otomo.App.Shared.Platform;

/// <summary>An interface as <see cref="NetworkAddressRule"/> sees it: the facts the OS reports, nothing else.</summary>
/// <param name="Name">The OS's interface name (untrusted text, D16).</param>
/// <param name="IsUp">The interface is up.</param>
/// <param name="IsLoopback">The interface is a loopback interface.</param>
/// <param name="HasIPv4Gateway">The interface has an IPv4 default gateway.</param>
/// <param name="Addresses">Its unicast addresses.</param>
public sealed record NetworkInterfaceFacts(string Name, bool IsUp, bool IsLoopback, bool HasIPv4Gateway, IReadOnlyList<IPAddress> Addresses);

/// <summary>
/// Which addresses of this computer the desktop app offers other devices (D48): IPv4 only, on interfaces that are up and
/// not loopback. <see cref="NetworkAddressKind.Tailscale"/>: 100.64.0.0/10. <see cref="NetworkAddressKind.Lan"/>: a
/// private address (10/8, 172.16/12, 192.168/16) on an interface with an IPv4 default gateway, which leaves out the
/// bridges of container engines and virtual machines (<c>docker0</c>'s 172.17.0.1 has no gateway). Link-local,
/// loopback, public and IPv6 addresses are not offered.
/// </summary>
public static class NetworkAddressRule
{
    public const int MaxInterfaceNameLength = 32;

    public static IReadOnlyList<NetworkAddress> Select(IEnumerable<NetworkInterfaceFacts> interfaces)
    {
        ArgumentNullException.ThrowIfNull(interfaces);
        var lan = new List<NetworkAddress>();
        var tailscale = new List<NetworkAddress>();
        foreach (var nic in interfaces)
        {
            if (!nic.IsUp || nic.IsLoopback)
            {
                continue;
            }
            var name = SafeInterfaceName(nic.Name);
            foreach (var address in nic.Addresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }
                var b = address.GetAddressBytes();
                var text = address.ToString();
                if (b[0] == 100 && b[1] is >= 64 and <= 127)
                {
                    AddOnce(tailscale, new NetworkAddress(NetworkAddressKind.Tailscale, text, name));
                }
                else if (nic.HasIPv4Gateway && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)))
                {
                    AddOnce(lan, new NetworkAddress(NetworkAddressKind.Lan, text, name));
                }
            }
        }
        return [.. lan, .. tailscale];
    }

    /// <summary>The interface name for display: printable ASCII letters, digits and <c>-_.:@ </c> only, at most 32 characters.</summary>
    public static string SafeInterfaceName(string? name)
    {
        var builder = new StringBuilder();
        foreach (var c in name ?? "")
        {
            if (builder.Length == MaxInterfaceNameLength)
            {
                break;
            }
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '@' or ' ')
            {
                builder.Append(c);
            }
        }
        return builder.ToString().Trim();
    }

    private static void AddOnce(List<NetworkAddress> list, NetworkAddress address)
    {
        if (!list.Exists(a => a.Address == address.Address))
        {
            list.Add(address);
        }
    }
}

/// <summary><see cref="INetworkAddresses"/> from the BCL's <see cref="NetworkInterface"/> (Windows, macOS, Linux).</summary>
public sealed class SystemNetworkAddresses : INetworkAddresses
{
    public IReadOnlyList<NetworkAddress> GetAddresses()
    {
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
        return NetworkAddressRule.Select(interfaces.Select(Facts).OfType<NetworkInterfaceFacts>());
    }

    private static NetworkInterfaceFacts? Facts(NetworkInterface nic)
    {
        try
        {
            var properties = nic.GetIPProperties();
            return new NetworkInterfaceFacts(
                nic.Name,
                nic.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown,
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback,
                properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)),
                [.. properties.UnicastAddresses.Select(a => a.Address)]);
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}
