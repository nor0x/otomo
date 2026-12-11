using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-07: the tool task's gate, argument validation, missing tools, timeouts and sleeping tools.</summary>
public sealed class ToolTaskTests
{
    private const string Schema = """
        { "type": "object", "properties": { "count": { "type": "integer", "minimum": 1 } }, "required": ["count"], "additionalProperties": false }
        """;

    private sealed class FixedGate(ApprovalDecision decision) : IApprovalGate
    {
        public ValueTask<ApprovalDecision> EvaluateAsync(ApprovalRequest request, CancellationToken ct) => ValueTask.FromResult(decision);
    }

    private static async Task<(RuntimeFixture F, Guid Thread, Guid Run)> RunAsync(IAgentTool[] tools, object args, string name, Action<IServiceCollection>? more = null, Action<Otomo.Runtime.RuntimeOptions>? options = null)
    {
        var f = new RuntimeFixture(s =>
        {
            s.AddSingleton<IToolProvider>(new TestToolProvider(tools));
            more?.Invoke(s);
        }, options);
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools((name, args)), Turns.Text("ok"));
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "go")).TaskId!.Value;
        return (f, thread, run);
    }

    private static async Task<ToolResultPayload> ResultAsync(RuntimeFixture f, Guid thread, Guid run)
    {
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        return (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>();
    }

    [Fact]
    public async Task Arguments_that_do_not_match_the_schema_are_rejected_before_execution()
    {
        var executed = false;
        var tool = new TestTool("count", (_, _) => { executed = true; return ValueTask.FromResult(ToolResult.Text("x")); }, schema: Schema);
        var (f, thread, run) = await RunAsync([tool], new { count = 0, extra = true }, "count");
        await using var _ = f;

        var result = await ResultAsync(f, thread, run);
        result.Status.ShouldBe(ToolResultStatus.Error);
        result.Content.Single().Text.ShouldStartWith("Error (invalid_arguments):");
        result.Content.Single().Text!.ShouldContain("/count");
        executed.ShouldBeFalse();
        f.Projected<ToolCallChanged>().Last().Status.ShouldBe(ToolCallStatus.Failed);
        // The model saw the error and could correct itself.
        f.Models.For(RuntimeFixture.Primary).Requests[1].Texts().ShouldContain("invalid_arguments");
    }

    [Fact]
    public async Task A_call_to_an_unknown_tool_gets_tool_not_available()
    {
        var (f, thread, run) = await RunAsync([], new { }, "does_not_exist");
        await using var _ = f;

        var result = await ResultAsync(f, thread, run);
        result.Status.ShouldBe(ToolResultStatus.Error);
        result.Content.Single().Text.ShouldStartWith("Error (tool_not_available):");
    }

    [Fact]
    public async Task A_denied_call_is_not_executed_and_an_ask_is_unavailable_until_input_requests_exist()
    {
        var executed = 0;
        var tool = new TestTool("act", (_, _) => { Interlocked.Increment(ref executed); return ValueTask.FromResult(ToolResult.Text("x")); });

        var (f, thread, run) = await RunAsync([tool], new { }, "act", s => s.AddSingleton<IApprovalGate>(new FixedGate(new ApprovalDecision.Deny("blocked by policy"))));
        await using (f)
        {
            var denied = await ResultAsync(f, thread, run);
            denied.Status.ShouldBe(ToolResultStatus.Denied);
            denied.Content.Single().Text!.ShouldContain("blocked by policy");
            f.Projected<ToolCallChanged>().Last().Status.ShouldBe(ToolCallStatus.Denied);
        }

        var (g, thread2, run2) = await RunAsync([tool], new { }, "act", s => s.AddSingleton<IApprovalGate>(new FixedGate(new ApprovalDecision.Ask("run act"))));
        await using (g)
        {
            (await ResultAsync(g, thread2, run2)).Content.Single().Text.ShouldStartWith("Error (approval_unavailable):");
        }
        executed.ShouldBe(0);
    }

    [Fact]
    public async Task An_exception_becomes_tool_failed_and_a_slow_tool_times_out()
    {
        var failing = new TestTool("explode", (_, _) => throw new InvalidOperationException("kaboom"));
        var (f, thread, run) = await RunAsync([failing], new { }, "explode");
        await using (f)
        {
            var result = await ResultAsync(f, thread, run);
            result.Content.Single().Text.ShouldBe("Error (tool_failed): kaboom");
        }

        var slow = new TestTool("slow", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ToolResult.Text("never");
        });
        var (g, thread2, run2) = await RunAsync([slow], new { }, "slow", options: o => o.DefaultToolTimeoutMinutes = 1);
        await using (g)
        {
            await g.WaitForTaskAsync(run2, _ => g.Projected<ToolCallChanged>().Any(c => c.Status == ToolCallStatus.Running), "the tool to start");
            await RuntimeFixture.WaitUntilAsync(() =>
            {
                g.Clock.Advance(TimeSpan.FromSeconds(30));
                return g.Projected<ToolCallChanged>().Any(c => c.Status == ToolCallStatus.Failed);
            }, "the timeout");
            (await ResultAsync(g, thread2, run2)).Content.Single().Text.ShouldStartWith("Error (tool_timeout):");
        }
    }

    [Fact]
    public async Task The_wait_tool_sleeps_durably_until_its_time()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("wait", new { minutes = 30, reason = "the build runs" })), Turns.Text("Done waiting."));
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "wait for the build")).TaskId!.Value;

        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ToolCallCreated>().Any(), "the tool call");
        var toolTask = f.Projected<ToolCallCreated>().Single().TaskId;
        await f.WaitForTaskAsync(toolTask, t => t.Status == DurableTaskStatus.Sleeping, "the wait tool to sleep");
        f.Clock.Advance(TimeSpan.FromMinutes(29));
        await Task.Delay(100, RuntimeFixture.Ct);
        (await f.Harness.GetTaskAsync(toolTask, RuntimeFixture.Ct))!.Status.ShouldBe(DurableTaskStatus.Sleeping);

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var result = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Single().Payload<ToolResultPayload>();
        result.Content.Single().Text.ShouldBe("Waited 30 minutes.");
    }
}
