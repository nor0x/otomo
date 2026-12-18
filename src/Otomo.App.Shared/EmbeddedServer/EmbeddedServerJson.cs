using System.Text.Json.Serialization;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// <c>&lt;appdata&gt;/embedded.json</c>: the server kept running after the app closed (spec 21 §5.4), so the next app
/// run reconnects to it. It names the token file, never the token. <paramref name="AllowOtherDevices"/> and
/// <paramref name="PublicBaseUrl"/> say how that server was started (listening on every interface, with that address for
/// pairing links), so a server that no longer matches the desktop settings is restarted (D48). A file of an older app
/// version lacks them: a loopback server.
/// </summary>
public sealed record EmbeddedServerInfo(int Port, string TokenFile, int Pid, bool AllowOtherDevices = false, string? PublicBaseUrl = null);

/// <summary>
/// <c>&lt;appdata&gt;/desktop.json</c>: the desktop settings (glossary; spec 21 §5.4, §9.1, D48). Fields a file lacks get
/// their defaults, so files of older app versions still read.
/// </summary>
/// <param name="KeepServerRunning">"Keep the server running when the app is closed": started without <c>--parent-pid</c>.</param>
/// <param name="AllowOtherDevices">"Allow other devices to connect": the server listens on <c>0.0.0.0:<see cref="Port"/></c>.</param>
/// <param name="Port">The fixed port while other devices may connect (1024–65535).</param>
/// <param name="PublicBaseUrl">The address other devices use, passed as <c>--public-base-url</c> for pairing links; required while <paramref name="AllowOtherDevices"/> is on.</param>
public sealed record DesktopSettings(bool KeepServerRunning = false, bool AllowOtherDevices = false, int Port = DesktopSettings.DefaultPort, string? PublicBaseUrl = null)
{
    /// <summary>The default fixed port: otomo-server's own default (spec 00 §6), D48.</summary>
    public const int DefaultPort = 5280;

    public const int MinPort = 1024;
    public const int MaxPort = 65535;

    public static DesktopSettings Default { get; } = new();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(EmbeddedServerInfo))]
[JsonSerializable(typeof(DesktopSettings))]
public sealed partial class EmbeddedServerJsonContext : JsonSerializerContext;
