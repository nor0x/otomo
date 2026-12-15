using System.Net;
using Otomo.Core;
using Otomo.Server.Observability;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>EH-09: an external CLI run in the run trace, the usage report and the usage summary (dashboard).</summary>
public sealed partial class RunTraceTests
{
    [Fact]
    public async Task An_external_cli_run_matches_the_golden_trace_and_counts_in_usage()
    {
        await using var app = SandboxTestApp.Create();
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, ExternalCliEndpointTests.ExternalConfig(), "Claude");
        Guid sandboxId;
        await using (var db = app.CreateDbContext())
        {
            var row = await db.Agents.FindAsync([agentId], Ct);
            row!.ExternalCliTermsAcknowledgedAt = app.Clock.GetUtcNow();
            sandboxId = row.SandboxId!.Value;
            await db.SaveChangesAsync(Ct);
        }
        await app.Manager().GetSessionAsync(agentId, Ct);
        var session = app.Provider().Session(sandboxId);
        session.OnExec("command -v claude", "2.1.346 (Claude Code)\n");
        session.AddFile("/home/agent/.claude/.credentials.json", "{}", "0600");

        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "List the files")).RunId;
        await WaitUntilAsync(() => System.Threading.Tasks.Task.FromResult(!session.ProcessCalls.IsEmpty), "the CLI to start");
        var processId = (await session.ListProcessesAsync(Ct)).Single(p => p.Name?.StartsWith("otomo-run-", StringComparison.Ordinal) == true).ProcessId;
        session.AppendProcessOutput(processId, string.Join('\n',
            """{"type":"system","subtype":"init","session_id":"s1","model":"claude-sonnet-4-6","tools":["Bash"]}""",
            """{"type":"assistant","message":{"id":"m1","role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"ls"}}]}}""",
            """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_1","type":"tool_result","content":"notes.md","is_error":false}]}}""",
            """{"type":"assistant","message":{"id":"m2","role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"text","text":"One file: notes.md."}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"num_turns":2,"result":"One file: notes.md.","session_id":"s1","total_cost_usd":0.0123,"usage":{"input_tokens":100,"cache_creation_input_tokens":20,"cache_read_input_tokens":30,"output_tokens":40}}""",
            ""));
        session.CompleteProcess(processId, 0);
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var response = await client.GetAsync($"/api/runs/{runId}/trace", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var trace = (await response.Content.ReadFromJsonAsync<RunTraceDto>(OtomoJson.Options, Ct))!;
        var model = trace.Items.Single(i => i.Kind == TraceItemKind.ModelCall).ModelCall!;
        (model.ConnectionId, model.ModelId, model.InputTokens, model.OutputTokens, model.CachedInputTokens, model.CostMicroUsd)
            .ShouldBe((Guid.Empty, "claude-code:claude-sonnet-4-6", 150, 40, 30, 12_300L));
        trace.Items.Single(i => i.Kind == TraceItemKind.ToolCall).ToolCall!.ToolName.ShouldBe("cli.Bash");
        await CompareGoldenAsync("run-trace-external", Normalize(await response.Content.ReadAsStringAsync(Ct), trace.Run.CreatedAt));

        // The usage report and the dashboard's summary count the CLI's model like any other ([from, to) ends now).
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var usage = await client.GetAsync("/api/usage?groupBy=model", Ct);
        var usageText = await usage.Content.ReadAsStringAsync(Ct);
        usage.StatusCode.ShouldBe(HttpStatusCode.OK, usageText);
        usageText.ShouldContain("claude-code:claude-sonnet-4-6");
        var summary = await client.GetAsync("/api/usage/summary", Ct);
        summary.StatusCode.ShouldBe(HttpStatusCode.OK, await summary.Content.ReadAsStringAsync(Ct));
        (await summary.Content.ReadFromJsonAsync<UsageSummaryDto>(OtomoJson.Options, Ct))!.Today.CostUsd.ShouldBe(0.0123m);
    }
}
