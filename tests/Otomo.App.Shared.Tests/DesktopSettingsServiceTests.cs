using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>Spec 21 NA-11, D48, D49: the desktop settings behind <c>getDesktopSettings</c> and <c>setDesktopSettings</c>.</summary>
public sealed class DesktopSettingsServiceTests
{
    private const string Lan = "http://192.168.1.10:5280";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedAddresses(params NetworkAddress[] addresses) : INetworkAddresses
    {
        public IReadOnlyList<NetworkAddress> GetAddresses() => addresses;
    }

    private static EmbeddedDesktopSettings Service(EmbeddedServerFakes f) => new(f.Manager, new FixedAddresses(
        new NetworkAddress(NetworkAddressKind.Lan, "192.168.1.10", "wlan0"),
        new NetworkAddress(NetworkAddressKind.Tailscale, "100.100.77.1", "tailscale0")));

    [Fact]
    public async Task Get_reports_the_settings_the_sharing_state_and_the_addresses()
    {
        using var f = new EmbeddedServerFakes();
        var state = await Service(f).GetAsync(Ct);

        state.ShouldBe(new DesktopSettingsState(true, false, false, 5280, null, "stopped", state.Addresses));
        state.Addresses.ShouldBe([new("lan", "192.168.1.10", "wlan0"), new("tailscale", "100.100.77.1", "tailscale0")]);
    }

    [Fact]
    public async Task Turning_sharing_on_needs_a_password()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        f.Client.OwnerHasPassword = false;

        var error = await Should.ThrowAsync<NativeBridgeException>(() => Service(f).SetAsync(new DesktopSettings(false, true, 5280, Lan), Ct));

        error.Code.ShouldBe("password_required");
        f.Launcher.Started.Count.ShouldBe(1);
        (await f.Manager.GetSettingsAsync(Ct)).AllowOtherDevices.ShouldBeFalse("nothing saved");
    }

    [Fact]
    public async Task Turning_sharing_on_needs_the_local_server()
    {
        using var f = new EmbeddedServerFakes();
        f.Client.OwnerHasPassword = true;

        (await Should.ThrowAsync<NativeBridgeException>(() => Service(f).SetAsync(new DesktopSettings(false, true, 5280, Lan), Ct)))
            .Code.ShouldBe("not_connected");
    }

    [Fact]
    public async Task With_a_password_sharing_turns_on_and_the_state_says_so()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        f.Client.OwnerHasPassword = true;

        var state = await Service(f).SetAsync(new DesktopSettings(false, true, 5280, Lan + "/"), Ct);

        state.AllowOtherDevices.ShouldBeTrue();
        state.PublicBaseUrl.ShouldBe(Lan, "normalized without the trailing slash");
        state.Sharing.ShouldBe("on");
        f.Launcher.Last.Argument("--public-base-url").ShouldBe(Lan);
    }

    [Fact]
    public async Task Sharing_needs_an_address_but_off_settings_may_keep_one()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        f.Client.OwnerHasPassword = true;

        (await Should.ThrowAsync<NativeBridgeException>(() => Service(f).SetAsync(new DesktopSettings(false, true, 5280, null), Ct)))
            .Code.ShouldBe("invalid_argument");
        (await Service(f).SetAsync(new DesktopSettings(true, false, 5280, Lan), Ct)).PublicBaseUrl.ShouldBe(Lan);
    }

    [Theory]
    [InlineData("https://desk.tailnet.ts.net", 5280, "https://desk.tailnet.ts.net")]
    [InlineData("https://otomo.example.com/base/", 5280, "https://otomo.example.com/base")]
    [InlineData("http://192.168.1.10:5280", 5280, "http://192.168.1.10:5280")]
    [InlineData("http://100.100.77.1:5281/", 5281, "http://100.100.77.1:5281")]
    [InlineData("http://10.0.0.5:5280", 5281, null)]
    [InlineData("http://10.0.0.5", 5280, null)]
    [InlineData("http://10.0.0.5:5280/otomo", 5280, null)]
    [InlineData("http://127.0.0.1:5280", 5280, null)]
    [InlineData("http://localhost:5280", 5280, null)]
    [InlineData("http://desk.local:5280", 5280, null)]
    [InlineData("http://203.0.113.9:5280", 5280, null)]
    [InlineData("ftp://10.0.0.5:5280", 5280, null)]
    public void The_address_other_devices_use_follows_the_pairing_rule(string url, int port, string? accepted)
    {
        if (accepted is null)
        {
            Should.Throw<NativeBridgeException>(() => EmbeddedDesktopSettings.CheckPublicBaseUrl(url, port)).Code.ShouldBe("invalid_argument");
        }
        else
        {
            EmbeddedDesktopSettings.CheckPublicBaseUrl(url, port).ShouldBe(accepted);
        }
    }

    [Fact]
    public async Task Mobile_has_no_desktop_settings()
    {
        var none = new NoDesktopSettings();
        (await none.GetAsync(Ct)).Available.ShouldBeFalse();
        (await Should.ThrowAsync<NativeBridgeException>(() => none.SetAsync(DesktopSettings.Default, Ct))).Code.ShouldBe("unsupported");
    }
}
