using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Inputs;
using Otomo.Sandbox.Bridge;
using Otomo.Server.Mcp;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

using static RuntimeTestApp;

/// <summary>MC-07 (otomo's MCP server, spec 13 §6.5) and MC-08 (elicitation → input request, §6.4).</summary>
public sealed class OtomoMcpServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Plays sandboxd: sends HTTP requests from "inside the sandbox" through the server's bridge dispatcher.</summary>
    private sealed class BridgeHandler(BridgeDispatcher dispatcher, BridgeIdentity identity) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            Stream body = request.Content is null ? Stream.Null : new MemoryStream(await request.Content.ReadAsByteArrayAsync(cancellationToken));
            var uri = request.RequestUri!;
            var response = await dispatcher.DispatchAsync(new BridgeRequest(request.Method.Method, uri.AbsolutePath, uri.Query, headers, body, identity), cancellationToken);
            var buffer = new MemoryStream();
            if (response.WriteBodyAsync is { } write)
            {
                await write(buffer, cancellationToken);
            }
            buffer.Position = 0;
            var message = new HttpResponseMessage((HttpStatusCode)response.Status) { Content = new StreamContent(buffer), RequestMessage = request };
            foreach (var (name, values) in response.Headers)
            {
                if (!message.Headers.TryAddWithoutValidation(name, values))
                {
                    message.Content.Headers.TryAddWithoutValidation(name, values);
                }
            }
            return message;
        }
    }

    internal static HttpClient BridgeClient(OtomoAppFactory app, Guid agentId) =>
        new(new BridgeHandler(app.Services.GetRequiredService<BridgeDispatcher>(), new BridgeIdentity(WellKnownIds.DefaultWorkspace, agentId, Guid.CreateVersion7())))
        {
            BaseAddress = new Uri("http://127.0.0.1:7001"),
        };

    internal static async Task<McpClient> ConnectAsync(HttpClient http, Guid? runId = null)
    {
        var headers = new Dictionary<string, string>();
        if (runId is { } id)
        {
            headers[OtomoMcpServer.RunHeader] = id.ToString();
        }
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = headers,
        }, http, loggerFactory: null, ownsHttpClient: false);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    internal static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task Bridge_identity_sees_only_agent_tools_and_user_sees_user_tools()
    {
        await using var app = Create(new ScriptedModels());
        var (client, agentId) = await SetUpAsync(app);

        // Agent identity, through the host bridge.
        using var bridge = BridgeClient(app, agentId);
        await using (var agent = await ConnectAsync(bridge))
        {
            (await agent.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ShouldBe(OtomoMcpServer.ToolNames(agent: true), ignoreOrder: true);
            OtomoMcpServer.ToolNames(agent: true).ShouldBe(["get_agent_status", "ask_user", "request_secret", "publish_artifact", "permission_prompt"], ignoreOrder: true);
            var status = await agent.CallToolAsync("get_agent_status", cancellationToken: Ct);
            (status.IsError ?? false).ShouldBeFalse(Text(status));
            Text(status).ShouldContain(agentId.ToString());
            foreach (var userTool in OtomoMcpServer.ToolNames(agent: false))
            {
                var refused = await agent.CallToolAsync(userTool, new Dictionary<string, object?> { ["requestId"] = Guid.Empty.ToString(), ["response"] = new { } }, cancellationToken: Ct);
                (refused.IsError, Text(refused)).ShouldBe((true, $"Error (tool_not_available): There is no tool '{userTool}' for you."));
            }
        }

        // The bridge stays an allowlist: no API, no other methods on /mcp.
        (await bridge.GetAsync("/api/agents", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await bridge.GetAsync("/api/mcp-servers", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await bridge.GetAsync("/mcp", Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);

        // User identity at /mcp, signed in.
        await using (var user = await ConnectAsync(client))
        {
            (await user.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ShouldBe(OtomoMcpServer.ToolNames(agent: false), ignoreOrder: true);
            var agents = await user.CallToolAsync("list_agents", cancellationToken: Ct);
            Text(agents).ShouldContain("Helper");
            var ask = await user.CallToolAsync("ask_user", new Dictionary<string, object?> { ["question"] = "?" }, cancellationToken: Ct);
            (ask.IsError ?? false).ShouldBeTrue();
        }

        // Anonymous callers get nothing.
        using var anonymous = app.CreateClient();
        var post = await anonymous.PostAsync("/mcp", new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"), Ct);
        post.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task User_tools_send_messages_and_answer_input_requests()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Which color?" }), Turns.Text("Blue it is."));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        await using var user = await ConnectAsync(client);

        var sent = await user.CallToolAsync("send_message", new Dictionary<string, object?> { ["agentId"] = agentId.ToString(), ["text"] = "pick a color" }, cancellationToken: Ct);
        (sent.IsError ?? false).ShouldBeFalse(Text(sent));
        var outcome = JsonElement.Parse(Text(sent));
        var runId = outcome.GetProperty("runId").GetGuid();
        await WaitForRunAsync(client, runId, RunStatus.WaitingForInput);

        var pending = JsonElement.Parse(Text(await user.CallToolAsync("list_input_requests", cancellationToken: Ct)));
        pending.GetArrayLength().ShouldBe(1);
        var requestId = pending[0].GetProperty("id").GetString();
        var answered = await user.CallToolAsync("answer_input_request",
            new Dictionary<string, object?> { ["requestId"] = requestId, ["response"] = new { text = "blue" } }, cancellationToken: Ct);
        Text(answered).ShouldContain("Answered");
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var entries = await user.CallToolAsync("get_thread_entries", new Dictionary<string, object?> { ["threadId"] = outcome.GetProperty("threadId").GetString() }, cancellationToken: Ct);
        Text(entries).ShouldContain("Blue it is.");
    }

    [Fact]
    public async Task Agent_calls_through_the_bridge_pass_the_approval_gate()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Wait here" }), Turns.Text("ok"));
        await using var app = Create(models);

        // The block list applies in every mode, even "never ask".
        var (client, blocked) = await SetUpAsync(app, new AgentConfig { Approval = new ApprovalPolicy { Block = ["get_agent_status"] } }, name: "Blocked");
        using (var http = BridgeClient(app, blocked))
        await using (var agent = await ConnectAsync(http))
        {
            var denied = await agent.CallToolAsync("get_agent_status", cancellationToken: Ct);
            (denied.IsError, Text(denied)).ShouldBe((true, "Error (denied): Denied by your approval policy: Blocked by rule get_agent_status"));
        }

        // "Ask" needs a run to ask in.
        var asking = await CreateAgentAsync(client, new AgentConfig
        {
            Tools = new ToolSettings { Overrides = new() { ["get_agent_status"] = ToolApprovalOverride.AlwaysAsk } },
        }, name: "Asking");
        using var bridge = BridgeClient(app, asking);
        await using (var agent = await ConnectAsync(bridge))
        {
            var refused = await agent.CallToolAsync("get_agent_status", cancellationToken: Ct);
            Text(refused).ShouldStartWith("Error (approval_required)");
        }

        // Bound to one of its active runs, the call waits for the user's approval in that run's thread.
        var thread = await CreateThreadAsync(client, asking);
        var runId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        await WaitForRunAsync(client, runId, RunStatus.WaitingForInput);

        // Another agent's run does not count.
        using (var other = BridgeClient(app, blocked))
        await using (var agent = await ConnectAsync(other, runId))
        {
            Text(await agent.CallToolAsync("ask_user", new Dictionary<string, object?> { ["question"] = "hi" }, cancellationToken: Ct)).ShouldStartWith("Error (run_required)");
        }

        await using (var agent = await ConnectAsync(bridge, runId))
        {
            var call = agent.CallToolAsync("get_agent_status", cancellationToken: Ct).AsTask();
            var approval = await WaitForPendingAsync(app, InputRequestKind.Approval);
            approval.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!.ToolName.ShouldBe("get_agent_status");
            approval.RunId.ShouldBe(runId);
            var answer = await client.PostAsJsonAsync($"/api/input-requests/{approval.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
            var result = await call;
            (result.IsError ?? false).ShouldBeFalse(Text(result));
            Text(result).ShouldContain(asking.ToString());

            var second = agent.CallToolAsync("get_agent_status", cancellationToken: Ct).AsTask();
            var again = await WaitForPendingAsync(app, InputRequestKind.Approval);
            await client.PostAsJsonAsync($"/api/input-requests/{again.Id}/answer", new { response = new { decision = "reject" } }, OtomoJson.Options, Ct);
            (await second).IsError.ShouldBe(true);
        }
    }

    [Fact]
    public async Task External_agents_publish_through_mcp_and_otomo_publish_and_block_lists_apply()
    {
        var models = new ScriptedModels();
        await using var app = SandboxTestApp.Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Cli");
        var session = (Otomo.Sandbox.Fake.FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        session.AddFile("out/report.md", "# Report");
        session.AddFile("out/chart.vl.json", "{}");

        using var bridge = BridgeClient(app, agentId);
        await using (var agent = await ConnectAsync(bridge))
        {
            var result = await agent.CallToolAsync("publish_artifact",
                new Dictionary<string, object?> { ["title"] = "Report", ["kind"] = "markdown", ["paths"] = new[] { "out/report.md" } }, cancellationToken: Ct);
            (result.IsError ?? false).ShouldBeFalse(Text(result));
            Text(result).ShouldContain("\"versionNumber\":1");
            var escape = await agent.CallToolAsync("publish_artifact",
                new Dictionary<string, object?> { ["title"] = "x", ["kind"] = "markdown", ["paths"] = new[] { "/etc/passwd" } }, cancellationToken: Ct);
            Text(escape).ShouldStartWith("Error (invalid_path)");
        }

        // otomo publish: the kind follows the extension, the title the file name.
        var published = await bridge.PostAsJsonAsync("/bridge/v1/publish", new { path = "/home/agent/workspace/out/chart.vl.json", title = "" }, Ct);
        published.StatusCode.ShouldBe(HttpStatusCode.OK, await published.Content.ReadAsStringAsync(Ct));
        (await published.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("versionNumber").GetInt32().ShouldBe(1);
        var outside = await bridge.PostAsJsonAsync("/bridge/v1/publish", new { path = "/home/agent/.bashrc" }, Ct);
        (await outside.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString().ShouldBe("invalid_path");
        await using (var db = app.CreateDbContext())
        {
            var artifacts = await db.Artifacts.OrderBy(a => a.CreatedAt).ToListAsync(Ct);
            artifacts.Select(a => (a.Title, a.Kind, a.ThreadId)).ShouldBe([("Report", OutputKind.Markdown, (Guid?)null), ("chart.vl.json", OutputKind.Chart, null)]);
        }

        // A block list stops publishing in every mode, auto-approve included.
        var blocked = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with
        {
            Approval = new ApprovalPolicy { Mode = ApprovalMode.Auto, Block = ["publish_artifact"] },
        }, "Blocked");
        var blockedSession = (Otomo.Sandbox.Fake.FakeSandboxSession)await app.Manager().GetSessionAsync(blocked, Ct);
        blockedSession.AddFile("x.md", "# x");
        using var blockedBridge = BridgeClient(app, blocked);
        await using (var agent = await ConnectAsync(blockedBridge))
        {
            var denied = await agent.CallToolAsync("publish_artifact",
                new Dictionary<string, object?> { ["title"] = "x", ["kind"] = "markdown", ["paths"] = new[] { "x.md" } }, cancellationToken: Ct);
            Text(denied).ShouldStartWith("Error (denied)");
        }
        var deniedBridge = await blockedBridge.PostAsJsonAsync("/bridge/v1/publish", new { path = "x.md" }, Ct);
        deniedBridge.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using (var db = app.CreateDbContext())
        {
            (await db.Artifacts.CountAsync(a => a.AgentId == blocked, Ct)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Elicitation_becomes_a_question_and_the_answer_goes_back_to_the_server()
    {
        await using var fixture = await McpHttpFixture.StartAsync(Ct);
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("mcp__fixture__ask", new { question = "Favourite fruit?" }),
            Turns.Tool("mcp__fixture__ask", new { question = "And now?" }),
            Turns.Text("done"));
        await using var app = Create(models);
        var (client, _) = await SetUpAsync(app);
        var created = await client.PostAsJsonAsync("/api/mcp-servers", new { name = "fixture", transport = "Http", url = fixture.Endpoint.ToString() }, OtomoJson.Options, Ct);
        var server = (await created.Content.ReadFromJsonAsync<McpServerDto>(OtomoJson.Options, Ct))!;
        var agentId = await CreateAgentAsync(client, new AgentConfig { McpServers = [new McpBinding(server.Id, null)] }, name: "Asker");
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "ask me")).RunId;

        var question = await WaitForPendingAsync(app, InputRequestKind.Question);
        var payload = question.Payload.Deserialize<QuestionPayload>(OtomoJson.Options)!;
        (payload.Source, payload.Prompt).ShouldBe((QuestionSources.McpElicitation, "The MCP server **fixture** asks:\n\nFavourite fruit?"));
        payload.Schema!.Value.GetProperty("properties").TryGetProperty("answer", out _).ShouldBeTrue();
        question.ExpiresAt.ShouldNotBeNull();
        var answer = await client.PostAsJsonAsync($"/api/input-requests/{question.Id}/answer",
            new { response = new { formValues = new { answer = "mango" } } }, OtomoJson.Options, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));

        // Dismissing the second one cancels the elicitation.
        var second = await WaitForPendingAsync(app, InputRequestKind.Question);
        (await client.PostAsync($"/api/input-requests/{second.Id}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var run = await WaitForRunAsync(client, runId, RunStatus.Completed);
        run.ToolCalls!.Select(c => c.ResultPreview).ShouldBe(["The user said: mango", "The user chose: cancel"], ignoreOrder: true);
    }

    internal static async Task<Core.Entities.InputRequest> WaitForPendingAsync(OtomoAppFactory app, InputRequestKind kind)
    {
        Core.Entities.InputRequest? found = null;
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            found = await db.InputRequests.AsNoTracking().Where(r => r.Kind == kind && r.Status == InputRequestStatus.Pending).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(Ct);
            return found is not null;
        }, $"a pending {kind}");
        return found!;
    }
}
