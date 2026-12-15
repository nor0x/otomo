#if DEBUG
using System.Reflection;
#endif
using System.Runtime.InteropServices;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// Where the app looks for <c>otomo-server</c> (spec 21 §5.4, §9.1): first <c>server/&lt;rid&gt;/otomo-server</c> next to
/// the app, where desktop packages put the self-contained build (NA-06); in debug builds then the server built from
/// <c>src/Otomo.Server.Host</c>, whose output folder <c>Otomo.App.Heads.props</c> writes into the head's assembly
/// metadata (<see cref="DevServerDirectoryKey"/>). No project references the server (D2).
/// </summary>
public static class EmbeddedServerLocator
{
    public const string DevServerDirectoryKey = "OtomoDevServerDirectory";

    /// <summary><c>otomo-server.exe</c> on Windows, <c>otomo-server</c> elsewhere.</summary>
    public static string ExecutableName => OperatingSystem.IsWindows() ? "otomo-server.exe" : "otomo-server";

    /// <summary>The portable runtime ID of this process (<c>linux-x64</c>, <c>osx-arm64</c>, <c>win-x64</c>, …).</summary>
    public static string RuntimeId
    {
        get
        {
            var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            return $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        }
    }

    /// <summary>The paths the app tries, in order.</summary>
    public static IReadOnlyList<string> Candidates()
    {
        List<string> paths = [Path.Combine(AppContext.BaseDirectory, "server", RuntimeId, ExecutableName)];
#if DEBUG
        var dev = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == DevServerDirectoryKey)?.Value;
        if (!string.IsNullOrWhiteSpace(dev))
        {
            paths.Add(Path.GetFullPath(Path.Combine(dev, ExecutableName)));
        }
#endif
        return paths;
    }

    /// <summary>The first candidate that exists, or null.</summary>
    public static string? Find() => Candidates().FirstOrDefault(File.Exists);
}
