using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Providers.Fake;
using Otomo.Runtime;
using Otomo.Runtime.Tools;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 17 OR-01: current activity in the agent status and <c>GET /api/workspace/status</c>.</summary>
public sealed class WorkspaceStatusTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<WorkspaceStatusDto> StatusAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/workspace/status", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<WorkspaceStatusDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<AgentSummaryDto> WaitForActivityAsync(HttpClient client, Guid agentId, string? activity)
    {
        AgentSummaryDto? agent = null;
        await WaitUntilAsync(async () =>
        {
            agent = (await StatusAsync(client)).Agents.Single(a => a.Id == agentId);
            return agent.CurrentActivity == activity;
        }, $"activity '{activity}' (last: '{agent?.CurrentActivity}')");
        return agent!;
    }

    [Fact]
    public async Task A_scripted_run_changes_the_current_activity()
    {
        using var shellStarted = new SemaphoreSlim(0);
        using var shellRelease = new SemaphoreSlim(0);
        var deploy = new LambdaTool("deploy", (_, _) => ValueTask.FromResult(ToolResult.Text("deployed")), risk: ToolRisk.External);
        var models = new ScriptedModels();
        models.Script(
            new ScriptedTurn { Text = ["Let me think."], DelayMs = 400 },
            Turns.Tool("shell", new { command = "npm test\necho done" }),
            Turns.Tool("deploy", new { target = "prod" }),
            Turns.Text("All done."));
        await using var app = SandboxTestApp.Create(models);
        app.ExtraServices += services => services.AddSingleton<IToolProvider>(new LambdaToolProvider(deploy));
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with
        {
            Approval = new ApprovalPolicy { Mode = ApprovalMode.Ask, Allow = ["shell"] },
        }, approvals: true);
        await using (var db = app.CreateDbContext())
        {
            var sandboxId = (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct)).SandboxId!.Value;
            app.Provider().Session(sandboxId).OnExec(request =>
            {
                if (!request.Command.Contains("npm test", StringComparison.Ordinal))
                {
                    return null;
                }
                shellStarted.Release();
                shellRelease.Wait(TimeSpan.FromSeconds(20));
                return new Otomo.Sandbox.Contracts.ExecResult(0, "ok", "", 5, false, false);
            });
        }
        var idle = (await StatusAsync(client)).Agents.Single(a => a.Id == agentId);
        (idle.Status, idle.CurrentActivity).ShouldBe((AgentStatus.Idle, null));

        // First run: a slow text answer.
        var thread = await CreateThreadAsync(client, agentId);
        var first = (await SubmitAsync(client, thread.Id, "think")).RunId;
        await WaitForActivityAsync(client, agentId, AgentActivity.Thinking);
        await WaitForRunAsync(client, first, RunStatus.Completed);
        await WaitForActivityAsync(client, agentId, null);

        // Second run: a shell command, then a tool that needs approval.
        var second = (await SubmitAsync(client, thread.Id, "test and deploy")).RunId;
        (await shellStarted.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
        var running = await WaitForActivityAsync(client, agentId, "Running shell: npm test");
        running.Status.ShouldBe(AgentStatus.Running);
        (await StatusAsync(client)).RunningRuns.Select(r => r.Id).ShouldContain(second);
        shellRelease.Release();

        var waiting = await WaitForActivityAsync(client, agentId, AgentActivity.WaitingForApproval);
        waiting.Status.ShouldBe(AgentStatus.WaitingForInput);
        waiting.PendingInputCount.ShouldBe(1);
        (await StatusAsync(client)).PendingInputCount.ShouldBe(1);

        await using (var db = app.CreateDbContext())
        {
            var request = await db.InputRequests.AsNoTracking().SingleAsync(r => r.Status == InputRequestStatus.Pending, Ct);
            var answer = await client.PostAsJsonAsync($"/api/input-requests/{request.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
        }
        await WaitForRunAsync(client, second, RunStatus.Completed);
        var done = await WaitForActivityAsync(client, agentId, null);
        (done.Status, done.ActiveRunCount, done.PendingInputCount).ShouldBe((AgentStatus.Idle, 0, 0));
        var after = await StatusAsync(client);
        (after.RunningRuns.Count, after.PendingInputCount).ShouldBe((0, 0));
    }

    [Fact]
    public async Task Status_lists_agents_running_runs_pending_inputs_next_job_runs_and_the_engine()
    {
        var release = new TaskCompletionSource();
        var slow = new LambdaTool("slow", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return ToolResult.Text("ok");
        });
        var models = new ScriptedModels();
        models.Script(Turns.Tool("slow"), Turns.Text("done"));
        await using var app = Create(models, [slow]);
        var (client, agentId) = await SetUpAsync(app);
        var other = await CreateAgentAsync(client, name: "Other");
        var archived = await CreateAgentAsync(client, name: "Old");
        (await client.PostAsync($"/api/agents/{archived}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, name: "Nightly");
        var jobId = job.Id;
        await JobEndpointTests.AddTriggerAsync(client, jobId, new { kind = "Cron", cronExpression = "0 3 * * *" });

        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        await WaitForActivityAsync(client, agentId, "Running slow");

        var status = await StatusAsync(client);
        status.Agents.Select(a => a.Id).ShouldBe([agentId, other]);
        status.RunningRuns.Single().Id.ShouldBe(runId);
        status.PendingInputCount.ShouldBe(0);
        var next = status.Jobs.NextRuns.ShouldHaveSingleItem();
        (next.JobId, next.JobName, next.AgentId).ShouldBe((jobId, "Nightly", agentId));
        next.NextFireAt.ShouldBeGreaterThan(app.Clock.GetUtcNow());
        // The test server runs without a sandbox provider.
        (status.SandboxEngine.Provider, status.SandboxEngine.Status).ShouldBe(("None", "disabled"));

        release.SetResult();
        await WaitForRunAsync(client, runId, RunStatus.Completed);
    }

    [Fact]
    public async Task Status_needs_a_signed_in_user()
    {
        await using var app = Create(new ScriptedModels());
        await app.AuthenticatedClientAsync();
        using var anonymous = app.CreateWebClient();
        (await anonymous.GetAsync("/api/workspace/status", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void Activity_text_names_the_tool_and_what_it_works_on()
    {
        AgentActivity.Describe("shell", JsonElement.Parse("""{ "command": "  npm test\nnpm run lint" }""")).ShouldBe("Running shell: npm test");
        AgentActivity.Describe("read_file", JsonElement.Parse("""{ "path": "src/app.ts" }""")).ShouldBe("Running read_file: src/app.ts");
        AgentActivity.Describe("update_plan", JsonElement.Parse("""{ "items": [] }""")).ShouldBe("Running update_plan");
        AgentActivity.Describe("shell", JsonElement.Parse($$"""{ "command": "{{new string('x', 300)}}" }""")).Length.ShouldBe(AgentActivity.MaxLength);
    }
}
