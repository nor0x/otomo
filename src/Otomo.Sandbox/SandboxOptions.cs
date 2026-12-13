using Otomo.Core;

namespace Otomo.Sandbox;

/// <summary><c>Otomo:Sandbox</c> (spec 09 §8).</summary>
public sealed class SandboxOptions
{
    public const string Section = "Otomo:Sandbox";

    /// <summary>Used until spec 22 names the published image (see spec 09 §9.1); <c>dev.sh</c> builds it.</summary>
    public const string DevBaseImage = "otomo-sandbox-full:dev";

    /// <summary><c>Docker</c> or <c>None</c>.</summary>
    public string Provider { get; set; } = "Docker";

    /// <summary>Docker or Podman API endpoint (<c>unix://…</c>, <c>tcp://…</c>, <c>npipe://…</c>); null detects it.</summary>
    public string? DockerEndpoint { get; set; }

    /// <summary><c>Auto</c>, <c>HostPort</c> or <c>ContainerNetwork</c> (spec 09 §6.4).</summary>
    public string ConnectVia { get; set; } = "Auto";

    /// <summary>The server's own container (ContainerNetwork mode); null uses the host name, which Docker sets to the container ID.</summary>
    public string? ServerContainer { get; set; }

    /// <summary>The image of the built-in <c>default</c> template.</summary>
    public string BaseImage { get; set; } = DevBaseImage;

    public bool AutoRebuild { get; set; }

    public SandboxResources DefaultResources { get; set; } = new();

    /// <summary>Where sandbox tokens live (<c>DataDir/sandboxes</c>); set by the server.</summary>
    public string DataDirectory { get; set; } = "";

    public int HealthTimeoutSeconds { get; set; } = 60;

    /// <summary>The bridge network shared by sandboxes in HostPort mode (inter-container traffic off).</summary>
    public string SharedNetwork { get; set; } = "otomo-sandboxes";

    public bool Disabled => string.Equals(Provider, "None", StringComparison.OrdinalIgnoreCase);
}

/// <summary>How the server reaches sandboxd.</summary>
public enum SandboxConnectMode { HostPort, ContainerNetwork }
