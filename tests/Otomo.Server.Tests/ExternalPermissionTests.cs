using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.ExternalHarness;
using Otomo.Runtime.Inputs;
using Shouldly;

namespace Otomo.Server.Tests;

using static OtomoMcpServerTests;
using static RuntimeTestApp;

/// <summary>EH-08: Claude Code's permission prompts become otomo approvals through <c>permission_prompt</c> on the bridge.</summary>
public sealed class ExternalPermissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ModelContextProtocol.Protocol.CallToolResult> PromptAsync(McpClient agent, string tool, object input, string? useId) =>
        agent.CallToolAsync(ExternalPermissions.ToolName, new Dictionary<string, object?>
        {
            ["tool_name"] = tool,
            ["input"] = input,
            ["tool_use_id"] = useId,
        }, cancellationToken: Ct).AsTask();

    /// <summary>
    /// The answer as Claude Code reads it: exactly one text block and no structured content (Claude Code 2.1.346 rejects
    /// anything else as "an invalid result", and the tool the CLI asked about never runs).
    /// </summary>
    private static JsonElement Json(ModelContextProtocol.Protocol.CallToolResult result)
    {
        (result.IsError ?? false).ShouldBeFalse(Text(result));
        result.Content.ShouldHaveSingleItem().ShouldBeOfType<ModelContextProtocol.Protocol.TextContentBlock>();
        result.StructuredContent.ShouldBeNull();
        return JsonElement.Parse(Text(result));
    }

    private static async Task<int> ApprovalCountAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        return await db.InputRequests.CountAsync(r => r.Kind == InputRequestKind.Approval, Ct);
    }

    [Fact]
    public async Task Permission_prompts_follow_the_policy_and_wait_for_the_users_answer()
    {
        await using var app = SandboxTestApp.Create();
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var config = ExternalCliEndpointTests.ExternalConfig() is var c
            ? c with
            {
                Harness = c.Harness with { ExternalCli = c.Harness.ExternalCli! with { PermissionMode = ExternalPermissionMode.AskOtomo } },
                Approval = new ApprovalPolicy { Block = ["cli.WebFetch"] },
            }
            : null;
        var agentId = await CreateAgentAsync(client, config, "Claude", approvals: true);
        Guid sandboxId;
        await using (var db = app.CreateDbContext())
        {
            var row = await db.Agents.FirstAsync(a => a.Id == agentId, Ct);
            row.ExternalCliTermsAcknowledgedAt = DateTimeOffset.UtcNow;
            sandboxId = row.SandboxId!.Value;
            await db.SaveChangesAsync(Ct);
        }
        await app.Manager().GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        session.OnExec("command -v claude", "2.1.346 (Claude Code)\n");
        session.AddFile("/home/agent/.claude/.credentials.json", "{}", "0600");

        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Clean up")).RunId;
        await WaitUntilAsync(() => Task.FromResult(session.ProcessCalls.Any(p => p.Name == ExternalProcessNames.Run(runId))), "the CLI to start");
        session.ProcessCalls.Single(p => p.Name == ExternalProcessNames.Run(runId)).Command
            .ShouldContain("--permission-prompt-tool mcp__otomo__permission_prompt");

        using var bridge = BridgeClient(app, agentId);

        // Outside a run, otomo answers no prompts.
        await using (var unbound = await ConnectAsync(bridge))
        {
            var refused = Json(await PromptAsync(unbound, "Bash", new { command = "ls" }, "toolu_0"));
            refused.GetProperty("behavior").GetString().ShouldBe("deny");
        }

        await using var agent = await ConnectAsync(bridge, runId);

        // Read-only tools pass in Ask mode; the block list denies without asking.
        Json(await PromptAsync(agent, "Read", new { file_path = "/home/agent/workspace/a.txt" }, "toolu_r")).GetProperty("behavior").GetString().ShouldBe("allow");
        var blocked = Json(await PromptAsync(agent, "WebFetch", new { url = "https://example.com" }, "toolu_w"));
        blocked.GetProperty("behavior").GetString().ShouldBe("deny");
        blocked.GetProperty("message").GetString()!.ShouldContain("approval policy");
        (await ApprovalCountAsync(app)).ShouldBe(0);

        // A write tool asks: the approval shows the CLI's tool and input, and the CLI waits for the answer.
        var call = PromptAsync(agent, "Bash", new { command = "rm -rf build" }, "toolu_1");
        var approval = await WaitForPendingAsync(app, InputRequestKind.Approval);
        var payload = approval.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!;
        (payload.ToolName, payload.ApprovalKey, approval.RunId).ShouldBe(("cli.Bash", "rm -rf build", runId));
        payload.RememberPatterns.ShouldBe(["cli.Bash(rm -rf build)"], "remembering it must not allow other commands");
        call.IsCompleted.ShouldBeFalse();
        (await client.PostAsJsonAsync($"/api/input-requests/{approval.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var allowed = Json(await call);
        allowed.GetProperty("behavior").GetString().ShouldBe("allow");
        allowed.GetProperty("updatedInput").GetProperty("command").GetString().ShouldBe("rm -rf build");

        // The same tool use again gets the same answer, without asking twice.
        Json(await PromptAsync(agent, "Bash", new { command = "rm -rf build" }, "toolu_1")).GetProperty("behavior").GetString().ShouldBe("allow");
        (await ApprovalCountAsync(app)).ShouldBe(1);

        // Rejected, with the user's note for the CLI.
        var write = PromptAsync(agent, "Write", new { file_path = "/etc/hosts", content = "x" }, "toolu_2");
        var second = await WaitForPendingAsync(app, InputRequestKind.Approval);
        await client.PostAsJsonAsync($"/api/input-requests/{second.Id}/answer", new { response = new { decision = "reject", note = "not there" } }, OtomoJson.Options, Ct);
        var denied = Json(await write);
        denied.GetProperty("behavior").GetString().ShouldBe("deny");
        denied.GetProperty("message").GetString()!.ShouldContain("not there");

        // After a restart nobody waits for an open request any more; the CLI's repeated prompt re-links to it.
        var harness = app.Services.GetRequiredService<DurableHarness>();
        var orphan = Guid.CreateVersion7();
        await harness.CommitAsync(tx =>
        {
            InputRequestCommits.Create(tx, new InputRequestDraft(agentId, "Claude", thread.Id, runId, null, InputRequestKind.Approval,
                new ApprovalPayload { ToolName = "cli.Edit", Arguments = JsonElement.Parse("{}"), Reason = "Policy" }, DateTimeOffset.UtcNow.AddMinutes(30), null), DateTimeOffset.UtcNow, orphan);
        }, Ct);
        var storage = app.Services.GetRequiredService<IDurableStorage>();
        var doc = await storage.GetStateDocAsync(runId, ExternalPermissions.Doc, Ct);
        var prompts = doc!.Value.Deserialize<ExternalPermissionsDoc>(OtomoJson.Options)!.Prompts;
        prompts["toolu_3"] = new ExternalPermission(orphan, null, null);
        await harness.CommitAsync(tx => tx.SetStateDoc(runId, ExternalPermissions.Doc, new ExternalPermissionsDoc(prompts), doc.Version), Ct);
        var again = PromptAsync(agent, "Edit", new { file_path = "a.txt" }, "toolu_3");
        await WaitUntilAsync(() => Task.FromResult(app.Services.GetRequiredService<InputWaiters>().IsWaiting(orphan)), "the prompt to re-link");
        (await client.PostAsJsonAsync($"/api/input-requests/{orphan}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        Json(await again).GetProperty("behavior").GetString().ShouldBe("allow");
        (await ApprovalCountAsync(app)).ShouldBe(3);

        // Cancelling the run cancels the prompt that still waits.
        var last = PromptAsync(agent, "Bash", new { command = "make" }, "toolu_4");
        var open = await WaitForPendingAsync(app, InputRequestKind.Approval);
        (await client.PostAsync($"/api/runs/{runId}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForRunAsync(client, runId, RunStatus.Cancelled);
        await using (var db = app.CreateDbContext())
        {
            (await db.InputRequests.SingleAsync(r => r.Id == open.Id, Ct)).Status.ShouldBe(InputRequestStatus.Cancelled);
        }
        _ = last; // the CLI was stopped; its call ends with the connection
    }
}
