using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Docker;

using Sandbox = Otomo.Core.Entities.Sandbox;
using SandboxTemplate = Otomo.Core.Entities.SandboxTemplate;

/// <summary>A provisioning step failed; <see cref="OtomoException.ErrorCode"/> is the sandbox's <c>LastErrorCode</c> (spec 09 §6.3).</summary>
public sealed class SandboxProvisioningException(string errorCode, string message, Exception? inner = null)
    : OtomoException(errorCode, message, 503, inner)
{
    public const string ImageBuildFailed = "image_build_failed";
    public const string ContainerStartFailed = "container_start_failed";
    public const string HealthTimeout = "health_timeout";
    public const string SetupFailed = "setup_failed";
}

/// <summary>
/// Sandboxes as Docker (or Podman) containers (spec 09 §6). Every operation is idempotent and looks objects up by name, so
/// the manager can rerun it after a crash. The container is the security boundary: no Docker socket, no privileged mode,
/// all capabilities dropped but the few a normal user session needs, sandboxd only on loopback or a private network.
/// </summary>
public sealed partial class DockerSandboxProvider : ISandboxProvider, IDisposable
{
    public const int SandboxdPort = SandboxdApi.Port;
    private static readonly string[] CapAdd = ["CHOWN", "DAC_OVERRIDE", "FOWNER", "SETUID", "SETGID", "KILL", "NET_BIND_SERVICE", "AUDIT_WRITE"];
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(60);
    private const long ShmSizeBytes = 1L << 30;

    /// <summary>The session secrets tmpfs (spec 30 §6.4): 1 MB, only <c>agent</c> (uid 1000) can enter it, nothing on it runs.</summary>
    public const string SessionSecretsMountOptions = "rw,nosuid,nodev,noexec,size=1m,mode=0700,uid=1000,gid=1000";

    private readonly SandboxOptions _options;
    private readonly SandboxTokenStore _tokens;
    private readonly TimeProvider _time;
    private readonly ILogger<DockerSandboxProvider> _log;
    private readonly SemaphoreSlim _engineLock = new(1, 1);
    private readonly SemaphoreSlim _networkLock = new(1, 1);
    private readonly Func<string?, IEnumerable<string>> _candidates;
    private DockerClient? _client;
    private EngineStatus? _status;
    private DateTimeOffset _checkedAt;

    public DockerSandboxProvider(IOptions<SandboxOptions> options, SandboxTokenStore tokens, TimeProvider time, ILogger<DockerSandboxProvider> log)
        : this(options, tokens, time, log, EndpointCandidates) { }

    internal DockerSandboxProvider(IOptions<SandboxOptions> options, SandboxTokenStore tokens, TimeProvider time, ILogger<DockerSandboxProvider> log,
        Func<string?, IEnumerable<string>> candidates)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _tokens = tokens;
        _time = time;
        _log = log;
        _candidates = candidates;
    }

    public SandboxProviderKind Kind => SandboxProviderKind.Docker;

    /// <summary>How the server reaches sandboxd: configured, else ContainerNetwork when the server itself runs in a container.</summary>
    public SandboxConnectMode ConnectMode => _options.ConnectVia.ToUpperInvariant() switch
    {
        "HOSTPORT" => SandboxConnectMode.HostPort,
        "CONTAINERNETWORK" => SandboxConnectMode.ContainerNetwork,
        _ => File.Exists("/.dockerenv") || File.Exists("/run/.containerenv") ? SandboxConnectMode.ContainerNetwork : SandboxConnectMode.HostPort,
    };

    // ---- engine ---------------------------------------------------------------------------------------------------

    public async Task<EngineStatus> GetEngineStatusAsync(CancellationToken ct)
    {
        if (_options.Disabled)
        {
            return new EngineStatus("None", EngineStatus.Disabled);
        }
        if (_status is { IsAvailable: true } || (_status is not null && _time.GetUtcNow() - _checkedAt < RecheckInterval))
        {
            return _status;
        }
        await _engineLock.WaitAsync(ct);
        try
        {
            if (_status is { IsAvailable: true } || (_status is not null && _time.GetUtcNow() - _checkedAt < RecheckInterval))
            {
                return _status;
            }
            _status = await DetectAsync(ct);
            _checkedAt = _time.GetUtcNow();
            return _status;
        }
        finally
        {
            _engineLock.Release();
        }
    }

    /// <summary>Forgets the cached status (after the engine failed a call), so the next check detects again.</summary>
    public void Invalidate()
    {
        _status = null;
    }

    /// <summary>The endpoints tried in order (spec 09 §6.1).</summary>
    public static IEnumerable<string> EndpointCandidates(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return configured;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 } dockerHost)
        {
            yield return dockerHost;
        }
        if (OperatingSystem.IsWindows())
        {
            yield return "npipe://./pipe/docker_engine";
            yield break;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var socket in new[]
        {
            "/var/run/docker.sock",
            Path.Combine(home, ".docker", "run", "docker.sock"),
            Path.Combine(home, ".orbstack", "run", "docker.sock"),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } xdg ? Path.Combine(xdg, "podman", "podman.sock") : null,
        })
        {
            if (socket is not null && File.Exists(socket))
            {
                yield return "unix://" + socket;
            }
        }
    }

    private async Task<EngineStatus> DetectAsync(CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var endpoint in _candidates(_options.DockerEndpoint))
        {
            DockerClient? client = null;
            try
            {
                client = new DockerClientConfiguration(new Uri(endpoint), defaultTimeout: TimeSpan.FromMinutes(10)).CreateClient();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var version = await client.System.GetVersionAsync(timeout.Token);
                var engine = version.Components?.Any(c => c.Name.Contains("Podman", StringComparison.OrdinalIgnoreCase)) == true ? "Podman" : "Docker";
                Interlocked.Exchange(ref _client, client)?.Dispose();
                client = null;
                LogEngineFound(engine, version.Version, endpoint);
                return new EngineStatus("Docker", EngineStatus.Available, $"{engine} {version.Version}", endpoint);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                errors.Add($"{endpoint}: {ex.GetBaseException().Message}");
            }
            finally
            {
                client?.Dispose();
            }
        }
        var error = errors.Count == 0 ? "No Docker or Podman socket was found." : string.Join("; ", errors);
        LogEngineMissing(error);
        return new EngineStatus("Docker", EngineStatus.Unavailable, Error: error);
    }

    private async Task<DockerClient> ClientAsync(CancellationToken ct)
    {
        var status = await GetEngineStatusAsync(ct);
        return status.IsAvailable && _client is { } client
            ? client
            : throw new OtomoException("sandbox_engine_unavailable", status.Error ?? "No container engine is available.", 503);
    }

    // ---- provisioning --------------------------------------------------------------------------------------------

    public async Task<SandboxRuntimeInfo> EnsureRunningAsync(Sandbox sandbox, SandboxTemplate template, SandboxLaunch launch,
        IProgress<SandboxProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(launch);
        var client = await ClientAsync(ct);
        var name = SandboxNames.Container(sandbox.Id);
        var existing = await InspectContainerAsync(client, name, ct);

        // A stopped container with other account mounts is created again; a running one keeps them until a recreate (spec 28 §6.5).
        var mountsDiffer = existing is not null && Get(existing.Config.Labels, SandboxNames.MountsLabel) is var current
            && (string.IsNullOrEmpty(current) ? null : current) != launch.MountRevision;
        if (existing is not null && (launch.Recreate || (mountsDiffer && !existing.State.Running)))
        {
            await client.Containers.RemoveContainerAsync(existing.ID, new ContainerRemoveParameters { Force = true }, ct);
            existing = null;
        }

        string imageTag;
        if (existing is null)
        {
            progress?.Report(new SandboxProgress(SandboxStages.Building));
            imageTag = (await BuildTemplateImageAsync(template, new Progress<string>(line => progress?.Report(new SandboxProgress(SandboxStages.Building, line))), ct)).ImageTag;
            progress?.Report(new SandboxProgress(SandboxStages.Creating));
            await EnsureVolumeAsync(client, sandbox, ct);
            var network = await EnsureNetworkAsync(client, sandbox, ct);
            existing = await CreateContainerAsync(client, sandbox, template, launch, imageTag, network, ct);
        }
        else
        {
            imageTag = existing.Config.Image;
            if (ConnectMode == SandboxConnectMode.ContainerNetwork)
            {
                // The sandbox outlives the server's container: after `docker compose down` and `up`, or an image update,
                // a new server container must join the sandbox's own network again (spec 09 §6.4).
                await EnsureNetworkAsync(client, sandbox, ct);
            }
        }

        var started = !existing.State.Running;
        if (started)
        {
            progress?.Report(new SandboxProgress(SandboxStages.Starting));
            try
            {
                await client.Containers.StartContainerAsync(existing.ID, new ContainerStartParameters(), ct);
            }
            catch (DockerApiException ex)
            {
                throw new SandboxProvisioningException(SandboxProvisioningException.ContainerStartFailed, "The container did not start: " + ex.ResponseBody, ex);
            }
            existing = await client.Containers.InspectContainerAsync(existing.ID, ct);
        }

        var runtime = RuntimeInfo(existing, sandbox, template) with { Started = started };
        progress?.Report(new SandboxProgress(SandboxStages.WaitingForHealth));
        await WaitForHealthAsync(sandbox, runtime, ct);
        return runtime;
    }

    private SandboxRuntimeInfo RuntimeInfo(ContainerInspectResponse container, Sandbox sandbox, SandboxTemplate template)
    {
        var revision = Get(container.Config.Labels, SandboxNames.TemplateRevisionLabel) ?? template.Revision;
        var mounts = Get(container.Config.Labels, SandboxNames.MountsLabel);
        mounts = string.IsNullOrEmpty(mounts) ? null : mounts;
        if (ConnectMode == SandboxConnectMode.ContainerNetwork)
        {
            return new SandboxRuntimeInfo(new Uri($"http://{SandboxNames.Container(sandbox.Id)}:{SandboxdPort}/"), container.ID, null, container.Config.Image, revision) { MountRevision = mounts };
        }
        var binding = Get(container.NetworkSettings?.Ports, $"{SandboxdPort}/tcp")?.FirstOrDefault(b => !string.IsNullOrEmpty(b.HostPort))
            ?? throw new SandboxProvisioningException(SandboxProvisioningException.ContainerStartFailed, "The container publishes no sandboxd port.");
        var port = int.Parse(binding.HostPort, CultureInfo.InvariantCulture);
        return new SandboxRuntimeInfo(new Uri($"http://127.0.0.1:{port}/"), container.ID, port, container.Config.Image, revision) { MountRevision = mounts };
    }

    private async Task WaitForHealthAsync(Sandbox sandbox, SandboxRuntimeInfo runtime, CancellationToken ct)
    {
        var session = OpenSession(sandbox, runtime);
        var deadline = _time.GetUtcNow().AddSeconds(Math.Max(1, _options.HealthTimeoutSeconds));
        OtomoException? last = null;
        while (_time.GetUtcNow() < deadline)
        {
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                await session.HealthAsync(attempt.Token);
                return;
            }
            catch (OtomoException ex)
            {
                last = ex;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // That attempt timed out; try again.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), _time, ct);
        }
        throw new SandboxProvisioningException(SandboxProvisioningException.HealthTimeout,
            $"sandboxd did not answer within {_options.HealthTimeoutSeconds} s" + (last is null ? "." : $": {last.Message}"));
    }

    private static async Task<ContainerInspectResponse?> InspectContainerAsync(DockerClient client, string nameOrId, CancellationToken ct)
    {
        try
        {
            return await client.Containers.InspectContainerAsync(nameOrId, ct);
        }
        catch (DockerContainerNotFoundException)
        {
            return null;
        }
    }

    private async Task EnsureVolumeAsync(DockerClient client, Sandbox sandbox, CancellationToken ct)
    {
        var name = string.IsNullOrEmpty(sandbox.VolumeName) ? SandboxNames.Volume(sandbox.Id) : sandbox.VolumeName;
        try
        {
            await client.Volumes.InspectAsync(name, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            await client.Volumes.CreateAsync(new VolumesCreateParameters
            {
                Name = name,
                Labels = new Dictionary<string, string>
                {
                    [SandboxNames.ManagedLabel] = "true",
                    [SandboxNames.InstanceLabel] = _tokens.InstanceId,
                    [SandboxNames.SandboxIdLabel] = sandbox.Id.ToString(),
                    [SandboxNames.WorkspaceIdLabel] = sandbox.WorkspaceId.ToString(),
                },
            }, ct);
        }
    }

    /// <summary>The network the container joins: the shared one (HostPort) or its own, with the server connected (ContainerNetwork).</summary>
    private async Task<string> EnsureNetworkAsync(DockerClient client, Sandbox sandbox, CancellationToken ct)
    {
        var own = ConnectMode == SandboxConnectMode.ContainerNetwork;
        var name = own ? SandboxNames.Network(sandbox.Id) : _options.SharedNetwork;
        await _networkLock.WaitAsync(ct);
        try
        {
            var found = await client.Networks.ListNetworksAsync(new NetworksListParameters { Filters = Filter("name", name) }, ct);
            if (!found.Any(n => n.Name == name))
            {
                await client.Networks.CreateNetworkAsync(new NetworksCreateParameters
                {
                    Name = name,
                    Driver = "bridge",
                    CheckDuplicate = true,
                    Labels = new Dictionary<string, string> { [SandboxNames.ManagedLabel] = "true", [SandboxNames.InstanceLabel] = _tokens.InstanceId },
                    // Sandboxes on the shared network cannot reach each other (spec 09 §6.4).
                    Options = own ? null : new Dictionary<string, string> { ["com.docker.network.bridge.enable_icc"] = "false" },
                }, ct);
            }
            if (own)
            {
                var server = string.IsNullOrWhiteSpace(_options.ServerContainer) ? Environment.MachineName : _options.ServerContainer;
                try
                {
                    await client.Networks.ConnectNetworkAsync(name, new NetworkConnectParameters { Container = server }, ct);
                }
                catch (DockerApiException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict
                    || ex.ResponseBody.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                {
                    // Already connected.
                }
            }
            return name;
        }
        finally
        {
            _networkLock.Release();
        }
    }

    private async Task<ContainerInspectResponse> CreateContainerAsync(DockerClient client, Sandbox sandbox, SandboxTemplate template, SandboxLaunch launch,
        string imageTag, string network, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(template.EnvVars, StringComparer.Ordinal);
        foreach (var (key, value) in launch.Environment)
        {
            env[key] = value;
        }
        env["OTOMO_SANDBOX_ID"] = sandbox.Id.ToString();
        if (sandbox.AgentId is { } agentId)
        {
            env["OTOMO_AGENT_ID"] = agentId.ToString();
        }
        env["OTOMO_BRIDGE_URL"] = $"http://127.0.0.1:{SandboxdApi.BridgePort}";

        var resources = sandbox.Resources ?? _options.DefaultResources;
        var hostPort = ConnectMode == SandboxConnectMode.HostPort;
        var parameters = new CreateContainerParameters
        {
            Name = SandboxNames.Container(sandbox.Id),
            Image = imageTag,
            Hostname = SandboxNames.Hostname(launch.Hostname),
            User = "agent",
            Env = [.. env.Select(e => $"{e.Key}={e.Value}")],
            Labels = new Dictionary<string, string>
            {
                [SandboxNames.ManagedLabel] = "true",
                [SandboxNames.InstanceLabel] = _tokens.InstanceId,
                [SandboxNames.SandboxIdLabel] = sandbox.Id.ToString(),
                [SandboxNames.WorkspaceIdLabel] = sandbox.WorkspaceId.ToString(),
                [SandboxNames.TemplateRevisionLabel] = template.Revision,
                [SandboxNames.TemplateIdLabel] = template.Id.ToString(),
                [SandboxNames.MountsLabel] = launch.MountRevision ?? "",
            },
            ExposedPorts = new Dictionary<string, EmptyStruct> { [$"{SandboxdPort}/tcp"] = default },
            HostConfig = new HostConfig
            {
                Mounts =
                [
                    new Mount { Type = "volume", Source = string.IsNullOrEmpty(sandbox.VolumeName) ? SandboxNames.Volume(sandbox.Id) : sandbox.VolumeName, Target = launch.VolumeTarget },
                    .. launch.Mounts.Select(m => new Mount { Type = "volume", Source = m.VolumeName, Target = m.Target, ReadOnly = m.ReadOnly }),
                ],
                // Session secrets of external CLI agents (spec 30 §6.4): in memory, not on the volume, gone when the container stops.
                Tmpfs = new Dictionary<string, string> { [SandboxdApi.SessionSecretsPath] = SessionSecretsMountOptions },
                ShmSize = ShmSizeBytes,
                PortBindings = hostPort
                    ? new Dictionary<string, IList<PortBinding>> { [$"{SandboxdPort}/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }] }
                    : null,
                NanoCPUs = (long)(resources.CpuLimit * 1_000_000_000),
                Memory = resources.MemoryMb * 1024L * 1024L,
                PidsLimit = resources.PidsLimit,
                CapDrop = ["ALL"],
                CapAdd = CapAdd,
                Privileged = false,
                NetworkMode = network,
                RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No },
            },
        };
        CreateContainerResponse created;
        try
        {
            created = await client.Containers.CreateContainerAsync(parameters, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Created by an earlier attempt that did not finish (the manager reruns provisioning after a crash).
            return await client.Containers.InspectContainerAsync(parameters.Name, ct);
        }
        catch (DockerApiException ex)
        {
            throw new SandboxProvisioningException(SandboxProvisioningException.ContainerStartFailed, "The container could not be created: " + ex.ResponseBody, ex);
        }
        await CopyTokenAsync(client, sandbox, created.ID, ct);
        return await client.Containers.InspectContainerAsync(created.ID, ct);
    }

    /// <summary>Puts the token at <c>/run/otomo/token</c> (0400, owner agent) before the first start (spec 09 §4).</summary>
    private async Task CopyTokenAsync(DockerClient client, Sandbox sandbox, string containerId, CancellationToken ct)
    {
        var token = await _tokens.GetOrCreateAsync(sandbox.Id, ct);
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "otomo/") { Uid = 1000, Gid = 1000, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "otomo/token")
            {
                Uid = 1000,
                Gid = 1000,
                Mode = UnixFileMode.UserRead,
                DataStream = new MemoryStream(Encoding.ASCII.GetBytes(token)),
            });
        }
        tar.Position = 0;
        await client.Containers.ExtractArchiveToContainerAsync(containerId, new ContainerPathStatParameters { Path = "/run", AllowOverwriteDirWithFile = false }, tar, ct);
    }

    public async Task StopAsync(Sandbox sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var client = await ClientAsync(ct);
        if (await InspectContainerAsync(client, SandboxNames.Container(sandbox.Id), ct) is { State.Running: true } container)
        {
            await client.Containers.StopContainerAsync(container.ID, new ContainerStopParameters { WaitBeforeKillSeconds = 10 }, ct);
        }
    }

    public async Task RemoveContainerAsync(Sandbox sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var client = await ClientAsync(ct);
        await RemoveContainerByNameAsync(client, SandboxNames.Container(sandbox.Id), ct);
    }

    /// <summary>Removes an orphaned container found by reconciliation (its volume stays).</summary>
    public async Task RemoveContainerByIdAsync(string containerId, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        await RemoveContainerByNameAsync(client, containerId, ct);
    }

    private static async Task RemoveContainerByNameAsync(DockerClient client, string nameOrId, CancellationToken ct)
    {
        try
        {
            await client.Containers.RemoveContainerAsync(nameOrId, new ContainerRemoveParameters { Force = true, RemoveVolumes = false }, ct);
        }
        catch (DockerContainerNotFoundException)
        {
            // Already gone.
        }
    }

    public async Task DeleteAsync(Sandbox sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var client = await ClientAsync(ct);
        await RemoveContainerByNameAsync(client, SandboxNames.Container(sandbox.Id), ct);
        try
        {
            await client.Volumes.RemoveAsync(string.IsNullOrEmpty(sandbox.VolumeName) ? SandboxNames.Volume(sandbox.Id) : sandbox.VolumeName, force: true, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already gone.
        }
        try
        {
            await client.Networks.DeleteNetworkAsync(SandboxNames.Network(sandbox.Id), ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
        {
            // Never created (HostPort mode) or still has the server attached; harmless.
        }
        _tokens.Delete(sandbox.Id);
    }

    // ---- images ---------------------------------------------------------------------------------------------------

    public async Task<ImageBuildResult> BuildTemplateImageAsync(SandboxTemplate template, IProgress<string> log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(log);
        var client = await ClientAsync(ct);
        if (string.IsNullOrWhiteSpace(template.DockerfileFragment))
        {
            await EnsureImageAsync(client, template.BaseImage, log, ct);
            return new ImageBuildResult(template.BaseImage, false);
        }
        var tag = SandboxNames.TemplateImage(template.Id, template.Revision);
        if (await ImageExistsAsync(client, tag, ct))
        {
            return new ImageBuildResult(tag, false);
        }
        await EnsureImageAsync(client, template.BaseImage, log, ct);
        using var context = BuildContext(template);
        string? error = null;
        var progress = new Progress<JSONMessage>(m =>
        {
            if (!string.IsNullOrEmpty(m.ErrorMessage) || m.Error is not null)
            {
                error = m.ErrorMessage ?? m.Error?.Message;
            }
            foreach (var line in (m.Stream ?? m.Status ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                log.Report(line.TrimEnd('\r'));
            }
        });
        try
        {
            await client.Images.BuildImageFromDockerfileAsync(new ImageBuildParameters
            {
                Tags = [tag],
                Dockerfile = "Dockerfile",
                Remove = true,
                ForceRemove = true,
                Labels = new Dictionary<string, string>
                {
                    [SandboxNames.ManagedLabel] = "true",
                    [SandboxNames.InstanceLabel] = _tokens.InstanceId,
                    [SandboxNames.TemplateIdLabel] = template.Id.ToString(),
                    [SandboxNames.TemplateRevisionLabel] = template.Revision,
                },
            }, context, null, null, progress, ct);
        }
        catch (DockerApiException ex)
        {
            throw new SandboxProvisioningException(SandboxProvisioningException.ImageBuildFailed, "The template image did not build: " + ex.ResponseBody, ex);
        }
        if (error is not null || !await ImageExistsAsync(client, tag, ct))
        {
            throw new SandboxProvisioningException(SandboxProvisioningException.ImageBuildFailed, "The template image did not build: " + (error ?? "no image was produced."));
        }
        return new ImageBuildResult(tag, true);
    }

    /// <summary>The generated Dockerfile (spec 09 §6.2) as a tar build context.</summary>
    public static string Dockerfile(SandboxTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return $"""
            FROM {template.BaseImage}
            USER root
            {template.DockerfileFragment?.Trim()}
            USER agent
            LABEL {SandboxNames.TemplateIdLabel}={template.Id} {SandboxNames.TemplateRevisionLabel}={template.Revision}

            """;
    }

    private static MemoryStream BuildContext(SandboxTemplate template)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "Dockerfile")
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(Dockerfile(template))),
            });
        }
        tar.Position = 0;
        return tar;
    }

    private static async Task<bool> ImageExistsAsync(DockerClient client, string image, CancellationToken ct)
    {
        try
        {
            await client.Images.InspectImageAsync(image, ct);
            return true;
        }
        catch (DockerImageNotFoundException)
        {
            return false;
        }
        catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>Pulls an image that is not present (base images of templates).</summary>
    private static async Task EnsureImageAsync(DockerClient client, string image, IProgress<string> log, CancellationToken ct)
    {
        if (await ImageExistsAsync(client, image, ct))
        {
            return;
        }
        var colon = image.LastIndexOf(':');
        var slash = image.LastIndexOf('/');
        var (repository, tag) = colon > slash ? (image[..colon], image[(colon + 1)..]) : (image, "latest");
        log.Report($"Pulling {image}");
        try
        {
            await client.Images.CreateImageAsync(new ImagesCreateParameters { FromImage = repository, Tag = tag }, null,
                new Progress<JSONMessage>(m => { if (m.Status is { Length: > 0 } s && m.Progress is null) { log.Report(s); } }), ct);
        }
        catch (DockerApiException ex)
        {
            throw new SandboxProvisioningException(SandboxProvisioningException.ImageBuildFailed, $"The image {image} is not available: {ex.ResponseBody}", ex);
        }
        if (!await ImageExistsAsync(client, image, ct))
        {
            throw new SandboxProvisioningException(SandboxProvisioningException.ImageBuildFailed, $"The image {image} could not be pulled.");
        }
    }

    public async Task<IReadOnlyList<ObservedImage>> ListTemplateImagesAsync(CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        var images = await client.Images.ListImagesAsync(new ImagesListParameters { Filters = Filter("label", SandboxNames.TemplateIdLabel, $"{SandboxNames.InstanceLabel}={_tokens.InstanceId}") }, ct);
        return [.. images.SelectMany(i => (i.RepoTags ?? []).Where(t => t.StartsWith("otomo-tpl-", StringComparison.Ordinal)).Select(tag =>
            new ObservedImage(tag, Guid.TryParse(Get(i.Labels, SandboxNames.TemplateIdLabel), out var id) ? id : Guid.Empty,
                Get(i.Labels, SandboxNames.TemplateRevisionLabel), new DateTimeOffset(DateTime.SpecifyKind(i.Created, DateTimeKind.Utc)))))];
    }

    public async Task RemoveImageAsync(string imageTag, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        try
        {
            await client.Images.DeleteImageAsync(imageTag, new ImageDeleteParameters { Force = false, NoPrune = false }, ct);
        }
        catch (DockerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            // Gone, or still used by a container.
        }
    }

    // ---- observation and sessions -----------------------------------------------------------------------------------

    public async Task<IReadOnlyList<ObservedContainer>> ListManagedAsync(CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        var containers = await client.Containers.ListContainersAsync(new ContainersListParameters { All = true, Filters = Filter("label", $"{SandboxNames.ManagedLabel}=true", $"{SandboxNames.InstanceLabel}={_tokens.InstanceId}") }, ct);
        return [.. containers.Select(c => new ObservedContainer(
            c.ID,
            Guid.TryParse(Get(c.Labels, SandboxNames.SandboxIdLabel), out var sandboxId) ? sandboxId : null,
            Guid.TryParse(Get(c.Labels, SandboxNames.WorkspaceIdLabel), out var workspaceId) ? workspaceId : null,
            c.State,
            Get(c.Labels, SandboxNames.TemplateRevisionLabel),
            c.Image))];
    }

    public ISandboxSession OpenSession(Sandbox sandbox, SandboxRuntimeInfo runtime, Action? onActivity = null)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(runtime);
        var token = _tokens.Get(sandbox.Id) ?? throw new OtomoException("sandbox_unavailable", "The sandbox has no token yet.", 503);
        return new SandboxdClient(sandbox.Id, runtime.Endpoint, token, onActivity);
    }

    /// <summary>The runtime info of a running container (the manager's fast path).</summary>
    public async Task<SandboxRuntimeInfo?> GetRuntimeAsync(Sandbox sandbox, SandboxTemplate template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var client = await ClientAsync(ct);
        return await InspectContainerAsync(client, SandboxNames.Container(sandbox.Id), ct) is { State.Running: true } container
            ? RuntimeInfo(container, sandbox, template)
            : null;
    }

    /// <summary>Docker reports volume sizes only through the slow <c>system df</c>; not used in v1.</summary>
    public Task<long?> GetVolumeSizeAsync(Sandbox sandbox, CancellationToken ct) => Task.FromResult<long?>(null);

    private static T? Get<T>(IDictionary<string, T>? values, string key) where T : class =>
        values is not null && values.TryGetValue(key, out var value) ? value : null;

    /// <summary>An engine filter; several values of one key must all match.</summary>
    private static Dictionary<string, IDictionary<string, bool>> Filter(string key, params string[] values) =>
        new() { [key] = values.ToDictionary(v => v, _ => true) };

    public void Dispose()
    {
        _client?.Dispose();
        _engineLock.Dispose();
        _networkLock.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Container engine {Engine} {Version} found at {Endpoint}.")]
    private partial void LogEngineFound(string engine, string version, string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No container engine found; sandboxes are unavailable: {Error}")]
    private partial void LogEngineMissing(string error);
}
