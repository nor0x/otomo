using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Otomo.Core;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Tests;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// SB-10/SB-12 against the real engine: the server provisions a sandbox from the base image, runs a command, answers the
/// host bridge, relays a terminal and previews a port with the CSP sandbox header.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerServerCollection.Name)]
public sealed class SandboxDockerServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 120_000)] // a hang fails the run instead of stalling CI
    public async Task A_real_sandbox_runs_commands_answers_the_bridge_relays_a_terminal_and_previews_a_port()
    {
        var image = await DockerTestEngine.RequireBaseImageAsync();
        var network = "otomo-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        await using var app = new OtomoAppFactory(new()
        {
            ["Otomo:Sandbox:Provider"] = "Docker",
            ["Otomo:Sandbox:BaseImage"] = image,
            ["Otomo:Sandbox:SharedNetwork"] = network,
        })
        { UseSystemClock = true };
        var (_, token, _) = await app.DeviceClientAsync();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, client: client);
        var manager = app.Manager();
        try
        {
            var meta = await client.GetFromJsonAsync<MetaDto>("/api/meta", OtomoJson.Options, Ct);
            meta!.Features.Sandbox.ShouldBe("available");

            var session = await manager.GetSessionAsync(agentId, TestContext.Current.CancellationToken);
            var whoami = await session.ExecAsync(new ExecRequest { Command = "whoami && hostname", TimeoutSeconds = 30 }, Ct);
            whoami.Stdout.ShouldBe("agent\nbuilder\n", whoami.Stderr);

            // The host bridge: `otomo ping` inside the sandbox reaches the server with the agent's identity.
            string ping = "";
            await RuntimeTestApp.WaitUntilAsync(async () =>
            {
                var result = await session.ExecAsync(new ExecRequest { Command = "otomo ping", TimeoutSeconds = 30 }, Ct);
                ping = result.Stdout;
                return result.ExitCode == 0;
            }, "the bridge to connect");
            ping.ShouldContain(agentId.ToString());
            var blocked = await session.ExecAsync(new ExecRequest { Command = "curl -s -o /dev/null -w '%{http_code}' \"$OTOMO_BRIDGE_URL/api/agents\"", TimeoutSeconds = 30 }, Ct);
            blocked.Stdout.ShouldBe("404");

            // Terminal relay through the server.
            var ws = app.Server.CreateWebSocketClient();
            using (var socket = await ws.ConnectAsync(new Uri(app.Server.BaseAddress, $"ws/sandboxes/{sandboxId}/terminal?session=main&access_token={token}"), Ct))
            {
                await socket.SendAsync("echo relayed-$((40+2))\r"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
                (await ReceiveUntilAsync(socket, "relayed-42")).ShouldContain("relayed-42");
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Ct);
            }

            // Port preview of a real app.
            await session.WriteFileAsync("site/index.html", new MemoryStream("<h1>preview works</h1>"u8.ToArray()), null, Ct);
            await session.StartProcessAsync(new ProcessStartSpec { Command = "python3 -m http.server 8123 --directory site", Shell = true }, Ct);
            await RuntimeTestApp.WaitUntilAsync(async () =>
                (await client.GetFromJsonAsync<List<SandboxPortDto>>($"/api/sandboxes/{sandboxId}/ports", OtomoJson.Options, Ct))!.Any(p => p.Port == 8123),
                "the app to listen");
            // Only ports the preview can reach: not Docker's DNS resolver on 127.0.0.11 in the shared network.
            (await client.GetFromJsonAsync<List<SandboxPortDto>>($"/api/sandboxes/{sandboxId}/ports", OtomoJson.Options, Ct))!
                .Select(p => p.Port).ShouldBe([8123]);
            var preview = await client.GetAsync($"/api/sandboxes/{sandboxId}/ports/8123/index.html", Ct);
            preview.StatusCode.ShouldBe(HttpStatusCode.OK);
            preview.Headers.GetValues("Content-Security-Policy").ShouldBe([SandboxEndpoints.PreviewCsp]);
            (await preview.Content.ReadAsStringAsync(Ct)).ShouldContain("preview works");
        }
        finally
        {
            await manager.DeleteDataAsync(sandboxId, CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }

    private static async Task<string> ReceiveUntilAsync(WebSocket socket, string until)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!text.ToString().Contains(until, StringComparison.Ordinal))
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
        }
        return text.ToString();
    }
}
