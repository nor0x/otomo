using System.Net;
using Otomo.Core;
using Otomo.Sandbox.Contracts;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// BR-02: sandboxd's <c>/v1/browser/*</c> forwards to the otomo-browser service, which it starts on demand. Runs the real
/// sandboxd and the service from the repository (<c>sandbox/browser</c>) with Playwright from <c>web/node_modules</c>;
/// headful mode is covered by the Docker test in <see cref="SandboxImageTests"/>.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SandboxdBrowserTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixtures => Path.Combine(RepoPaths.Root, "tests", "fixtures", "web");

    private static async Task<SandboxdProcess> StartAsync(string[] capabilities)
    {
        var nodeModules = Path.Combine(RepoPaths.Root, "web", "node_modules");
        Assert.SkipUnless(Directory.Exists(Path.Combine(nodeModules, "playwright")), "web/node_modules has no Playwright (npm --prefix web ci).");
        var env = new Dictionary<string, string>
        {
            ["OTOMO_BROWSER_SERVICE"] = Path.Combine(RepoPaths.Root, "sandbox", "browser", "server.mjs"),
            ["NODE_PATH"] = nodeModules,
        };
        // sandboxd gives its processes the temporary home: point Playwright at the user's browser cache.
        var cache = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ms-playwright");
        if (Directory.Exists(cache))
        {
            env["PLAYWRIGHT_BROWSERS_PATH"] = cache;
        }
        return await SandboxdProcess.StartAsync(capabilities, bridge: false, env, Ct);
    }

    private static SandboxdClient ClientOf(SandboxdProcess sbd) => new(Guid.CreateVersion7(), sbd.BaseUri, sbd.Token);

    [Fact]
    public async Task Browser_routes_need_the_browser_capability()
    {
        await using var sbd = await SandboxdProcess.StartAsync(["shell"], ct: Ct);
        var browser = ClientOf(sbd).Browser;
        var error = await Should.ThrowAsync<OtomoException>(() => browser.StartAsync(BrowserModes.Headless, Ct));
        error.ErrorCode.ShouldBe("browser_unavailable");
        (await Should.ThrowAsync<OtomoException>(() => browser.StateAsync(Ct))).ErrorCode.ShouldBe("browser_unavailable");
    }

    [Fact]
    public async Task Headful_mode_needs_the_desktop_capability_and_modes_are_validated()
    {
        await using var sbd = await SandboxdProcess.StartAsync(["shell", "browser"], ct: Ct);
        var browser = ClientOf(sbd).Browser;
        (await Should.ThrowAsync<OtomoException>(() => browser.StartAsync(BrowserModes.Headful, Ct))).ErrorCode.ShouldBe("display_unavailable");
        (await Should.ThrowAsync<OtomoException>(() => browser.StartAsync("sideways", Ct))).ErrorCode.ShouldBe("invalid_mode");
    }

    [Fact]
    public async Task State_before_start_says_not_running_and_tools_need_a_started_browser()
    {
        await using var sbd = await SandboxdProcess.StartAsync(["shell", "browser"], ct: Ct);
        var browser = ClientOf(sbd).Browser;
        var state = await browser.StateAsync(Ct);
        state.Running.ShouldBeFalse();
        state.Tabs.ShouldBeEmpty();
        var error = await Should.ThrowAsync<OtomoException>(() => browser.NavigateAsync(new BrowserNavigateRequest { Url = "about:blank" }, Ct));
        error.ErrorCode.ShouldBe("browser_not_running");
        // Stopping a browser that does not run is fine.
        await browser.StopAsync(Ct);
    }

    [Fact]
    public async Task Screen_snapshots_never_start_a_display_and_are_not_activity()
    {
        // Snapshots and the home page's view-only stream are housekeeping, like health checks (spec 26 §6.8).
        SandboxdClient.IsHousekeeping("v1/screen/snapshot?width=640").ShouldBeTrue();
        SandboxdClient.IsHousekeeping("v1/screen?watch=1").ShouldBeTrue();
        SandboxdClient.IsHousekeeping("v1/screen").ShouldBeFalse();
        await using (var plain = await SandboxdProcess.StartAsync(["shell", "browser"], ct: Ct))
        {
            var activity = 0;
            var client = new SandboxdClient(Guid.CreateVersion7(), plain.BaseUri, plain.Token, () => Interlocked.Increment(ref activity));
            (await Should.ThrowAsync<OtomoException>(() => client.Browser.ScreenSnapshotAsync(640, Ct))).ErrorCode.ShouldBe("display_unavailable");
            activity.ShouldBe(0);
            await client.Browser.StateAsync(Ct);
            activity.ShouldBe(1);
        }
        await using var desktop = await SandboxdProcess.StartAsync(["shell", "browser", "desktop"], ct: Ct);
        (await Should.ThrowAsync<OtomoException>(() => ClientOf(desktop).Browser.ScreenSnapshotAsync(640, Ct))).ErrorCode.ShouldBe("display_not_running");
        using var anonymous = new HttpClient { BaseAddress = desktop.BaseUri };
        (await anonymous.GetAsync("v1/screen/snapshot", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Requests_need_the_token()
    {
        await using var sbd = await SandboxdProcess.StartAsync(["shell", "browser"], ct: Ct);
        using var anonymous = new HttpClient { BaseAddress = sbd.BaseUri };
        (await anonymous.GetAsync("v1/browser/state", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Headless_browser_navigates_snapshots_acts_and_takes_screenshots()
    {
        await using var sbd = await StartAsync(["shell", "browser"]);
        var browser = ClientOf(sbd).Browser;
        File.Copy(Path.Combine(Fixtures, "form.html"), Path.Combine(sbd.Workspace, "form.html"));
        try
        {
            (await browser.StartAsync(BrowserModes.Headless, Ct)).Status.ShouldBe("started");
            var page = "file://" + Path.Combine(sbd.Workspace, "form.html");
            var navigated = await browser.NavigateAsync(new BrowserNavigateRequest { Url = page }, Ct);
            navigated.Url.ShouldBe(page);

            var snapshot = await browser.SnapshotAsync(new BrowserSnapshotRequest(), Ct);
            snapshot.Snapshot.ShouldContain("textbox");
            snapshot.Truncated.ShouldBeFalse();
            var nameRef = System.Text.RegularExpressions.Regex.Match(snapshot.Snapshot, @"textbox ""Name""[^\n]*\[ref=([a-z0-9]+)\]").Groups[1].Value;
            nameRef.ShouldNotBeEmpty();
            var act = await browser.ActAsync(new BrowserActRequest { Action = BrowserActions.Fill, Ref = nameRef, Text = "Ada" }, Ct);
            act.Ok.ShouldBeTrue();
            var value = await browser.EvaluateAsync(new BrowserEvaluateRequest { Expression = "document.querySelector('[name=name]').value" }, Ct);
            value.Ok.ShouldBeTrue();
            value.Result.ShouldBe("\"Ada\"");

            var png = await browser.ScreenshotAsync(new BrowserScreenshotRequest(), Ct);
            png.AsSpan(0, 4).ToArray().ShouldBe(new byte[] { 0x89, 0x50, 0x4E, 0x47 });

            var state = await browser.StateAsync(Ct);
            state.Running.ShouldBeTrue();
            state.Mode.ShouldBe(BrowserModes.Headless);
            state.Tabs.ShouldHaveSingleItem().Url.ShouldBe(page);

            // Service errors come through with their code.
            var stale = await browser.ActAsync(new BrowserActRequest { Action = BrowserActions.Click, Ref = "e9999" }, Ct);
            stale.Ok.ShouldBeFalse();
            (await Should.ThrowAsync<OtomoException>(() => browser.NavigateAsync(new BrowserNavigateRequest { Url = "javascript:alert(1)" }, Ct)))
                .ErrorCode.ShouldBe("invalid_url");

            // The service listens on an owner-only Unix socket, nothing on TCP.
            var socket = Path.Combine(sbd.Home, ".otomo", "browser", "browser.sock");
            File.Exists(socket).ShouldBeTrue();
            (File.GetUnixFileMode(socket) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)).ShouldBe(UnixFileMode.None);
            var processes = await ClientOf(sbd).ListProcessesAsync(Ct);
            processes.ShouldContain(p => p.Name == "otomo-browser" && p.Status == ProcessStatuses.Running);
        }
        finally
        {
            await browser.StopAsync(Ct);
        }
        (await browser.StateAsync(Ct)).Running.ShouldBeFalse();
        var after = await ClientOf(sbd).ListProcessesAsync(Ct);
        after.ShouldNotContain(p => p.Name == "otomo-browser" && p.Status == ProcessStatuses.Running);
    }
}
