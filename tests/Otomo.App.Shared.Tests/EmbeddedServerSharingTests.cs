using System.Text.Json;
using Otomo.App.Shared.EmbeddedServer;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>Spec 21 NA-11, D48: "Allow other devices to connect" in the embedded server manager.</summary>
public sealed class EmbeddedServerSharingTests
{
    private const string Lan = "http://192.168.1.10:5280";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task Settings(EmbeddedServerFakes f, DesktopSettings settings) =>
        f.Files.WriteTextAsync(f.SettingsPath, JsonSerializer.Serialize(settings, EmbeddedServerJsonContext.Default.DesktopSettings), Ct);

    private static DesktopSettings Shared(int port = 5280, string url = Lan, bool keep = false) => new(keep, true, port, url);

    [Fact]
    public async Task Sharing_listens_on_every_interface_on_the_fixed_port_and_the_app_stays_on_loopback()
    {
        using var f = new EmbeddedServerFakes();
        await Settings(f, Shared());

        await f.Manager.StartAsync(Ct);

        var process = f.Launcher.Started.ShouldHaveSingleItem();
        process.Argument("--urls").ShouldBe("http://0.0.0.0:5280");
        process.Argument("--public-base-url").ShouldBe(Lan);
        f.Manager.BaseUrl.ShouldBe(new Uri("http://127.0.0.1:5280/"));
        f.Connection.Current!.BaseUrl.ShouldBe("http://127.0.0.1:5280");
        f.Manager.Sharing.ShouldBe(SharingState.On);
    }

    [Fact]
    public async Task Without_sharing_the_server_stays_on_a_loopback_port_without_a_public_base_url()
    {
        using var f = new EmbeddedServerFakes();
        await Settings(f, new DesktopSettings(PublicBaseUrl: Lan));

        await f.Manager.StartAsync(Ct);

        var process = f.Launcher.Started.ShouldHaveSingleItem();
        process.Argument("--urls").ShouldStartWith("http://127.0.0.1:");
        process.Arguments.ShouldNotContain("--public-base-url");
        f.Manager.Sharing.ShouldBe(SharingState.Off);
    }

    [Fact]
    public async Task A_taken_port_falls_back_to_loopback_and_reports_port_in_use()
    {
        using var f = new EmbeddedServerFakes();
        f.Ports.TakenElsewhere[5280] = true;
        await Settings(f, Shared());

        await f.Manager.StartAsync(Ct);

        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
        var process = f.Launcher.Started.ShouldHaveSingleItem();
        process.Argument("--urls").ShouldStartWith("http://127.0.0.1:");
        process.Argument("--urls").ShouldNotEndWith(":5280");
        process.Arguments.ShouldNotContain("--public-base-url");
        f.Manager.Sharing.ShouldBe(SharingState.PortInUse);
        f.Manager.RecentOutput.ShouldContain(l => l.Contains("Port 5280 is in use", StringComparison.Ordinal));
    }

    [Fact]
    public void Sharing_is_stopped_while_no_server_runs()
    {
        using var f = new EmbeddedServerFakes();
        f.Manager.Sharing.ShouldBe(SharingState.Stopped);
    }

    [Fact]
    public async Task Turning_sharing_on_and_off_restarts_the_server_with_the_same_token()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        var token = f.Connection.Current!.Token;
        var first = f.Launcher.Last;

        await f.Manager.ApplySettingsAsync(Shared(), Ct);

        f.Launcher.Started.Count.ShouldBe(2);
        f.Client.ShutdownRequests.Count.ShouldBe(1);
        first.Exited.IsCompleted.ShouldBeTrue();
        f.Launcher.Last.Argument("--urls").ShouldBe("http://0.0.0.0:5280");
        f.Manager.State.ShouldBe(EmbeddedServerState.Running);
        f.Manager.Sharing.ShouldBe(SharingState.On);
        f.Connection.Current!.Token.ShouldBe(token);
        f.Connection.Current.BaseUrl.ShouldBe("http://127.0.0.1:5280");
        (await f.Manager.GetSettingsAsync(Ct)).ShouldBe(Shared());

        await f.Manager.ApplySettingsAsync(new DesktopSettings(PublicBaseUrl: Lan), Ct);

        f.Launcher.Started.Count.ShouldBe(3);
        f.Launcher.Last.Argument("--urls").ShouldStartWith("http://127.0.0.1:");
        f.Manager.Sharing.ShouldBe(SharingState.Off);
        f.Connection.Current!.Token.ShouldBe(token);
    }

    [Fact]
    public async Task A_new_port_or_address_restarts_the_shared_server()
    {
        using var f = new EmbeddedServerFakes();
        await Settings(f, Shared());
        await f.Manager.StartAsync(Ct);

        await f.Manager.ApplySettingsAsync(Shared(url: "https://desk.tailnet.ts.net"), Ct);
        f.Launcher.Started.Count.ShouldBe(2);
        f.Launcher.Last.Argument("--public-base-url").ShouldBe("https://desk.tailnet.ts.net");

        await f.Manager.ApplySettingsAsync(Shared(port: 5299, url: "http://192.168.1.10:5299"), Ct);
        f.Launcher.Started.Count.ShouldBe(3);
        f.Launcher.Last.Argument("--urls").ShouldBe("http://0.0.0.0:5299");
        f.Manager.BaseUrl.ShouldBe(new Uri("http://127.0.0.1:5299/"));
    }

    [Fact]
    public async Task Unchanged_settings_and_keep_running_turned_off_need_no_restart()
    {
        using var f = new EmbeddedServerFakes();
        await Settings(f, Shared(keep: true));
        await f.Manager.StartAsync(Ct);

        await f.Manager.ApplySettingsAsync(Shared(keep: true), Ct);
        await f.Manager.ApplySettingsAsync(Shared(keep: false), Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        await f.Manager.QuitAsync(Ct);
        f.Launcher.Last.Exited.IsCompleted.ShouldBeTrue("keep-running is off at quit");
    }

    [Fact]
    public async Task Keep_running_turned_on_restarts_a_server_that_watches_the_app()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        f.Launcher.Last.Arguments.ShouldContain("--parent-pid");

        await f.Manager.ApplySettingsAsync(new DesktopSettings(KeepServerRunning: true), Ct);

        f.Launcher.Started.Count.ShouldBe(2);
        f.Launcher.Last.Arguments.ShouldNotContain("--parent-pid");
        f.Files.Text(f.InfoPath).ShouldNotBeNull();
        await f.Manager.QuitAsync(Ct);
        f.Launcher.Last.Exited.IsCompleted.ShouldBeFalse("kept running");
    }

    [Fact]
    public async Task Applying_again_retries_a_port_that_was_in_use()
    {
        using var f = new EmbeddedServerFakes();
        f.Ports.TakenElsewhere[5280] = true;
        await Settings(f, Shared());
        await f.Manager.StartAsync(Ct);
        f.Manager.Sharing.ShouldBe(SharingState.PortInUse);
        f.Ports.TakenElsewhere.Clear();

        await f.Manager.ApplySettingsAsync(Shared(), Ct);

        f.Launcher.Started.Count.ShouldBe(2);
        f.Manager.Sharing.ShouldBe(SharingState.On);
    }

    [Fact]
    public async Task Settings_changed_while_released_are_only_saved()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        await f.Manager.ReleaseAsync(Ct);

        await f.Manager.ApplySettingsAsync(Shared(), Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        f.Manager.Sharing.ShouldBe(SharingState.Stopped);
        (await f.Manager.GetSettingsAsync(Ct)).AllowOtherDevices.ShouldBeTrue();
        await f.Manager.StartAsync(Ct);
        f.Launcher.Last.Argument("--urls").ShouldBe("http://0.0.0.0:5280");
    }

    [Fact]
    public async Task A_kept_shared_server_records_how_it_was_started_and_the_next_run_reconnects()
    {
        using var f = new EmbeddedServerFakes();
        await Settings(f, Shared(keep: true));
        await f.Manager.StartAsync(Ct);
        await f.Manager.QuitAsync(Ct);
        var info = JsonSerializer.Deserialize(f.Files.Text(f.InfoPath)!, EmbeddedServerJsonContext.Default.EmbeddedServerInfo)!;
        info.AllowOtherDevices.ShouldBeTrue();
        info.PublicBaseUrl.ShouldBe(Lan);
        info.Port.ShouldBe(5280);

        var next = f.NextAppRun();
        await next.StartAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        next.Sharing.ShouldBe(SharingState.On);
        next.RecentOutput.ShouldContain(l => l.Contains("Reconnected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_kept_server_started_for_other_settings_is_restarted_at_reconnect()
    {
        using var f = new EmbeddedServerFakes();
        await Settings(f, new DesktopSettings(KeepServerRunning: true));
        await f.Manager.StartAsync(Ct);
        await f.Manager.QuitAsync(Ct);
        var kept = f.Launcher.Last;
        await Settings(f, Shared(keep: true));

        var next = f.NextAppRun();
        await next.StartAsync(Ct);

        kept.Exited.IsCompleted.ShouldBeTrue("stopped through its shutdown endpoint");
        f.Client.ShutdownRequests.Count.ShouldBe(1);
        f.Launcher.Started.Count.ShouldBe(2);
        f.Launcher.Last.Argument("--urls").ShouldBe("http://0.0.0.0:5280");
        next.Sharing.ShouldBe(SharingState.On);
    }

    [Fact]
    public async Task Files_of_older_app_versions_still_read()
    {
        using var f = new EmbeddedServerFakes();
        await f.Files.WriteTextAsync(f.SettingsPath, """{ "keepServerRunning": true }""", Ct);
        (await f.Manager.GetSettingsAsync(Ct)).ShouldBe(new DesktopSettings(KeepServerRunning: true));
        await f.Manager.StartAsync(Ct);
        var pid = f.Launcher.Last.Id;
        await f.Manager.QuitAsync(Ct);
        // An embedded.json without the D48 fields: a loopback server, which matches sharing off.
        await f.Files.WriteTextAsync(f.InfoPath, $$"""{ "port": {{f.Manager.BaseUrl?.Port ?? 41001}}, "tokenFile": "{{f.TokenPath}}", "pid": {{pid}} }""", Ct);

        var next = f.NextAppRun();
        await next.StartAsync(Ct);

        f.Launcher.Started.Count.ShouldBe(1);
        next.Sharing.ShouldBe(SharingState.Off);
    }

    [Fact]
    public async Task The_owners_password_is_asked_of_the_running_server()
    {
        using var f = new EmbeddedServerFakes();
        (await f.Manager.OwnerHasPasswordAsync(Ct)).ShouldBeNull("no server runs");
        await f.Manager.StartAsync(Ct);
        f.Client.OwnerHasPassword = false;
        (await f.Manager.OwnerHasPasswordAsync(Ct)).ShouldBe(false);
        f.Client.OwnerHasPassword = true;
        (await f.Manager.OwnerHasPasswordAsync(Ct)).ShouldBe(true);
        await f.Manager.ReleaseAsync(Ct);
        (await f.Manager.OwnerHasPasswordAsync(Ct)).ShouldBeNull("another profile is active");
    }

    [Fact]
    public async Task The_token_is_in_neither_settings_file()
    {
        using var f = new EmbeddedServerFakes();
        await f.Manager.StartAsync(Ct);
        await f.Manager.ApplySettingsAsync(Shared(keep: true), Ct);
        var token = f.Connection.Current!.Token!;

        f.Files.Text(f.SettingsPath)!.ShouldNotContain(token);
        f.Files.Text(f.InfoPath)!.ShouldNotContain(token);
        f.Files.Files[f.SettingsPath].Secret.ShouldBeFalse();
        f.Log.Lines.ShouldAllBe(l => !l.Contains(token, StringComparison.Ordinal));
    }
}
