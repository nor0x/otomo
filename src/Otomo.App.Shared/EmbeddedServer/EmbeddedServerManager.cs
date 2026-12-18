using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// Starts and supervises the bundled <c>otomo-server</c> on desktop (D2, spec 21 §5.4): the server of the profile
/// <c>local</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Start: a free loopback port and a new <c>ote_</c> token per app run, written to
/// <c>&lt;appdata&gt;/embedded.token</c> (0600); <c>otomo-server --mode embedded --data-dir &lt;appdata&gt; --urls
/// http://127.0.0.1:&lt;port&gt; --embedded-token-file &lt;file&gt; --parent-pid &lt;app&gt;</c>; output to
/// <see cref="RecentOutput"/>; <c>/health/ready</c> polled for up to 60 s.</item>
/// <item>Crash: restarted on the same port (when still free) with the same token, so the SPA reconnects by itself, up
/// to 3 times within 5 minutes; the next exit is <see cref="EmbeddedServerState.Crashed"/>.</item>
/// <item>Stop: <c>POST /api/internal/shutdown</c> with the token, up to 30 s for the exit, then kill.</item>
/// <item>Keep running (<c>desktop.json</c>): started without <c>--parent-pid</c>, recorded in <c>embedded.json</c>;
/// <see cref="QuitAsync"/> leaves it running and the next app run reconnects to it. A live server in
/// <c>embedded.json</c> is reconnected to whatever the setting says, so two servers never share the data folder.</item>
/// <item>Allow other devices to connect (<c>desktop.json</c>, D48): the server listens on <c>0.0.0.0:&lt;port&gt;</c> with
/// <c>--public-base-url</c>, while the app keeps talking to it on <c>127.0.0.1:&lt;port&gt;</c>; when the port is taken it
/// runs on a loopback port (<see cref="SharingState.PortInUse"/>). <see cref="ApplySettingsAsync"/> saves the settings and
/// restarts the server only when the running one does not match them; a kept server that does not match is restarted
/// at reconnect.</item>
/// </list>
/// While <see cref="EmbeddedServerState.Running"/>, <see cref="ActiveConnection"/> is the server with profile
/// <see cref="LocalProfileId"/>; it is cleared when the server is stopped or has crashed (only while it is the local
/// connection). When a remote profile becomes active, <see cref="ReleaseAsync"/> stops the server, or leaves a server the
/// user keeps running for the next start (spec 21 §9.1, D41). The token appears in no log, exception,
/// <see cref="RecentOutput"/> or <c>embedded.json</c>.
/// </remarks>
public sealed partial class EmbeddedServerManager : ILocalServerControl, Updates.IServerStopForUpdate, IDisposable
{
    public const string LocalProfileId = "local";
    public const string TokenFileName = "embedded.token";
    public const string InfoFileName = "embedded.json";
    public const string SettingsFileName = "desktop.json";
    public const int RecentOutputCapacity = 500;
    public const int MaxRestarts = 3;
    public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(5);

    private readonly IServerProcessLauncher _launcher;
    private readonly IEmbeddedServerClient _client;
    private readonly IEmbeddedServerFiles _files;
    private readonly ILoopbackPorts _ports;
    private readonly ActiveConnection _connection;
    private readonly TimeProvider _time;
    private readonly ILogger<EmbeddedServerManager> _logger;
    private readonly RecentOutput _output = new(RecentOutputCapacity);
    private readonly Lock _lock = new();
    // Serializes everything that starts, restarts or stops the process.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposed = new();
    private readonly List<DateTimeOffset> _restarts = [];

    private EmbeddedServerState _state = EmbeddedServerState.Stopped;
    private EmbeddedServerFailure _failure = EmbeddedServerFailure.None;
    private Uri? _baseUrl;
    private Task _startTask = Task.CompletedTask;
    private CancellationTokenSource? _startCts;

    // Guarded by _gate.
    private string? _token;
    private int? _port;
    private IServerProcess? _process;
    private Uri? _processUrl;
    private bool _processWatchesParent;
    // How the running process was started (D48): what the settings asked for, and whether it listens on every interface.
    private bool _sharingWanted;
    private bool _boundToAll;
    private string? _publicBaseUrl;
    // Set by ReleaseAsync until the next start: what is left (a kept server, its embedded.json) is not this run's to stop.
    private bool _released;

    public EmbeddedServerManager(IAppDataFolder appData, IServerProcessLauncher launcher, IEmbeddedServerClient client,
        IEmbeddedServerFiles files, ILoopbackPorts ports, ActiveConnection connection, TimeProvider time,
        ILogger<EmbeddedServerManager> logger)
    {
        ArgumentNullException.ThrowIfNull(appData);
        DataDirectory = Path.GetFullPath(appData.Path);
        _launcher = launcher;
        _client = client;
        _files = files;
        _ports = ports;
        _connection = connection;
        _time = time;
        _logger = logger;
    }

    /// <summary>The server's state; <see cref="StateChanged"/> reports each change.</summary>
    public EmbeddedServerState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>Why the server is <see cref="EmbeddedServerState.Crashed"/>; <see cref="EmbeddedServerFailure.None"/> otherwise.</summary>
    public EmbeddedServerFailure Failure
    {
        get
        {
            lock (_lock)
            {
                return _failure;
            }
        }
    }

    /// <summary><c>http://127.0.0.1:&lt;port&gt;/</c> while running (and while it restarts after a crash), else null.</summary>
    public Uri? BaseUrl
    {
        get
        {
            lock (_lock)
            {
                return _baseUrl;
            }
        }
    }

    /// <summary>Whether the server serves other devices now (D48).</summary>
    public SharingState Sharing
    {
        get
        {
            lock (_lock)
            {
                return _state != EmbeddedServerState.Running ? SharingState.Stopped
                    : _boundToAllSnapshot ? SharingState.On
                    : _sharingWantedSnapshot ? SharingState.PortInUse
                    : SharingState.Off;
            }
        }
    }

    // Copies of _boundToAll and _sharingWanted under _lock, for readers that do not hold the gate.
    private bool _boundToAllSnapshot;
    private bool _sharingWantedSnapshot;

    /// <summary>The app-data folder: the server's data folder and the app's files (spec 00 §5).</summary>
    public string DataDirectory { get; }

    /// <summary>The last 500 lines the server wrote (and the manager's own notes about it), for the error screen.</summary>
    public IReadOnlyList<string> RecentOutput => _output.Snapshot();

    /// <summary>Raised on every state change, on any thread.</summary>
    public event EventHandler<EmbeddedServerState>? StateChanged;

    private string TokenPath => Path.Combine(DataDirectory, TokenFileName);

    private string InfoPath => Path.Combine(DataDirectory, InfoFileName);

    private string SettingsPath => Path.Combine(DataDirectory, SettingsFileName);

    /// <summary>
    /// Starts the server, or reconnects to one kept running; returns once it runs or has failed (see <see cref="State"/>).
    /// Idempotent: while running it returns at once, while starting it waits for that start. After a failure it starts
    /// again (the error screen's "Restart"). <paramref name="ct"/> stops the waiting, not the start.
    /// </summary>
    public Task StartAsync(CancellationToken ct)
    {
        Task start;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            if (_state == EmbeddedServerState.Running)
            {
                return Task.CompletedTask;
            }
            if (_startTask.IsCompleted)
            {
                _startCts?.Dispose();
                _startCts = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
                var token = _startCts.Token;
                _startTask = Task.Run(() => StartCoreAsync(token), CancellationToken.None);
            }
            start = _startTask;
        }
        return start.WaitAsync(ct);
    }

    /// <summary>
    /// Stops the server: <c>POST /api/internal/shutdown</c>, up to 30 s for it to exit, then kill. A start in progress
    /// is cancelled. Afterwards the state is <see cref="EmbeddedServerState.Stopped"/> and there is no active connection.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            _startCts?.Cancel();
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process is { } process)
            {
                _process = null;
                await ShutDownAsync(process, _processUrl, ct).ConfigureAwait(false);
            }
            await DeleteRunFilesAsync(ct).ConfigureAwait(false);
            SetState(EmbeddedServerState.Stopped, EmbeddedServerFailure.None, baseUrl: null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The app quits: with "Keep the server running when the app is closed" set, a server running without a parent
    /// watch is left running for the next app run (<c>embedded.json</c>); otherwise it is stopped (<see cref="StopAsync"/>).
    /// </summary>
    public async Task QuitAsync(CancellationToken ct)
    {
        var settings = await ReadSettingsAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        bool keep;
        try
        {
            if (_released && _process is null)
            {
                // A remote profile is active: nothing of this app run is to stop, and a kept server stays recorded.
                return;
            }
            keep = settings.KeepServerRunning && _process is not null && !_processWatchesParent && State == EmbeddedServerState.Running;
            if (keep)
            {
                LogLeftRunning(_logger, _process!.Id);
            }
        }
        finally
        {
            _gate.Release();
        }
        if (!keep)
        {
            await StopAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The app is about to be updated (spec 24 §6.3): stops the server this run supervises and also a server an earlier
    /// run kept running (it may run from the files the update replaces), whatever "Keep the server running" says. True
    /// when this run's server was running, so <see cref="ResumeAfterFailedUpdateAsync"/> knows to start it again.
    /// </summary>
    public async Task<bool> StopForUpdateAsync(CancellationToken ct)
    {
        bool wasRunning;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            wasRunning = _process is not null;
            if (!wasRunning && await FindKeptServerAsync(ct).ConfigureAwait(false) is { } kept)
            {
                Note($"Stopping the otomo-server that kept running (process {kept.Process.Id}) for an app update.");
                var token = _token;
                _token = kept.Token;
                try
                {
                    await ShutDownAsync(kept.Process, kept.Url, ct).ConfigureAwait(false);
                }
                finally
                {
                    _token = token;
                }
                await DeleteRunFilesAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
        if (wasRunning)
        {
            await StopAsync(ct).ConfigureAwait(false);
        }
        return wasRunning;
    }

    /// <summary>The updater could not be started after <see cref="StopForUpdateAsync"/>: the app keeps running, so does its server.</summary>
    public Task ResumeAfterFailedUpdateAsync(CancellationToken ct) => StartAsync(ct);

    /// <summary>
    /// A remote profile becomes active (spec 21 §9.1, D41): a server this app run started or reconnected to is
    /// stopped, unless "Keep the server running" is on and it runs without a parent watch; then it is left running
    /// without supervision, with <c>embedded.json</c> and the token file, and the next <see cref="StartAsync"/>
    /// reconnects to it. Without a process (nothing started yet, or it crashed) nothing is touched, so a server an
    /// earlier app run kept running stays recorded. Afterwards the state is <see cref="EmbeddedServerState.Stopped"/>
    /// and the local connection is cleared; <see cref="QuitAsync"/> then leaves everything as it is.
    /// </summary>
    public async Task ReleaseAsync(CancellationToken ct)
    {
        var settings = await ReadSettingsAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            _startCts?.Cancel();
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process is null)
            {
                _released = true;
                if (State != EmbeddedServerState.Stopped)
                {
                    SetState(EmbeddedServerState.Stopped, EmbeddedServerFailure.None, baseUrl: null);
                }
                return;
            }
            if (settings.KeepServerRunning && !_processWatchesParent && State == EmbeddedServerState.Running)
            {
                // Its supervision ends: SuperviseAsync returns when this process exits, because it is no longer _process.
                LogLeftRunning(_logger, _process.Id);
                Note($"Left otomo-server running for the next start (process {_process.Id}); another server profile is active.");
                _process = null;
                _processUrl = null;
                _released = true;
                SetState(EmbeddedServerState.Stopped, EmbeddedServerFailure.None, baseUrl: null);
                return;
            }
        }
        finally
        {
            _gate.Release();
        }
        await StopAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The desktop settings as <c>desktop.json</c> has them (defaults when it is missing or broken).</summary>
    public Task<DesktopSettings> GetSettingsAsync(CancellationToken ct) => ReadSettingsAsync(ct);

    /// <summary>
    /// Saves the desktop settings (D48) and, while this app run's server is running, restarts it when it does not match
    /// them: sharing turned on or off, another port or address while sharing is on, sharing on but the port was taken at
    /// the last start (a new try), or keep-running turned on for a server that watches the app's process. Turning
    /// keep-running off needs no restart: <see cref="QuitAsync"/> reads the setting. A restart keeps the token and does
    /// not count against the crash budget. Returns once the server runs again (or has failed, see <see cref="State"/>).
    /// </summary>
    public async Task ApplySettingsAsync(DesktopSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _files.CreateDirectoryAsync(DataDirectory, ct).ConfigureAwait(false);
            await _files.WriteTextAsync(SettingsPath, JsonSerializer.Serialize(settings, EmbeddedServerJsonContext.Default.DesktopSettings), ct).ConfigureAwait(false);
            if (_process is not { } process || State != EmbeddedServerState.Running || !NeedsRestart(settings))
            {
                return;
            }
            LogRestartingForSettings(_logger, process.Id);
            Note("Restarting otomo-server for the changed settings.");
            _process = null;
            await ShutDownAsync(process, _processUrl, ct).ConfigureAwait(false);
            await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
            SetState(EmbeddedServerState.Starting, EmbeddedServerFailure.None, BaseUrl);
            await LaunchUntilReadyAsync(_disposed.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Whether the owner of the running server has a password (<c>GET /api/me</c> with the embedded token); null when no
    /// local server runs or it did not answer.
    /// </summary>
    public async Task<bool?> OwnerHasPasswordAsync(CancellationToken ct)
    {
        Uri? url;
        string? token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            url = State == EmbeddedServerState.Running && _process is not null ? _processUrl : null;
            token = _token;
        }
        finally
        {
            _gate.Release();
        }
        return url is null || token is null ? null : await _client.OwnerHasPasswordAsync(url, token, ct).ConfigureAwait(false);
    }

    private bool NeedsRestart(DesktopSettings settings) =>
        settings.AllowOtherDevices != _sharingWanted
        || (settings.AllowOtherDevices && (!_boundToAll || settings.Port != _port || !string.Equals(settings.PublicBaseUrl, _publicBaseUrl, StringComparison.Ordinal)))
        || (settings.KeepServerRunning && _processWatchesParent);

    /// <summary>Cancels a start in progress. The process is left alone: quitting goes through <see cref="QuitAsync"/>.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed.IsCancellationRequested)
            {
                return;
            }
            _disposed.Cancel();
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (State == EmbeddedServerState.Running)
            {
                return;
            }
            _released = false;
            _restarts.Clear();
            SetState(EmbeddedServerState.Starting, EmbeddedServerFailure.None, BaseUrl);
            if (_process is null && await TryReconnectAsync(ct).ConfigureAwait(false))
            {
                return;
            }
            await LaunchUntilReadyAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped (StopAsync sets the state) or disposed.
        }
#pragma warning disable CA1031 // A background start must end in a state the error screen can show, never in an unobserved exception.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogStartFailed(_logger, e.GetType().Name);
            await FailAsync(EmbeddedServerFailure.StartFailed).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Launches until the server is ready, restarting after early exits while the restart budget allows. Holds the gate.</summary>
    private async Task LaunchUntilReadyAsync(CancellationToken ct)
    {
        while (true)
        {
            var outcome = await LaunchOnceAsync(ct).ConfigureAwait(false);
            switch (outcome)
            {
                case LaunchOutcome.Ready:
                    return;
                case LaunchOutcome.Exited when TryRecordRestart():
                    continue;
                case LaunchOutcome.Exited:
                    await FailAsync(EmbeddedServerFailure.CrashedTooOften).ConfigureAwait(false);
                    return;
                case LaunchOutcome.NotFound:
                    await FailAsync(EmbeddedServerFailure.NotFound).ConfigureAwait(false);
                    return;
                case LaunchOutcome.NotReady:
                    await FailAsync(EmbeddedServerFailure.NotReady).ConfigureAwait(false);
                    return;
                default:
                    await FailAsync(EmbeddedServerFailure.StartFailed).ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task<LaunchOutcome> LaunchOnceAsync(CancellationToken ct)
    {
        var settings = await ReadSettingsAsync(ct).ConfigureAwait(false);
        await _files.CreateDirectoryAsync(DataDirectory, ct).ConfigureAwait(false);
        _token ??= NewToken();
        // Other devices: the fixed port on every interface, or, when it is taken, a loopback port as without sharing (D48).
        var all = settings.AllowOtherDevices && _ports.IsFreeOnAllInterfaces(settings.Port);
        if (settings.AllowOtherDevices && !all)
        {
            LogPortInUse(_logger, settings.Port);
            Note($"Port {settings.Port} is in use: other devices cannot connect until it is free.");
        }
        var port = all ? settings.Port : _port is int previous && _ports.IsFree(previous) ? previous : _ports.Allocate();
        _port = port;
        var url = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
        await _files.WriteSecretAsync(TokenPath, _token, ct).ConfigureAwait(false);

        List<string> arguments =
        [
            "--mode", "embedded",
            "--data-dir", DataDirectory,
            "--urls", all ? $"http://0.0.0.0:{port.ToString(CultureInfo.InvariantCulture)}" : url.GetLeftPart(UriPartial.Authority),
            "--embedded-token-file", TokenPath,
        ];
        var publicBaseUrl = all ? settings.PublicBaseUrl : null;
        if (publicBaseUrl is not null)
        {
            arguments.AddRange(["--public-base-url", publicBaseUrl]);
        }
        if (!settings.KeepServerRunning)
        {
            arguments.AddRange(["--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)]);
        }

        IServerProcess process;
        try
        {
            process = _launcher.Start(arguments, _output.Add);
        }
        catch (EmbeddedServerNotFoundException e)
        {
            LogNotFound(_logger, e.Message);
            Note("otomo-server was not found in this installation.");
            return LaunchOutcome.NotFound;
        }
#pragma warning disable CA1031 // Whatever the platform throws when it cannot start a process ends as StartFailed.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogLaunchFailed(_logger, e);
            Note("otomo-server could not be started.");
            return LaunchOutcome.StartFailed;
        }

        _process = process;
        _processUrl = url;
        _processWatchesParent = !settings.KeepServerRunning;
        SetLaunchFacts(settings.AllowOtherDevices, all, publicBaseUrl);
        LogLaunched(_logger, process.Id, port, settings.KeepServerRunning, all);
        Note($"otomo-server started (process {process.Id}, port {port}).");

        var ready = await WaitUntilReadyAsync(process, url, ct).ConfigureAwait(false);
        switch (ready)
        {
            case LaunchOutcome.Ready:
                if (settings.KeepServerRunning)
                {
                    var info = new EmbeddedServerInfo(port, TokenPath, process.Id, all, publicBaseUrl);
                    await _files.WriteTextAsync(InfoPath, JsonSerializer.Serialize(info, EmbeddedServerJsonContext.Default.EmbeddedServerInfo), ct).ConfigureAwait(false);
                }
                else
                {
                    await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
                }
                SetRunning(url);
                _ = SuperviseAsync(process);
                return LaunchOutcome.Ready;
            case LaunchOutcome.Exited:
                var code = await process.Exited.ConfigureAwait(false);
                LogExitedEarly(_logger, process.Id, code);
                Note($"otomo-server exited before it was ready (exit code {FormatCode(code)}).");
                break;
            default:
                LogNotReady(_logger, process.Id, (int)ReadyTimeout.TotalSeconds);
                Note($"otomo-server was not ready within {(int)ReadyTimeout.TotalSeconds} s and was stopped.");
                await KillAsync(process, ct).ConfigureAwait(false);
                break;
        }
        _process = null;
        process.Dispose();
        return ready;
    }

    private async Task<LaunchOutcome> WaitUntilReadyAsync(IServerProcess process, Uri url, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            if (process.Exited.IsCompleted)
            {
                return LaunchOutcome.Exited;
            }
            if (await _client.IsReadyAsync(url, ct).ConfigureAwait(false))
            {
                return LaunchOutcome.Ready;
            }
            if (_time.GetElapsedTime(started) >= ReadyTimeout)
            {
                return LaunchOutcome.NotReady;
            }
            await Task.WhenAny(process.Exited, Task.Delay(ReadyPollInterval, _time, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Waits for a running server's exit; an exit nobody asked for is a crash.</summary>
    private async Task SuperviseAsync(IServerProcess process)
    {
        int? code;
        try
        {
            code = await process.Exited.WaitAsync(_disposed.Token).ConfigureAwait(false);
            await _gate.WaitAsync(_disposed.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        CancellationToken ct;
        try
        {
            if (!ReferenceEquals(_process, process))
            {
                return; // Stopped on purpose.
            }
            _process = null;
            process.Dispose();
            LogCrashed(_logger, process.Id, code);
            Note($"otomo-server stopped unexpectedly (exit code {FormatCode(code)}).");
            if (!TryRecordRestart())
            {
                await FailAsync(EmbeddedServerFailure.CrashedTooOften).ConfigureAwait(false);
                return;
            }
            lock (_lock)
            {
                _startCts?.Dispose();
                _startCts = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
                ct = _startCts.Token;
            }
            SetState(EmbeddedServerState.Starting, EmbeddedServerFailure.None, BaseUrl);
            await LaunchUntilReadyAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped or disposed while restarting.
        }
#pragma warning disable CA1031 // Fire and forget: end in a state the error screen can show.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogStartFailed(_logger, e.GetType().Name);
            await FailAsync(EmbeddedServerFailure.StartFailed).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// A server an earlier app run kept running (<c>embedded.json</c>) that provably belongs to this app: its process lives,
    /// answers <c>/health/ready</c> and accepts the token file's token. Anything else is forgotten (the file deleted), never
    /// killed. Holds the gate.
    /// </summary>
    private async Task<KeptServer?> FindKeptServerAsync(CancellationToken ct)
    {
        var json = await _files.ReadTextAsync(InfoPath, ct).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }
        EmbeddedServerInfo? info;
        try
        {
            info = JsonSerializer.Deserialize(json, EmbeddedServerJsonContext.Default.EmbeddedServerInfo);
        }
        catch (JsonException)
        {
            info = null;
        }
        // Only the app's own token file counts, whatever the file names.
        if (info is null || info.Port is < 1 or > 65535 || info.Pid <= 0 || !IsTokenPath(info.TokenFile))
        {
            LogInfoIgnored(_logger);
            await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
            return null;
        }
        var token = (await _files.ReadTextAsync(TokenPath, ct).ConfigureAwait(false))?.Trim();
        var process = _launcher.Attach(info.Pid);
        if (process is null || token is null || !token.StartsWith("ote_", StringComparison.Ordinal))
        {
            process?.Dispose();
            LogKeptServerGone(_logger, info.Pid);
            await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
            return null;
        }
        var url = new Uri($"http://127.0.0.1:{info.Port.ToString(CultureInfo.InvariantCulture)}/");
        if (!await _client.IsReadyAsync(url, ct).ConfigureAwait(false) || !await _client.AcceptsTokenAsync(url, token, ct).ConfigureAwait(false))
        {
            // Not provably ours: never kill it, start a new server instead.
            process.Dispose();
            LogKeptServerNotAnswering(_logger, info.Pid, info.Port);
            await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
            return null;
        }
        return new KeptServer(info, process, url, token);
    }

    private sealed record KeptServer(EmbeddedServerInfo Info, IServerProcess Process, Uri Url, string Token);

    /// <summary>Reconnects to a server an earlier app run kept running (<c>embedded.json</c>). Holds the gate.</summary>
    private async Task<bool> TryReconnectAsync(CancellationToken ct)
    {
        if (await FindKeptServerAsync(ct).ConfigureAwait(false) is not var (info, process, url, token))
        {
            return false;
        }
        var settings = await ReadSettingsAsync(ct).ConfigureAwait(false);
        if (!Matches(info, settings))
        {
            // Ours (it took the token), but started for other desktop settings: stop it and start one that matches (D48).
            LogKeptServerMismatch(_logger, process.Id);
            Note($"Restarting the otomo-server that kept running (process {process.Id}): the settings changed.");
            _token = token;
            await ShutDownAsync(process, url, ct).ConfigureAwait(false);
            await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
            _token = null;
            return false;
        }
        _token = token;
        _port = info.Port;
        _process = process;
        _processUrl = url;
        _processWatchesParent = false;
        SetLaunchFacts(settings.AllowOtherDevices, info.AllowOtherDevices, info.PublicBaseUrl);
        LogReconnected(_logger, process.Id, info.Port);
        Note($"Reconnected to the otomo-server that kept running (process {process.Id}, port {info.Port}).");
        SetRunning(url);
        _ = SuperviseAsync(process);
        return true;
    }

    private static bool Matches(EmbeddedServerInfo info, DesktopSettings settings) =>
        info.AllowOtherDevices == settings.AllowOtherDevices
        && (!settings.AllowOtherDevices
            || (info.Port == settings.Port && string.Equals(info.PublicBaseUrl, settings.PublicBaseUrl, StringComparison.Ordinal)));

    private void SetLaunchFacts(bool wanted, bool all, string? publicBaseUrl)
    {
        _sharingWanted = wanted;
        _boundToAll = all;
        _publicBaseUrl = publicBaseUrl;
        lock (_lock)
        {
            _sharingWantedSnapshot = wanted;
            _boundToAllSnapshot = all;
        }
    }

    private bool IsTokenPath(string? path)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && string.Equals(Path.GetFullPath(path), TokenPath, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private async Task ShutDownAsync(IServerProcess process, Uri? url, CancellationToken ct)
    {
        LogStopping(_logger, process.Id);
        try
        {
            var asked = url is not null && _token is not null
                && await _client.RequestShutdownAsync(url, _token, ct).ConfigureAwait(false);
            if (asked)
            {
                try
                {
                    await process.Exited.WaitAsync(ShutdownTimeout, _time, ct).ConfigureAwait(false);
                    LogStopped(_logger, process.Id);
                    return;
                }
                catch (TimeoutException)
                {
                    LogShutdownTimedOut(_logger, process.Id, (int)ShutdownTimeout.TotalSeconds);
                }
            }
            else
            {
                LogShutdownRefused(_logger, process.Id);
            }
            await KillAsync(process, ct).ConfigureAwait(false);
        }
        finally
        {
            process.Dispose();
        }
    }

    private async Task KillAsync(IServerProcess process, CancellationToken ct)
    {
        process.Kill();
        try
        {
            await process.Exited.WaitAsync(KillTimeout, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogKillTimedOut(_logger, process.Id);
        }
    }

    private async Task DeleteRunFilesAsync(CancellationToken ct)
    {
        await _files.DeleteAsync(InfoPath, ct).ConfigureAwait(false);
        await _files.DeleteAsync(TokenPath, ct).ConfigureAwait(false);
    }

    private async Task<DesktopSettings> ReadSettingsAsync(CancellationToken ct)
    {
        var json = await _files.ReadTextAsync(SettingsPath, ct).ConfigureAwait(false);
        if (json is null)
        {
            return DesktopSettings.Default;
        }
        try
        {
            return JsonSerializer.Deserialize(json, EmbeddedServerJsonContext.Default.DesktopSettings) ?? DesktopSettings.Default;
        }
        catch (JsonException)
        {
            LogSettingsIgnored(_logger, SettingsFileName);
            return DesktopSettings.Default;
        }
    }

    /// <summary>True if one more restart fits into the window (3 within 5 minutes), and records it.</summary>
    private bool TryRecordRestart()
    {
        var now = _time.GetUtcNow();
        _restarts.RemoveAll(t => now - t >= RestartWindow);
        if (_restarts.Count >= MaxRestarts)
        {
            return false;
        }
        _restarts.Add(now);
        LogRestarting(_logger, _restarts.Count, MaxRestarts);
        Note($"Restarting otomo-server ({_restarts.Count} of {MaxRestarts} within {(int)RestartWindow.TotalMinutes} minutes).");
        return true;
    }

    private async Task FailAsync(EmbeddedServerFailure failure)
    {
        if (failure == EmbeddedServerFailure.CrashedTooOften)
        {
            LogGaveUp(_logger, MaxRestarts, (int)RestartWindow.TotalMinutes);
        }
        // The token is dead with the server; "Restart" writes it again.
        await _files.DeleteAsync(TokenPath, CancellationToken.None).ConfigureAwait(false);
        SetState(EmbeddedServerState.Crashed, failure, baseUrl: null);
    }

    private void SetRunning(Uri url)
    {
        _connection.Set(new NativeConnection(url.GetLeftPart(UriPartial.Authority), _token, LocalProfileId));
        LogReady(_logger, url.Port);
        SetState(EmbeddedServerState.Running, EmbeddedServerFailure.None, url);
    }

    private void SetState(EmbeddedServerState state, EmbeddedServerFailure failure, Uri? baseUrl)
    {
        if (state is EmbeddedServerState.Stopped or EmbeddedServerState.Crashed)
        {
            _connection.ClearIfProfile(LocalProfileId);
        }
        bool changed;
        lock (_lock)
        {
            changed = _state != state;
            _state = state;
            _failure = failure;
            _baseUrl = baseUrl;
        }
        if (changed)
        {
            StateChanged?.Invoke(this, state);
        }
    }

    private void Note(string line) => _output.Add($"[otomo app] {line}");

    private static string FormatCode(int? code) => code?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    /// <summary><c>ote_</c> + 32 random bytes, base64url (spec 03 §5.5).</summary>
    public static string NewToken() => "ote_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private enum LaunchOutcome
    {
        Ready,
        Exited,
        NotReady,
        NotFound,
        StartFailed,
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "otomo-server started as process {ProcessId} on port {Port} (keep running: {KeepRunning}, other devices: {OtherDevices})")]
    private static partial void LogLaunched(ILogger logger, int processId, int port, bool keepRunning, bool otherDevices);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Port {Port} is in use: the embedded server runs on loopback only, other devices cannot connect")]
    private static partial void LogPortInUse(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarting the embedded server (process {ProcessId}) for the changed desktop settings")]
    private static partial void LogRestartingForSettings(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The embedded server kept running (process {ProcessId}) was started for other desktop settings; restarting it")]
    private static partial void LogKeptServerMismatch(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The embedded server is ready on port {Port}")]
    private static partial void LogReady(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Message}")]
    private static partial void LogNotFound(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "otomo-server could not be started")]
    private static partial void LogLaunchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Starting the embedded server failed ({ExceptionType})")]
    private static partial void LogStartFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "otomo-server (process {ProcessId}) exited before it was ready, exit code {ExitCode}")]
    private static partial void LogExitedEarly(ILogger logger, int processId, int? exitCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "otomo-server (process {ProcessId}) was not ready within {Seconds} s; killing it")]
    private static partial void LogNotReady(ILogger logger, int processId, int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "otomo-server (process {ProcessId}) stopped unexpectedly, exit code {ExitCode}")]
    private static partial void LogCrashed(ILogger logger, int processId, int? exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarting the embedded server ({Restart} of {MaxRestarts})")]
    private static partial void LogRestarting(ILogger logger, int restart, int maxRestarts);

    [LoggerMessage(Level = LogLevel.Error, Message = "The embedded server crashed after {MaxRestarts} restarts within {Minutes} minutes; not restarting it again")]
    private static partial void LogGaveUp(ILogger logger, int maxRestarts, int minutes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopping the embedded server (process {ProcessId})")]
    private static partial void LogStopping(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The embedded server (process {ProcessId}) has stopped")]
    private static partial void LogStopped(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The embedded server (process {ProcessId}) did not stop within {Seconds} s; killing it")]
    private static partial void LogShutdownTimedOut(ILogger logger, int processId, int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The embedded server (process {ProcessId}) did not accept the shutdown request; killing it")]
    private static partial void LogShutdownRefused(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Error, Message = "otomo-server (process {ProcessId}) did not exit after it was killed")]
    private static partial void LogKillTimedOut(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Leaving the embedded server (process {ProcessId}) running: the setting to keep it running is on")]
    private static partial void LogLeftRunning(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconnected to the embedded server kept running (process {ProcessId}, port {Port})")]
    private static partial void LogReconnected(ILogger logger, int processId, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "embedded.json was not valid and was removed")]
    private static partial void LogInfoIgnored(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The server kept running earlier (process {ProcessId}) is gone; starting a new one")]
    private static partial void LogKeptServerGone(ILogger logger, int processId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Process {ProcessId} on port {Port} from embedded.json does not answer as this app's server; starting a new one and leaving it alone")]
    private static partial void LogKeptServerNotAnswering(ILogger logger, int processId, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{FileName} is not valid JSON; using the default settings")]
    private static partial void LogSettingsIgnored(ILogger logger, string fileName);
}
