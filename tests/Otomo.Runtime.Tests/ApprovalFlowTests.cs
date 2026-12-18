using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>HL-04: the tool task asks the user, sleeps in <c>decide</c> and acts on the answer.</summary>
public sealed class ApprovalFlowTests
{
    private sealed class RecordingRules : IApprovalRuleStore
    {
        public ConcurrentQueue<(Guid AgentId, string[] Patterns)> Added { get; } = new();

        public Task AddAllowPatternsAsync(Guid agentId, IReadOnlyList<string> patterns, CancellationToken ct)
        {
            Added.Enqueue((agentId, [.. patterns]));
            return Task.CompletedTask;
        }
    }

    private sealed record Setup(RuntimeFixture F, Guid AgentId, Guid Thread, RecordingRules Rules, Func<int> Executions);

    private static async Task<Setup> SetUpAsync(ApprovalPolicy? policy = null)
    {
        var executions = 0;
        var tool = new TestTool("deploy", (inv, _) =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.FromResult(ToolResult.Text("deployed " + inv.Arguments.GetProperty("target").GetString()));
        }, risk: ToolRisk.External, source: ToolSource.Builtin, approvalKey: a => a.GetProperty("target").GetString());
        var rules = new RecordingRules();
        var f = new RuntimeFixture(s =>
        {
            s.AddSingleton<IToolProvider>(new TestToolProvider(tool));
            s.AddSingleton<IApprovalRuleStore>(rules);
            // The real gate (the fixture's default runs every call).
            s.AddScoped<IApprovalGate, PolicyApprovalGate>();
        });
        var agent = f.CreateAgent(new AgentConfig { Approval = policy ?? new ApprovalPolicy { Mode = ApprovalMode.Ask } });
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        return new Setup(f, agent.Id, thread, rules, () => Volatile.Read(ref executions));
    }

    private static async Task<(Guid Run, Otomo.Core.Entities.InputRequest Request)> CallAsync(Setup s, string target = "prod")
    {
        s.F.Models.Script(RuntimeFixture.Primary, Turns.Tools(("deploy", new { target })), Turns.Text("ok"));
        var before = s.F.Store.InputRequests.Keys.ToHashSet();
        var run = (await s.F.SubmitAsync(s.Thread, "deploy")).TaskId!.Value;
        Otomo.Core.Entities.InputRequest? request = null;
        await RuntimeFixture.WaitUntilAsync(() =>
        {
            request = s.F.Store.InputRequests.Values.FirstOrDefault(r => !before.Contains(r.Id));
            return request is not null;
        }, "the approval request");
        return (run, request!);
    }

    private static IInputRequestService Service(RuntimeFixture f) => f.Services.CreateScope().ServiceProvider.GetRequiredService<IInputRequestService>();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, OtomoJson.Options);

    private static async Task<ToolResultPayload> LastResultAsync(RuntimeFixture f, Guid thread) =>
        (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Last().Payload<ToolResultPayload>();

    [Fact]
    public async Task An_approved_call_runs_once_with_the_arguments_that_were_shown()
    {
        var s = await SetUpAsync();
        await using var _ = s.F;
        var (run, request) = await CallAsync(s);

        request.Kind.ShouldBe(InputRequestKind.Approval);
        var payload = request.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options)!;
        payload.ToolName.ShouldBe("deploy");
        payload.Arguments.GetProperty("target").GetString().ShouldBe("prod");
        payload.Reason.ShouldBe("Policy: ask before external tools.");
        payload.ApprovalKey.ShouldBe("prod");
        payload.RememberPatterns.ShouldBe(["deploy(prod)"]);
        s.F.Projected<ToolCallChanged>().ShouldContain(c => c.Status == ToolCallStatus.AwaitingApproval);
        (await s.F.EventsAsync()).ShouldContain(e => e.Type == RuntimeEvents.RunStatus && e.Data["status"]!.GetValue<string>() == "WaitingForInput");
        s.Executions().ShouldBe(0);

        await Service(s.F).AnswerAsync(request.Id, Json(new { decision = "approve" }), Guid.CreateVersion7(), RuntimeFixture.Ct);

        (await s.F.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Executions().ShouldBe(1);
        (await LastResultAsync(s.F, s.Thread)).Content.Single().Text.ShouldBe("deployed prod");
        s.Rules.Added.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rejected_call_is_denied_with_the_note()
    {
        var s = await SetUpAsync();
        await using var _ = s.F;
        var (run, request) = await CallAsync(s);

        await Service(s.F).AnswerAsync(request.Id, Json(new { decision = "reject", note = "not on Fridays" }), Guid.CreateVersion7(), RuntimeFixture.Ct);

        (await s.F.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Executions().ShouldBe(0);
        var result = await LastResultAsync(s.F, s.Thread);
        result.Status.ShouldBe(ToolResultStatus.Denied);
        result.Content.Single().Text!.ShouldContain("not on Fridays");
        s.F.Projected<ToolCallChanged>().Last().Status.ShouldBe(ToolCallStatus.Denied);
    }

    [Fact]
    public async Task Approve_for_this_thread_remembers_the_pattern_for_later_calls()
    {
        var s = await SetUpAsync();
        await using var _ = s.F;
        var (run, request) = await CallAsync(s);

        var answer = await Service(s.F).AnswerAsync(request.Id, Json(new { decision = "approve", remember = "thread" }), Guid.CreateVersion7(), RuntimeFixture.Ct);
        answer.RememberedPatterns.ShouldBe(["deploy(prod)"]);
        (await s.F.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await s.F.DocAsync<ThreadApprovalsDoc>(s.Thread, ThreadDocs.Approvals))!.Allow.ShouldBe(["deploy(prod)"]);

        // The same call again in this thread runs without asking.
        s.F.Models.Script(RuntimeFixture.Primary, Turns.Tools(("deploy", new { target = "prod" })), Turns.Text("ok"));
        var second = (await s.F.SubmitAsync(s.Thread, "again")).TaskId!.Value;
        (await s.F.WaitForEndAsync(second)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Executions().ShouldBe(2);
        s.F.Store.InputRequests.Count.ShouldBe(1);
        s.Rules.Added.ShouldBeEmpty();
    }

    [Fact]
    public async Task Always_allow_hands_the_pattern_to_the_rule_store()
    {
        var s = await SetUpAsync();
        await using var _ = s.F;
        var (run, request) = await CallAsync(s);

        await Service(s.F).AnswerAsync(request.Id, Json(new { decision = "approve", remember = "always" }), Guid.CreateVersion7(), RuntimeFixture.Ct);

        (await s.F.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Executions().ShouldBe(1);
        var added = s.Rules.Added.ShouldHaveSingleItem();
        added.AgentId.ShouldBe(s.AgentId);
        added.Patterns.ShouldBe(["deploy(prod)"]);
    }

    [Fact]
    public async Task An_unanswered_approval_expires_and_rejects_the_call()
    {
        var s = await SetUpAsync(new ApprovalPolicy { Mode = ApprovalMode.Ask, TimeoutMinutes = 5 });
        await using var _ = s.F;
        var (run, request) = await CallAsync(s);
        request.ExpiresAt.ShouldBe(s.F.Clock.GetUtcNow().AddMinutes(5));

        s.F.Clock.Advance(TimeSpan.FromMinutes(6));

        (await s.F.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Executions().ShouldBe(0);
        var result = await LastResultAsync(s.F, s.Thread);
        result.Status.ShouldBe(ToolResultStatus.Denied);
        result.Content.Single().Text!.ShouldContain("No answer within 5 minutes");
        s.F.Store.InputRequests[request.Id].Status.ShouldBe(InputRequestStatus.Expired);
        var late = await Should.ThrowAsync<OtomoException>(() => Service(s.F).AnswerAsync(request.Id, Json(new { decision = "approve" }), Guid.CreateVersion7(), RuntimeFixture.Ct));
        late.ErrorCode.ShouldBe("not_pending");
    }

    [Fact]
    public async Task Cancelling_the_run_cancels_its_pending_approval()
    {
        var s = await SetUpAsync();
        await using var _ = s.F;
        var (run, request) = await CallAsync(s);

        await s.F.Harness.CancelTaskAsync(run, "stop", RuntimeFixture.Ct);

        await RuntimeFixture.WaitUntilAsync(() => s.F.Store.InputRequests[request.Id].Status == InputRequestStatus.Cancelled, "the request to be cancelled");
        var late = await Should.ThrowAsync<OtomoException>(() => Service(s.F).AnswerAsync(request.Id, Json(new { decision = "approve" }), Guid.CreateVersion7(), RuntimeFixture.Ct));
        late.ErrorCode.ShouldBe("not_pending");
        s.Executions().ShouldBe(0);
    }

    [Fact]
    public async Task A_blocked_call_is_denied_even_when_the_thread_allows_it()
    {
        var s = await SetUpAsync(new ApprovalPolicy { Mode = ApprovalMode.Never, Block = ["deploy(prod)"] });
        await using var _ = s.F;
        await s.F.Harness.CommitAsync(tx => tx.SetStateDoc(s.Thread, ThreadDocs.Approvals, new ThreadApprovalsDoc(["deploy"]), 0), RuntimeFixture.Ct);
        s.F.Models.Script(RuntimeFixture.Primary, Turns.Tools(("deploy", new { target = "prod" })), Turns.Text("ok"));

        var run = (await s.F.SubmitAsync(s.Thread, "deploy")).TaskId!.Value;

        (await s.F.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Executions().ShouldBe(0);
        (await LastResultAsync(s.F, s.Thread)).Status.ShouldBe(ToolResultStatus.Denied);
    }
}
