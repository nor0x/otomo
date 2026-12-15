using System.Text.Json;
using Otomo.App.Shared.EmbeddedServer;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>Spec 21 §5.4 and NA-05: the embedded server manager over fakes of the process, HTTP, files, ports and clock.</summary>
public sealed class EmbeddedServerManagerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Start_launches_otomo_server_in_embedded_mode_and_sets_the_active_connection()
    {
        using var f = new EmbeddedServerFakes();

        await f.Manager.StartAsync(Ct);

        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
        var process = f.Launcher.Started.ShouldHaveSingleItem();
        var port = int.Parse(process.Argument("--urls")["http://127.0.0.1:".Length..], System.Globalization.CultureInfo.InvariantCulture);
        process.Arguments.ShouldBe([
            "--mode", "embedded",
            "--data-dir", EmbeddedServerFakes.DataDir,
            "--urls", $"http://127.0.0.1:{port}",
            "--embedded-token-file", f.TokenPath,
            "--parent-pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ]);
        f.Manager.BaseUrl.ShouldBe(new Uri($"http://127.0.0.1:{port}/"));
        f.Files.Directories.ShouldContain(EmbeddedServerFakes.DataDir);

        var token = f.Files.Files[f.TokenPath];
        token.Secret.ShouldBeTrue("the token file is written 0600");
        token.Content.ShouldMatch("^ote_[A-Za-z0-9_-]{43}$");
        var connection = f.Connection.Current.ShouldNotBeNull();
        connection.BaseUrl.ShouldBe($"http://127.0.0.1:{port}");
        connection.Token.ShouldBe(token.Content);
        connection.ProfileId.ShouldBe("local");
        f.States.ShouldBe([EmbeddedServerState.Starting, EmbeddedServerState.Running]);
        f.Files.Text(f.InfoPath).ShouldBeNull("embedded.json is only for a server kept running");
    }

    [Fact]
    public async Task Start_is_idempotent()
    {
        using var f = new EmbeddedServerFakes();
        var ready = false;
        f.Client.Ready = _ => ready;

        var first = f.Manager.StartAsync(Ct);
        var second = f.Manager.StartAsync(Ct);
        await EmbeddedServerFakes.Until(() => f.Client.ReadyProbes > 0, "the first health probe");
        ready = true;
        await f.AdvanceUntil(() => first.IsCompleted && second.IsCompleted, EmbeddedServerManager.ReadyPollInterval, TimeSpan.FromSeconds(5), "start");
        await f.Manager.StartAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
    }

    [Fact]
    public async Task Each_app_run_gets_a_new_random_token()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        var first = f.Files.Text(f.TokenPath);
        await f.Manager.QuitAsync(Ct);
        f.Files.Text(f.TokenPath).ShouldBeNull("stopping deletes the token file");

        await f.NextAppRun().StartAsync(Ct);

        var second = f.Files.Text(f.TokenPath).ShouldNotBeNull();
        second.ShouldNotBe(first);
        f.Connection.Current!.Token.ShouldBe(second);
    }

    [Fact]
    public async Task Start_waits_for_health_ready()
    {
        using var f = new EmbeddedServerFakes();
        var ready = false;
        f.Client.Ready = _ => ready;

        var start = f.Manager.StartAsync(Ct);
        await f.AdvanceUntil(() => f.Client.ReadyProbes >= 5, EmbeddedServerManager.ReadyPollInterval, TimeSpan.FromSeconds(10), "five probes");

        f.Manager.State.ShouldBe(EmbeddedServerState.Starting);
        f.Connection.Current.ShouldBeNull();
        ready = true;
        await f.AdvanceUntil(() => start.IsCompleted, EmbeddedServerManager.ReadyPollInterval, TimeSpan.FromSeconds(5), "start");
        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
    }

    [Fact]
    public async Task A_server_not_ready_within_60_seconds_is_killed_and_the_manager_gives_up()
    {
        using var f = new EmbeddedServerFakes();
        f.Client.Ready = _ => false;

        var start = f.Manager.StartAsync(Ct);
        await EmbeddedServerFakes.Until(() => f.Client.ReadyProbes > 0, "the first probe");
        f.Time.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(20, Ct);
        f.Manager.State.ShouldBe(EmbeddedServerState.Starting);
        await f.AdvanceUntil(() => start.IsCompleted, EmbeddedServerManager.ReadyPollInterval, TimeSpan.FromSeconds(10), "the timeout");

        f.Manager.State.ShouldBe(EmbeddedServerState.Crashed);
        f.Manager.Failure.ShouldBe(EmbeddedServerFailure.NotReady);
        f.Launcher.Last.Killed.ShouldBeTrue();
        f.Launcher.Started.Count.ShouldBe(1, "a server that hangs is not restarted");
        f.Connection.Current.ShouldBeNull();
        f.Files.Text(f.TokenPath).ShouldBeNull();
    }

    [Fact]
    public async Task A_crash_restarts_the_server_on_the_same_port_with_the_same_token()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        var first = f.Launcher.Last;
        var connection = f.Connection.Current;

        first.Exit(139);
        await EmbeddedServerFakes.Until(() => f.Launcher.Started.Count == 2 && f.Manager.State == EmbeddedServerState.Running, "the restart");

        var second = f.Launcher.Last;
        second.Argument("--urls").ShouldBe(first.Argument("--urls"));
        f.Files.Text(f.TokenPath).ShouldBe(connection!.Token);
        f.Connection.Current.ShouldBe(connection);
        f.Manager.BaseUrl.ShouldBe(new Uri(first.Argument("--urls") + "/"));
        f.States.ShouldBe([EmbeddedServerState.Starting, EmbeddedServerState.Running, EmbeddedServerState.Starting, EmbeddedServerState.Running]);
        f.Manager.RecentOutput.ShouldContain(l => l.Contains("stopped unexpectedly (exit code 139)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restart_picks_a_new_port_when_the_old_one_is_taken()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        var oldUrl = f.Manager.BaseUrl!;
        f.Ports.Taken[oldUrl.Port] = true;

        f.Launcher.Last.Exit(1);
        await EmbeddedServerFakes.Until(() => f.Launcher.Started.Count == 2 && f.Manager.State == EmbeddedServerState.Running, "the restart");

        f.Manager.BaseUrl!.Port.ShouldNotBe(oldUrl.Port);
        f.Connection.Current!.BaseUrl.ShouldBe(f.Manager.BaseUrl.GetLeftPart(UriPartial.Authority));
    }

    [Fact]
    public async Task After_three_restarts_within_five_minutes_the_next_crash_is_final()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);

        for (var restart = 1; restart <= 3; restart++)
        {
            f.Time.Advance(TimeSpan.FromSeconds(30));
            f.Launcher.Last.Exit(1);
            var expected = restart + 1;
            await EmbeddedServerFakes.Until(() => f.Launcher.Started.Count == expected && f.Manager.State == EmbeddedServerState.Running, $"restart {restart}");
        }
        f.Launcher.Last.Exit(1);
        await EmbeddedServerFakes.Until(() => f.Manager.State == EmbeddedServerState.Crashed, "giving up");

        f.Manager.Failure.ShouldBe(EmbeddedServerFailure.CrashedTooOften);
        f.Launcher.Started.Count.ShouldBe(4);
        f.Connection.Current.ShouldBeNull();
        f.Manager.BaseUrl.ShouldBeNull();
        f.Files.Text(f.TokenPath).ShouldBeNull();
        f.Manager.RecentOutput.Count(l => l.Contains("stopped unexpectedly", StringComparison.Ordinal)).ShouldBe(4);
    }

    [Fact]
    public async Task Crashes_more_than_five_minutes_apart_keep_being_restarted()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);

        for (var restart = 1; restart <= 6; restart++)
        {
            f.Time.Advance(TimeSpan.FromMinutes(2));
            f.Launcher.Last.Exit(1);
            var expected = restart + 1;
            await EmbeddedServerFakes.Until(() => f.Launcher.Started.Count == expected && f.Manager.State == EmbeddedServerState.Running, $"restart {restart}");
        }

        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
    }

    [Fact]
    public async Task Exits_before_ready_count_as_crashes()
    {
        using var f = new EmbeddedServerFakes();
        f.Client.Ready = _ => false;
        f.Launcher.OutputOnStart.Add("fail: the database is locked");
        var start = f.Manager.StartAsync(Ct);

        for (var launch = 1; launch <= 4; launch++)
        {
            var expected = launch;
            await EmbeddedServerFakes.Until(() => f.Launcher.Started.Count == expected, $"launch {launch}");
            f.Launcher.Last.Exit(3);
        }
        await start;

        f.Manager.State.ShouldBe(EmbeddedServerState.Crashed);
        f.Manager.Failure.ShouldBe(EmbeddedServerFailure.CrashedTooOften);
        f.Launcher.Started.Count.ShouldBe(4);
        f.Manager.RecentOutput.ShouldContain("fail: the database is locked");
    }

    [Fact]
    public async Task Restart_after_giving_up_starts_again_with_a_fresh_budget()
    {
        using var f = new EmbeddedServerFakes();
        f.Launcher.NotFound = true;
        await f.Manager.StartAsync(Ct);
        f.Manager.Failure.ShouldBe(EmbeddedServerFailure.NotFound);

        f.Launcher.NotFound = false;
        await f.Manager.StartAsync(Ct);

        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
        f.Manager.Failure.ShouldBe(EmbeddedServerFailure.None);
    }

    [Fact]
    public async Task A_missing_server_is_reported_as_not_found()
    {
        using var f = new EmbeddedServerFakes();
        f.Launcher.NotFound = true;

        await f.Manager.StartAsync(Ct);

        f.Manager.State.ShouldBe(EmbeddedServerState.Crashed);
        f.Manager.Failure.ShouldBe(EmbeddedServerFailure.NotFound);
        f.Connection.Current.ShouldBeNull();
        f.Manager.RecentOutput.ShouldContain(l => l.Contains("not found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_asks_the_server_to_shut_down_with_the_embedded_token()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        var token = f.Connection.Current!.Token;
        var url = f.Manager.BaseUrl;

        await f.Manager.StopAsync(Ct);

        f.Client.ShutdownRequests.ShouldHaveSingleItem().ShouldBe((url!, token!));
        f.Launcher.Last.Killed.ShouldBeFalse();
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
        f.Manager.BaseUrl.ShouldBeNull();
        f.Connection.Current.ShouldBeNull();
        f.Files.Text(f.TokenPath).ShouldBeNull();
        await Task.Delay(50, Ct);
        f.Launcher.Started.Count.ShouldBe(1, "a stop is no crash");
    }

    [Fact]
    public async Task Stop_kills_a_server_that_does_not_exit_within_30_seconds()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        f.Client.ExitsOnShutdown = false;

        var stop = f.Manager.StopAsync(Ct);
        await EmbeddedServerFakes.Until(() => !f.Client.ShutdownRequests.IsEmpty, "the shutdown request");
        f.Time.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(20, Ct);
        f.Launcher.Last.Killed.ShouldBeFalse();
        await f.AdvanceUntil(() => stop.IsCompleted, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), "the stop");

        f.Launcher.Last.Killed.ShouldBeTrue();
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
    }

    [Fact]
    public async Task Stop_kills_at_once_when_the_shutdown_request_fails()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        f.Client.AcceptsShutdown = false;

        await f.Manager.StopAsync(Ct);

        f.Launcher.Last.Killed.ShouldBeTrue();
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
    }

    [Fact]
    public async Task Stop_during_start_cancels_it_and_ends_the_process()
    {
        using var f = new EmbeddedServerFakes();
        f.Client.Ready = _ => false;
        _ = f.Manager.StartAsync(Ct);
        await EmbeddedServerFakes.Until(() => f.Client.ReadyProbes > 0, "the first probe");

        await f.Manager.StopAsync(Ct);

        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
        f.Launcher.Last.Exited.IsCompleted.ShouldBeTrue();
        f.Launcher.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Quit_stops_the_server_by_default()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);

        await f.Manager.QuitAsync(Ct);

        f.Client.ShutdownRequests.Count.ShouldBe(1);
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
    }

    [Fact]
    public async Task Keep_running_starts_without_parent_pid_records_embedded_json_and_survives_quit()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);

        await f.Manager.StartAsync(Ct);
        var process = f.Launcher.Last;
        process.Arguments.ShouldNotContain("--parent-pid");
        var json = f.Files.Text(f.InfoPath).ShouldNotBeNull();
        var info = JsonSerializer.Deserialize(json, EmbeddedServerJsonContext.Default.EmbeddedServerInfo).ShouldNotBeNull();
        info.ShouldBe(new EmbeddedServerInfo(f.Manager.BaseUrl!.Port, f.TokenPath, process.Id));
        json.ShouldNotContain(f.Connection.Current!.Token!);

        await f.Manager.QuitAsync(Ct);

        f.Client.ShutdownRequests.ShouldBeEmpty();
        process.Exited.IsCompleted.ShouldBeFalse();
        f.Files.Text(f.InfoPath).ShouldNotBeNull();
        f.Files.Text(f.TokenPath).ShouldNotBeNull();
    }

    [Fact]
    public async Task Release_stops_the_server_and_clears_only_the_local_connection()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);

        await f.Manager.ReleaseAsync(Ct);

        f.Client.ShutdownRequests.Count.ShouldBe(1);
        f.Launcher.Last.Exited.IsCompleted.ShouldBeTrue();
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
        f.Connection.Current.ShouldBeNull();
        f.Files.Text(f.TokenPath).ShouldBeNull();

        // A remote profile is active now: quitting the app touches nothing, and the remote connection stays.
        f.Connection.Set(new Bridge.NativeConnection("https://otomo.example", "otd_x", "remote-1"));
        await f.Manager.QuitAsync(Ct);
        f.Connection.Current!.ProfileId.ShouldBe("remote-1");
    }

    [Fact]
    public async Task Release_leaves_a_kept_server_running_and_the_next_start_reconnects_to_it()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        var process = f.Launcher.Last;
        var url = f.Manager.BaseUrl;

        await f.Manager.ReleaseAsync(Ct);

        f.Client.ShutdownRequests.ShouldBeEmpty();
        process.Exited.IsCompleted.ShouldBeFalse();
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
        f.Connection.Current.ShouldBeNull();
        f.Files.Text(f.InfoPath).ShouldNotBeNull();
        f.Files.Text(f.TokenPath).ShouldNotBeNull();

        // Quitting while a remote profile is active leaves it running and recorded.
        await f.Manager.QuitAsync(Ct);
        process.Exited.IsCompleted.ShouldBeFalse();
        f.Files.Text(f.InfoPath).ShouldNotBeNull();

        // A crash while released is not restarted: the server is no longer this app run's to supervise.
        await f.Manager.StartAsync(Ct);
        f.Launcher.Started.Count.ShouldBe(1, "reconnected, not started again");
        f.Manager.BaseUrl.ShouldBe(url);
        f.Connection.Current!.ProfileId.ShouldBe("local");
    }

    [Fact]
    public async Task Release_without_a_process_leaves_a_server_recorded_by_an_earlier_run_alone()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        var process = f.Launcher.Last;
        await f.Manager.QuitAsync(Ct);

        // The next app run starts with a remote profile: the manager never started, then the user switches profiles.
        var next = f.NextAppRun();
        await next.ReleaseAsync(Ct);
        await next.QuitAsync(Ct);

        process.Exited.IsCompleted.ShouldBeFalse();
        f.Client.ShutdownRequests.ShouldBeEmpty();
        f.Files.Text(f.InfoPath).ShouldNotBeNull();
        f.Files.Text(f.TokenPath).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_released_kept_server_that_crashes_is_not_restarted()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        await f.Manager.ReleaseAsync(Ct);
        f.Connection.Set(new Bridge.NativeConnection("https://otomo.example", "otd_x", "remote-1"));

        f.Launcher.Last.Exit(1);
        await Task.Delay(50, Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        f.Manager.State.ShouldBe(EmbeddedServerState.Stopped);
        f.Connection.Current!.ProfileId.ShouldBe("remote-1");
    }

    [Fact]
    public async Task The_next_app_run_reconnects_to_a_server_kept_running()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        var token = f.Connection.Current!.Token;
        var url = f.Manager.BaseUrl;
        await f.Manager.QuitAsync(Ct);
        f.Connection.Clear();

        var next = f.NextAppRun();
        await next.StartAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1, "no second server");
        next.State.ShouldBe(EmbeddedServerState.Running);
        next.BaseUrl.ShouldBe(url);
        f.Connection.Current.ShouldBe(new Bridge.NativeConnection(url!.GetLeftPart(UriPartial.Authority), token, "local"));
        next.RecentOutput.ShouldContain(l => l.Contains("Reconnected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_reconnected_server_is_stopped_on_quit_when_keep_running_is_off()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        await f.Manager.QuitAsync(Ct);
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": false }""", Ct);

        var next = f.NextAppRun();
        await next.StartAsync(Ct);
        await next.QuitAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        f.Client.ShutdownRequests.Count.ShouldBe(1);
        f.Launcher.Last.Exited.IsCompleted.ShouldBeTrue();
        f.Files.Text(f.InfoPath).ShouldBeNull();
        next.State.ShouldBe(EmbeddedServerState.Stopped);
    }

    [Fact]
    public async Task A_kept_server_that_is_gone_is_replaced()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteSecretAsync(f.TokenPath, EmbeddedServerManager.NewToken(), Ct);
        await f.Files.WriteTextAsync(f.InfoPath, Info(41999, f.TokenPath, 4242), Ct);

        await f.Manager.StartAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
        f.Files.Text(f.InfoPath).ShouldBeNull();
    }

    [Fact]
    public async Task A_kept_server_that_does_not_accept_the_token_is_left_alone_and_a_new_one_starts()
    {
        using var f = new EmbeddedServerFakes();
        var stranger = f.Launcher.AddKeptProcess(4242);
        await f.Files.WriteSecretAsync(f.TokenPath, EmbeddedServerManager.NewToken(), Ct);
        await f.Files.WriteTextAsync(f.InfoPath, Info(41999, f.TokenPath, 4242), Ct);
        f.Client.AcceptsToken = (url, _) => url.Port != 41999;

        await f.Manager.StartAsync(Ct);

        stranger.Killed.ShouldBeFalse();
        f.Launcher.Started.Count.ShouldBe(1);
        f.Manager.BaseUrl!.Port.ShouldNotBe(41999);
    }

    [Theory]
    [InlineData("/elsewhere/token")]
    [InlineData("")]
    public async Task Embedded_json_naming_another_token_file_is_ignored(string tokenFile)
    {
        using var f = new EmbeddedServerFakes();
        f.Launcher.AddKeptProcess(4242);
        await f.Files.WriteTextAsync(f.InfoPath, Info(41999, tokenFile, 4242), Ct);

        await f.Manager.StartAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        f.Manager.BaseUrl!.Port.ShouldNotBe(41999);
    }

    [Fact]
    public async Task Invalid_files_fall_back_to_defaults()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, "{ not json", Ct);
        await f.Files.WriteTextAsync(f.InfoPath, "[]", Ct);

        await f.Manager.StartAsync(Ct);

        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
        f.Launcher.Last.Arguments.ShouldContain("--parent-pid");
    }

    [Fact]
    public async Task The_token_appears_in_no_log_output_or_file_but_the_token_file()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        await f.Manager.StartAsync(Ct);
        var token = f.Connection.Current!.Token!;
        // A server line that (wrongly) contained it.
        f.Launcher.OutputOnStart.Add($"info: bearer {token} accepted");
        f.Launcher.Last.Exit(1);
        await EmbeddedServerFakes.Until(() => f.Launcher.Started.Count == 2 && f.Manager.State == EmbeddedServerState.Running, "the restart");
        f.Launcher.NotFound = true;
        f.Launcher.Last.Exit(1);
        await EmbeddedServerFakes.Until(() => f.Manager.State == EmbeddedServerState.Crashed, "the failure");

        f.Log.Lines.ShouldNotBeEmpty();
        f.Log.Lines.ShouldAllBe(l => !l.Contains(token, StringComparison.Ordinal));
        f.Manager.RecentOutput.ShouldAllBe(l => !l.Contains(token, StringComparison.Ordinal));
        f.Manager.RecentOutput.ShouldContain("info: bearer ote_… accepted");
        f.Launcher.Started.SelectMany(p => p.Arguments).ShouldAllBe(a => !a.Contains(token, StringComparison.Ordinal));
        f.Files.Files.Where(kv => kv.Key != f.TokenPath).ShouldAllBe(kv => !kv.Value.Content.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recent_output_keeps_the_last_500_lines()
    {
        using var f = new EmbeddedServerFakes();
        for (var i = 0; i < 600; i++)
        {
            f.Launcher.OutputOnStart.Add($"line {i}");
        }

        await f.Manager.StartAsync(Ct);

        var output = f.Manager.RecentOutput;
        output.Count.ShouldBe(500);
        output[^1].ShouldStartWith("[otomo app] otomo-server started");
        output[0].ShouldBe("line 101");
    }

    [Fact]
    public void Tokens_are_ote_with_32_random_bytes()
    {
        var tokens = Enumerable.Range(0, 20).Select(_ => EmbeddedServerManager.NewToken()).ToList();
        tokens.ShouldAllBe(t => System.Text.RegularExpressions.Regex.IsMatch(t, "^ote_[A-Za-z0-9_-]{43}$"));
        tokens.Distinct().Count().ShouldBe(20);
    }

    private static string Info(int port, string tokenFile, int pid) =>
        JsonSerializer.Serialize(new EmbeddedServerInfo(port, tokenFile, pid), EmbeddedServerJsonContext.Default.EmbeddedServerInfo);
}
