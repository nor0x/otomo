using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared.Lifecycle;

/// <summary>
/// The app lock (glossary; spec 21 §6.6, D43): "Require device unlock to open otomo". When the setting is on, the app
/// is <see cref="AppLockState.Locked"/> after a fresh start and after 5 minutes or more in the background, until the
/// user passes <see cref="IDeviceAuthenticator"/>. Platform-neutral: <see cref="AppLifecycle"/> reports the window's
/// background and foreground, <see cref="MainPage"/> shows the lock screen, <see cref="WebHost.DeepLinkRouter"/> holds
/// links and <see cref="Bridge.NativeBridgeDispatcher"/> refuses calls that act while the app is not unlocked.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The setting is the device's own (<see cref="ILocalPreferences"/>, key <see cref="EnabledKey"/>), never the
/// server's: it protects this device. Changing it in either direction needs the device credential.</item>
/// <item>Time in the background is the larger of the wall-clock and the monotonic time (Android's monotonic clock stops
/// while the device sleeps); a wall clock that went backwards locks too.</item>
/// <item>A device that no longer has a credential cannot be unlocked: the lock lets the user in and turns the setting
/// off. Removing the credential needs the credential, so this opens nothing.</item>
/// <item>Until <see cref="InitializeAsync"/> has run, the state is <see cref="AppLockState.Background"/>, so links
/// that start the app wait for its decision.</item>
/// </list>
/// </remarks>
public sealed partial class AppLock : IDisposable
{
    /// <summary>The preferences key of the setting: <c>true</c> when on, absent when off.</summary>
    public const string EnabledKey = "otomo.app-lock.enabled";

    /// <summary>Time in the background after which the app locks (spec 21 §6.6).</summary>
    public static readonly TimeSpan LockAfter = TimeSpan.FromMinutes(5);

    private readonly IDeviceAuthenticator _authenticator;
    private readonly ILocalPreferences _preferences;
    private readonly TimeProvider _time;
    private readonly ILogger<AppLock> _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _prompt = new(1, 1);
    private readonly SemaphoreSlim _init = new(1, 1);
    private AppLockState _state = AppLockState.Background;
    private bool _initialized;
    private bool _enabled;
    private bool _promptDeclined;
    private long _generation;
    private (DateTimeOffset Wall, long Timestamp)? _since;

    public AppLock(IDeviceAuthenticator authenticator, ILocalPreferences preferences, TimeProvider time, ILogger<AppLock> logger)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _authenticator = authenticator;
        _preferences = preferences;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised on any thread after <see cref="State"/> changed.</summary>
    public event EventHandler<AppLockState>? StateChanged;

    public AppLockState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>Whether the setting is on, as last read or changed.</summary>
    public bool IsEnabled
    {
        get
        {
            lock (_lock)
            {
                return _enabled;
            }
        }
    }

    /// <summary>
    /// The fresh-start decision: <see cref="AppLockState.Locked"/> when the setting is on and the device can
    /// authenticate, else <see cref="AppLockState.Unlocked"/> (turning a setting off that can no longer be met). Runs once.
    /// </summary>
    public async Task<AppLockState> InitializeAsync(CancellationToken ct)
    {
        await _init.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return State;
            }
            var enabled = await ReadEnabledAsync(ct).ConfigureAwait(false);
            var next = AppLockState.Unlocked;
            if (enabled)
            {
                if (await _authenticator.IsAvailableAsync(ct).ConfigureAwait(false))
                {
                    next = AppLockState.Locked;
                }
                else
                {
                    await DisableAsync(ct).ConfigureAwait(false);
                    enabled = false;
                }
            }
            lock (_lock)
            {
                _enabled = enabled;
                _initialized = true;
            }
            SetState(next);
            return next;
        }
        finally
        {
            _init.Release();
        }
    }

    /// <summary>The window went to the background: links wait from now on (<see cref="AppLockState.Background"/>).</summary>
    public void OnBackground()
    {
        bool changed;
        lock (_lock)
        {
            if (!_initialized)
            {
                return;
            }
            _generation++;
            _since ??= (_time.GetUtcNow(), _time.GetTimestamp());
            _promptDeclined = false;
            changed = _state == AppLockState.Unlocked;
            if (changed)
            {
                _state = AppLockState.Background;
            }
        }
        if (changed)
        {
            RaiseChanged(AppLockState.Background);
        }
    }

    /// <summary>
    /// The window came back to the foreground: locks after <see cref="LockAfter"/> or more in the background when the
    /// setting is on, else unlocks. Returns how long the app was in the background, or null when it was not (a second
    /// foreground event, or a fresh start, which <see cref="InitializeAsync"/> decides).
    /// </summary>
    public async Task<TimeSpan?> OnForegroundAsync(CancellationToken ct)
    {
        (DateTimeOffset Wall, long Timestamp) since;
        long generation;
        bool enabled;
        lock (_lock)
        {
            if (_since is not { } value)
            {
                return null;
            }
            since = value;
            _since = null;
            generation = _generation;
            enabled = _enabled;
        }
        var wall = _time.GetUtcNow() - since.Wall;
        var monotonic = _time.GetElapsedTime(since.Timestamp);
        var away = wall > monotonic ? wall : monotonic;
        if (State != AppLockState.Background)
        {
            return away;
        }
        var next = AppLockState.Unlocked;
        if (enabled && (away >= LockAfter || wall < TimeSpan.Zero))
        {
            if (await _authenticator.IsAvailableAsync(ct).ConfigureAwait(false))
            {
                next = AppLockState.Locked;
            }
            else
            {
                await DisableAsync(ct).ConfigureAwait(false);
            }
        }
        lock (_lock)
        {
            // Back in the background while this ran: the next foreground decides.
            if (_generation != generation || _state != AppLockState.Background)
            {
                return away;
            }
        }
        SetState(next);
        return away;
    }

    /// <summary>
    /// Asks for the device credential while <see cref="AppLockState.Locked"/>; returns whether the app is unlocked
    /// afterwards. One prompt at a time. <paramref name="automatic"/> prompts (when the lock screen appears) stop
    /// after the user dismissed one in this foreground; the lock screen's button always asks.
    /// </summary>
    public async Task<bool> UnlockAsync(bool automatic, CancellationToken ct)
    {
        if (!await _prompt.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return false;
        }
        try
        {
            lock (_lock)
            {
                if (_state != AppLockState.Locked)
                {
                    return _state == AppLockState.Unlocked;
                }
                if (automatic && _promptDeclined)
                {
                    return false;
                }
            }
            var result = await _authenticator.AuthenticateAsync("Unlock otomo", ct).ConfigureAwait(false);
            LogPrompt(_logger, result);
            switch (result)
            {
                case DeviceAuthenticationResult.Succeeded:
                    UnlockFrom(AppLockState.Locked);
                    return true;
                case DeviceAuthenticationResult.Unavailable:
                    await DisableAsync(ct).ConfigureAwait(false);
                    UnlockFrom(AppLockState.Locked);
                    return true;
                case DeviceAuthenticationResult.Cancelled:
                    lock (_lock)
                    {
                        _promptDeclined = true;
                    }
                    return false;
                default:
                    return false;
            }
        }
        finally
        {
            _prompt.Release();
        }
    }

    /// <summary>The setting as <c>NativeBridge.getAppLock()</c> reports it: whether it can be used here, and whether it is on.</summary>
    public async Task<AppLockSetting> GetSettingAsync(CancellationToken ct)
    {
        var available = await _authenticator.IsAvailableAsync(ct).ConfigureAwait(false);
        var enabled = await ReadEnabledAsync(ct).ConfigureAwait(false);
        return new AppLockSetting(available, available && enabled);
    }

    /// <summary>
    /// Turns the setting on or off after the user passed the device credential. Turning it off on a device that has
    /// no credential any more needs none. Takes effect at the next background.
    /// </summary>
    public async Task<AppLockChange> SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        if (await ReadEnabledAsync(ct).ConfigureAwait(false) == enabled)
        {
            return AppLockChange.Unchanged;
        }
        var available = await _authenticator.IsAvailableAsync(ct).ConfigureAwait(false);
        if (!available)
        {
            if (enabled)
            {
                return AppLockChange.Unavailable;
            }
            await DisableAsync(ct).ConfigureAwait(false);
            return AppLockChange.Changed;
        }
        if (!await _prompt.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return AppLockChange.Cancelled;
        }
        DeviceAuthenticationResult result;
        try
        {
            result = await _authenticator.AuthenticateAsync(enabled ? "Turn on the app lock" : "Turn off the app lock", ct).ConfigureAwait(false);
        }
        finally
        {
            _prompt.Release();
        }
        LogPrompt(_logger, result);
        switch (result)
        {
            case DeviceAuthenticationResult.Succeeded:
                if (enabled)
                {
                    await _preferences.SetAsync(EnabledKey, "true", ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _enabled = true;
                    }
                    LogSetting(_logger, true);
                }
                else
                {
                    await DisableAsync(ct).ConfigureAwait(false);
                }
                return AppLockChange.Changed;
            case DeviceAuthenticationResult.Unavailable when !enabled:
                await DisableAsync(ct).ConfigureAwait(false);
                return AppLockChange.Changed;
            case DeviceAuthenticationResult.Unavailable:
                return AppLockChange.Unavailable;
            default:
                return AppLockChange.Cancelled;
        }
    }

    public void Dispose()
    {
        _prompt.Dispose();
        _init.Dispose();
    }

    private async Task<bool> ReadEnabledAsync(CancellationToken ct) =>
        string.Equals(await _preferences.GetAsync(EnabledKey, ct).ConfigureAwait(false), "true", StringComparison.Ordinal);

    private async Task DisableAsync(CancellationToken ct)
    {
        await _preferences.RemoveAsync(EnabledKey, ct).ConfigureAwait(false);
        lock (_lock)
        {
            _enabled = false;
        }
        LogSetting(_logger, false);
    }

    private void UnlockFrom(AppLockState from)
    {
        lock (_lock)
        {
            if (_state != from)
            {
                return;
            }
            _state = AppLockState.Unlocked;
        }
        RaiseChanged(AppLockState.Unlocked);
    }

    private void SetState(AppLockState next)
    {
        lock (_lock)
        {
            if (_state == next)
            {
                return;
            }
            _state = next;
        }
        RaiseChanged(next);
    }

    private void RaiseChanged(AppLockState state)
    {
        LogState(_logger, state);
        StateChanged?.Invoke(this, state);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "App lock: {State}")]
    private static partial void LogState(ILogger logger, AppLockState state);

    [LoggerMessage(Level = LogLevel.Information, Message = "App lock: the device prompt ended with {Result}")]
    private static partial void LogPrompt(ILogger logger, DeviceAuthenticationResult result);

    [LoggerMessage(Level = LogLevel.Information, Message = "App lock setting turned {Enabled}")]
    private static partial void LogSetting(ILogger logger, bool enabled);
}

/// <summary>Where the app stands with its lock (<see cref="AppLock.State"/>).</summary>
public enum AppLockState
{
    /// <summary>In the background, or starting before the lock decided: links wait; the screen is covered when the lock is on.</summary>
    Background,

    /// <summary>In the foreground and open.</summary>
    Unlocked,

    /// <summary>The lock screen shows until the user passes the device credential; links wait and calls that act are refused.</summary>
    Locked,
}

/// <summary>The app lock setting (<c>NativeBridge.getAppLock()</c>): <paramref name="Available"/> when the device can authenticate.</summary>
public sealed record AppLockSetting(bool Available, bool Enabled);

/// <summary>How <see cref="AppLock.SetEnabledAsync"/> ended.</summary>
public enum AppLockChange
{
    Changed,
    Unchanged,

    /// <summary>The user did not pass the prompt, or another prompt was showing.</summary>
    Cancelled,

    /// <summary>The device cannot authenticate, so the lock cannot be turned on.</summary>
    Unavailable,
}
