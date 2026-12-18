using System.Collections.Concurrent;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Mcp;
using Otomo.Sandbox.Fake;
using Otomo.Server.Mcp;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

using static RuntimeTestApp;

/// <summary>MC-03..MC-05: HTTP and stdio transports, discovery and the tool round trip through the runtime (spec 13 §5–§6).</summary>
public sealed class McpRuntimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<McpServerDto> CreateServerAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/mcp-servers", body, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<McpServerDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<McpTestResult> TestServerAsync(HttpClient client, Guid id, Guid? agentId = null)
    {
        var response = await client.PostAsJsonAsync($"/api/mcp-servers/{id}/test", new { agentId }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<McpTestResult>(OtomoJson.Options, Ct))!;
    }

    [Fact]
    public async Task Http_servers_get_their_headers_and_bearer_token_and_are_discovered_on_save()
    {
        await using var fixture = await McpHttpFixture.StartAsync(Ct);
        fixture.RequiredBearer = "fixture-token-123456";
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var server = await CreateServerAsync(client, new
        {
            name = "fixture",
            transport = "Http",
            url = fixture.Endpoint.ToString(),
            headers = new Dictionary<string, string> { ["X-Team"] = "blue" },
            secretHeaders = new Dictionary<string, object> { ["X-Api-Key"] = new { value = "api-key-000111222" } },
            auth = "Bearer",
            bearerToken = new { value = "fixture-token-123456" },
        });
        (server.Status, server.ToolCount).ShouldBe(("connected", 9));
        fixture.Requests.ShouldContain(h => h["Authorization"] == "Bearer fixture-token-123456" && h["X-Api-Key"] == "api-key-000111222" && h["X-Team"] == "blue");

        var tools = (await client.GetFromJsonAsync<List<McpToolDto>>($"/api/mcp-servers/{server.Id}/tools", OtomoJson.Options, Ct))!.ToDictionary(t => t.ToolName);
        (tools["echo"].Name, tools["echo"].Risk, tools["echo"].Replay).ShouldBe(("mcp__fixture__echo", "ReadOnly", "Safe"));
        (tools["delete_item"].Risk, tools["delete_item"].Replay).ShouldBe(("Destructive", "Interrupted"));
        (tools["set_value"].Risk, tools["set_value"].Replay).ShouldBe(("Write", "Safe"));
        tools["search_web"].Risk.ShouldBe("ReadOnly");
        tools["plain"].Description.ShouldBe("A tool without annotations.");

        // A wrong token: the save works, the server needs a new token, Test says why.
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/mcp-servers/{server.Id}")
        {
            Content = JsonContent.Create(new { name = "fixture", transport = "Http", url = fixture.Endpoint.ToString(), auth = "Bearer", bearerToken = new { value = "wrong-token-abcdefgh" } }, options: OtomoJson.Options),
        };
        put.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"1\""));
        var updated = await (await client.SendAsync(put, Ct)).Content.ReadFromJsonAsync<McpServerDto>(OtomoJson.Options, Ct);
        updated!.Status.ShouldBe("needs_reauth");
        var test = await TestServerAsync(client, server.Id);
        (test.Ok, test.ErrorCode).ShouldBe((false, "mcp_auth_required"));
        test.Tools.Count.ShouldBe(9); // the cache stays
    }

    [Fact]
    public async Task Mcp_tools_run_through_the_runtime_and_map_their_results()
    {
        await using var fixture = await McpHttpFixture.StartAsync(Ct);
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("mcp__fixture__echo", new { text = "hi there" }),
            Turns.Tool("mcp__fixture__image"),
            Turns.Tool("mcp__fixture__add", new { a = 2, b = 3 }),
            Turns.Tool("mcp__fixture__fail"),
            Turns.Tool("mcp__fixture__delete_item", new { path = "/x" }),
            Turns.Text("done"));
        await using var app = Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var server = await CreateServerAsync(client, new { name = "fixture", transport = "Http", url = fixture.Endpoint.ToString() });
        var agentId = await CreateAgentAsync(client, new AgentConfig
        {
            McpServers = [new McpBinding(server.Id, ["echo", "image", "add", "fail"])],
        });
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "use the tools")).RunId;

        var run = await WaitForRunAsync(client, runId, RunStatus.Completed);
        var calls = run.ToolCalls!.ToDictionary(c => c.ToolName);
        calls.Values.Select(c => (c.ToolName, c.Status)).ShouldBe(
        [
            ("mcp__fixture__echo", ToolCallStatus.Succeeded),
            ("mcp__fixture__image", ToolCallStatus.Succeeded),
            ("mcp__fixture__add", ToolCallStatus.Succeeded),
            ("mcp__fixture__fail", ToolCallStatus.Failed),
            ("mcp__fixture__delete_item", ToolCallStatus.Failed), // not in AllowedTools: the model cannot call it
        ], ignoreOrder: true);
        calls["mcp__fixture__echo"].Source.ShouldBe(ToolSource.Mcp);
        calls["mcp__fixture__echo"].ResultPreview.ShouldBe("hi there");
        calls["mcp__fixture__add"].ResultPreview!.ShouldContain("5");
        calls["mcp__fixture__fail"].ResultPreview!.ShouldContain("It failed on purpose.");
        calls["mcp__fixture__delete_item"].ResultPreview!.ShouldContain("tool_not_available");
        fixture.ToolCalls.ShouldBe(["echo: \"hi there\"", "image: null", "add: {\"a\":2,\"b\":3}", "fail: null"], ignoreOrder: true);

        await using var db = app.CreateDbContext();
        var image = await db.Files.AsNoTracking().SingleAsync(f => f.Origin == FileOrigin.ToolOutput, Ct);
        (image.MimeType, image.SizeBytes).ShouldBe(("image/png", McpFixtures.Png.Length));
        var results = (await EntriesAsync(client, thread.Id)).Items.Where(e => e.Type == EntryTypes.ToolResult).Select(e => e.Payload.GetRawText()).ToList();
        results.ShouldContain(p => p.Contains("\"sum\":5", StringComparison.Ordinal));
        results.ShouldContain(p => p.Contains(image.Id.ToString(), StringComparison.Ordinal) && p.Contains("\"image\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stdio_servers_run_in_the_agents_sandbox_with_their_secret_env_and_reconnect_once()
    {
        var calls = new ConcurrentQueue<string>();
        var kill = new CancellationTokenSource();
        var models = new ScriptedModels();
        models.Script(Turns.Tool("mcp__local__echo", new { text = "one" }), Turns.Text("first"));
        await using var app = SandboxTestApp.Create(models);
        app.Provider().ConfigureSession = s => s.StdioHandler = async (spec, stream, ct) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, kill.Token);
            try
            {
                await McpFixtures.StdioHandler(calls)(spec, stream, linked.Token);
            }
            catch (OperationCanceledException) when (kill.IsCancellationRequested)
            {
                // The process was killed.
            }
        };
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var server = await CreateServerAsync(client, new
        {
            name = "local",
            transport = "Stdio",
            command = "npx",
            args = new[] { "-y", "local-mcp" },
            env = new Dictionary<string, string> { ["MODE"] = "test" },
            secretEnv = new Dictionary<string, object> { ["FIXTURE_TOKEN"] = new { value = "stdio-secret-value-1" } },
        });
        server.Status.ShouldBe("unknown"); // stdio needs an agent's sandbox to connect

        var test = await client.PostAsJsonAsync($"/api/mcp-servers/{server.Id}/test", new { }, OtomoJson.Options, Ct);
        test.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with { McpServers = [new McpBinding(server.Id)] }, "Local");
        var result = await TestServerAsync(client, server.Id, agentId);
        result.Ok.ShouldBeTrue(result.Error);
        (result.ServerInfo!.Name, result.Tools.Count).ShouldBe(("otomo-fixture", 9));

        var thread = await CreateThreadAsync(client, agentId);
        (await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "go")).RunId, RunStatus.Completed)).ToolCalls!.Single().Status
            .ShouldBe(ToolCallStatus.Succeeded);

        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        var start = session.StdioCalls.ShouldHaveSingleItem(); // Test and the run share the pooled session
        start.Command.ShouldBe("npx");
        start.Args.ShouldBe(["-y", "local-mcp"]);
        start.Env.ShouldBe(new Dictionary<string, string> { ["MODE"] = "test", ["FIXTURE_TOKEN"] = "stdio-secret-value-1" }, ignoreOrder: true);
        app.Provider().Launches.ShouldAllBe(l => !l.Launch.Environment.Values.Contains("stdio-secret-value-1"));
        start.ToString().ShouldNotContain("stdio-secret-value-1");

        // The process dies: the next call reconnects once and succeeds.
        await kill.CancelAsync();
        kill = new CancellationTokenSource();
        models.Script(Turns.Tool("mcp__local__echo", new { text = "two" }), Turns.Text("second"));
        var second = await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "again")).RunId, RunStatus.Completed);
        second.ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Succeeded);
        session.StdioCalls.Count.ShouldBe(2);
        calls.Count(c => c.StartsWith("echo:", StringComparison.Ordinal)).ShouldBe(2);

        // Stopping the sandbox closes the session.
        var pool = (McpClientPool)app.Services.GetRequiredService<IMcpClientPool>();
        pool.OpenSessions.ShouldBe(1);
        await using (var db = app.CreateDbContext())
        {
            var sandboxId = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId == agentId).Select(s => s.Id).SingleAsync(Ct);
            (await client.PostAsync($"/api/sandboxes/{sandboxId}/stop", null, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        }
        await WaitUntilAsync(() => Task.FromResult(pool.OpenSessions == 0 && session.RunningStdioProcesses == 0), "the stdio session to close");
    }

    [Fact]
    public async Task Idle_sessions_close_and_changed_definitions_reconnect()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var pool = new McpClientPool(time);
        var session = new FakeSandboxSession(Guid.CreateVersion7()) { StdioHandler = McpFixtures.StdioHandler() };
        var server = new Core.Entities.McpServer { Id = Guid.CreateVersion7(), Name = "local", Transport = McpTransport.Stdio, Command = "node", Args = ["x.mjs"] };
        var agentId = Guid.CreateVersion7();
        McpConnection Connection(string token) =>
            new(server, agentId, new Dictionary<string, string> { ["TOKEN"] = token }, new Dictionary<string, string>(), _ => Task.FromResult<Sandbox.ISandboxSession>(session));

        await using (var lease = await pool.AcquireAsync(Connection("a"), Ct))
        {
            (await lease.Client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = "x" }, cancellationToken: Ct)).IsError.ShouldNotBe(true);
        }
        (await pool.DiscoverAsync(Connection("a"), Ct)).Tools.Length.ShouldBe(9);
        session.StdioCalls.Count.ShouldBe(1);

        // A rotated secret is a new revision: a new process.
        await (await pool.AcquireAsync(Connection("b"), Ct)).DisposeAsync();
        session.StdioCalls.Count.ShouldBe(2);
        session.StdioCalls.Last().Env["TOKEN"].ShouldBe("b");

        // 10 minutes idle closes it.
        time.Advance(TimeSpan.FromMinutes(9));
        await pool.SweepNowAsync();
        pool.OpenSessions.ShouldBe(1);
        time.Advance(TimeSpan.FromMinutes(2));
        await pool.SweepNowAsync();
        pool.OpenSessions.ShouldBe(0);
        await WaitUntilAsync(() => Task.FromResult(session.RunningStdioProcesses == 0), "the process to end");

        // A command that does not start is mcp_unavailable.
        session.StdioHandler = null;
        var error = await Should.ThrowAsync<OtomoException>(() => pool.AcquireAsync(Connection("c"), Ct));
        error.ErrorCode.ShouldBe("mcp_unavailable");
    }
}
