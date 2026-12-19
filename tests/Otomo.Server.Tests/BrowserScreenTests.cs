using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Fake;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// BR-05: the screen relay <c>/ws/sandboxes/{id}/screen</c> with the fake screen stream: frames reach every viewer,
/// input reaches the sandbox only from the user who holds the lease (checked on the server), and workspaces are kept apart.
/// </summary>
public sealed class BrowserScreenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(OtomoAppFactory App, HttpClient Client, string Token, Guid AgentId, Guid SandboxId) : IAsyncDisposable
    {
        public FakeSandboxBrowser Browser => App.Provider().Session(SandboxId).Browser;

        public Uri ScreenUri(Guid? sandboxId = null) => new(App.Server.BaseAddress, $"ws/sandboxes/{sandboxId ?? SandboxId}/screen?access_token={Token}");

        public ValueTask DisposeAsync()
        {
            Client.Dispose();
            return App.DisposeAsync();
        }
    }

    private static async Task<Setup> SetUpAsync(BrowserMode mode = BrowserMode.Headful)
    {
        var app = SandboxTestApp.Create(new ScriptedModels());
        var (_, token, _) = await app.DeviceClientAsync();
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, BrowserEndpointTests.BrowserConfig(mode), "Surfer");
        await using var db = app.CreateDbContext();
        return new Setup(app, client, token, agentId, (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value);
    }

    private static async Task<byte[]> ReceiveFrameAsync(WebSocket socket)
    {
        var buffer = new byte[256 * 1024];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        result.MessageType.ShouldBe(WebSocketMessageType.Binary);
        return message.ToArray();
    }

    private static Task SendInputAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, Ct);

    [Fact]
    public async Task Viewers_get_frames_and_only_the_lease_holder_sends_input()
    {
        await using var s = await SetUpAsync();
        using var socket = await s.App.Server.CreateWebSocketClient().ConnectAsync(s.ScreenUri(), Ct);

        // Opening the live view starts the headful browser; frames are [1][jpeg].
        s.Browser.Mode.ShouldBe(BrowserModes.Headful);
        var frame = await ReceiveFrameAsync(socket);
        frame[0].ShouldBe(BrowserApi.JpegFrame);
        var jpeg = frame[1..];
        FakeSandboxBrowser.Frames.Any(f => f.SequenceEqual(jpeg)).ShouldBeTrue();
        s.App.Manager().IsAttached(s.SandboxId).ShouldBeTrue();

        // Without the lease, input is dropped by the server.
        await SendInputAsync(socket, """{"type":"mouse","x":10,"y":20,"button":0,"action":"down"}""");
        await ReceiveFrameAsync(socket);
        await ReceiveFrameAsync(socket);
        s.Browser.ScreenInputs.ShouldBeEmpty();

        (await s.Client.PostAsync($"/api/sandboxes/{s.SandboxId}/browser/takeover", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await SendInputAsync(socket, """{"type":"mouse","x":10,"y":20,"button":0,"action":"down"}""");
        await SendInputAsync(socket, """{"type":"text","text":"hello"}""");
        // Binary messages from a client are never input.
        await socket.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, Ct);
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(s.Browser.ScreenInputs.Count == 2), "the input to arrive");
        s.Browser.ScreenInputs.Select(i => (i.Type, i.Action, i.Text)).ShouldBe([("mouse", "down", null), ("text", null, "hello")]);

        // Input keeps the lease alive past the idle time; after giving back, input is dropped again.
        s.App.Clock.Advance(TimeSpan.FromMinutes(8));
        await SendInputAsync(socket, """{"type":"key","key":"Enter","action":"down"}""");
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(s.Browser.ScreenInputs.Count == 3), "the key to arrive");
        s.App.Clock.Advance(TimeSpan.FromMinutes(8));
        var lease = await BrowserEndpointTests.OkAsync<Otomo.Server.Endpoints.BrowserStatusDto>(await s.Client.GetAsync($"/api/sandboxes/{s.SandboxId}/browser", Ct));
        lease.Lease.Driver.ShouldBe(Otomo.Runtime.Browser.BrowserDriver.User);

        (await s.Client.PostAsync($"/api/sandboxes/{s.SandboxId}/browser/giveback", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await SendInputAsync(socket, """{"type":"text","text":"dropped"}""");
        await ReceiveFrameAsync(socket);
        await ReceiveFrameAsync(socket);
        s.Browser.ScreenInputs.Count.ShouldBe(3);

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Ct);
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(s.Browser.OpenScreens == 0), "the upstream stream to close");
    }

    [Fact]
    public async Task Another_users_lease_does_not_let_a_viewer_send_input()
    {
        await using var s = await SetUpAsync();
        using var socket = await s.App.Server.CreateWebSocketClient().ConnectAsync(s.ScreenUri(), Ct);
        await ReceiveFrameAsync(socket);
        // Someone else drives (a lease held by another user id).
        await s.App.Services.GetRequiredService<Otomo.Runtime.Browser.IBrowserLeaseService>().TakeOverAsync(s.AgentId, Guid.CreateVersion7(), Ct);

        await SendInputAsync(socket, """{"type":"mouse","x":1,"y":1,"action":"move"}""");
        await ReceiveFrameAsync(socket);
        await ReceiveFrameAsync(socket);
        s.Browser.ScreenInputs.ShouldBeEmpty();
    }

    [Fact]
    public async Task Headless_agents_have_no_live_view_and_other_origins_are_refused()
    {
        await using (var headless = await SetUpAsync(BrowserMode.Headless))
        {
            (await Should.ThrowAsync<Exception>(() => headless.App.Server.CreateWebSocketClient().ConnectAsync(headless.ScreenUri(), Ct))).Message.ShouldContain("409");
            headless.Browser.Calls.ShouldBeEmpty();
        }
        await using var s = await SetUpAsync();
        var evil = s.App.Server.CreateWebSocketClient();
        evil.ConfigureRequest = r => r.Headers.Origin = "https://evil.example";
        (await Should.ThrowAsync<Exception>(() => evil.ConnectAsync(s.ScreenUri(), Ct))).Message.ShouldContain("403");
        (await Should.ThrowAsync<Exception>(() => s.App.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(s.App.Server.BaseAddress, $"ws/sandboxes/{s.SandboxId}/screen"), Ct))).Message.ShouldContain("401");
        s.Browser.OpenScreens.ShouldBe(0);
    }

    [Fact]
    public async Task One_workspace_cannot_open_another_workspaces_screen_or_browser()
    {
        await using var s = await SetUpAsync();
        Guid otherSandbox, otherAgent;
        await using (var db = s.App.CreateDbContext())
        {
            var workspace = new Workspace { Slug = "other-" + Guid.NewGuid().ToString("N")[..6] };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync(Ct);
            await using var other = s.App.CreateDbContext(new Otomo.Core.Abstractions.FixedWorkspaceContext(workspace.Id));
            var agent = new Agent { Name = "Other", Slug = "other-agent" };
            var sandbox = new Otomo.Core.Entities.Sandbox { AgentId = agent.Id, TemplateId = Guid.CreateVersion7(), Status = SandboxStatus.Running, VolumeName = "otomo-other" };
            agent.SandboxId = sandbox.Id;
            other.Agents.Add(agent);
            other.Sandboxes.Add(sandbox);
            await other.SaveChangesAsync(Ct);
            (otherSandbox, otherAgent) = (sandbox.Id, agent.Id);
        }

        var error = await Should.ThrowAsync<Exception>(() => s.App.Server.CreateWebSocketClient().ConnectAsync(s.ScreenUri(otherSandbox), Ct));
        error.Message.ShouldContain("404");
        await (await s.Client.GetAsync($"/api/sandboxes/{otherSandbox}/browser", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
        await (await s.Client.PostAsync($"/api/sandboxes/{otherSandbox}/browser/takeover", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
        await (await s.Client.PostAsync($"/api/sandboxes/{otherSandbox}/browser/giveback", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
        s.App.Provider().Session(otherSandbox).Browser.Calls.ShouldBeEmpty();
        s.App.Services.GetRequiredService<Otomo.Runtime.Browser.IBrowserLeaseService>().Get(otherAgent).Driver.ShouldBe(Otomo.Runtime.Browser.BrowserDriver.None);
    }

    /// <summary>Spec 26 §6.8: the home page's view-only stream never starts the browser or keeps the sandbox awake.</summary>
    [Fact]
    public async Task The_home_watch_stream_is_view_only_and_never_starts_or_keeps_a_sandbox_awake()
    {
        await using var s = await SetUpAsync();
        Uri WatchUri() => new(s.App.Server.BaseAddress, $"ws/agents/{s.AgentId}/computer/screen?access_token={s.Token}");

        // Not running: refused, and nothing was started.
        (await Should.ThrowAsync<Exception>(() => s.App.Server.CreateWebSocketClient().ConnectAsync(WatchUri(), Ct))).Message.ShouldContain("404");
        s.App.Provider().EnsureCalls.ShouldBe(0);

        // Running without a display: still refused, the browser stays off.
        await s.App.Manager().GetSessionAsync(s.AgentId, Ct);
        (await Should.ThrowAsync<Exception>(() => s.App.Server.CreateWebSocketClient().ConnectAsync(WatchUri(), Ct))).Message.ShouldContain("404");
        s.Browser.Running.ShouldBeFalse();

        await s.Browser.StartAsync(BrowserModes.Headful, Ct);
        await using (var db = s.App.CreateDbContext())
        {
            var before = (await db.Sandboxes.AsNoTracking().FirstAsync(x => x.Id == s.SandboxId, Ct)).LastActiveAt;
            s.App.Clock.Advance(TimeSpan.FromMinutes(5));
            using var socket = await s.App.Server.CreateWebSocketClient().ConnectAsync(WatchUri(), Ct);
            (await ReceiveFrameAsync(socket))[0].ShouldBe(BrowserApi.JpegFrame);
            s.App.Manager().IsAttached(s.SandboxId).ShouldBeFalse();
            await SendInputAsync(socket, """{"type":"text","text":"hello"}""");
            await ReceiveFrameAsync(socket);
            await ReceiveFrameAsync(socket);
            s.Browser.ScreenInputs.ShouldBeEmpty();
            (await db.Sandboxes.AsNoTracking().FirstAsync(x => x.Id == s.SandboxId, Ct)).LastActiveAt.ShouldBe(before);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Ct);
        }
    }
}
