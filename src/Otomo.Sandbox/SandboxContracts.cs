using System.Net.WebSockets;
using Otomo.Core;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox;

using Sandbox = Otomo.Core.Entities.Sandbox;
using SandboxTemplate = Otomo.Core.Entities.SandboxTemplate;

// The sandbox contracts the rest of otomo uses (spec 09 §5.1).

/// <summary>The backend that runs sandboxes (<c>Docker</c> in v1). Called by <see cref="ISandboxManager"/> only.</summary>
public interface ISandboxProvider
{
    SandboxProviderKind Kind { get; }

    /// <summary>Whether the engine answers; cached, rechecked every 60 s while unavailable (spec 09 §6.1).</summary>
    Task<EngineStatus> GetEngineStatusAsync(CancellationToken ct);

    /// <summary>
    /// Makes the container exist and run (image, volume, container, token, start, health). Idempotent; the manager holds
    /// the per-sandbox lock. First-time setup, startup scripts and the bridge are the manager's (spec 09 §6.3 steps 6–7).
    /// </summary>
    Task<SandboxRuntimeInfo> EnsureRunningAsync(Sandbox sandbox, SandboxTemplate template, SandboxLaunch launch, IProgress<SandboxProgress>? progress, CancellationToken ct);

    /// <summary>Stops the container and keeps it.</summary>
    Task StopAsync(Sandbox sandbox, CancellationToken ct);

    /// <summary>Removes the container and keeps the volume.</summary>
    Task RemoveContainerAsync(Sandbox sandbox, CancellationToken ct);

    /// <summary>Removes container, volume, network and token.</summary>
    Task DeleteAsync(Sandbox sandbox, CancellationToken ct);

    Task<ImageBuildResult> BuildTemplateImageAsync(SandboxTemplate template, IProgress<string> log, CancellationToken ct);

    /// <summary>Managed containers (label <c>io.otomo.managed=true</c>), for reconciliation.</summary>
    Task<IReadOnlyList<ObservedContainer>> ListManagedAsync(CancellationToken ct);

    /// <summary>Template images (label <c>io.otomo.template-id</c>), for pruning.</summary>
    Task<IReadOnlyList<ObservedImage>> ListTemplateImagesAsync(CancellationToken ct);

    Task RemoveImageAsync(string imageTag, CancellationToken ct);

    /// <summary>A sandboxd client for a running sandbox; <paramref name="onActivity"/> runs on every call (for idle tracking).</summary>
    ISandboxSession OpenSession(Sandbox sandbox, SandboxRuntimeInfo runtime, Action? onActivity = null);

    /// <summary>The size of the sandbox's volume, when the engine reports it.</summary>
    Task<long?> GetVolumeSizeAsync(Sandbox sandbox, CancellationToken ct);
}

/// <summary>Used by the rest of otomo: tools, terminal relay, endpoints.</summary>
public interface ISandboxManager
{
    /// <summary>Ensures the agent's sandbox runs (idempotent, per-sandbox lock) and returns a session for it.</summary>
    Task<ISandboxSession> GetSessionAsync(Guid agentId, CancellationToken ct);

    Task<SandboxStatus> GetStatusAsync(Guid sandboxId, CancellationToken ct);

    /// <summary>Updates <c>LastActiveAt</c> (debounced to once per 30 s).</summary>
    void Touch(Guid sandboxId);
}

/// <summary>A typed sandboxd client bound to one running sandbox (spec 09 §5.2). Errors are <see cref="OtomoException"/>s with sandboxd's error code.</summary>
public interface ISandboxSession
{
    Guid SandboxId { get; }

    Task<HealthInfo> HealthAsync(CancellationToken ct);

    Task<ExecResult> ExecAsync(ExecRequest request, CancellationToken ct);

    Task<ProcessInfo> StartProcessAsync(ProcessStartSpec spec, CancellationToken ct);

    Task<ProcessInfo> GetProcessAsync(string processId, CancellationToken ct);

    Task<IReadOnlyList<ProcessInfo>> ListProcessesAsync(CancellationToken ct);

    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadProcessOutputAsync(string processId, ProcessStream stream, long offset, bool follow, CancellationToken ct);

    Task WriteProcessStdinAsync(string processId, Stream input, bool close, CancellationToken ct);

    Task SignalProcessAsync(string processId, string signal, CancellationToken ct);

    Task<FileStat> StatAsync(string path, CancellationToken ct);

    Task<FileListing> ListAsync(string path, int depth, string? glob, CancellationToken ct);

    Task<FileContent> ReadFileAsync(string path, long offset, long? limit, CancellationToken ct);

    Task WriteFileAsync(string path, Stream content, string? mode, CancellationToken ct);

    Task<EditResult> EditFileAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct);

    Task DeleteFileAsync(string path, bool recursive, CancellationToken ct);

    Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct);

    /// <summary>A tar of the file or folder; the caller disposes the stream.</summary>
    Task<Stream> DownloadArchiveAsync(string path, CancellationToken ct);

    Task UploadArchiveAsync(string path, Stream tar, CancellationToken ct);

    Task<IReadOnlyList<ListeningPort>> ListPortsAsync(CancellationToken ct);

    Task<IReadOnlyList<TerminalSessionInfo>> ListTerminalsAsync(CancellationToken ct);

    Task KillTerminalAsync(string session, CancellationToken ct);

    /// <summary>
    /// Opens the terminal WebSocket of a session (spec 09 §5.3); the caller relays and disposes it. A new session runs
    /// <paramref name="command"/> with <paramref name="envFiles"/> (variable → file in the sandbox, spec 28 §5.2).
    /// </summary>
    Task<WebSocket> ConnectTerminalAsync(string session, int cols, int rows, string? command, IReadOnlyDictionary<string, string>? envFiles, CancellationToken ct);

    /// <summary>Forwards an HTTP request to a port inside the sandbox (<c>/v1/proxy/{port}/…</c>).</summary>
    Task<HttpResponseMessage> ProxyAsync(int port, HttpRequestMessage request, CancellationToken ct);

    /// <summary>Opens the host bridge (<c>GET /v1/bridge</c>, spec 09 §5.4); the caller serves it with a <c>BridgeConnection</c>.</summary>
    Task<WebSocket> ConnectBridgeAsync(CancellationToken ct);

    /// <summary>Opens a WebSocket to a port inside the sandbox through the proxy.</summary>
    Task<WebSocket> ConnectProxyWebSocketAsync(int port, string pathAndQuery, IReadOnlyList<string> subProtocols, CancellationToken ct);

    /// <summary>
    /// Starts a process with <c>GET /v1/stdio</c> (spec 09 §5.2) and returns the socket that carries its stdin/stdout as
    /// binary frames. The environment goes in the first frame, never in the URL. Disposing the socket kills the process.
    /// </summary>
    Task<WebSocket> ConnectStdioAsync(StdioSpec spec, CancellationToken ct);

    /// <summary>The sandbox browser (spec 10 §5.1): <c>/v1/browser/*</c> and the screen stream.</summary>
    ISandboxBrowser Browser { get; }
}

/// <summary>
/// The browser in a sandbox (spec 10 §5.1). Everything a page returns is untrusted data. Errors are
/// <see cref="OtomoException"/>s with the service's error code (<c>browser_not_running</c>, <c>browser_unavailable</c>,
/// <c>invalid_url</c>, …).
/// </summary>
public interface ISandboxBrowser
{
    /// <summary>Starts the browser in <paramref name="mode"/> (<see cref="BrowserModes"/>); restarts it when the mode differs.</summary>
    Task<BrowserStartResult> StartAsync(string mode, CancellationToken ct);

    /// <summary>Stops the browser, its service and the display.</summary>
    Task StopAsync(CancellationToken ct);

    Task<BrowserState> StateAsync(CancellationToken ct);

    Task<BrowserNavigateResult> NavigateAsync(BrowserNavigateRequest request, CancellationToken ct);

    Task<BrowserSnapshotResult> SnapshotAsync(BrowserSnapshotRequest request, CancellationToken ct);

    Task<BrowserActResult> ActAsync(BrowserActRequest request, CancellationToken ct);

    /// <summary>A PNG image.</summary>
    Task<byte[]> ScreenshotAsync(BrowserScreenshotRequest request, CancellationToken ct);

    Task<BrowserTabsResult> TabsAsync(BrowserTabsRequest request, CancellationToken ct);

    Task<BrowserEvaluateResult> EvaluateAsync(BrowserEvaluateRequest request, CancellationToken ct);

    Task<BrowserDownloadResult> DownloadAsync(BrowserDownloadRequest request, CancellationToken ct);

    /// <summary>
    /// Opens the screen stream (<c>GET /v1/screen</c>, spec 10 §5.3): binary frames <c>[1][jpeg]</c> from the sandbox,
    /// text frames with <see cref="ScreenInput"/> to it. The caller relays and disposes it.
    /// </summary>
    Task<WebSocket> ConnectScreenAsync(CancellationToken ct);

    /// <summary>
    /// The screen stream for watching only (spec 26 §6.8): input is ignored, and like health checks it does not count as
    /// activity, so a watched sandbox still goes to sleep when nothing else uses it.
    /// </summary>
    Task<WebSocket> WatchScreenAsync(CancellationToken ct);

    /// <summary>
    /// One JPEG of the display, at most <paramref name="maxWidth"/> (≤ 640) px wide (<c>GET /v1/screen/snapshot</c>,
    /// spec 26 §6.8). Never starts the display (<c>display_unavailable</c>, <c>display_not_running</c>) and does not
    /// count as activity.
    /// </summary>
    Task<byte[]> ScreenSnapshotAsync(int maxWidth, CancellationToken ct);
}

/// <summary>A process for <see cref="ISandboxSession.ConnectStdioAsync"/>; <c>Env</c> may hold decrypted secrets and is passed only to this process.</summary>
public sealed record StdioSpec(string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env, string? Cwd = null)
{
    /// <summary>Never prints environment values.</summary>
    public override string ToString() => $"{Command} {string.Join(' ', Args)} (env: {string.Join(", ", Env.Keys)})";
}

/// <summary><c>Status</c>: <c>available</c>, <c>disabled</c> (provider <c>None</c>) or <c>unavailable</c> (no engine found).</summary>
public sealed record EngineStatus(string Provider, string Status, string? Version = null, string? Endpoint = null, string? Error = null)
{
    public const string Available = "available";
    public const string Disabled = "disabled";
    public const string Unavailable = "unavailable";

    public bool IsAvailable => Status == Available;
}

/// <summary>What a container needs beyond the entities: resolved environment (secrets decrypted) and the agent's slug.</summary>
public sealed record SandboxLaunch(string Hostname, IReadOnlyDictionary<string, string> Environment, bool Recreate = false)
{
    /// <summary>Where <c>Sandbox.VolumeName</c> is mounted: the agent's home, or <c>/otomo/accounts/&lt;cli&gt;</c> for an account sandbox (spec 28 §6.6).</summary>
    public string VolumeTarget { get; init; } = SandboxdApi.HomePath;

    /// <summary>Further volumes: the CLI accounts the sandbox uses (spec 28 §6.5).</summary>
    public IReadOnlyList<SandboxMount> Mounts { get; init; } = [];

    /// <summary>
    /// Hash of <see cref="Mounts"/>, kept on the container as a label. A stopped container with another revision is
    /// created again; a running one keeps its mounts until <see cref="Recreate"/>.
    /// </summary>
    public string? MountRevision => SandboxMount.Revision(Mounts);
}

/// <summary>A volume mounted into a sandbox container besides its own (spec 28 §6.5).</summary>
public sealed record SandboxMount(string VolumeName, string Target, bool ReadOnly)
{
    /// <summary>SHA-256 (hex, 64) of the sorted mounts; null for none.</summary>
    public static string? Revision(IReadOnlyList<SandboxMount> mounts)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        if (mounts.Count == 0)
        {
            return null;
        }
        var text = string.Join('\n', mounts.OrderBy(m => m.Target, StringComparer.Ordinal).Select(m => $"{m.VolumeName}|{m.Target}|{(m.ReadOnly ? "ro" : "rw")}"));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }
}

/// <summary>Where sandboxd of a running sandbox answers.</summary>
/// <summary><c>Started</c>: this call started the container (it was not running before), so the startup script runs.</summary>
public sealed record SandboxRuntimeInfo(Uri Endpoint, string? ContainerId, int? HostPort, string ImageTag, string TemplateRevision, bool Started = true)
{
    /// <summary>The container's account mounts (spec 28 §6.5); null when it has none.</summary>
    public string? MountRevision { get; init; }
}

public static class SandboxStages
{
    public const string Building = "building";
    public const string Creating = "creating";
    public const string Starting = "starting";
    public const string WaitingForHealth = "health";
    public const string Setup = "setup";
    public const string Ready = "ready";
}

public sealed record SandboxProgress(string Stage, string? Message = null);

/// <summary><c>Built</c> is false when the image existed or the template has no Dockerfile fragment.</summary>
public sealed record ImageBuildResult(string ImageTag, bool Built);

/// <summary>A managed container. <c>State</c>: <c>running</c>, <c>exited</c>, <c>created</c>, ... (engine words).</summary>
public sealed record ObservedContainer(string ContainerId, Guid? SandboxId, Guid? WorkspaceId, string State, string? TemplateRevision, string? ImageTag)
{
    public bool IsRunning => State == "running";
}

/// <summary>A template image with the last time a container used it (from the engine or the image's creation).</summary>
public sealed record ObservedImage(string ImageTag, Guid TemplateId, string? TemplateRevision, DateTimeOffset CreatedAt);

/// <summary>A file read: <paramref name="Data"/> starts at <paramref name="Offset"/> of a file of <paramref name="TotalSize"/> bytes.</summary>
public sealed record FileContent(byte[] Data, long Offset, long TotalSize);

public sealed record FileListing(IReadOnlyList<FileStat> Entries, bool Truncated);
