using System.Reflection;
using Otomo.Core;

namespace Otomo.Sandbox;

/// <summary><c>Otomo:Sandbox</c> (spec 09 §8).</summary>
public sealed class SandboxOptions
{
    public const string Section = "Otomo:Sandbox";

    /// <summary>The image of builds without a published image repository (dev, tests); <c>dev.sh</c> builds it.</summary>
    public const string DevBaseImage = "otomo-sandbox-full:dev";

    /// <summary>
    /// The default of <see cref="BaseImage"/> (spec 22 §5.4, D36): <c>&lt;repository&gt;/otomo-sandbox-full:&lt;tag&gt;</c> when
    /// the build named a repository (MSBuild <c>OtomoSandboxImageRepository</c>), with the build's tag
    /// (<c>OtomoSandboxImageTag</c>, <c>edge</c> for main builds) or else the server's own version, so server and sandboxd
    /// match. Builds without a repository use <see cref="DevBaseImage"/>.
    /// </summary>
    public static string DefaultBaseImage { get; } = ResolveDefaultBaseImage(
        Metadata("OtomoSandboxImageRepository"),
        Metadata("OtomoSandboxImageTag"),
        typeof(SandboxOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary><c>Docker</c> or <c>None</c>.</summary>
    public string Provider { get; set; } = "Docker";

    /// <summary>Docker or Podman API endpoint (<c>unix://…</c>, <c>tcp://…</c>, <c>npipe://…</c>); null detects it.</summary>
    public string? DockerEndpoint { get; set; }

    /// <summary><c>Auto</c>, <c>HostPort</c> or <c>ContainerNetwork</c> (spec 09 §6.4).</summary>
    public string ConnectVia { get; set; } = "Auto";

    /// <summary>The server's own container (ContainerNetwork mode); null uses the host name, which Docker sets to the container ID.</summary>
    public string? ServerContainer { get; set; }

    /// <summary>The image of the built-in <c>default</c> template.</summary>
    public string BaseImage { get; set; } = DefaultBaseImage;

    public bool AutoRebuild { get; set; }

    public SandboxResources DefaultResources { get; set; } = new();

    /// <summary>Where sandbox tokens live (<c>DataDir/sandboxes</c>); set by the server.</summary>
    public string DataDirectory { get; set; } = "";

    public int HealthTimeoutSeconds { get; set; } = 60;

    /// <summary>The bridge network shared by sandboxes in HostPort mode (inter-container traffic off).</summary>
    public string SharedNetwork { get; set; } = "otomo-sandboxes";

    public bool Disabled => string.Equals(Provider, "None", StringComparison.OrdinalIgnoreCase);

    internal static string ResolveDefaultBaseImage(string? repository, string? tag, string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            return DevBaseImage;
        }
        if (string.IsNullOrWhiteSpace(tag))
        {
            // SemVer build metadata (`+<commit>`) is not part of the version and not allowed in image tags.
            tag = informationalVersion?.Split('+')[0];
        }
        return string.IsNullOrWhiteSpace(tag) ? DevBaseImage : $"{repository.Trim().TrimEnd('/')}/otomo-sandbox-full:{tag.Trim()}";
    }

    private static string? Metadata(string key) =>
        typeof(SandboxOptions).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;
}

/// <summary>How the server reaches sandboxd.</summary>
public enum SandboxConnectMode { HostPort, ContainerNetwork }
