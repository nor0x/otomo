namespace Otomo.App.Shared.Platform;

/// <summary>What kind of network a <see cref="NetworkAddress"/> is on (D48).</summary>
public enum NetworkAddressKind
{
    /// <summary>A private IPv4 address (10/8, 172.16/12, 192.168/16) on an interface with a default gateway: the local network.</summary>
    Lan,

    /// <summary>An address in 100.64.0.0/10, the range Tailscale gives its devices.</summary>
    Tailscale,
}

/// <summary>An IPv4 address of this computer that other devices can reach (glossary: network address).</summary>
/// <param name="Kind">The kind of network.</param>
/// <param name="Address">The IPv4 address, dotted.</param>
/// <param name="InterfaceName">The interface's name as the OS gives it, made safe to show (<see cref="NetworkAddressRule.SafeInterfaceName"/>).</param>
public sealed record NetworkAddress(NetworkAddressKind Kind, string Address, string InterfaceName);

/// <summary>The addresses other devices could use to reach this computer's embedded server (spec 21 NA-11, D48).</summary>
public interface INetworkAddresses
{
    /// <summary>LAN addresses first, then Tailscale ones; each kind in the OS's interface order. Empty when there are none.</summary>
    IReadOnlyList<NetworkAddress> GetAddresses();
}
