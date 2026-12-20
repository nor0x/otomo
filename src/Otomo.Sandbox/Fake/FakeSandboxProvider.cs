using System.Collections.Concurrent;
using Otomo.Core;
using Otomo.Core.Entities;


namespace Otomo.Sandbox.Fake;

/// <summary>
/// An in-memory <see cref="ISandboxProvider"/> (spec 09 §5.1): "containers" are records, sessions are
/// <see cref="FakeSandboxSession"/>s that survive stop/start (like a volume) and go away on delete. Counts calls and
/// can fail on purpose.
/// </summary>
public sealed class FakeSandboxProvider : ISandboxProvider
{
    private readonly ConcurrentDictionary<Guid, FakeContainer> _containers = new();
    private readonly ConcurrentDictionary<Guid, FakeSandboxSession> _sessions = new();
    private readonly ConcurrentDictionary<string, ObservedImage> _images = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private int _ensureCalls;
    private int _builds;

    public FakeSandboxProvider(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public SandboxProviderKind Kind => SandboxProviderKind.Docker;

    public EngineStatus EngineStatus { get; set; } = new("Docker", EngineStatus.Available, "fake", "fake://engine");

    /// <summary>Thrown by <see cref="EnsureRunningAsync"/> when set (e.g. a failed health wait).</summary>
    public OtomoException? EnsureFailure { get; set; }

    /// <summary>Thrown by <see cref="BuildTemplateImageAsync"/> when set.</summary>
    public OtomoException? BuildFailure { get; set; }

    /// <summary>Awaited inside <see cref="EnsureRunningAsync"/> (to hold provisioning open in tests).</summary>
    public Func<CancellationToken, Task>? EnsureGate { get; set; }

    /// <summary>Called for every new session (to script files and exec results before the first tool call).</summary>
    public Action<FakeSandboxSession>? ConfigureSession { get; set; }

    public int EnsureCalls => _ensureCalls;

    public int Builds => _builds;

    /// <summary>Launches in order (environment, hostname), for secret and env tests.</summary>
    public ConcurrentQueue<(Guid SandboxId, SandboxLaunch Launch)> Launches { get; } = new();

    private readonly ConcurrentDictionary<string, Guid> _volumeOwners = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> BuildLog { get; } = new();

    public IReadOnlyCollection<Guid> RunningSandboxes => [.. _containers.Where(c => c.Value.State == "running").Select(c => c.Key)];

    public bool HasContainer(Guid sandboxId) => _containers.ContainsKey(sandboxId);

    /// <summary>The session of a sandbox (created on first use, kept until <see cref="DeleteAsync"/>).</summary>
    public FakeSandboxSession Session(Guid sandboxId) => _sessions.GetOrAdd(sandboxId, id =>
    {
        var session = new FakeSandboxSession(id, _time);
        ConfigureSession?.Invoke(session);
        return session;
    });

    /// <summary>Simulates a container that died or was removed outside otomo.</summary>
    public void KillContainer(Guid sandboxId, bool remove = false)
    {
        if (remove)
        {
            _containers.TryRemove(sandboxId, out _);
        }
        else if (_containers.TryGetValue(sandboxId, out var c))
        {
            c.State = "exited";
        }
    }

    /// <summary>Adds a managed container otomo has no row for (an orphan).</summary>
    public void AddOrphan(Guid sandboxId, Guid workspaceId, string state = "running") =>
        _containers[sandboxId] = new FakeContainer("c-" + sandboxId.ToString("N")[..12], workspaceId, state, null, null);

    public Task<EngineStatus> GetEngineStatusAsync(CancellationToken ct) => Task.FromResult(EngineStatus);

    public async Task<SandboxRuntimeInfo> EnsureRunningAsync(Otomo.Core.Entities.Sandbox sandbox, SandboxTemplate template, SandboxLaunch launch,
        IProgress<SandboxProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(launch);
        Interlocked.Increment(ref _ensureCalls);
        RequireEngine();
        if (EnsureGate is { } gate)
        {
            await gate(ct);
        }
        if (EnsureFailure is { } failure)
        {
            throw failure;
        }
        Launches.Enqueue((sandbox.Id, launch));
        // Like Docker: a stopped container with other account mounts is created again (spec 28 §6.5).
        if (launch.Recreate || (_containers.TryGetValue(sandbox.Id, out var old) && old.State != "running" && old.MountRevision != launch.MountRevision))
        {
            _containers.TryRemove(sandbox.Id, out _);
        }
        // Like Docker: the image is built only when a container is created; an existing one keeps its revision.
        if (!_containers.TryGetValue(sandbox.Id, out var container))
        {
            var image = await BuildTemplateImageAsync(template, new Progress<string>(), ct);
            progress?.Report(new SandboxProgress(SandboxStages.Creating));
            container = _containers.GetOrAdd(sandbox.Id, id => new FakeContainer("c-" + id.ToString("N")[..12], sandbox.WorkspaceId, "created", template.Revision, image.ImageTag)
            {
                MountRevision = launch.MountRevision,
            });
        }
        var started = container.State != "running";
        if (started)
        {
            progress?.Report(new SandboxProgress(SandboxStages.Starting));
            container.State = "running";
        }
        progress?.Report(new SandboxProgress(SandboxStages.WaitingForHealth));
        var session = Session(sandbox.Id);
        // Named volumes: a CLI account's sandbox owns its volume; a sandbox that mounts it sees the files the account
        // sandbox wrote under the mount path when it starts (spec 28 §6.5). Not live, unlike Docker.
        if (!string.IsNullOrEmpty(sandbox.VolumeName))
        {
            _volumeOwners[sandbox.VolumeName] = sandbox.Id;
        }
        foreach (var mount in launch.Mounts ?? [])
        {
            if (_volumeOwners.TryGetValue(mount.VolumeName, out var owner) && owner != sandbox.Id)
            {
                session.CopyFrom(Session(owner), mount.Target);
            }
        }
        return new SandboxRuntimeInfo(new Uri($"http://fake-sandbox/{sandbox.Id:N}/"), container.Id, null, container.ImageTag ?? template.BaseImage, container.TemplateRevision ?? template.Revision, started)
        {
            MountRevision = container.MountRevision,
        };
    }

    public Task StopAsync(Otomo.Core.Entities.Sandbox sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        if (_containers.TryGetValue(sandbox.Id, out var c))
        {
            c.State = "exited";
        }
        return Task.CompletedTask;
    }

    public Task RemoveContainerAsync(Otomo.Core.Entities.Sandbox sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        _containers.TryRemove(sandbox.Id, out _);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Otomo.Core.Entities.Sandbox sandbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        _containers.TryRemove(sandbox.Id, out _);
        _sessions.TryRemove(sandbox.Id, out _);
        return Task.CompletedTask;
    }

    public Task<ImageBuildResult> BuildTemplateImageAsync(SandboxTemplate template, IProgress<string> log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(log);
        RequireEngine();
        if (BuildFailure is { } failure)
        {
            throw failure;
        }
        if (string.IsNullOrWhiteSpace(template.DockerfileFragment))
        {
            return Task.FromResult(new ImageBuildResult(template.BaseImage, false));
        }
        var tag = SandboxNames.TemplateImage(template.Id, template.Revision);
        if (_images.ContainsKey(tag))
        {
            return Task.FromResult(new ImageBuildResult(tag, false));
        }
        Interlocked.Increment(ref _builds);
        foreach (var line in new[] { $"FROM {template.BaseImage}", template.DockerfileFragment.Trim(), $"Successfully tagged {tag}" })
        {
            BuildLog.Enqueue(line);
            log.Report(line);
        }
        _images[tag] = new ObservedImage(tag, template.Id, template.Revision, _time.GetUtcNow());
        return Task.FromResult(new ImageBuildResult(tag, true));
    }

    public Task<IReadOnlyList<ObservedContainer>> ListManagedAsync(CancellationToken ct)
    {
        RequireEngine();
        return Task.FromResult<IReadOnlyList<ObservedContainer>>([.. _containers.Select(c => new ObservedContainer(c.Value.Id, c.Key, c.Value.WorkspaceId, c.Value.State, c.Value.TemplateRevision, c.Value.ImageTag))]);
    }

    public Task<IReadOnlyList<ObservedImage>> ListTemplateImagesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ObservedImage>>([.. _images.Values]);

    /// <summary>Adds a template image (for pruning tests).</summary>
    public void AddImage(ObservedImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        _images[image.ImageTag] = image;
    }

    public Task RemoveImageAsync(string imageTag, CancellationToken ct)
    {
        _images.TryRemove(imageTag, out _);
        return Task.CompletedTask;
    }

    public ISandboxSession OpenSession(Otomo.Core.Entities.Sandbox sandbox, SandboxRuntimeInfo runtime, Action? onActivity = null)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var session = Session(sandbox.Id);
        if (onActivity is not null)
        {
            session.OnActivity = onActivity;
        }
        return session;
    }

    public Task<long?> GetVolumeSizeAsync(Otomo.Core.Entities.Sandbox sandbox, CancellationToken ct) => Task.FromResult<long?>(4096);

    private void RequireEngine()
    {
        if (!EngineStatus.IsAvailable)
        {
            throw new OtomoException("sandbox_engine_unavailable", "No container engine is available.", 503);
        }
    }

    private sealed class FakeContainer(string id, Guid? workspaceId, string state, string? templateRevision, string? imageTag)
    {
        public string Id { get; } = id;
        public Guid? WorkspaceId { get; } = workspaceId;
        public string State { get; set; } = state;
        public string? TemplateRevision { get; } = templateRevision;
        public string? ImageTag { get; } = imageTag;
        public string? MountRevision { get; set; }
    }
}
