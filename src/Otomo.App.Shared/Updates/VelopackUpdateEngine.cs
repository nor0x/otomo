using Velopack;
using Velopack.Sources;

namespace Otomo.App.Shared.Updates;

/// <summary>
/// <see cref="IAppUpdateEngine"/> over Velopack's <see cref="UpdateManager"/> (spec 24 §3, D68). The feed is the one of the
/// installed package's channel (its runtime ID), read from the repository's GitHub releases or from
/// <see cref="AppUpdateOptions.Feed"/>. Needs <see cref="AppUpdateStartup.Run"/> at the start of <c>Main</c>.
/// </summary>
public sealed class VelopackUpdateEngine : IAppUpdateEngine
{
    private readonly UpdateManager? _manager;
    private readonly bool _silent;

    public VelopackUpdateEngine(AppUpdateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _silent = options.SilentApply;
        if (options.ManagedElsewhere)
        {
            Support = AppUpdateSupport.ManagedElsewhere;
            return;
        }
        if (options.Feed is null && options.Repository is null)
        {
            Support = AppUpdateSupport.Disabled;
            return;
        }
        IUpdateSource source = options.Feed switch
        {
            { } feed when feed.StartsWith("http", StringComparison.OrdinalIgnoreCase) => new SimpleWebSource(feed),
            { } folder => new SimpleFileSource(new DirectoryInfo(folder)),
            // Anonymous: no token ever goes to the update source (spec 24 §8).
            null => new GithubSource(options.Repository!, accessToken: null, prerelease: options.IsPrerelease),
        };
        _manager = new UpdateManager(source);
        Support = _manager.IsInstalled ? AppUpdateSupport.Supported : AppUpdateSupport.NotInstalled;
    }

    public AppUpdateSupport Support { get; }

    public string? PendingVersion =>
        Support == AppUpdateSupport.Supported ? _manager!.UpdatePendingRestart?.Version.ToString() : null;

    public string? PendingNotes =>
        Support == AppUpdateSupport.Supported ? _manager!.UpdatePendingRestart?.NotesMarkdown : null;

    public async Task<AppUpdateFound?> CheckAsync(CancellationToken ct)
    {
        var manager = Installed();
        // Velopack's check takes no token; the wait does.
        var info = await manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
        // The notes vpk pack took with --releaseNotes (D84); empty for a package without them.
        return info is null ? null : new AppUpdateFound(info.TargetFullRelease.Version.ToString(), info, info.TargetFullRelease.NotesMarkdown);
    }

    public Task DownloadAsync(AppUpdateFound update, IProgress<int> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(progress);
        if (update.Handle is not UpdateInfo info)
        {
            throw new ArgumentException("The update did not come from this engine.", nameof(update));
        }
        return Installed().DownloadUpdatesAsync(info, progress.Report, ct);
    }

    public void ApplyOnExit(bool restart)
    {
        var manager = Installed();
        var pending = manager.UpdatePendingRestart ?? throw new InvalidOperationException("No update has been downloaded.");
        manager.WaitExitThenApplyUpdates(pending, _silent, restart);
    }

    private UpdateManager Installed() =>
        Support == AppUpdateSupport.Supported ? _manager! : throw new InvalidOperationException("This copy of the app cannot update itself.");
}

/// <summary>Velopack's start-up hooks; each desktop head calls <see cref="Run"/> first in <c>Main</c> (spec 24 §3).</summary>
public static class AppUpdateStartup
{
    /// <summary>
    /// Runs Velopack's hooks: on Windows the installer's and uninstaller's calls end the process here. A package downloaded
    /// earlier is not installed at start; the app offers it as ready instead, so the embedded server is stopped first.
    /// </summary>
    /// <param name="beforeUninstall">Windows: undo what the app wrote outside its folder (the <c>otomo://</c> key, D62).</param>
    public static void Run(Action? beforeUninstall = null)
    {
        var app = VelopackApp.Build().SetAutoApplyOnStartup(false);
        if (beforeUninstall is not null && OperatingSystem.IsWindows())
        {
            app = app.OnBeforeUninstallFastCallback(_ => beforeUninstall());
        }
        app.Run();
    }
}
