using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>A network address as <c>getDesktopSettings</c> returns it.</summary>
/// <param name="Kind"><c>lan</c> or <c>tailscale</c>.</param>
/// <param name="Address">The IPv4 address, dotted.</param>
/// <param name="InterfaceName">The interface's name, made safe to show.</param>
public sealed record NativeNetworkAddress(string Kind, string Address, string InterfaceName);

/// <summary>
/// What <c>NativeBridge.getDesktopSettings()</c> returns (spec 19 §5.6, D49): the desktop settings, whether the server
/// serves other devices now (<c>sharing</c>: <c>off</c>, <c>on</c>, <c>portInUse</c>, <c>stopped</c>) and the addresses
/// other devices could use. <paramref name="Available"/> is false on mobile, where the rest is the defaults.
/// </summary>
public sealed record DesktopSettingsState(
    bool Available,
    bool KeepServerRunning,
    bool AllowOtherDevices,
    int Port,
    string? PublicBaseUrl,
    string Sharing,
    IReadOnlyList<NativeNetworkAddress> Addresses);

/// <summary>The desktop settings behind the bridge (spec 21 NA-11, D48, D49).</summary>
public interface IDesktopSettings
{
    Task<DesktopSettingsState> GetAsync(CancellationToken ct);

    /// <summary>
    /// Saves <paramref name="settings"/> (already checked for shape by <see cref="NativeBridgeTarget"/>) and applies them;
    /// returns the new state. Throws <see cref="NativeBridgeException"/>: <c>unsupported</c> on mobile,
    /// <c>invalid_argument</c> for an address other devices cannot use, <c>not_connected</c> when sharing is turned on
    /// while no local server runs, <c>password_required</c> when the owner has no password.
    /// </summary>
    Task<DesktopSettingsState> SetAsync(DesktopSettings settings, CancellationToken ct);
}

/// <summary>Mobile apps (D2): no embedded server, no desktop settings.</summary>
public sealed class NoDesktopSettings : IDesktopSettings
{
    public static DesktopSettingsState State { get; } = new(
        false, false, false, DesktopSettings.DefaultPort, null, SharingNames.Stopped, []);

    public Task<DesktopSettingsState> GetAsync(CancellationToken ct) => Task.FromResult(State);

    public Task<DesktopSettingsState> SetAsync(DesktopSettings settings, CancellationToken ct) =>
        throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "Only the desktop app has desktop settings.");
}

/// <summary>The desktop's settings over <see cref="EmbeddedServerManager"/> and the machine's addresses.</summary>
public sealed class EmbeddedDesktopSettings(EmbeddedServerManager manager, INetworkAddresses addresses) : IDesktopSettings
{
    public async Task<DesktopSettingsState> GetAsync(CancellationToken ct)
    {
        var settings = await manager.GetSettingsAsync(ct).ConfigureAwait(false);
        return new DesktopSettingsState(
            true, settings.KeepServerRunning, settings.AllowOtherDevices, settings.Port, settings.PublicBaseUrl,
            SharingNames.Of(manager.Sharing),
            [.. addresses.GetAddresses().Select(a => new NativeNetworkAddress(
                a.Kind == NetworkAddressKind.Tailscale ? "tailscale" : "lan", a.Address, a.InterfaceName))]);
    }

    public async Task<DesktopSettingsState> SetAsync(DesktopSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var publicBaseUrl = settings.PublicBaseUrl is null ? null : CheckPublicBaseUrl(settings.PublicBaseUrl, settings.Port);
        if (settings.AllowOtherDevices && publicBaseUrl is null)
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.InvalidArgument, "Allowing other devices needs the address they use (publicBaseUrl).");
        }
        var current = await manager.GetSettingsAsync(ct).ConfigureAwait(false);
        if (settings.AllowOtherDevices && !current.AllowOtherDevices)
        {
            // The owner must have a password first (spec 21 §5.4, D48): asked of the running server, never of the page.
            switch (await manager.OwnerHasPasswordAsync(ct).ConfigureAwait(false))
            {
                case null:
                    throw new NativeBridgeException(NativeBridgeErrorCodes.NotConnected, "Other devices can be allowed only while this computer's server runs and is the active server.");
                case false:
                    throw new NativeBridgeException(NativeBridgeErrorCodes.PasswordRequired, "Set a password for the owner before other devices may connect.");
            }
        }
        await manager.ApplySettingsAsync(settings with { PublicBaseUrl = publicBaseUrl }, ct).ConfigureAwait(false);
        return await GetAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The address other devices use (D48): <c>https</c> to any host, or <c>http</c> to a private IP literal (D41) on the
    /// fixed port without a path, which is where the server listens. Loopback, host names over <c>http</c> and public
    /// <c>http</c> addresses are refused: a phone would refuse them too. Returns it without a trailing slash.
    /// </summary>
    public static string CheckPublicBaseUrl(string value, int port)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url))
        {
            throw Invalid();
        }
        switch (PairingUrlRule.Classify(url))
        {
            case PairingUrlKind.Https:
                return PairingUrlRule.BaseUrl(url);
            case PairingUrlKind.PrivateHttp when url.Port == port && url.AbsolutePath == "/":
                return PairingUrlRule.BaseUrl(url);
            default:
                throw Invalid();
        }

        static NativeBridgeException Invalid() => new(NativeBridgeErrorCodes.InvalidArgument,
            "publicBaseUrl must be an https URL, or http://<private address>:<port> with the port of the setting.");
    }
}

/// <summary>The bridge's names of <see cref="SharingState"/>.</summary>
public static class SharingNames
{
    public const string Off = "off";
    public const string On = "on";
    public const string PortInUse = "portInUse";
    public const string Stopped = "stopped";

    public static string Of(SharingState state) => state switch
    {
        SharingState.On => On,
        SharingState.PortInUse => PortInUse,
        SharingState.Off => Off,
        _ => Stopped,
    };
}
