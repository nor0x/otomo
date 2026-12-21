using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Updates;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>Spec 24 §6 (AU-02): the app updater's schedule, its states and the order of "Restart to update".</summary>
public sealed class AppUpdaterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Checks_a_minute_after_start_downloads_what_it_finds_and_is_ready()
    {
        using var f = new UpdaterFakes();
        f.Engine.Next = "0.3.0";
        f.Updater.Start();
        await f.SettledAsync();

        f.Engine.Checks.ShouldBe(0, "nothing before the first minute");
        f.Time.Advance(AppUpdater.FirstCheckDelay);
        await f.SettledAsync();

        f.Engine.Checks.ShouldBe(1);
        f.Engine.Downloaded.ShouldBe(["0.3.0"]);
        var state = f.Updater.State;
        state.Status.ShouldBe("ready");
        state.AvailableVersion.ShouldBe("0.3.0");
        state.Support.ShouldBe("supported");
        state.ReleaseUrl.ShouldBe("https://github.com/nor0x/otomo/releases/tag/v0.3.0");
        state.CheckedAt.ShouldBe(f.Time.GetUtcNow());
        state.ReleaseNotes.ShouldBeNull("a package without notes");

        // Ready: the schedule ends, no more checks until the restart.
        f.Time.Advance(AppUpdater.CheckInterval * 3);
        await f.SettledAsync();
        f.Engine.Checks.ShouldBe(1);
    }

    [Fact]
    public async Task Up_to_date_checks_again_every_six_hours()
    {
        using var f = new UpdaterFakes();
        f.Updater.Start();
        await f.SettledAsync();
        f.Time.Advance(AppUpdater.FirstCheckDelay);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("upToDate");

        f.Time.Advance(AppUpdater.CheckInterval - TimeSpan.FromSeconds(1));
        await f.SettledAsync();
        f.Engine.Checks.ShouldBe(1);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await f.SettledAsync();
        f.Engine.Checks.ShouldBe(2);
    }

    [Fact]
    public async Task Automatic_off_contacts_nothing_until_the_user_checks()
    {
        using var f = new UpdaterFakes();
        f.Preferences.Values[AppUpdater.AutomaticKey] = "false";
        f.Engine.Next = "0.3.0";
        f.Updater.Start();
        await f.SettledAsync();

        f.Time.Advance(AppUpdater.CheckInterval * 4);
        await f.SettledAsync();
        f.Engine.Checks.ShouldBe(0);
        f.Updater.State.Automatic.ShouldBeFalse();

        var started = await f.Updater.CheckNowAsync(Ct);
        started.Status.ShouldBeOneOf("checking", "downloading", "ready");
        await f.SettledAsync();
        f.Engine.Checks.ShouldBe(1);
        f.Updater.State.Status.ShouldBe("ready");
    }

    [Fact]
    public async Task Turning_automatic_on_saves_it_and_checks_at_once()
    {
        using var f = new UpdaterFakes();
        f.Preferences.Values[AppUpdater.AutomaticKey] = "false";
        f.Updater.Start();
        await f.SettledAsync();

        var state = await f.Updater.SetAutomaticAsync(true, Ct);
        await f.SettledAsync();

        state.Automatic.ShouldBeTrue();
        f.Preferences.Values[AppUpdater.AutomaticKey].ShouldBe("true");
        f.Engine.Checks.ShouldBe(1);
    }

    [Fact]
    public async Task A_package_downloaded_by_an_earlier_run_is_ready_at_start_without_a_check()
    {
        using var f = new UpdaterFakes();
        f.Engine.Pending = "0.3.0";
        f.Engine.PendingNotesText = "### Fixes\r\n\r\n- A fix\r\n";
        f.Updater.Start();
        await f.SettledAsync();
        f.Time.Advance(AppUpdater.CheckInterval);
        await f.SettledAsync();

        f.Updater.State.Status.ShouldBe("ready");
        f.Updater.State.AvailableVersion.ShouldBe("0.3.0");
        f.Updater.State.ReleaseNotes.ShouldBe("### Fixes\n\n- A fix");
        f.Engine.Checks.ShouldBe(0);
    }

    [Fact]
    public async Task The_notes_of_the_update_found_come_with_it_and_go_once_up_to_date()
    {
        using var f = new UpdaterFakes();
        f.Preferences.Values[AppUpdater.AutomaticKey] = "false";
        f.Engine.Next = "0.3.0";
        f.Engine.NextNotes = "  \n### Features\n\n- Something new (abc1234)\n";
        f.Engine.FailDownloads = true;
        f.Updater.Start();
        await f.SettledAsync();

        await f.Updater.CheckNowAsync(Ct);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("failed");
        f.Updater.State.ReleaseNotes.ShouldBe("### Features\n\n- Something new (abc1234)");

        f.Engine.Next = null;
        await f.Updater.CheckNowAsync(Ct);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("upToDate");
        f.Updater.State.ReleaseNotes.ShouldBeNull();
    }

    [Fact]
    public void Release_notes_are_trimmed_and_long_ones_cut_at_a_line()
    {
        AppUpdater.Notes(null).ShouldBeNull();
        AppUpdater.Notes(" \n ").ShouldBeNull();
        var lines = string.Join('\n', Enumerable.Repeat("- " + new string('x', 98), 300));
        var cut = AppUpdater.Notes(lines)!;
        cut.Length.ShouldBeLessThanOrEqualTo(AppUpdater.MaxNotesChars + 3);
        cut.ShouldEndWith("x\n\n…");
    }

    [Fact]
    public async Task A_failed_check_is_a_state_and_the_next_check_tries_again()
    {
        using var f = new UpdaterFakes();
        f.Engine.FailChecks = true;
        f.Updater.Start();
        await f.SettledAsync();
        f.Time.Advance(AppUpdater.FirstCheckDelay);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("failed");

        f.Engine.FailChecks = false;
        f.Engine.Next = "0.3.0";
        f.Time.Advance(AppUpdater.CheckInterval);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("ready");
    }

    [Fact]
    public async Task A_failed_download_is_failed_and_the_user_can_retry()
    {
        using var f = new UpdaterFakes();
        f.Engine.Next = "0.3.0";
        f.Engine.FailDownloads = true;
        f.Updater.Start();
        await f.SettledAsync();
        f.Time.Advance(AppUpdater.FirstCheckDelay);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("failed");
        f.Updater.State.Progress.ShouldBeNull();

        f.Engine.FailDownloads = false;
        await f.Updater.CheckNowAsync(Ct);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("ready");
    }

    [Fact]
    public async Task Progress_is_reported_while_downloading()
    {
        using var f = new UpdaterFakes();
        f.Engine.Next = "0.3.0";
        f.Engine.HoldDownload = new TaskCompletionSource();
        f.Updater.Start();
        await f.SettledAsync();
        f.Time.Advance(AppUpdater.FirstCheckDelay);
        await f.Engine.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        f.Engine.Progress!.Report(42);

        var state = f.Updater.State;
        state.Status.ShouldBe("downloading");
        state.Progress.ShouldBe(42);
        // A second check while one runs does not start another.
        await f.Updater.CheckNowAsync(Ct);
        f.Engine.Checks.ShouldBe(1);

        f.Engine.HoldDownload.SetResult();
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("ready");
    }

    [Fact]
    public async Task Apply_stops_the_server_then_starts_the_updater_then_quits()
    {
        using var f = new UpdaterFakes();
        f.Engine.Pending = "0.3.0";
        f.Updater.Start();
        await f.SettledAsync();

        await f.Updater.ApplyAsync(Ct);

        f.Calls.ShouldBe(["stop server", "apply (restart)", "quit"]);
        f.Updater.State.Status.ShouldBe("applying");
    }

    [Fact]
    public async Task Apply_remembers_the_version_it_installs_until_the_next_start()
    {
        using var f = new UpdaterFakes();
        f.Engine.Pending = "0.3.0";
        f.Updater.Start();
        await f.SettledAsync();

        await f.Updater.ApplyAsync(Ct);

        f.Preferences.Values[AppUpdater.InstallingKey].ShouldBe("0.3.0");
    }

    [Fact]
    public async Task A_start_that_still_has_the_installed_package_pending_says_the_install_failed_and_tries_again()
    {
        // The updater could not swap the files and started the old version again (spec 24 §6.3).
        using var f = new UpdaterFakes();
        f.Preferences.Values[AppUpdater.InstallingKey] = "0.3.0";
        f.Engine.Pending = "0.3.0";
        f.Engine.Next = "0.3.0";
        f.Updater.Start();
        await f.SettledAsync();

        f.Updater.State.Status.ShouldBe("failed");
        f.Updater.State.AvailableVersion.ShouldBe("0.3.0");
        f.Preferences.Values.ContainsKey(AppUpdater.InstallingKey).ShouldBeFalse();

        f.Time.Advance(AppUpdater.FirstCheckDelay);
        await f.SettledAsync();
        f.Updater.State.Status.ShouldBe("ready");
        f.Engine.Checks.ShouldBe(1);
    }

    [Fact]
    public async Task A_start_after_a_finished_install_forgets_it()
    {
        using var f = new UpdaterFakes();
        f.Preferences.Values[AppUpdater.InstallingKey] = "0.2.0";
        f.Updater.Start();
        await f.SettledAsync();

        f.Updater.State.Status.ShouldBe("idle");
        f.Preferences.Values.ContainsKey(AppUpdater.InstallingKey).ShouldBeFalse();
    }

    [Fact]
    public async Task Apply_without_a_ready_update_is_refused()
    {
        using var f = new UpdaterFakes();
        f.Updater.Start();
        await f.SettledAsync();

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => f.Updater.ApplyAsync(Ct));
        refused.Code.ShouldBe(NativeBridgeErrorCodes.Unsupported);
        f.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task When_the_updater_cannot_start_the_server_comes_back_and_the_app_stays()
    {
        using var f = new UpdaterFakes();
        f.Engine.Pending = "0.3.0";
        f.Engine.FailApply = true;
        f.Server.WasRunning = true;
        f.Updater.Start();
        await f.SettledAsync();

        var failed = await Should.ThrowAsync<NativeBridgeException>(() => f.Updater.ApplyAsync(Ct));

        failed.Code.ShouldBe(NativeBridgeErrorCodes.InternalError);
        f.Calls.ShouldBe(["stop server", "resume server"]);
        f.Updater.State.Status.ShouldBe("failed");
        f.Preferences.Values.ContainsKey(AppUpdater.InstallingKey).ShouldBeFalse();
    }

    [Theory]
    [InlineData(AppUpdateSupport.NotInstalled, "notInstalled")]
    [InlineData(AppUpdateSupport.ManagedElsewhere, "managedElsewhere")]
    [InlineData(AppUpdateSupport.Disabled, "disabled")]
    public async Task A_copy_that_cannot_update_itself_never_checks_and_refuses_a_check(AppUpdateSupport support, string name)
    {
        using var f = new UpdaterFakes();
        f.Engine.Support = support;
        f.Updater.Start();
        await f.SettledAsync();
        f.Time.Advance(AppUpdater.CheckInterval);
        await f.SettledAsync();

        f.Engine.Checks.ShouldBe(0);
        f.Updater.State.Support.ShouldBe(name);
        f.Updater.State.ReleaseUrl.ShouldBe("https://github.com/nor0x/otomo/releases");
        (await Should.ThrowAsync<NativeBridgeException>(() => f.Updater.CheckNowAsync(Ct))).Code.ShouldBe(NativeBridgeErrorCodes.Unsupported);
    }

    [Fact]
    public async Task Mobile_has_no_app_updates()
    {
        var updates = new NoAppUpdates();
        updates.State.Support.ShouldBe("unavailable");
        (await Should.ThrowAsync<NativeBridgeException>(() => updates.ApplyAsync(Ct))).Code.ShouldBe(NativeBridgeErrorCodes.Unsupported);
    }

    [Theory]
    [InlineData("https://github.com/nor0x/otomo", "https://github.com/nor0x/otomo")]
    [InlineData("https://github.com/nor0x/otomo/", "https://github.com/nor0x/otomo")]
    [InlineData("none", null)]
    [InlineData("", null)]
    [InlineData("http://github.com/nor0x/otomo", null)]
    [InlineData("https://gitlab.com/nor0x/otomo", null)]
    [InlineData("https://github.com/nor0x/otomo/releases", null)]
    public void Only_a_github_repository_url_is_a_repository(string value, string? expected) =>
        AppUpdateOptions.CheckRepository(value).ShouldBe(expected);

    [Theory]
    [InlineData("https://updates.example/otomo", true)]
    [InlineData("/var/tmp/feed", true)]
    [InlineData("feed", false)]
    [InlineData("ftp://updates.example/otomo", false)]
    public void A_feed_is_an_http_url_or_an_absolute_folder(string value, bool accepted) =>
        (AppUpdateOptions.CheckFeed(value) is not null).ShouldBe(accepted);

    [Fact]
    public void A_prerelease_build_sees_prereleases_and_release_pages_need_a_version()
    {
        var release = new AppUpdateOptions { Repository = "https://github.com/nor0x/otomo", CurrentVersion = "0.2.0" };
        var prerelease = release with { CurrentVersion = "0.3.0-rc.1" };

        release.IsPrerelease.ShouldBeFalse();
        prerelease.IsPrerelease.ShouldBeTrue();
        release.ReleaseUrl("0.3.0-rc.1").ShouldBe("https://github.com/nor0x/otomo/releases/tag/v0.3.0-rc.1");
        release.ReleaseUrl("../../evil").ShouldBe("https://github.com/nor0x/otomo/releases");
    }

    [Fact]
    public async Task Stop_for_update_stops_a_kept_server_of_an_earlier_run()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        var kept = f.Launcher.Last;
        await f.Manager.QuitAsync(Ct);
        kept.Exited.IsCompleted.ShouldBeFalse();

        // The next run has a remote profile active: nothing of its own runs, but the kept server must go too.
        var next = f.NextAppRun();
        var wasRunning = await next.StopForUpdateAsync(Ct);

        wasRunning.ShouldBeFalse();
        kept.Exited.IsCompleted.ShouldBeTrue();
        f.Client.ShutdownRequests.Count.ShouldBe(1);
        f.Files.Text(f.InfoPath).ShouldBeNull();
        f.Files.Text(f.TokenPath).ShouldBeNull();
    }

    [Fact]
    public async Task Stop_for_update_stops_this_runs_server_even_when_it_is_kept_running()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);

        var wasRunning = await f.Manager.StopForUpdateAsync(Ct);

        wasRunning.ShouldBeTrue();
        f.Launcher.Last.Exited.IsCompleted.ShouldBeTrue();
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
        f.Files.Text(f.InfoPath).ShouldBeNull();

        await f.Manager.ResumeAfterFailedUpdateAsync(Ct);
        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
    }

    private sealed class UpdaterFakes : IDisposable
    {
        public UpdaterFakes()
        {
            Engine = new FakeEngine(Calls);
            Server = new FakeServerStop(Calls);
            Updater = new AppUpdater(
                Engine,
                new AppUpdateOptions { Repository = "https://github.com/nor0x/otomo", CurrentVersion = "0.2.0" },
                Preferences,
                Server,
                new FakeQuitter(Calls),
                Time,
                NullLogger<AppUpdater>.Instance);
        }

        public ConcurrentQueue<string> Calls { get; } = new();
        public ManualTime Time { get; } = new();
        public FakePreferences Preferences { get; } = new();
        public FakeEngine Engine { get; }
        public FakeServerStop Server { get; }
        public AppUpdater Updater { get; }

        /// <summary>Lets the schedule reach its next wait and any check or download finish.</summary>
        public async Task SettledAsync()
        {
            for (var i = 0; i < 20; i++)
            {
                if (Updater.Work is { } work && !Engine.Holding)
                {
                    await work.WaitAsync(TimeSpan.FromSeconds(5), Ct);
                }
                await Task.Delay(5, Ct);
            }
        }

        public void Dispose() => Updater.Dispose();
    }

    private sealed class FakeEngine(ConcurrentQueue<string> calls) : IAppUpdateEngine
    {
        private int _checks;

        public AppUpdateSupport Support { get; set; } = AppUpdateSupport.Supported;
        public string? Pending { get; set; }
        public string? PendingNotesText { get; set; }
        public string? Next { get; set; }
        public string? NextNotes { get; set; }
        public bool FailChecks { get; set; }
        public bool FailDownloads { get; set; }
        public bool FailApply { get; set; }
        public TaskCompletionSource? HoldDownload { get; set; }
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Holding => HoldDownload is { Task.IsCompleted: false } && DownloadStarted.Task.IsCompleted;
        public IProgress<int>? Progress { get; private set; }
        public int Checks => _checks;
        public ConcurrentQueue<string> Downloaded { get; } = new();

        public string? PendingVersion => Pending;

        public string? PendingNotes => PendingNotesText;

        public Task<AppUpdateFound?> CheckAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _checks);
            if (FailChecks)
            {
                throw new HttpRequestException("offline");
            }
            return Task.FromResult(Next is null ? null : new AppUpdateFound(Next, Next, NextNotes));
        }

        public async Task DownloadAsync(AppUpdateFound update, IProgress<int> progress, CancellationToken ct)
        {
            Progress = progress;
            DownloadStarted.TrySetResult();
            if (HoldDownload is { } hold)
            {
                await hold.Task.WaitAsync(ct);
            }
            if (FailDownloads)
            {
                throw new IOException("checksum mismatch");
            }
            progress.Report(100);
            Downloaded.Enqueue(update.Version);
            Pending = update.Version;
            PendingNotesText = update.Notes;
        }

        public void ApplyOnExit(bool restart)
        {
            if (FailApply)
            {
                throw new FileNotFoundException("Update.exe");
            }
            calls.Enqueue(restart ? "apply (restart)" : "apply");
        }
    }

    private sealed class FakeServerStop(ConcurrentQueue<string> calls) : IServerStopForUpdate
    {
        public bool WasRunning { get; set; }

        public Task<bool> StopForUpdateAsync(CancellationToken ct)
        {
            calls.Enqueue("stop server");
            return Task.FromResult(WasRunning);
        }

        public Task ResumeAfterFailedUpdateAsync(CancellationToken ct)
        {
            calls.Enqueue("resume server");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeQuitter(ConcurrentQueue<string> calls) : IAppQuitter
    {
        public void Quit() => calls.Enqueue("quit");
    }
}
