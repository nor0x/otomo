using System.Text.Json.Serialization;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// <c>&lt;appdata&gt;/embedded.json</c>: the server kept running after the app closed (spec 21 §5.4), so the next app
/// run reconnects to it. It names the token file, never the token.
/// </summary>
public sealed record EmbeddedServerInfo(int Port, string TokenFile, int Pid);

/// <summary>
/// <c>&lt;appdata&gt;/desktop.json</c>: the desktop app's settings (spec 21 §5.4, §9.1). Only
/// <see cref="KeepServerRunning"/> exists so far; the SPA gets a place to change it with a later task.
/// </summary>
public sealed record DesktopSettings(bool KeepServerRunning = false)
{
    public static DesktopSettings Default { get; } = new();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(EmbeddedServerInfo))]
[JsonSerializable(typeof(DesktopSettings))]
public sealed partial class EmbeddedServerJsonContext : JsonSerializerContext;
