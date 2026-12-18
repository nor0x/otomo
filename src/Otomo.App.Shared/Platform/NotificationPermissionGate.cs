using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Lifecycle;

namespace Otomo.App.Shared.Platform;

/// <summary>
/// When the app asks for the notification permission (spec 21 §9.1, NA-08 on Android, the owner's choice): when it is
/// first needed, but never from the background. The SPA calls <c>notify</c> only while the page has no focus, so on a
/// phone the first notification usually comes while the app is in the background, where Android does not reliably show
/// the question. So:
/// <list type="bullet">
/// <item>A notification without the permission is not shown (it is in the inbox anyway); if the app has never asked, it
/// notes that the permission is wanted.</item>
/// <item>The next time the app is open in the foreground (<see cref="AppLock"/> turns <see cref="AppLockState.Unlocked"/>:
/// back from the background, or past the lock screen), it asks.</item>
/// <item>It asks at most once per install (<see cref="AskedKey"/>, written before the question shows). After a refusal
/// nothing is shown until the user allows notifications in the system settings, which <see cref="AllowsAsync"/> sees.</item>
/// </list>
/// </summary>
public sealed partial class NotificationPermissionGate : IDisposable
{
    /// <summary>The preferences key that records that the app has asked: <c>true</c> once asked.</summary>
    public const string AskedKey = "otomo.notifications.permission-asked";

    private readonly INotificationPermission _permission;
    private readonly ILocalPreferences _preferences;
    private readonly AppLock _appLock;
    private readonly ILogger<NotificationPermissionGate> _logger;
    private readonly Lock _lock = new();
    private bool _wanted;
    private bool _asking;

    public NotificationPermissionGate(INotificationPermission permission, ILocalPreferences preferences, AppLock appLock, ILogger<NotificationPermissionGate> logger)
    {
        ArgumentNullException.ThrowIfNull(permission);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(appLock);
        ArgumentNullException.ThrowIfNull(logger);
        _permission = permission;
        _preferences = preferences;
        _appLock = appLock;
        _logger = logger;
        _appLock.StateChanged += OnLockStateChanged;
    }

    /// <summary>Whether a question is waiting for the next return to the foreground.</summary>
    public bool IsWanted
    {
        get
        {
            lock (_lock)
            {
                return _wanted;
            }
        }
    }

    public void Dispose() => _appLock.StateChanged -= OnLockStateChanged;

    /// <summary>Whether a notification may be shown now; without the permission, notes that it is wanted (once per install).</summary>
    public async Task<bool> AllowsAsync(CancellationToken ct)
    {
        if (await _permission.IsGrantedAsync(ct).ConfigureAwait(false))
        {
            return true;
        }
        if (await _preferences.GetAsync(AskedKey, ct).ConfigureAwait(false) is null)
        {
            bool first;
            lock (_lock)
            {
                first = !_wanted;
                _wanted = true;
            }
            if (first)
            {
                LogWanted(_logger);
            }
        }
        return false;
    }

    /// <summary>Asks now if a question is waiting and the app has never asked. Runs on its own when the app is unlocked.</summary>
    public async Task AskIfWantedAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_wanted || _asking)
            {
                return;
            }
            _wanted = false;
            _asking = true;
        }
        try
        {
            if (await _preferences.GetAsync(AskedKey, ct).ConfigureAwait(false) is not null
                || await _permission.IsGrantedAsync(ct).ConfigureAwait(false))
            {
                return;
            }
            // Recorded first: an app that is closed while the question shows does not ask again.
            await _preferences.SetAsync(AskedKey, "true", ct).ConfigureAwait(false);
            LogAsking(_logger);
            var granted = await _permission.RequestAsync(ct).ConfigureAwait(false);
            LogAnswer(_logger, granted);
        }
        finally
        {
            lock (_lock)
            {
                _asking = false;
            }
        }
    }

    private void OnLockStateChanged(object? sender, AppLockState state)
    {
        if (state == AppLockState.Unlocked)
        {
            _ = AskFromEventAsync();
        }
    }

    private async Task AskFromEventAsync()
    {
        try
        {
            await AskIfWantedAsync(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Called from a lifecycle event: log, never throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(_logger, e.GetType().FullName);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A notification needs the permission; the app asks the next time it is open in the foreground")]
    private static partial void LogWanted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Asking for the notification permission")]
    private static partial void LogAsking(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification permission answered: granted {Granted}")]
    private static partial void LogAnswer(ILogger logger, bool granted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Asking for the notification permission failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string? exceptionType);
}
