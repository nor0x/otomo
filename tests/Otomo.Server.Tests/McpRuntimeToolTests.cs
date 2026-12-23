using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Runtime;
using Otomo.Runtime.Tools;
using Otomo.Server.Endpoints;
using Otomo.Server.Mcp;
using Otomo.Server.Orchestration;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.OtomoMcpServerTests;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// External CLI agents get a native agent's tools on otomo's MCP server (<see cref="McpRuntimeTools"/>): delegation, the
/// agent's MCP servers and knowledge, minus what the CLI has itself, through the same approval gate.
/// </summary>
public sealed class McpRuntimeToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    /// <summary>Plays the CLI agent: a run that waits on a question, so bridge calls can name it in <c>X-Otomo-Run</c>.</summary>
    private static async Task<(Guid ThreadId, Guid RunId)> WaitingRunAsync(HttpClient client, AgentScripts scripts, AgentDto agent)
    {
        scripts.Script(agent.Slug, Turns.Tool("ask_user", new { question = "Wait here" }), Turns.Text("ok"));
        var thread = await CreateThreadAsync(client, agent.Id);
        var runId = (await SubmitAsync(client, thread.Id, "work")).RunId;
        await WaitForRunAsync(client, runId, RunStatus.WaitingForInput);
        return (thread.Id, runId);
    }

    private static AgentConfig Lead(params McpBinding[] servers) => new()
    {
        Delegation = new DelegationSettings { Enabled = true },
        McpServers = servers,
        Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet] },
    };

    [Fact]
    public async Task A_cli_agent_gets_the_native_tools_its_config_gives_minus_its_own_and_calls_its_mcp_servers_through_otomo()
    {
        await using var fixture = await McpHttpFixture.StartAsync(Ct);
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var created = await client.PostAsJsonAsync("/api/mcp-servers", new { name = "fixture", transport = "Http", url = fixture.Endpoint.ToString() }, OtomoJson.Options, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var server = (await created.Content.ReadFromJsonAsync<McpServerDto>(OtomoJson.Options, Ct))!;
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Lead(new McpBinding(server.Id, ["echo"])));
        await AgentScripts.CreateAgentAsync(client, "helper", "Helper", description: "Answers questions.");
        var plain = await AgentScripts.CreateAgentAsync(client, "plain", "Plain");
        var (_, runId) = await WaitingRunAsync(client, scripts, lead);

        using (var http = BridgeClient(app, lead.Id))
        await using (var agent = await ConnectAsync(http, runId))
        {
            var tools = (await agent.ListToolsAsync(cancellationToken: Ct)).ToDictionary(t => t.Name);
            tools.Keys.ShouldBe([.. OtomoMcpServer.ToolNames(agent: true), DelegateToAgentTool.Name, GetDelegationResultTool.Name, "mcp__fixture__echo"], ignoreOrder: true);
            // The native get_agent_status: the agents it may delegate to, not its own status.
            tools[GetAgentStatusTool.Name].Description!.ShouldContain("- helper (Helper): Answers questions.");
            tools[DelegateToAgentTool.Name].ProtocolTool.Annotations!.ReadOnlyHint.ShouldBe(false);

            var echo = await agent.CallToolAsync("mcp__fixture__echo", Args(("text", "hi there")), cancellationToken: Ct);
            (echo.IsError ?? false).ShouldBeFalse(Text(echo));
            Text(echo).ShouldBe("hi there");
            fixture.ToolCalls.ShouldContain("echo: \"hi there\"");
            var status = await agent.CallToolAsync(GetAgentStatusTool.Name, Args(("agent", "helper")), cancellationToken: Ct);
            JsonElement.Parse(Text(status)).GetProperty("name").GetString().ShouldBe("Helper");
        }

        // Without a run there is no run to delegate from or to ask in.
        using (var http = BridgeClient(app, lead.Id))
        await using (var agent = await ConnectAsync(http))
        {
            Text(await agent.CallToolAsync("mcp__fixture__echo", Args(("text", "x")), cancellationToken: Ct)).ShouldStartWith("Error (run_required)");
        }

        // An agent without delegation or MCP servers gets none of them.
        using (var http = BridgeClient(app, plain.Id))
        await using (var agent = await ConnectAsync(http))
        {
            (await agent.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ShouldBe(OtomoMcpServer.ToolNames(agent: true), ignoreOrder: true);
        }
    }

    [Fact]
    public async Task Delegations_from_a_cli_agent_wait_for_the_answer_or_run_async_like_native_ones()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Lead());
        var helper = await AgentScripts.CreateAgentAsync(client, "helper", "Helper");
        var (threadId, runId) = await WaitingRunAsync(client, scripts, lead);
        scripts.Script("helper", Turns.Text("The answer is 42."), Turns.Text("Later: 43."));
        using var http = BridgeClient(app, lead.Id);
        await using var agent = await ConnectAsync(http, runId);

        var waited = await agent.CallToolAsync(DelegateToAgentTool.Name, Args(("agent", "helper"), ("task", "What is the answer?")), cancellationToken: Ct);
        (waited.IsError ?? false).ShouldBeFalse(Text(waited));
        var answer = JsonElement.Parse(Text(waited));
        (answer.GetProperty("status").GetString(), answer.GetProperty("answer").GetString()).ShouldBe(("completed", "The answer is 42."));

        var started = await agent.CallToolAsync(DelegateToAgentTool.Name, Args(("agent", "helper"), ("task", "And later?"), ("mode", "async")), cancellationToken: Ct);
        var asyncRun = JsonElement.Parse(Text(started)).GetProperty("runId").GetGuid();
        await WaitForRunAsync(client, asyncRun, RunStatus.Completed);
        var result = await agent.CallToolAsync(GetDelegationResultTool.Name, Args(("runId", asyncRun.ToString())), cancellationToken: Ct);
        JsonElement.Parse(Text(result)).GetProperty("answer").GetString().ShouldBe("Later: 43.");

        var refused = await agent.CallToolAsync(DelegateToAgentTool.Name, Args(("agent", "nobody"), ("task", "x")), cancellationToken: Ct);
        (refused.IsError, Text(refused)).ShouldBe((true, "Error (agent_not_found): There is no agent 'nobody' you can delegate to. Call get_agent_status for the list."));

        // As for native delegations: child threads under the lead's thread, child runs under its run, cards in its thread.
        await using var db = app.CreateDbContext();
        var children = await db.Runs.AsNoTracking().Where(r => r.AgentId == helper.Id).ToListAsync(Ct);
        children.Count.ShouldBe(2);
        children.ShouldAllBe(r => r.ParentRunId == runId && r.Origin == RunOrigin.Delegation);
        var childThreads = await db.Threads.AsNoTracking().Where(t => t.AgentId == helper.Id).ToListAsync(Ct);
        childThreads.ShouldAllBe(t => t.ParentThreadId == threadId && t.Origin == ThreadOrigin.Delegation);
        var cards = (await EntriesAsync(client, threadId)).Items.Where(e => e.Type == EntryTypes.Delegation).ToList();
        cards.Select(c => c.Payload.GetProperty("mode").GetString()).ShouldBe(["Wait", "Async"], ignoreOrder: true);
        cards.ShouldAllBe(c => c.RunId == runId);
    }

    [Fact]
    public async Task Delegating_asks_in_approval_mode_ask_and_a_rejection_starts_nothing()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead",
            Lead() with { Approval = new ApprovalPolicy { Mode = ApprovalMode.Ask } }, approvals: true);
        var helper = await AgentScripts.CreateAgentAsync(client, "helper", "Helper");
        var (_, runId) = await WaitingRunAsync(client, scripts, lead);
        using var http = BridgeClient(app, lead.Id);
        await using var agent = await ConnectAsync(http, runId);

        var call = agent.CallToolAsync(DelegateToAgentTool.Name, Args(("agent", "helper"), ("task", "Do it")), cancellationToken: Ct).AsTask();
        var approval = await WaitForPendingAsync(app, InputRequestKind.Approval);
        var payload = approval.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!;
        (payload.ToolName, payload.ApprovalKey, approval.RunId).ShouldBe((DelegateToAgentTool.Name, "helper", runId));
        payload.RememberPatterns.ShouldBe(["delegate_to_agent(helper)"], "remembering it must not allow other agents");
        var answer = await client.PostAsJsonAsync($"/api/input-requests/{approval.Id}/answer", new { response = new { decision = "reject" } }, OtomoJson.Options, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK);
        Text(await call).ShouldStartWith("Error (rejected)");

        await using var db = app.CreateDbContext();
        (await db.Runs.AsNoTracking().CountAsync(r => r.AgentId == helper.Id, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_dropped_waiting_delegation_cancels_the_child_run()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Lead());
        var helper = await AgentScripts.CreateAgentAsync(client, "helper", "Helper");
        var (_, runId) = await WaitingRunAsync(client, scripts, lead);
        scripts.Script("helper", Turns.Tool("ask_user", new { question = "Which one?" }), Turns.Text("never"));
        using var http = BridgeClient(app, lead.Id);
        await using var agent = await ConnectAsync(http, runId);

        using var drop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = agent.CallToolAsync(DelegateToAgentTool.Name, Args(("agent", "helper"), ("task", "Do it")), cancellationToken: drop.Token).AsTask();
        var childId = Guid.Empty;
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            childId = await db.Runs.AsNoTracking().Where(r => r.AgentId == helper.Id).Select(r => r.Id).FirstOrDefaultAsync(Ct);
            return childId != Guid.Empty;
        }, "the child run");
        await WaitForRunAsync(client, childId, RunStatus.WaitingForInput);

        await drop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => call);
        await WaitForRunAsync(client, childId, RunStatus.Cancelled);
    }

    [Fact]
    public async Task A_tool_that_hangs_ends_with_its_timeout()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new LambdaTool("slow", async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return ToolResult.Text("never");
        });
        await using var app = Create(models);
        var previous = app.ExtraServices;
        app.ExtraServices = services =>
        {
            previous?.Invoke(services);
            services.AddSingleton<IToolProvider>(new LambdaToolProvider(slow));
        };
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Lead());
        var (_, runId) = await WaitingRunAsync(client, scripts, lead);
        using var http = BridgeClient(app, lead.Id);
        await using var agent = await ConnectAsync(http, runId);

        var call = agent.CallToolAsync("slow", cancellationToken: Ct).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        app.Clock.Advance(new RuntimeOptions().DefaultToolTimeout);
        var result = await call.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        (result.IsError, Text(result)).ShouldBe((true, "Error (tool_timeout): The tool did not finish within 10 minutes."));
    }
}
