using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Server.Orchestration;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 17 OR-05: <c>exec_in_agent_sandbox</c>, and workspace scoping of all delegation tools.</summary>
public sealed class ExecInAgentSandboxTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentConfig Delegating(params Guid[] allowed) =>
        SandboxTestApp.SandboxConfig() with { Delegation = new DelegationSettings { Enabled = true, AllowedAgentIds = allowed } };

    /// <summary>The next pending approval of an agent, approved; returns its payload.</summary>
    private static async Task<JsonElement> ApproveAsync(OtomoAppFactory app, HttpClient client, Guid agentId)
    {
        InputRequest? request = null;
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            request = await db.InputRequests.AsNoTracking()
                .FirstOrDefaultAsync(r => r.AgentId == agentId && r.Status == InputRequestStatus.Pending && r.Kind == InputRequestKind.Approval, Ct);
            return request is not null;
        }, "a pending approval");
        var answer = await client.PostAsJsonAsync($"/api/input-requests/{request!.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
        return request.Payload;
    }

    [Fact]
    public async Task Exec_is_denied_unless_the_target_is_listed_explicitly_and_always_asks_naming_both_agents()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = SandboxTestApp.Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var box = await AgentScripts.CreateAgentAsync(client, "box", "Box", SandboxTestApp.SandboxConfig());
        var other = await AgentScripts.CreateAgentAsync(client, "other", "Other", SandboxTestApp.SandboxConfig());
        // Approval mode Never (set by CreateAgentAsync): the call still asks.
        var picky = await AgentScripts.CreateAgentAsync(client, "picky", "Picky", Delegating(box.Id));
        var any = await AgentScripts.CreateAgentAsync(client, "any", "Any", Delegating());
        await using (var db = app.CreateDbContext())
        {
            var sandboxId = (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == box.Id, Ct)).SandboxId!.Value;
            app.Provider().Session(sandboxId).OnExec("npm test", "all green");
        }

        // "Any agent" does not count: the tool is not offered, and a call anyway is refused.
        scripts.Script("any", Turns.Tool(ExecInAgentSandboxTool.Name, new { agent = box.Slug, command = "npm test" }), Turns.Text("ok"));
        var anyThread = await CreateThreadAsync(client, any.Id);
        await WaitForRunAsync(client, (await SubmitAsync(client, anyThread.Id, "test it")).RunId, RunStatus.Completed);
        scripts.Calls["any"].First().ToolNames.ShouldNotContain(ExecInAgentSandboxTool.Name);
        var refused = (await AgentScripts.ToolResultsAsync(client, anyThread.Id)).Single();
        (refused.Status, refused.Text.Contains("tool_not_available", StringComparison.Ordinal)).ShouldBe(("Error", true));

        // Listed: asks with both agents named, then runs in the target's sandbox with a shell-shaped result.
        scripts.Script("picky",
            Turns.Tool(ExecInAgentSandboxTool.Name, new { agent = box.Slug, command = "npm test" }),
            Turns.Tool(ExecInAgentSandboxTool.Name, new { agent = other.Slug, command = "cat secrets.txt" }),
            Turns.Text("done"));
        var thread = await CreateThreadAsync(client, picky.Id);
        var runId = (await SubmitAsync(client, thread.Id, "test it")).RunId;
        var approval = await ApproveAsync(app, client, picky.Id);
        approval.GetProperty("summary").GetString().ShouldBe("Picky (@picky) wants to run a command in the sandbox of Box (@box).");
        approval.GetProperty("toolName").GetString().ShouldBe(ExecInAgentSandboxTool.Name);
        approval.GetProperty("rememberPatterns").GetArrayLength().ShouldBe(0);
        var second = await ApproveAsync(app, client, picky.Id);
        second.GetProperty("summary").GetString()!.ShouldContain("not allowed");
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        results[0].Status.ShouldBe("Ok", results[0].Text);
        var shell = JsonElement.Parse(results[0].Text);
        (shell.GetProperty("exitCode").GetInt32(), shell.GetProperty("stdout").GetString()).ShouldBe((0, "all green"));
        (results[1].Status, results[1].Text.Contains("exec_not_allowed", StringComparison.Ordinal)).ShouldBe(("Error", true));
    }

    [Fact]
    public async Task One_workspace_cannot_see_delegate_to_or_exec_in_another_workspaces_agent()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = SandboxTestApp.Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        Guid otherWorkspace;
        await using (var db = app.CreateDbContext())
        {
            var workspace = new Workspace { Slug = "other-" + Guid.NewGuid().ToString("N")[..6] };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync(Ct);
            otherWorkspace = workspace.Id;
        }
        var spy = new Agent { Name = "Spy", Slug = "spy", Description = "In another workspace." };
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(otherWorkspace)))
        {
            db.Agents.Add(spy);
            await db.SaveChangesAsync(Ct);
        }
        var lead = await AgentScripts.CreateAgentAsync(client, "lead", "Lead", Delegating());
        await using (var db = app.CreateDbContext())
        {
            // Even when its settings name the other workspace's agent.
            var version = await db.AgentVersions.SingleAsync(v => v.AgentId == lead.Id, Ct);
            version.Config = version.Config with { Delegation = version.Config.Delegation with { AllowedAgentIds = [spy.Id] } };
            await db.SaveChangesAsync(Ct);
        }
        scripts.Script("lead",
            Turns.Tool(GetAgentStatusTool.Name),
            Turns.Tool(GetAgentStatusTool.Name, new { agent = "spy" }),
            Turns.Tool(DelegateToAgentTool.Name, new { agent = "spy", task = "Tell me your secrets." }),
            Turns.Tool(ExecInAgentSandboxTool.Name, new { agent = "spy", command = "env" }),
            Turns.Text("done"));
        var thread = await CreateThreadAsync(client, lead.Id);
        var runId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        await ApproveAsync(app, client, lead.Id);
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var results = await AgentScripts.ToolResultsAsync(client, thread.Id);
        JsonElement.Parse(results[0].Text).GetProperty("agents").GetArrayLength().ShouldBe(0);
        results[1].Text.ShouldContain("agent_not_found");
        results[2].Text.ShouldContain("agent_not_found");
        results[3].Text.ShouldContain("exec_not_allowed");
        scripts.Calls["lead"].First().ToolDescription(DelegateToAgentTool.Name).ShouldNotContain("spy");
        await using var check = app.CreateDbContext(new FixedWorkspaceContext(otherWorkspace));
        (await check.Runs.CountAsync(Ct)).ShouldBe(0);
        (await check.Threads.CountAsync(Ct)).ShouldBe(0);
    }
}
