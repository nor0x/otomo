using Microsoft.Extensions.Logging;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared.Lifecycle;

/// <summary>
/// The window's background and foreground (spec 21 §6.4, §6.6, NA-09, D43, D44) from MAUI's portable window events:
/// <c>Stopped</c> (Android <c>OnStop</c>, iOS "did enter background"), <c>Resumed</c> (Android <c>OnRestart</c>,
/// iOS "will enter foreground") and <c>Activated</c>. It tells <see cref="AppLock"/>, and on the way back sends the
/// page <c>{"type":"resumed","backgroundMs":…}</c>, which the SPA's resume handling takes as one of its triggers
/// (<c>NativeBridge.onResume</c>). <c>Deactivated</c> alone (Control Center, a call) is not the background.
/// </summary>
/// <remarks>
/// Foreground events run one after the other, so <c>Activated</c> sees the decision <c>Resumed</c> made. The lock
/// prompts by itself on <c>Activated</c> only: on iOS a prompt needs an active app, on Android a started activity.
/// </remarks>
public sealed partial class AppLifecycle(AppLock appLock, ILogger<AppLifecycle> logger, IOtomoWebHost? webHost = null) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    /// <summary>Follows <paramref name="window"/>'s events (the app has one window, <see cref="App"/>).</summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.Stopped += (_, _) => OnStopped();
        window.Resumed += (_, _) => _ = OnResumedAsync();
        window.Activated += (_, _) => _ = OnActivatedAsync();
    }

    public void OnStopped() => appLock.OnBackground();

    public Task OnResumedAsync() => ForegroundAsync(prompt: false);

    public Task OnActivatedAsync() => ForegroundAsync(prompt: true);

    private async Task ForegroundAsync(bool prompt)
    {
        try
        {
            TimeSpan? away;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                away = await appLock.OnForegroundAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
            if (away is { } duration && webHost is { PageState: WebPageState.Loaded })
            {
                // Also while locked: the SPA resyncs behind the lock screen, so its data is fresh once unlocked.
                await webHost.SendToJsAsync(NativeHostScript.ResumedMessage(duration), CancellationToken.None).ConfigureAwait(false);
            }
            if (prompt)
            {
                await appLock.UnlockAsync(automatic: true, CancellationToken.None).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Called from window events: log, never throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, e.GetType().FullName);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Handling the app's return to the foreground failed ({ExceptionType})")]
    private static partial void LogFailed(ILogger logger, string? exceptionType);
}
