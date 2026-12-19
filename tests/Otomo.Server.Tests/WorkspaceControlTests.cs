using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Server.Mcp;
using Otomo.Server.Orchestration;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 17 OR-06: workspace-control tools for agents (always approval-gated) and for users on <c>/mcp</c>.</summary>
public sealed class WorkspaceControlTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentConfig Controlling() => new() { WorkspaceControl = new WorkspaceControlSettings { Enabled = true } };

    /// <summary>Approves every approval of the agent until the run ends; returns the approval payloads in order.</summary>
    private static async Task<List<JsonElement>> ApproveAllAsync(OtomoAppFactory app, HttpClient client, Guid agentId, Guid runId)
    {
        var approvals = new List<JsonElement>();
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            var pending = await db.InputRequests.AsNoTracking()
                .Where(r => r.AgentId == agentId && r.Status == InputRequestStatus.Pending && r.Kind == InputRequestKind.Approval).ToListAsync(Ct);
            foreach (var request in pending)
            {
                approvals.Add(request.Payload);
                var answer = await client.PostAsJsonAsync($"/api/input-requests/{request.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
                answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
            }
            var run = await db.Runs.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
            return run.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled;
        }, "the run to end");
        return approvals;
    }

    private static async Task<McpClient> ConnectAsync(HttpClient http)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, http, loggerFactory: null, ownsHttpClient: false);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task An_agent_cannot_change_its_own_permissions_and_every_call_asks_even_in_mode_never()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var worker = await AgentScripts.CreateAgentAsync(client, "worker", "Worker");
        // Approval mode Never: workspace-control calls still ask.
        var boss = await AgentScripts.CreateAgentAsync(client, "boss", "Boss", Controlling());
        object Patch(string agent, object patch) => new { agent, patch, changeNote = "test" };
        scripts.Script("boss",
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { approval = new { allow = new[] { "shell" } } })),
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { Approval = new { Mode = "Ask" } })),
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { workspaceControl = new { enabled = false } })),
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { tools = new { overrides = new Dictionary<string, string> { ["shell"] = "NeverAsk" } } })),
            Turns.Tool("update_agent_config", Patch(boss.Id.ToString(), new { delegation = new { enabled = true } })),
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { approval = (object?)null })),
            Turns.Tool("update_agent_config", Patch(boss.Slug, new { instructions = AgentScripts.Marker("boss") + "\nBe brief." })),
            Turns.Tool("update_agent_config", Patch(worker.Slug, new { approval = new { mode = "Ask" } })),
            Turns.Text("done"));

        var thread = await CreateThreadAsync(client, boss.Id);
        var runId = (await SubmitAsync(client, thread.Id, "change things")).RunId;
        var approvals = await ApproveAllAsync(app, client, boss.Id, runId);

        approvals.Count.ShouldBe(8);
        approvals.ShouldAllBe(a => a.GetProperty("toolSource").GetString() == "Workspace" && a.GetProperty("rememberPatterns").GetArrayLength() == 0);
        var first = approvals[0];
        first.GetProperty("arguments").GetProperty("patch").GetProperty("approval").GetProperty("allow")[0].GetString().ShouldBe("shell");
        first.GetProperty("summary").GetString().ShouldBe($"Boss (@boss) wants to: Change the configuration of Boss (@boss): test");

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results.Take(6).ShouldAllBe(r => r.Status == "Error" && r.Text.Contains("self_escalation"));
        results[6].Status.ShouldBe("Ok", results[6].Text);
        results[7].Status.ShouldBe("Ok", results[7].Text);
        await using var db = app.CreateDbContext();
        var bossVersions = await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == boss.Id).OrderBy(v => v.Number).ToListAsync(Ct);
        bossVersions.Count.ShouldBe(2);
        (bossVersions[1].Config.Instructions.EndsWith("Be brief.", StringComparison.Ordinal), bossVersions[1].Config.Approval, bossVersions[1].Config.WorkspaceControl.Enabled)
            .ShouldBe((true, bossVersions[0].Config.Approval, true));
        bossVersions[1].ChangeNote.ShouldBe("test");
        var workerAgent = await db.Agents.AsNoTracking().SingleAsync(a => a.Id == worker.Id, Ct);
        (await db.AgentVersions.AsNoTracking().SingleAsync(v => v.Id == workerAgent.CurrentVersionId, Ct)).Config.Approval.Mode.ShouldBe(ApprovalMode.Ask);
    }

    [Fact]
    public async Task An_agent_creates_agents_jobs_and_skills_and_sends_messages_after_approval()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var worker = await AgentScripts.CreateAgentAsync(client, "worker", "Worker");
        var boss = await AgentScripts.CreateAgentAsync(client, "boss", "Boss", Controlling());
        scripts.Script("boss",
            Turns.Tool("create_agent", new { name = "Scout", description = "Looks around.", config = new { instructions = "Scout things.", sandbox = new { enabled = false } } }),
            Turns.Tool("create_job", new { agent = worker.Slug, name = "Morning", promptTemplate = "Summarize {{now}}.", cron = "0 7 * * 1-5" }),
            Turns.Tool("create_job", new { agent = worker.Slug, name = "Broken", promptTemplate = "x", cron = "every day" }),
            Turns.Tool("create_skill", new { name = "tone-guide", description = "How we write.", body = "Write plainly." }),
            Turns.Tool("update_skill_file", new { skill = "tone-guide", path = "references/words.md", content = "Use short words." }),
            Turns.Tool("list_jobs", new { agent = worker.Slug }),
            Turns.Tool("send_message", new { agent = worker.Slug, text = "Please tidy the notes." }),
            Turns.Text("done"));
        scripts.Script("worker", Turns.Text("Tidied."));

        var thread = await CreateThreadAsync(client, boss.Id);
        var runId = (await SubmitAsync(client, thread.Id, "set things up")).RunId;
        (await ApproveAllAsync(app, client, boss.Id, runId)).Count.ShouldBe(7);

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results[0].Status.ShouldBe("Ok", results[0].Text);
        results[1].Status.ShouldBe("Ok", results[1].Text);
        (results[2].Status, results[2].Text.Contains("invalid_cron", StringComparison.Ordinal)).ShouldBe(("Error", true));
        results[3].Status.ShouldBe("Ok", results[3].Text);
        results[4].Status.ShouldBe("Ok", results[4].Text);
        var jobs = JsonElement.Parse(results[5].Text).GetProperty("jobs");
        jobs.GetArrayLength().ShouldBe(1);
        jobs[0].GetProperty("triggers")[0].GetProperty("cron").GetString().ShouldBe("0 7 * * 1-5");
        var sent = JsonElement.Parse(results[6].Text);
        var childRun = await WaitForRunAsync(client, sent.GetProperty("runId").GetGuid(), RunStatus.Completed);

        await using var db = app.CreateDbContext();
        var scout = await db.Agents.AsNoTracking().SingleAsync(a => a.Name == "Scout", Ct);
        (await db.AgentVersions.AsNoTracking().SingleAsync(v => v.Id == scout.CurrentVersionId, Ct)).Config.Instructions.ShouldBe("Scout things.");
        (await db.Jobs.CountAsync(Ct)).ShouldBe(1);
        (await db.JobTriggers.SingleAsync(Ct)).NextFireAt.ShouldNotBeNull();
        (await db.Skills.SingleAsync(s => s.Name == "tone-guide", Ct)).Manifest.Select(f => f.Path).ShouldContain("references/words.md");
        var message = await db.Threads.AsNoTracking().SingleAsync(t => t.Id == childRun.ThreadId, Ct);
        (message.AgentId, message.Origin, message.ParentThreadId).ShouldBe((worker.Id, ThreadOrigin.Delegation, thread.Id));
        (childRun.ParentRunId, childRun.Origin).ShouldBe((runId, RunOrigin.Delegation));
    }

    [Fact]
    public async Task A_user_on_mcp_calls_workspace_control_tools_without_approval()
    {
        var models = new ScriptedModels();
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        await using var user = await ConnectAsync(client);
        var names = (await user.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToList();
        names.ShouldContain("update_agent_config");
        names.ShouldContain("create_job");
        names.Count(n => n == "list_agents").ShouldBe(1);

        var update = await user.CallToolAsync("update_agent_config", new Dictionary<string, object?>
        {
            ["agent"] = agentId.ToString(),
            ["patch"] = new Dictionary<string, object?> { ["approval"] = new Dictionary<string, object?> { ["mode"] = "Auto" } },
            ["changeNote"] = "from Claude Desktop",
        }, cancellationToken: Ct);
        (update.IsError ?? false).ShouldBeFalse(Text(update));
        var job = await user.CallToolAsync("create_job", new Dictionary<string, object?>
        {
            ["agent"] = agentId.ToString(),
            ["name"] = "Nightly",
            ["promptTemplate"] = "Check the build.",
            ["cron"] = "0 3 * * *",
        }, cancellationToken: Ct);
        (job.IsError ?? false).ShouldBeFalse(Text(job));
        var jobId = JsonElement.Parse(Text(job)).GetProperty("id").GetString();
        var disabled = await user.CallToolAsync("set_job_enabled", new Dictionary<string, object?> { ["jobId"] = jobId, ["enabled"] = false }, cancellationToken: Ct);
        (disabled.IsError ?? false).ShouldBeFalse(Text(disabled));
        var config = await user.CallToolAsync("get_agent_config", new Dictionary<string, object?> { ["agent"] = agentId.ToString() }, cancellationToken: Ct);
        JsonElement.Parse(Text(config)).GetProperty("config").GetProperty("approval").GetProperty("mode").GetString().ShouldBe("Auto");

        await using var db = app.CreateDbContext();
        (await db.InputRequests.CountAsync(Ct)).ShouldBe(0);
        (await db.Jobs.SingleAsync(Ct)).Enabled.ShouldBeFalse();
        (await db.AgentVersions.CountAsync(v => v.AgentId == agentId, Ct)).ShouldBe(2);
    }

    [Fact]
    public async Task There_are_no_delete_secret_provider_or_device_tools()
    {
        var names = WorkspaceControl.Tools.Select(t => t.Name).ToList();
        // get_layout / update_layout came with spec 20 ST-05.
        names.ShouldBe([
            "list_agents", "get_agent_config", "create_agent", "update_agent_config", "list_jobs", "create_job", "update_job", "set_job_enabled",
            "create_skill", "update_skill_file", "list_knowledge_bases", "create_knowledge_base", "send_message", "get_layout", "update_layout",
            // Spec 26 HD-11: the home tools; none deletes a pack, sets the app-wide theme or starts kiosk mode.
            "get_home", "read_home_files", "validate_home_files", "write_home_files", "edit_home_file", "upload_home_asset", "set_home_design",
            "install_home_pack"], ignoreOrder: true);
        string[] forbidden = ["delete", "remove", "secret", "provider", "connection", "device", "token", "kiosk", "app_theme"];
        names.Concat(OtomoMcpServer.ToolNames(agent: false)).ShouldAllBe(n => !forbidden.Any(f => n.Contains(f, StringComparison.Ordinal)));

        // Agents without workspace control do not get them.
        var tools = await new WorkspaceControlToolProvider().GetToolsAsync(new Otomo.Runtime.Tools.ToolProviderContext(Guid.CreateVersion7(), new AgentConfig(), null!), Ct);
        tools.ShouldBeEmpty();
        var enabled = await new WorkspaceControlToolProvider().GetToolsAsync(new Otomo.Runtime.Tools.ToolProviderContext(Guid.CreateVersion7(), Controlling(), null!), Ct);
        enabled.ShouldAllBe(t => t.Descriptor.Source == ToolSource.Workspace);
    }

    [Fact]
    public void Raising_own_permissions_is_detected_per_section()
    {
        var current = new AgentConfig();
        WorkspaceControl.RaisesOwnPermissions(current, current with { Instructions = "x" }).ShouldBeNull();
        WorkspaceControl.RaisesOwnPermissions(current, current with { Approval = current.Approval with { Mode = ApprovalMode.Never } }).ShouldBe("approval");
        WorkspaceControl.RaisesOwnPermissions(current, current with { Tools = current.Tools with { Overrides = new() { ["shell"] = ToolApprovalOverride.NeverAsk } } }).ShouldBe("approval");
        WorkspaceControl.RaisesOwnPermissions(current, current with { WorkspaceControl = new WorkspaceControlSettings { Enabled = true } }).ShouldBe("workspace control");
        WorkspaceControl.RaisesOwnPermissions(current, current with { Delegation = new DelegationSettings { Enabled = true } }).ShouldBe("delegation");
    }
}
