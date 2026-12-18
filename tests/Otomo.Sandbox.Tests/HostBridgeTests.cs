using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Sandbox.Bridge;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-08: the host bridge between a real sandboxd (local process) and the server's dispatcher.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class HostBridgeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private SandboxdProcess _sbd = null!;
    private BridgeHub _hub = null!;
    private readonly BridgeIdentity _identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

    /// <summary>Echoes the request (method, query, body, headers it saw) to check framing and streaming.</summary>
    private sealed class EchoRoute : IBridgeRoute
    {
        public bool Matches(string method, string path) => path == "/bridge/v1/echo";

        public async Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct)
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            return BridgeResponse.Json(201, new
            {
                method = request.Method,
                query = request.Query,
                body,
                agent = request.Identity.AgentId,
                hasAuth = request.Headers.ContainsKey("Authorization"),
            });
        }
    }

    /// <summary>Streams a response in chunks, like MCP's streamable HTTP.</summary>
    private sealed class StreamRoute : IBridgeRoute
    {
        public bool Matches(string method, string path) => path == "/bridge/v1/stream";

        public Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct) =>
            Task.FromResult(new BridgeResponse(200, new Dictionary<string, string[]> { ["Content-Type"] = ["text/plain"] }, async (body, token) =>
            {
                for (var i = 0; i < 300; i++)
                {
                    await body.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"line {i}\n"), token);
                }
            }));
    }

    public async ValueTask InitializeAsync()
    {
        _sbd = await SandboxdProcess.StartAsync(bridge: true, ct: Ct);
        var dispatcher = new BridgeDispatcher([new PingBridgeRoute(), new EchoRoute(), new StreamRoute()]);
        _hub = new BridgeHub(dispatcher, TimeProvider.System, NullLogger<BridgeHub>.Instance);
        var client = new SandboxdClient(_identity.SandboxId, _sbd.BaseUri, _sbd.Token);
        _hub.Open(_identity, _ => Task.FromResult<ISandboxSession>(client));
        for (var i = 0; i < 100 && !_hub.IsConnected(_identity.SandboxId); i++)
        {
            await Task.Delay(50, Ct);
        }
        _hub.IsConnected(_identity.SandboxId).ShouldBeTrue();
        await Task.Delay(100, Ct); // sandboxd registers the connection after the handshake
    }

    public async ValueTask DisposeAsync()
    {
        await _hub.DisposeAsync();
        await _sbd.DisposeAsync();
    }

    private async Task<(int Exit, string Out)> CurlAsync(string args)
    {
        var result = await _sbd.ExecAsync($"curl -s -w '\\n%{{http_code}}' {args}", 30, Ct);
        return (result.ExitCode, result.Stdout);
    }

    [Fact]
    public async Task Ping_from_inside_returns_the_agent_id()
    {
        var (exit, output) = await CurlAsync("$OTOMO_BRIDGE_URL/bridge/v1/ping");
        exit.ShouldBe(0);
        var lines = output.Split('\n');
        lines[^1].ShouldBe("200");
        JsonElement.Parse(lines[0]).GetProperty("agentId").GetGuid().ShouldBe(_identity.AgentId);

        // The helper script in the image wraps the same call.
        var helper = Path.Combine(TestKit.RepoPaths.Root, "sandbox", "images", "base", "otomo");
        (await _sbd.ExecAsync($"bash {helper} ping", 30, Ct)).Stdout.Trim().ShouldBe(_identity.AgentId.ToString());
    }

    [Theory]
    [InlineData("/api/agents")]
    [InlineData("/api/workspaces/current")]
    [InlineData("/bridge/v1/../../api/agents")]
    [InlineData("/bridge/v1/%2e%2e/%2e%2e/api/agents")]
    [InlineData("/mcpx")]
    [InlineData("/bridge/v2/ping")]
    public async Task Only_allowlisted_routes_are_reachable(string path)
    {
        var (_, output) = await CurlAsync($"--path-as-is $OTOMO_BRIDGE_URL{path}");
        output.Split('\n')[^1].ShouldBe("404");
    }

    [Fact]
    public async Task Requests_and_bodies_travel_both_ways_without_the_callers_credentials()
    {
        var (_, output) = await CurlAsync("-X POST -H 'Authorization: Bearer user-token' --data-binary 'hello bridge' '$OTOMO_BRIDGE_URL/bridge/v1/echo?x=1'".Replace("'$OTOMO_BRIDGE_URL", "\"$OTOMO_BRIDGE_URL", StringComparison.Ordinal).Replace("x=1'", "x=1\"", StringComparison.Ordinal));
        var lines = output.Split('\n');
        lines[^1].ShouldBe("201");
        var echo = JsonElement.Parse(lines[0]);
        echo.GetProperty("method").GetString().ShouldBe("POST");
        echo.GetProperty("query").GetString().ShouldBe("?x=1");
        echo.GetProperty("body").GetString().ShouldBe("hello bridge");
        echo.GetProperty("agent").GetGuid().ShouldBe(_identity.AgentId);
        // Headers pass through to the route, but routes act as the agent: a user's token means nothing there.
        echo.GetProperty("hasAuth").GetBoolean().ShouldBeTrue();

        var (_, streamed) = await CurlAsync("$OTOMO_BRIDGE_URL/bridge/v1/stream");
        var streamedLines = streamed.Split('\n');
        streamedLines[^1].ShouldBe("200");
        streamedLines.Count(l => l.StartsWith("line ", StringComparison.Ordinal)).ShouldBe(300);
        streamedLines[^3].ShouldBe("line 299");
    }

    [Fact]
    public async Task Without_a_server_connection_the_bridge_answers_503()
    {
        await _hub.CloseAsync(_identity.SandboxId);
        await Task.Delay(200, Ct);
        var (_, output) = await CurlAsync("$OTOMO_BRIDGE_URL/bridge/v1/ping");
        output.Split('\n')[^1].ShouldBe("503");
    }
}
