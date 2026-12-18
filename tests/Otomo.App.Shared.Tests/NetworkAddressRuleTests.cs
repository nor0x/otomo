using System.Net;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>D48: which of this computer's addresses the desktop offers other devices.</summary>
public sealed class NetworkAddressRuleTests
{
    private static NetworkInterfaceFacts Nic(string name, bool gateway, params string[] addresses) =>
        new(name, IsUp: true, IsLoopback: false, gateway, [.. addresses.Select(IPAddress.Parse)]);

    [Fact]
    public void Lan_needs_a_private_address_on_an_interface_with_a_gateway_and_tailscale_comes_after()
    {
        var addresses = NetworkAddressRule.Select([
            Nic("tailscale0", gateway: false, "100.100.77.1", "fd7a:115c:a1e0::1"),
            Nic("wlan0", gateway: true, "192.168.1.10", "fe80::1", "2001:db8::1"),
            Nic("docker0", gateway: false, "172.17.0.1"),
            Nic("eth0", gateway: true, "10.0.0.5", "172.20.1.2", "169.254.3.4", "203.0.113.9"),
            Nic("virbr0", gateway: false, "192.168.122.1"),
        ]);

        addresses.ShouldBe([
            new NetworkAddress(NetworkAddressKind.Lan, "192.168.1.10", "wlan0"),
            new NetworkAddress(NetworkAddressKind.Lan, "10.0.0.5", "eth0"),
            new NetworkAddress(NetworkAddressKind.Lan, "172.20.1.2", "eth0"),
            new NetworkAddress(NetworkAddressKind.Tailscale, "100.100.77.1", "tailscale0"),
        ]);
    }

    [Theory]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    public void Tailscale_is_100_64_slash_10_with_or_without_a_gateway(string address, bool offered) =>
        NetworkAddressRule.Select([Nic("ts", gateway: false, address)]).Count.ShouldBe(offered ? 1 : 0);

    [Fact]
    public void Down_and_loopback_interfaces_are_skipped_and_duplicates_listed_once()
    {
        NetworkAddressRule.Select([
            new NetworkInterfaceFacts("eth1", IsUp: false, IsLoopback: false, HasIPv4Gateway: true, [IPAddress.Parse("192.168.5.5")]),
            new NetworkInterfaceFacts("lo", IsUp: true, IsLoopback: true, HasIPv4Gateway: false, [IPAddress.Loopback]),
            Nic("a", gateway: true, "10.1.1.1"),
            Nic("b", gateway: true, "10.1.1.1"),
        ]).ShouldBe([new NetworkAddress(NetworkAddressKind.Lan, "10.1.1.1", "a")]);
    }

    [Theory]
    [InlineData("wlan0", "wlan0")]
    [InlineData("Wi-Fi 2", "Wi-Fi 2")]
    [InlineData("eth0\u001b[31m<b>", "eth031mb")]
    [InlineData("an interface name that is far too long to show", "an interface name that is far to")]
    [InlineData(null, "")]
    public void Interface_names_are_made_safe_to_show(string? name, string shown) =>
        NetworkAddressRule.SafeInterfaceName(name).ShouldBe(shown);

    [Fact]
    public void The_system_source_answers_without_throwing() =>
        new SystemNetworkAddresses().GetAddresses().ShouldAllBe(a => a.Address.Length > 0);
}
