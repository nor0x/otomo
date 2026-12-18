using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.Tools;
using Otomo.Server.Agents;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 15 HL-04 on the server: approvals project onto runs, tool calls and the agent state, and survive restarts.</summary>
public sealed class ApprovalServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LambdaTool Deploy(Action onRun) => new("deploy", (_, _) =>
    {
        onRun();
        return ValueTask.FromResult(ToolResult.Text("deployed"));
    }, risk: ToolRisk.External);

    private static async Task<Otomo.Core.Entities.InputRequest> PendingRequestAsync(OtomoAppFactory app)
    {
        Otomo.Core.Entities.InputRequest? request = null;
        await WaitUntilAsync(async () =>
        {
            await using var db = app.CreateDbContext();
            request = await db.InputRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Status == InputRequestStatus.Pending, Ct);
            return request is not null;
        }, "a pending input request");
        return request!;
    }

    private static async Task AnswerAsync(OtomoAppFactory app, Guid requestId, object response)
    {
        using var scope = app.Services.CreateScope();
        await using var db = app.CreateDbContext();
        var owner = await db.Users.IgnoreQueryFilters().Select(u => u.Id).FirstAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IInputRequestService>()
            .AnswerAsync(requestId, JsonSerializer.SerializeToElement(response, OtomoJson.Options), owner, Ct);
    }

    [Fact]
    public async Task Approve_always_creates_a_new_agent_version_with_the_rule()
    {
        var runs = 0;
        var models = new ScriptedModels();
        models.Script(Turns.Tool("deploy"), Turns.Text("done"));
        await using var app = Create(models, [Deploy(() => Interlocked.Increment(ref runs))]);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "deploy it")).RunId;

        var request = await PendingRequestAsync(app);
        var waiting = await WaitForRunAsync(client, runId, RunStatus.WaitingForInput);
        waiting.ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.AwaitingApproval);
        await using (var db = app.CreateDbContext())
        {
            var state = await db.AgentRuntimeStates.IgnoreQueryFilters().SingleAsync(s => s.AgentId == agentId, Ct);
            state.PendingInputCount.ShouldBe(1);
            state.Status.ShouldBe(AgentStatus.WaitingForInput);
            (await db.ToolCalls.AsNoTracking().SingleAsync(Ct)).ApprovalRequestId.ShouldBe(request.Id);
        }

        await AnswerAsync(app, request.Id, new { decision = "approve", remember = "always" });

        (await WaitForRunAsync(client, runId, RunStatus.Completed)).ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Succeeded);
        runs.ShouldBe(1);
        await using (var db = app.CreateDbContext())
        {
            var versions = await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == agentId).OrderBy(v => v.Number).ToListAsync(Ct);
            versions.Count.ShouldBe(2);
            versions[1].ChangeNote.ShouldBe(ApprovalRuleStore.ChangeNote);
            versions[1].Config.Approval.Allow.ShouldBe(["deploy"]);
            (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct)).CurrentVersionId.ShouldBe(versions[1].Id);
            var state = await db.AgentRuntimeStates.IgnoreQueryFilters().SingleAsync(s => s.AgentId == agentId, Ct);
            state.PendingInputCount.ShouldBe(0);
            state.Status.ShouldBe(AgentStatus.Idle);
            var row = await db.InputRequests.AsNoTracking().SingleAsync(Ct);
            row.Status.ShouldBe(InputRequestStatus.Answered);
            row.AnsweredAt.ShouldNotBeNull();
        }

        // The next run uses the new version, so the same call no longer asks.
        models.Script(Turns.Tool("deploy"), Turns.Text("done again"));
        var second = (await SubmitAsync(client, thread.Id, "once more")).RunId;
        await WaitForRunAsync(client, second, RunStatus.Completed);
        runs.ShouldBe(2);
    }

    [Fact]
    public async Task An_approval_survives_a_server_restart_and_the_tool_runs_once()
    {
        var dataDir = Directory.CreateTempSubdirectory("otomo-approval-").FullName;
        try
        {
            var runs = 0;
            var tool = Deploy(() => Interlocked.Increment(ref runs));
            var models = new ScriptedModels();
            models.Script(Turns.Tool("deploy"), Turns.Text("done"));
            var settings = new Dictionary<string, string?> { ["Otomo:DataDir"] = dataDir };

            Guid runId, requestId;
            await using (var first = Create(models, [tool], settings))
            {
                var (client, agentId) = await SetUpAsync(first, approvals: true);
                var thread = await CreateThreadAsync(client, agentId);
                runId = (await SubmitAsync(client, thread.Id, "deploy it")).RunId;
                requestId = (await PendingRequestAsync(first)).Id;
                await first.Services.GetRequiredService<DurableHarness>().StopAsync(Ct);
            }

            await using var second = Create(models, [tool], settings);
            using var client2 = second.CreateWebClient();
            (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
                .EnsureSuccessStatusCode();
            await AnswerAsync(second, requestId, new { decision = "approve" });

            (await WaitForRunAsync(client2, runId, RunStatus.Completed)).ToolCalls!.Single().Status.ShouldBe(ToolCallStatus.Succeeded);
            runs.ShouldBe(1);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(dataDir, recursive: true);
            }
            catch (IOException)
            {
                // Harmless leftover in the temp folder.
            }
        }
    }
}
