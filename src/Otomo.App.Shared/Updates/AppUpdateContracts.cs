namespace Otomo.App.Shared.Updates;

/// <summary>Whether this copy of the app can update itself (spec 24 §6.1).</summary>
public enum AppUpdateSupport
{
    /// <summary>Installed from a Velopack package: the AppImage, the Windows installer or portable zip, the signed macOS app.</summary>
    Supported,

    /// <summary>A development build, a plain publish folder or the ad-hoc macOS zip: no Velopack package around it.</summary>
    NotInstalled,

    /// <summary>The MSIX: Windows updates the package (App Installer, the Store).</summary>
    ManagedElsewhere,

    /// <summary>The build has no update repository (<c>OtomoUpdateRepository</c> is <c>none</c>).</summary>
    Disabled,

    /// <summary>The mobile apps: no app updates at all (their stores update them).</summary>
    Unavailable,
}

/// <summary>Where an app update is (spec 24 §5.2).</summary>
public enum AppUpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    Downloading,
    Ready,
    Applying,
    Failed,
}

/// <summary>
/// A newer release the update source offers; <see cref="Handle"/> is the engine's own description of it, and
/// <see cref="Notes"/> its release notes as Markdown (the package's, D84), or null.
/// </summary>
public sealed record AppUpdateFound(string Version, object Handle, string? Notes = null);

/// <summary>
/// What <c>NativeBridge.getAppUpdate()</c> returns (spec 24 §5.2). <paramref name="Support"/> and <paramref name="Status"/>
/// are the camel-case names of <see cref="AppUpdateSupport"/> and <see cref="AppUpdateStatus"/>.
/// </summary>
/// <param name="Support">Whether this copy can update itself: <c>supported</c>, <c>notInstalled</c>, <c>managedElsewhere</c>, <c>disabled</c>, <c>unavailable</c>.</param>
/// <param name="CurrentVersion">This app's version, without build metadata.</param>
/// <param name="Automatic">"Check for and download updates automatically".</param>
/// <param name="Status"><c>idle</c>, <c>checking</c>, <c>upToDate</c>, <c>downloading</c>, <c>ready</c>, <c>applying</c> or <c>failed</c>.</param>
/// <param name="AvailableVersion">The newer version found, being downloaded or ready; null otherwise.</param>
/// <param name="Progress">0–100 while downloading, else null.</param>
/// <param name="CheckedAt">The end of the last finished check, UTC; null before the first.</param>
/// <param name="ReleaseUrl">The release page of <paramref name="AvailableVersion"/>, or the releases page; null without a repository.</param>
/// <param name="ReleaseNotes">
/// The release notes of <paramref name="AvailableVersion"/> as Markdown, from its package (D84); null without a version or
/// notes. Untrusted text: the SPA renders it sanitized.
/// </param>
public sealed record AppUpdateState(
    string Support,
    string CurrentVersion,
    bool Automatic,
    string Status,
    string? AvailableVersion,
    int? Progress,
    DateTimeOffset? CheckedAt,
    string? ReleaseUrl,
    string? ReleaseNotes = null);

/// <summary>Velopack behind an interface (spec 24 §5.1), so <see cref="AppUpdater"/> can be tested without packages.</summary>
public interface IAppUpdateEngine
{
    AppUpdateSupport Support { get; }

    /// <summary>A package an earlier run downloaded that waits for a restart, or null.</summary>
    string? PendingVersion { get; }

    /// <summary>The release notes of <see cref="PendingVersion"/> (Markdown), or null.</summary>
    string? PendingNotes { get; }

    /// <summary>The newest release newer than this app, or null when there is none.</summary>
    Task<AppUpdateFound?> CheckAsync(CancellationToken ct);

    /// <summary>Downloads <paramref name="update"/> and checks it against the feed's SHA-256; reports 0–100.</summary>
    Task DownloadAsync(AppUpdateFound update, IProgress<int> progress, CancellationToken ct);

    /// <summary>
    /// Starts the updater for the pending package: it waits for this process to exit, installs the package and, with
    /// <paramref name="restart"/>, starts the new version. The caller quits the app next.
    /// </summary>
    void ApplyOnExit(bool restart);
}

/// <summary>App updates as the bridge sees them; <see cref="AppUpdater"/> on desktop, <see cref="NoAppUpdates"/> on mobile.</summary>
public interface IAppUpdates
{
    AppUpdateState State { get; }

    /// <summary>Starts a check (and the download it leads to) unless one runs or an update is ready; returns at once.</summary>
    Task<AppUpdateState> CheckNowAsync(CancellationToken ct);

    Task<AppUpdateState> SetAutomaticAsync(bool enabled, CancellationToken ct);

    /// <summary>Stops the embedded server, hands the ready package to the updater and quits the app (spec 24 §6.3).</summary>
    Task ApplyAsync(CancellationToken ct);
}

/// <summary>Ends the app the way closing its window does, on the UI thread; each desktop head has its own (spec 24 §5.1).</summary>
public interface IAppQuitter
{
    void Quit();
}

/// <summary>Stops every embedded server of this app before its files are replaced (<c>EmbeddedServerManager</c>).</summary>
public interface IServerStopForUpdate
{
    /// <summary>Stops this run's server and a kept one; true when this run's server was running (to resume it on failure).</summary>
    Task<bool> StopForUpdateAsync(CancellationToken ct);

    /// <summary>The updater could not be started: start this run's server again.</summary>
    Task ResumeAfterFailedUpdateAsync(CancellationToken ct);
}
