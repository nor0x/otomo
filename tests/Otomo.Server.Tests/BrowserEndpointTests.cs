using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Runtime.Browser;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>BR-04: the browser state and the driver lease over the API (spec 10 §6.1), with the fake sandbox.</summary>
public sealed class BrowserEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static AgentConfig BrowserConfig(BrowserMode mode = BrowserMode.Headful) =>
        SandboxTestApp.SandboxConfig() with { Browser = new BrowserSettings { Mode = mode } };

    /// <summary>Signs in and creates an agent with a sandbox and a browser; returns its sandbox.</summary>
    internal static async Task<(HttpClient Client, Guid AgentId, Guid SandboxId)> SetUpAsync(OtomoAppFactory app, BrowserMode mode = BrowserMode.Headful)
    {
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, BrowserConfig(mode), "Surfer");
        await using var db = app.CreateDbContext();
        return (client, agentId, (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value);
    }

    internal static async Task<T> OkAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    [Fact]
    public async Task Taking_control_makes_agent_browser_tools_fail_until_control_is_given_back()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("browser_snapshot"), Turns.Text("I will wait."), Turns.Tool("browser_snapshot"), Turns.Text("Done."));
        var events = new RecordingEventPublisher();
        await using var app = SandboxTestApp.Create(models);
        app.ExtraServices += services =>
        {
            services.RemoveAll<IEventPublisher>();
            services.AddSingleton<IEventPublisher>(events);
        };
        var (client, agentId, sandboxId) = await SetUpAsync(app);

        var state = await OkAsync<BrowserStatusDto>(await client.GetAsync($"/api/sandboxes/{sandboxId}/browser", Ct));
        (state.AgentId, state.Mode, state.Lease.Driver).ShouldBe((agentId, BrowserMode.Headful, BrowserDriver.None));

        var lease = await OkAsync<BrowserLeaseDto>(await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/takeover", null, Ct));
        (lease.Driver, lease.UserName, lease.IdleTimeoutSeconds).ShouldBe((BrowserDriver.User, "Owner", 600));
        lease.UserId.ShouldNotBeNull();

        var thread = await CreateThreadAsync(client, agentId);
        var run = await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "look")).RunId, RunStatus.Completed);
        var result = (await EntriesAsync(client, thread.Id)).Items.Single(e => e.Type == EntryTypes.ToolResult).Payload;
        result.GetProperty("status").GetString().ShouldBe(nameof(ToolResultStatus.Error));
        result.GetProperty("content")[0].GetProperty("text").GetString().ShouldBe(
            "Error (browser_taken_over): The user has taken control of the browser. Use ask_user if you need to wait for them to hand it back.");
        run.ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Failed);
        app.Provider().Session(sandboxId).Browser.Calls.ShouldBeEmpty();

        (await OkAsync<BrowserLeaseDto>(await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/giveback", null, Ct))).Driver.ShouldBe(BrowserDriver.None);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/giveback", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "lease_not_held");

        var again = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, again.Id, "look again")).RunId, RunStatus.Completed);
        (await EntriesAsync(client, again.Id)).Items.Single(e => e.Type == EntryTypes.ToolResult).Payload.GetProperty("status").GetString()
            .ShouldBe(nameof(ToolResultStatus.Ok));

        List<BrowserLeaseEventData> changes;
        lock (events.Events)
        {
            changes = [.. events.Events.Where(e => e.Type == BrowserLeaseEvents.Changed && e.Topic == $"agent:{agentId}").Select(e => (BrowserLeaseEventData)e.Data)];
        }
        changes.Select(c => c.Driver).ShouldBe([BrowserDriver.User, BrowserDriver.None, BrowserDriver.Agent, BrowserDriver.None]);
        changes[0].UserId.ShouldBe(lease.UserId);
    }

    [Fact]
    public async Task An_agent_without_a_browser_cannot_be_taken_over()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, _, sandboxId) = await SetUpAsync(app, BrowserMode.Off);

        (await OkAsync<BrowserStatusDto>(await client.GetAsync($"/api/sandboxes/{sandboxId}/browser", Ct))).Mode.ShouldBe(BrowserMode.Off);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/takeover", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_disabled");
        await (await client.GetAsync($"/api/sandboxes/{Guid.CreateVersion7()}/browser", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
    }

    [Fact]
    public async Task The_state_shows_the_running_browser_and_an_image_without_one()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, _, sandboxId) = await SetUpAsync(app);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(sandboxId) is not null), "the sandbox to run");
        var browser = app.Provider().Session(sandboxId).Browser;
        await browser.StartAsync("headful", Ct);
        await browser.NavigateAsync(new Otomo.Sandbox.Contracts.BrowserNavigateRequest { Url = "https://example.com/" }, Ct);

        var state = await OkAsync<BrowserStatusDto>(await client.GetAsync($"/api/sandboxes/{sandboxId}/browser", Ct));
        (state.Available, state.Running).ShouldBe((true, true));
        state.Tabs.ShouldHaveSingleItem().Url.ShouldBe("https://example.com/");

        browser.Available = false;
        state = await OkAsync<BrowserStatusDto>(await client.GetAsync($"/api/sandboxes/{sandboxId}/browser", Ct));
        (state.Available, state.Running).ShouldBe((false, false));
    }

    [Fact]
    public async Task A_fresh_screenshot_needs_a_running_browser_but_no_lease()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, _, sandboxId) = await SetUpAsync(app, BrowserMode.Headless);
        // The sandbox does not run: nothing is started.
        await (await client.GetAsync($"/api/sandboxes/{sandboxId}/browser/screenshot", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_not_running");
        app.Provider().EnsureCalls.ShouldBe(0);

        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(sandboxId) is not null), "the sandbox to run");
        var browser = app.Provider().Session(sandboxId).Browser;
        await (await client.GetAsync($"/api/sandboxes/{sandboxId}/browser/screenshot", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_not_running");
        browser.Mode.ShouldBeNull();

        await browser.StartAsync("headless", Ct);
        var response = await client.GetAsync($"/api/sandboxes/{sandboxId}/browser/screenshot", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Otomo.Sandbox.Fake.FakeSandboxBrowser.Png);
    }

    [Fact]
    public async Task Saving_a_screenshot_writes_a_png_into_the_workspace_without_the_lease()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, agentId, sandboxId) = await SetUpAsync(app);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(sandboxId) is not null), "the sandbox to run");
        var session = app.Provider().Session(sandboxId);
        var browser = session.Browser;
        await browser.StartAsync("headful", Ct);
        await browser.NavigateAsync(new Otomo.Sandbox.Contracts.BrowserNavigateRequest { Url = "https://example.com/" }, Ct);
        browser.Calls.Clear();
        // The fake clock stands still, so every save below happens in the same second.
        var stem = "screenshot-" + app.Clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var url = $"/api/sandboxes/{sandboxId}/browser/screenshots";

        // Nobody drives; no body at all is the visible area of the active tab.
        var response = await client.PostAsync(url, null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var saved = (await response.Content.ReadFromJsonAsync<BrowserSavedScreenshotDto>(OtomoJson.Options, Ct))!;
        saved.Path.ShouldBe($"screenshots/{stem}.png");
        saved.SizeBytes.ShouldBe(Otomo.Sandbox.Fake.FakeSandboxBrowser.Png.Length);
        (saved.Url, saved.TakenAt).ShouldBe(("https://example.com/", app.Clock.GetUtcNow()));
        response.Headers.Location!.OriginalString.ShouldBe(
            $"/api/sandboxes/{sandboxId}/files/content?path=%2Fhome%2Fagent%2Fworkspace%2Fscreenshots%2F{stem}.png");
        var first = $"/home/agent/workspace/screenshots/{stem}.png";
        session.FileExists(first).ShouldBeTrue();
        Convert.ToString(session.ModeOf(first), 8).ShouldBe("644");
        (await session.ReadFileAsync(first, 0, null, Ct)).Data.ShouldBe(Otomo.Sandbox.Fake.FakeSandboxBrowser.Png);
        var request = (Otomo.Sandbox.Contracts.BrowserScreenshotRequest)browser.Calls.Single(c => c.Op == "screenshot").Request!;
        (request.FullPage, request.TabId).ShouldBe((null, null));

        // The same second while an agent call holds the lease: a new name; fullPage and the tab are passed through.
        browser.Calls.Clear();
        var tab = (await browser.StateAsync(Ct)).Tabs.Single().Id;
        await using (await app.Services.GetRequiredService<IBrowserLeaseService>().TryAcquireForAgentAsync(agentId, Ct))
        {
            saved = await CreatedAsync(await client.PostAsJsonAsync(url, new BrowserSaveScreenshotDto(true, tab), Ct));
        }
        saved.Path.ShouldBe($"screenshots/{stem}-2.png");
        request = (Otomo.Sandbox.Contracts.BrowserScreenshotRequest)browser.Calls.Single(c => c.Op == "screenshot").Request!;
        (request.FullPage, request.TabId).ShouldBe((true, tab));

        // While the user drives too.
        await OkAsync<BrowserLeaseDto>(await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/takeover", null, Ct));
        (await CreatedAsync(await client.PostAsJsonAsync(url, new BrowserSaveScreenshotDto(false, null), Ct))).Path
            .ShouldBe($"screenshots/{stem}-3.png");

        var listing = await OkAsync<SandboxFileListDto>(await client.GetAsync($"/api/sandboxes/{sandboxId}/files?path=/home/agent/workspace/screenshots", Ct));
        listing.Entries.Select(e => e.Name).ShouldBe(
            [$"{stem}-2.png", $"{stem}-3.png", $"{stem}.png"], ignoreOrder: true);
    }

    [Fact]
    public async Task Saving_a_screenshot_needs_a_running_browser_and_never_starts_one()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, _, sandboxId) = await SetUpAsync(app, BrowserMode.Headless);
        var url = $"/api/sandboxes/{sandboxId}/browser/screenshots";

        // The sandbox does not run: nothing is started.
        await (await client.PostAsync(url, null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_not_running");
        app.Provider().EnsureCalls.ShouldBe(0);

        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(sandboxId) is not null), "the sandbox to run");
        var session = app.Provider().Session(sandboxId);
        await (await client.PostAsync(url, null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_not_running");
        session.Browser.Mode.ShouldBeNull();
        await Should.ThrowAsync<OtomoException>(() => session.StatAsync("/home/agent/workspace/screenshots", Ct));

        // Headless works like headful.
        await session.Browser.StartAsync("headless", Ct);
        (await CreatedAsync(await client.PostAsync(url, null, Ct))).Path.ShouldStartWith("screenshots/screenshot-");

        await (await client.PostAsync($"/api/sandboxes/{Guid.CreateVersion7()}/browser/screenshots", null, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
    }

    [Fact]
    public async Task Saving_a_screenshot_is_refused_when_the_browser_is_off_and_in_another_workspace()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, _, sandboxId) = await SetUpAsync(app, BrowserMode.Off);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/screenshots", null, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_disabled");
        app.Provider().EnsureCalls.ShouldBe(0);

        // A running browser of another workspace's agent: not found, nothing written.
        var otherAgent = await CreateAgentAsync(client, BrowserConfig(), "Other");
        Guid otherSandbox;
        await using (var db = app.CreateDbContext())
        {
            otherSandbox = (await db.Agents.FindAsync([otherAgent], Ct))!.SandboxId!.Value;
        }
        await (await client.PostAsync($"/api/sandboxes/{otherSandbox}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(otherSandbox) is not null), "the sandbox to run");
        var session = app.Provider().Session(otherSandbox);
        await session.Browser.StartAsync("headful", Ct);
        var other = await RunTraceTests.OtherWorkspaceAsync(app);
        await using (var db = app.CreateDbContext())
        {
            await db.Sandboxes.IgnoreQueryFilters().Where(s => s.Id == otherSandbox).ExecuteUpdateAsync(u => u.SetProperty(s => s.WorkspaceId, other), Ct);
            await db.Agents.IgnoreQueryFilters().Where(a => a.Id == otherAgent).ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkspaceId, other), Ct);
        }
        await (await client.PostAsync($"/api/sandboxes/{otherSandbox}/browser/screenshots", null, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
        await Should.ThrowAsync<OtomoException>(() => session.StatAsync("/home/agent/workspace/screenshots", Ct));
    }

    private static async Task<BrowserSavedScreenshotDto> CreatedAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<BrowserSavedScreenshotDto>(OtomoJson.Options, Ct))!;
    }

    [Fact]
    public async Task Only_the_driving_user_navigates_and_switches_tabs()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, agentId, sandboxId) = await SetUpAsync(app);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(sandboxId) is not null), "the sandbox to run");
        var browser = app.Provider().Session(sandboxId).Browser;
        await browser.StartAsync("headful", Ct);
        browser.Calls.Clear();

        // Not driving: refused, nothing reaches the browser.
        await (await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/navigate", new BrowserNavigateDto("https://example.com/", null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "lease_not_held");
        await (await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/tabs", new BrowserTabsDto("new", null, null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "lease_not_held");
        browser.Calls.ShouldBeEmpty();

        await OkAsync<BrowserLeaseDto>(await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/takeover", null, Ct));
        await (await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/navigate", new BrowserNavigateDto("javascript:alert(1)", null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_url");
        await (await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/tabs", new BrowserTabsDto("close", null, null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_tab_op");
        var page = await OkAsync<Otomo.Sandbox.Contracts.BrowserNavigateResult>(
            await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/navigate", new BrowserNavigateDto("https://example.com/docs", null), Ct));
        page.Url.ShouldBe("https://example.com/docs");
        var tabs = await OkAsync<Otomo.Sandbox.Contracts.BrowserTabsResult>(
            await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/tabs", new BrowserTabsDto("new", null, "https://example.org/"), Ct));
        tabs.Tabs.Length.ShouldBe(2);
        var first = tabs.Tabs.Single(t => t.Url == "https://example.com/docs");
        tabs = await OkAsync<Otomo.Sandbox.Contracts.BrowserTabsResult>(
            await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/tabs", new BrowserTabsDto("activate", first.Id, null), Ct));
        tabs.Tabs.Single(t => t.Active).Id.ShouldBe(first.Id);
        browser.Calls.Select(c => c.Op).ShouldBe(["navigate", "tabs", "tabs"]);

        // Someone else drives now: this user is refused again.
        await app.Services.GetRequiredService<IBrowserLeaseService>().TakeOverAsync(agentId, Guid.CreateVersion7(), Ct);
        await (await client.PostAsJsonAsync($"/api/sandboxes/{sandboxId}/browser/navigate", new BrowserNavigateDto("https://example.com/", null), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "lease_not_held");
    }

    [Fact]
    public async Task Resetting_the_profile_stops_the_browser_and_deletes_only_the_profile()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, agentId, sandboxId) = await SetUpAsync(app);
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).Content.ReadAsStringAsync(Ct);
        await WaitUntilAsync(() => Task.FromResult(app.Manager().TryGetLiveSession(sandboxId) is not null), "the sandbox to run");
        var session = app.Provider().Session(sandboxId);
        foreach (var path in new[]
        {
            "/home/agent/.otomo/browser/profile/Default/Cookies", "/home/agent/.otomo/browser/profile/Local State",
            "/home/agent/.otomo/browser/browser.log", "/home/agent/workspace/downloads/report.csv", "/home/agent/.bashrc",
        })
        {
            await using var content = new MemoryStream("x"u8.ToArray());
            await session.WriteFileAsync(path, content, null, Ct);
        }
        await session.Browser.StartAsync("headful", Ct);
        session.Browser.Calls.Clear();

        // Not while an agent step uses the browser.
        await using (await app.Services.GetRequiredService<IBrowserLeaseService>().TryAcquireForAgentAsync(agentId, Ct))
        {
            await (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/reset-profile", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "browser_busy");
        }
        session.FileExists("/home/agent/.otomo/browser/profile/Default/Cookies").ShouldBeTrue();

        (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/reset-profile", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        session.Browser.Calls.Select(c => c.Op).ShouldBe(["stop"]);
        session.Browser.Running.ShouldBeFalse();
        session.FileExists("/home/agent/.otomo/browser/profile/Default/Cookies").ShouldBeFalse();
        session.FileExists("/home/agent/.otomo/browser/profile/Local State").ShouldBeFalse();
        await Should.ThrowAsync<OtomoException>(() => session.StatAsync(Otomo.Sandbox.Contracts.BrowserApi.ProfilePath, Ct));
        session.FileExists("/home/agent/.otomo/browser/browser.log").ShouldBeTrue();
        session.FileExists("/home/agent/workspace/downloads/report.csv").ShouldBeTrue();
        session.FileExists("/home/agent/.bashrc").ShouldBeTrue();

        // Again: nothing left to delete is fine; an image without a browser too.
        session.Browser.Available = false;
        (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/reset-profile", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.PostAsync($"/api/sandboxes/{Guid.CreateVersion7()}/browser/reset-profile", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
    }
}
