using System.Formats.Tar;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>SB-12: sandbox endpoints, the terminal relay and the port preview proxy, with the fake provider.</summary>
public sealed class SandboxEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task WaitForCommandAsync(OtomoAppFactory app, Guid sandboxId) =>
        app.Services.GetRequiredService<SandboxCommands>().Last(sandboxId).WaitAsync(TimeSpan.FromSeconds(20), Ct);

    private static async Task<SandboxDetailDto> DetailAsync(HttpClient client, Guid sandboxId) =>
        (await client.GetFromJsonAsync<SandboxDetailDto>($"/api/sandboxes/{sandboxId}", OtomoJson.Options, Ct))!;

    [Fact]
    public async Task Engine_list_detail_and_lifecycle_commands()
    {
        await using var app = SandboxTestApp.Create();
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);

        var engine = await client.GetFromJsonAsync<SandboxEngineDto>("/api/sandbox/engine", OtomoJson.Options, Ct);
        engine!.Status.ShouldBe("available");
        engine.Version.ShouldBe("fake");

        var list = await client.GetFromJsonAsync<List<SandboxDto>>($"/api/sandboxes?agentId={agentId}", OtomoJson.Options, Ct);
        var item = list!.ShouldHaveSingleItem();
        item.Id.ShouldBe(sandboxId);
        item.AgentName.ShouldBe("Builder");
        item.Status.ShouldBe(SandboxStatus.None);
        item.TemplateName.ShouldBe("default");
        (await client.GetFromJsonAsync<List<SandboxDto>>($"/api/sandboxes?agentId={Guid.CreateVersion7()}", OtomoJson.Options, Ct))!.ShouldBeEmpty();

        (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForCommandAsync(app, sandboxId);
        var detail = await DetailAsync(client, sandboxId);
        detail.Sandbox.Status.ShouldBe(SandboxStatus.Running);
        detail.Live.ShouldBeTrue();
        detail.Capabilities.ShouldBe(["shell", "office-gen"]);
        detail.Sandbox.VolumeSizeBytes.ShouldBe(4096);

        (await client.PostAsync($"/api/sandboxes/{sandboxId}/stop", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForCommandAsync(app, sandboxId);
        (await DetailAsync(client, sandboxId)).Sandbox.Status.ShouldBe(SandboxStatus.Stopped);

        (await client.PostAsync($"/api/sandboxes/{sandboxId}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForCommandAsync(app, sandboxId);
        (await DetailAsync(client, sandboxId)).Sandbox.Status.ShouldBe(SandboxStatus.Running);

        var calls = app.Provider().EnsureCalls;
        (await client.PostAsync($"/api/sandboxes/{sandboxId}/rebuild", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForCommandAsync(app, sandboxId);
        app.Provider().EnsureCalls.ShouldBe(calls + 1);
        app.Provider().Launches.Last().Launch.Recreate.ShouldBeTrue();

        (await client.DeleteAsync($"/api/sandboxes/{sandboxId}/data", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await DetailAsync(client, sandboxId)).Sandbox.Status.ShouldBe(SandboxStatus.None);
        app.Provider().HasContainer(sandboxId).ShouldBeFalse();

        await (await client.PostAsync($"/api/sandboxes/{Guid.CreateVersion7()}/start", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "sandbox_not_found");
        app.Provider().EngineStatus = new EngineStatus("Docker", EngineStatus.Unavailable, Error: "socket missing");
        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.ServiceUnavailable, "sandbox_unavailable");
    }

    [Fact]
    public async Task A_sandbox_whose_agent_turned_it_off_does_not_start()
    {
        await using var app = SandboxTestApp.Create();
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        await using (var db = app.CreateDbContext())
        {
            var agent = await db.Agents.FirstAsync(a => a.Id == agentId, Ct);
            var version = await db.AgentVersions.FirstAsync(v => v.Id == agent.CurrentVersionId, Ct);
            version.Config = version.Config with { Sandbox = version.Config.Sandbox with { Enabled = false } };
            await db.SaveChangesAsync(Ct);
        }

        await (await client.PostAsync($"/api/sandboxes/{sandboxId}/start", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "sandbox_disabled");
        await (await client.GetAsync($"/api/sandboxes/{sandboxId}/files", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "sandbox_disabled");
    }

    [Fact]
    public async Task Files_are_listed_uploaded_and_served_without_running_on_otomos_origin()
    {
        await using var app = SandboxTestApp.Create();
        var (client, _, sandboxId) = await SandboxTestApp.SetUpAsync(app);

        using (var upload = new ByteArrayContent("<script>alert(1)</script>"u8.ToArray()))
        {
            (await client.PutAsync($"/api/sandboxes/{sandboxId}/files/content?path=site/index.html", upload, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
        // Browsers send the file's own type; absolute paths inside the home folder work too.
        using (var typed = new StringContent("hello", Encoding.UTF8, "text/plain"))
        {
            (await client.PutAsync($"/api/sandboxes/{sandboxId}/files/content?path={Uri.EscapeDataString(SandboxdApi.WorkspacePath + "/notes.txt")}", typed, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var root = await client.GetFromJsonAsync<SandboxFileListDto>($"/api/sandboxes/{sandboxId}/files", OtomoJson.Options, Ct);
        root!.Path.ShouldBe(SandboxdApi.WorkspacePath);
        root.Entries.Select(e => e.Name).ShouldBe(["site", "notes.txt"]);
        var site = await client.GetFromJsonAsync<SandboxFileListDto>($"/api/sandboxes/{sandboxId}/files?path=site", OtomoJson.Options, Ct);
        site!.Entries.ShouldHaveSingleItem().Name.ShouldBe("index.html");

        var inline = await client.GetAsync($"/api/sandboxes/{sandboxId}/files/content?path=site/index.html", Ct);
        inline.StatusCode.ShouldBe(HttpStatusCode.OK);
        inline.Content.Headers.ContentType!.MediaType.ShouldBe("text/plain");
        inline.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("sandbox");
        inline.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        (await inline.Content.ReadAsStringAsync(Ct)).ShouldBe("<script>alert(1)</script>");

        var download = await client.GetAsync($"/api/sandboxes/{sandboxId}/files/content?path=notes.txt&download=true", Ct);
        download.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        download.Content.Headers.ContentDisposition.FileName.ShouldBe("notes.txt");

        await (await client.GetAsync($"/api/sandboxes/{sandboxId}/files/content?path=missing.txt", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "file_not_found");
        await (await client.GetAsync($"/api/sandboxes/{sandboxId}/files/content?path=site", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "is_a_directory");
    }

    [Fact]
    public async Task Port_preview_sends_the_csp_sandbox_header_strips_cookies_and_never_forwards_otomo_credentials()
    {
        await using var app = SandboxTestApp.Create();
        var (client, _, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        HttpRequestMessage? seen = null;
        app.Provider().ConfigureSession = s =>
        {
            s.Ports.Add(new ListeningPort(3000, "node"));
            s.Ports.Add(new ListeningPort(SandboxdApi.Port, "sandboxd"));
            s.ProxyHandler = (port, request) =>
            {
                seen = request;
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<h1>app</h1>", Encoding.UTF8, "text/html") };
                response.Headers.TryAddWithoutValidation("Set-Cookie", "session=steal-me; Path=/");
                response.Headers.TryAddWithoutValidation("Content-Security-Policy", "default-src *");
                response.Headers.TryAddWithoutValidation("X-App", "yes");
                return response;
            };
        };

        var ports = await client.GetFromJsonAsync<List<SandboxPortDto>>($"/api/sandboxes/{sandboxId}/ports", OtomoJson.Options, Ct);
        var port = ports!.ShouldHaveSingleItem();
        port.Port.ShouldBe(3000);
        port.PreviewPath.ShouldBe($"/api/sandboxes/{sandboxId}/ports/3000/");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/sandboxes/{sandboxId}/ports/3000/app/page?x=1");
        request.Headers.Add("X-App-Header", "kept");
        var response = await client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.GetValues("Content-Security-Policy").ShouldBe([SandboxEndpoints.PreviewCsp]);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        response.Headers.GetValues("X-App").Single().ShouldBe("yes");
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBe("<h1>app</h1>");
        seen!.RequestUri!.OriginalString.ShouldBe("/app/page?x=1");
        seen.Headers.GetValues("X-App-Header").Single().ShouldBe("kept");
        seen.Headers.Contains("Cookie").ShouldBeFalse();
        seen.Headers.Contains("Authorization").ShouldBeFalse();
        seen.Headers.Contains("X-Otomo-Client").ShouldBeFalse();

        await (await client.GetAsync($"/api/sandboxes/{sandboxId}/ports/{SandboxdApi.Port}/v1/health", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_port");

        // Without a scripted handler: the fake app's own response still gets the header and loses its cookie.
        app.Provider().Session(sandboxId).ProxyHandler = null;
        var fake = await client.GetAsync($"/api/sandboxes/{sandboxId}/ports/3000/", Ct);
        fake.Headers.GetValues("Content-Security-Policy").ShouldBe([SandboxEndpoints.PreviewCsp]);
        fake.Headers.Contains("Set-Cookie").ShouldBeFalse();

        using (var noRedirects = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        {
            var bare = await noRedirects.GetAsync($"/api/sandboxes/{sandboxId}/ports/3000?a=b", Ct);
            bare.StatusCode.ShouldBe(HttpStatusCode.Unauthorized); // the redirect needs a signed-in user too
        }

        // Signed out: no preview.
        using var anonymous = app.CreateWebClient();
        (await anonymous.GetAsync($"/api/sandboxes/{sandboxId}/ports/3000/", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Terminal_websocket_relays_frames_and_keeps_the_sandbox_attached()
    {
        await using var app = SandboxTestApp.Create();
        var (_, token, _) = await app.DeviceClientAsync();
        using var owner = app.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var (_, _, sandboxId) = await SandboxTestApp.SetUpAsync(app, client: owner);

        var ws = app.Server.CreateWebSocketClient();
        using var socket = await ws.ConnectAsync(new Uri(app.Server.BaseAddress, $"ws/sandboxes/{sandboxId}/terminal?session=main&cols=100&rows=30&access_token={token}"), Ct);
        var banner = await ReceiveTextAsync(socket, "$ ");
        banner.ShouldContain("fake terminal 'main'");
        app.Manager().IsAttached(sandboxId).ShouldBeTrue();

        await socket.SendAsync("echo relayed\r"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
        (await ReceiveTextAsync(socket, "relayed\r\n")).ShouldContain("relayed");

        await socket.SendAsync("exit\r"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
        await ReceiveTextAsync(socket, "\"exit\"");
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(!app.Manager().IsAttached(sandboxId)), "the terminal to detach");

        var terminals = await owner.GetFromJsonAsync<List<SandboxTerminalDto>>($"/api/sandboxes/{sandboxId}/terminals", OtomoJson.Options, Ct);
        terminals.ShouldNotBeNull();
    }

    [Fact]
    public async Task Terminal_websocket_rejects_other_origins_and_signed_out_clients()
    {
        await using var app = SandboxTestApp.Create();
        var (_, token, _) = await app.DeviceClientAsync();
        using var owner = app.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var (_, _, sandboxId) = await SandboxTestApp.SetUpAsync(app, client: owner);
        var uri = new Uri(app.Server.BaseAddress, $"ws/sandboxes/{sandboxId}/terminal?access_token={token}");

        var evil = app.Server.CreateWebSocketClient();
        evil.ConfigureRequest = r => r.Headers.Origin = "https://evil.example";
        (await Should.ThrowAsync<Exception>(() => evil.ConnectAsync(uri, Ct))).Message.ShouldContain("403");

        var anonymous = app.Server.CreateWebSocketClient();
        (await Should.ThrowAsync<Exception>(() => anonymous.ConnectAsync(new Uri(app.Server.BaseAddress, $"ws/sandboxes/{sandboxId}/terminal"), Ct)))
            .Message.ShouldContain("401");
        app.Provider().EnsureCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Logs_and_export()
    {
        await using var app = SandboxTestApp.Create();
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < 3; i++)
            {
                db.LogEvents.Add(new LogEvent
                {
                    Timestamp = app.Clock.GetUtcNow(),
                    Level = LogLevelName.Information,
                    Category = "Otomo.Server.Sandboxes.SandboxManager",
                    Message = $"line {i}",
                    SandboxId = sandboxId,
                });
            }
            db.LogEvents.Add(new LogEvent { Timestamp = app.Clock.GetUtcNow(), Category = "x", Message = "other sandbox", SandboxId = Guid.CreateVersion7() });
            await db.SaveChangesAsync(Ct);
        }

        var page = await client.GetFromJsonAsync<CursorPage<SandboxLogDto>>($"/api/sandboxes/{sandboxId}/logs?limit=2", OtomoJson.Options, Ct);
        page!.Items.Select(l => l.Message).ShouldBe(["line 2", "line 1"]);
        page.NextCursor.ShouldNotBeNull();
        var rest = await client.GetFromJsonAsync<CursorPage<SandboxLogDto>>($"/api/sandboxes/{sandboxId}/logs?limit=2&cursor={page.NextCursor}", OtomoJson.Options, Ct);
        rest!.Items.Select(l => l.Message).ShouldBe(["line 0"]);
        rest.NextCursor.ShouldBeNull();

        await app.Manager().GetSessionAsync(agentId, Ct);
        app.Provider().Session(sandboxId).AddFile("~/.config/tool/settings.json", "{}");
        var export = await client.PostAsync($"/api/sandboxes/{sandboxId}/export", null, Ct);
        export.StatusCode.ShouldBe(HttpStatusCode.OK, await export.Content.ReadAsStringAsync(Ct));
        export.Content.Headers.ContentDisposition!.FileName.ShouldBe("builder-sandbox.tar");
        var names = new List<string>();
        await using var tar = new TarReader(await export.Content.ReadAsStreamAsync(Ct));
        while (await tar.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
        {
            names.Add(entry.Name);
        }
        names.ShouldContain(n => n.EndsWith("settings.json", StringComparison.Ordinal));
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket, string until)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!text.ToString().Contains(until, StringComparison.Ordinal))
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
        return text.ToString();
    }
}
