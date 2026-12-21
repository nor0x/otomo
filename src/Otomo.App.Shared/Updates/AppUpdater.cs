using System.Text.Json;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared.Updates;

/// <summary>
/// The desktop app's updates (spec 24 §6, D68): checks a minute after start and every 6 hours while
/// <c>otomo.updates.automatic</c> is on, downloads what it finds, and on <see cref="ApplyAsync"/> stops the embedded server,
/// hands the package to the updater and quits the app. With the setting off it contacts nothing until
/// <see cref="CheckNowAsync"/>. A package an earlier run downloaded is ready from the start.
/// </summary>
public sealed partial class AppUpdater : IAppUpdates, IDisposable
{
    public const string AutomaticKey = "otomo.updates.automatic";

    /// <summary>
    /// The version an install was started for, kept until the next start: if that start still runs the old version with
    /// the package pending, the updater could not swap the files and the state says so (spec 24 §6.3).
    /// </summary>
    public const string InstallingKey = "otomo.updates.installing";
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    /// <summary>Longer release notes are cut here; the release page has the rest.</summary>
    public const int MaxNotesChars = 20_000;

    /// <summary>How long the server may take to stop before the update goes on anyway (its shutdown, then kill).</summary>
    public static readonly TimeSpan ServerStopTimeout = TimeSpan.FromSeconds(45);

    private readonly IAppUpdateEngine _engine;
    private readonly AppUpdateOptions _options;
    private readonly ILocalPreferences _preferences;
    private readonly IServerStopForUpdate _server;
    private readonly IAppQuitter _quitter;
    private readonly TimeProvider _time;
    private readonly ILogger<AppUpdater> _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _settingsLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private AppUpdateStatus _status = AppUpdateStatus.Idle;
    private string? _available;
    private string? _notes;
    private int? _progress;
    private DateTimeOffset? _checkedAt;
    private bool _automatic = true;
    private Task? _loop;
    private Task? _work;

    public AppUpdater(
        IAppUpdateEngine engine,
        AppUpdateOptions options,
        ILocalPreferences preferences,
        IServerStopForUpdate server,
        IAppQuitter quitter,
        TimeProvider time,
        ILogger<AppUpdater> logger)
    {
        _engine = engine;
        _options = options;
        _preferences = preferences;
        _server = server;
        _quitter = quitter;
        _time = time;
        _logger = logger;
    }

    public AppUpdateState State
    {
        get
        {
            lock (_lock)
            {
                var support = _engine.Support;
                return new AppUpdateState(
                    Name(support.ToString()),
                    _options.CurrentVersion,
                    _automatic,
                    Name(_status.ToString()),
                    _available,
                    _status == AppUpdateStatus.Downloading ? _progress ?? 0 : null,
                    _checkedAt,
                    support == AppUpdateSupport.Supported && _available is not null ? _options.ReleaseUrl(_available) : _options.ReleasesUrl,
                    _available is null ? null : _notes);
            }
        }
    }

    /// <summary>The check or download running now, or null; for callers that wait for it (tests).</summary>
    public Task? Work
    {
        get
        {
            lock (_lock)
            {
                return _work;
            }
        }
    }

    /// <summary>Loads the setting and starts the schedule; called once when the app starts.</summary>
    public void Start()
    {
        _loop ??= Task.Run(() => RunScheduleAsync(_stop.Token));
    }

    public async Task<AppUpdateState> CheckNowAsync(CancellationToken ct)
    {
        if (_engine.Support != AppUpdateSupport.Supported)
        {
            throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "This copy of the app cannot update itself.");
        }
        await _settingsLoaded.Task.WaitAsync(ct).ConfigureAwait(false);
        _ = TryStartWork();
        return State;
    }

    public async Task<AppUpdateState> SetAutomaticAsync(bool enabled, CancellationToken ct)
    {
        await _preferences.SetAsync(AutomaticKey, enabled ? "true" : "false", ct).ConfigureAwait(false);
        lock (_lock)
        {
            _automatic = enabled;
        }
        // Turned on: check now rather than at the next tick, hours away.
        if (enabled && _engine.Support == AppUpdateSupport.Supported && _settingsLoaded.Task.IsCompleted)
        {
            _ = TryStartWork();
        }
        return State;
    }

    public async Task ApplyAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_status != AppUpdateStatus.Ready)
            {
                throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "No update is ready to install.");
            }
            _status = AppUpdateStatus.Applying;
        }
        LogApplying(_logger, _available);
        var serverWasRunning = false;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(ServerStopTimeout);
            try
            {
                serverWasRunning = await _server.StopForUpdateAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Out of time: the updater may still succeed; if a file is in use it starts the old version again.
                LogServerStopTimedOut(_logger);
            }
        }
        try
        {
            await _preferences.SetAsync(InstallingKey, _available ?? "", ct).ConfigureAwait(false);
            _engine.ApplyOnExit(restart: true);
        }
#pragma warning disable CA1031 // Whatever failed, the app must keep working: bring the server back and say the update failed.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogApplyFailed(_logger, e.GetType().FullName);
            lock (_lock)
            {
                _status = AppUpdateStatus.Failed;
            }
            await _preferences.RemoveAsync(InstallingKey, ct).ConfigureAwait(false);
            if (serverWasRunning)
            {
                await _server.ResumeAfterFailedUpdateAsync(ct).ConfigureAwait(false);
            }
            throw new NativeBridgeException(NativeBridgeErrorCodes.InternalError, "The update could not be started.");
        }
        _quitter.Quit();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private async Task RunScheduleAsync(CancellationToken ct)
    {
        try
        {
            var stored = await _preferences.GetAsync(AutomaticKey, ct).ConfigureAwait(false);
            lock (_lock)
            {
                _automatic = stored is not "false";
            }
        }
        finally
        {
            _settingsLoaded.TrySetResult();
        }
        if (_engine.Support != AppUpdateSupport.Supported)
        {
            return;
        }
        var installing = await _preferences.GetAsync(InstallingKey, ct).ConfigureAwait(false);
        if (installing is not null)
        {
            await _preferences.RemoveAsync(InstallingKey, ct).ConfigureAwait(false);
        }
        if (_engine.PendingVersion is { } pending)
        {
            lock (_lock)
            {
                _available = pending;
                _notes = Notes(_engine.PendingNotes);
                // The install of this package ended in this version again: the swap failed and the updater restarted
                // the old app. Failed, so the card says so; the schedule (or "Check for updates") makes it ready again.
                _status = installing == pending ? AppUpdateStatus.Failed : AppUpdateStatus.Ready;
            }
            if (installing != pending)
            {
                return;
            }
            LogInstallFailed(_logger, pending);
        }
        var delay = FirstCheckDelay;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = CheckInterval;
            bool automatic;
            lock (_lock)
            {
                automatic = _automatic;
            }
            if (automatic && TryStartWork() is { } work)
            {
                await work.ConfigureAwait(false);
            }
            lock (_lock)
            {
                if (_status is AppUpdateStatus.Ready or AppUpdateStatus.Applying)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Starts a check and download unless one runs or an update is ready; the work, or null.</summary>
    private Task? TryStartWork()
    {
        lock (_lock)
        {
            if (_status is not (AppUpdateStatus.Idle or AppUpdateStatus.UpToDate or AppUpdateStatus.Failed))
            {
                return null;
            }
            _status = AppUpdateStatus.Checking;
            _progress = null;
            _work = Task.Run(() => CheckAndDownloadAsync(_stop.Token));
            return _work;
        }
    }

    private async Task CheckAndDownloadAsync(CancellationToken ct)
    {
        try
        {
            var found = await _engine.CheckAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                _checkedAt = _time.GetUtcNow();
                if (found is null)
                {
                    _status = AppUpdateStatus.UpToDate;
                    _available = null;
                    _notes = null;
                    return;
                }
                _available = found.Version;
                _notes = Notes(found.Notes);
                _status = AppUpdateStatus.Downloading;
                _progress = 0;
            }
            LogDownloading(_logger, found.Version);
            await _engine.DownloadAsync(found, new Reporter(this), ct).ConfigureAwait(false);
            lock (_lock)
            {
                _status = AppUpdateStatus.Ready;
                _progress = null;
            }
            LogReady(_logger, found.Version);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The app is closing.
        }
#pragma warning disable CA1031 // A failed check or download is a state, retried by the next check; the type is logged, the message may hold a URL.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(_logger, e.GetType().FullName);
            lock (_lock)
            {
                _status = AppUpdateStatus.Failed;
                _progress = null;
            }
        }
        finally
        {
            lock (_lock)
            {
                _work = null;
            }
        }
    }

    private void SetProgress(int value)
    {
        lock (_lock)
        {
            if (_status == AppUpdateStatus.Downloading)
            {
                _progress = Math.Clamp(value, 0, 100);
            }
        }
    }

    private static string Name(string value) => JsonNamingPolicy.CamelCase.ConvertName(value);

    /// <summary>Trimmed notes, null when empty, cut at <see cref="MaxNotesChars"/> (at a line break when there is one).</summary>
    public static string? Notes(string? markdown)
    {
        var text = markdown?.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        if (text.Length <= MaxNotesChars)
        {
            return text;
        }
        var cut = text.LastIndexOf('\n', MaxNotesChars - 1);
        return text[..(cut > 0 ? cut : char.IsHighSurrogate(text[MaxNotesChars - 1]) ? MaxNotesChars - 1 : MaxNotesChars)].TrimEnd() + "\n\n…";
    }

    /// <summary>Reports progress at once, on the reporting thread (<see cref="Progress{T}"/> would post to a UI context).</summary>
    private sealed class Reporter(AppUpdater updater) : IProgress<int>
    {
        public void Report(int value) => updater.SetProgress(value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Downloading app update {Version}")]
    private static partial void LogDownloading(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "App update {Version} is ready to install")]
    private static partial void LogReady(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "App update check or download failed with {ExceptionType}")]
    private static partial void LogFailed(ILogger logger, string? exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Installing app update {Version}: stopping the embedded server and quitting")]
    private static partial void LogApplying(ILogger logger, string? version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The embedded server did not stop in time for the app update")]
    private static partial void LogServerStopTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The app update to {Version} was not installed: this is still the old version")]
    private static partial void LogInstallFailed(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Starting the app updater failed with {ExceptionType}")]
    private static partial void LogApplyFailed(ILogger logger, string? exceptionType);
}

/// <summary>The mobile apps (spec 24 §6.1): no app updates; their stores update them.</summary>
public sealed class NoAppUpdates : IAppUpdates
{
    public AppUpdateState State { get; } = new(
        "unavailable", OtomoAppVersion.Informational.Split('+')[0], false, "idle", null, null, null, null);

    public Task<AppUpdateState> CheckNowAsync(CancellationToken ct) => throw Unsupported();

    public Task<AppUpdateState> SetAutomaticAsync(bool enabled, CancellationToken ct) => throw Unsupported();

    public Task ApplyAsync(CancellationToken ct) => throw Unsupported();

    private static NativeBridgeException Unsupported() =>
        new(NativeBridgeErrorCodes.Unsupported, "This app is updated by its store.");
}
