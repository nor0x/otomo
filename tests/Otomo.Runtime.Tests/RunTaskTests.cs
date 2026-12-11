using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-06: the run task's start, generate, tools and finish phases.</summary>
public sealed class RunTaskTests
{
    [Fact]
    public async Task A_text_only_run_streams_one_assistant_message_and_completes()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("Hel", "lo!"));
        await f.StartAsync();

        var submitted = await f.SubmitAsync(thread, "Hi there");
        var run = submitted.TaskId!.Value;
        var task = await f.WaitForEndAsync(run);

        task.Status.ShouldBe(DurableTaskStatus.Completed);
        var entries = await f.EntriesAsync(thread);
        entries.Select(e => e.Type).ShouldBe([EntryTypes.UserMessage, EntryTypes.AssistantMessage]);
        entries.ShouldAllBe(e => e.State == EntryState.Sealed && e.RunId == run);
        var answer = entries[1].Payload<AssistantMessagePayload>();
        answer.Text.ShouldBe("Hello!");
        answer.State.ShouldBe(AssistantMessageState.Complete);
        answer.Model.ShouldBe(RuntimeFixture.Primary);

        f.Projected<RunCreated>().Single().RunId.ShouldBe(run);
        f.Projected<RunStarted>().Single().AgentVersionId.ShouldBe(agent.CurrentVersionId);
        f.Projected<RunStepStarted>().Single().AssistantEntrySeq.ShouldBe(2);
        f.Projected<RunStepCompleted>().Single().InputTokens.ShouldBe(100);
        var finished = f.Projected<RunFinished>().Single();
        finished.Status.ShouldBe(RunStatus.Completed);
        finished.StepCount.ShouldBe(1);
        finished.OutputTokens.ShouldBe(10);
        (await f.DocAsync<ActiveRunDoc>(thread, ThreadDocs.ActiveRun)).ShouldBeNull();

        var events = await f.EventsAsync();
        events.Where(e => e.Type == RuntimeEvents.EntryAppended).Select(e => e.Data["seq"]!.GetValue<long>()).ShouldBe([1L, 2L]);
        events.Where(e => e.Type == RuntimeEvents.EntryUpdated).Single().Data["entry"]!["payload"]!["text"]!.GetValue<string>().ShouldBe("Hello!");
        events.Where(e => e.Type == RuntimeEvents.RunStatus && e.Topic == RuntimeTopics.Thread(thread))
            .Select(e => e.Data["status"]!.GetValue<string>()).ShouldBe(["Queued", "Running", "Completed"]);

        var request = f.Models.For(RuntimeFixture.Primary).Requests.Single();
        request.Streaming.ShouldBeTrue();
        request.Messages[0].Role.ShouldBe(ChatRole.System);
        request.Messages[^1].Text.ShouldBe("Hi there");
    }

    [Fact]
    public async Task Two_tool_calls_run_one_after_another_in_the_models_order()
    {
        var log = new ConcurrentQueue<string>();
        TestTool Recording(string name) => new(name, async (inv, ct) =>
        {
            log.Enqueue($"{name} start");
            await Task.Delay(30, ct);
            log.Enqueue($"{name} end");
            return ToolResult.Text($"{name} done");
        });
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(Recording("first"), Recording("second"))));
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary,
            Turns.Tools(("first", new { }), ("second", new { })),
            Turns.Text("Both done."));
        await f.StartAsync();

        var run = (await f.SubmitAsync(thread, "Do two things")).TaskId!.Value;
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);

        log.ShouldBe(["first start", "first end", "second start", "second end"]);
        var entries = await f.EntriesAsync(thread);
        entries.Select(e => e.Type).ShouldBe([EntryTypes.UserMessage, EntryTypes.AssistantMessage, EntryTypes.ToolResult, EntryTypes.ToolResult, EntryTypes.AssistantMessage]);
        var calls = entries[1].Payload<AssistantMessagePayload>().ToolCalls;
        calls.Select(c => c.Name).ShouldBe(["first", "second"]);
        entries[2].Payload<ToolResultPayload>().ToolCallId.ShouldBe(calls[0].ToolCallId);
        entries[3].Payload<ToolResultPayload>().ToolCallId.ShouldBe(calls[1].ToolCallId);

        var created = f.Projected<ToolCallCreated>().ToList();
        created.Select(c => c.ToolName).ShouldBe(["first", "second"]);
        created.Select(c => c.ProviderCallId).ShouldBe(["call_1", "call_2"]);
        f.Projected<ToolCallChanged>().Where(c => c.Status == ToolCallStatus.Succeeded).Select(c => c.ToolCallId).ShouldBe(created.Select(c => c.ToolCallId));
        f.Projected<ToolCallChanged>().Where(c => c.ResultEntrySeq is not null).Select(c => c.ResultEntrySeq).ShouldBe([3L, 4L]);
        f.Projected<RunFinished>().Single().StepCount.ShouldBe(2);

        // The second model call sees the calls and their results, wrapped as untrusted output.
        var second = f.Models.For(RuntimeFixture.Primary).Requests[1];
        var results = second.Messages.Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
        results.Select(r => r.CallId).ShouldBe(calls.Select(c => c.ToolCallId));
        results[0].Result!.ToString()!.ShouldBe("<tool_output tool=\"first\">\nfirst done\n</tool_output>");
    }

    [Fact]
    public async Task Read_only_safe_calls_start_together()
    {
        var running = 0;
        var maxRunning = 0;
        TestTool Reader(string name) => new(name, async (_, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            await Task.Delay(100, ct);
            Interlocked.Decrement(ref running);
            return ToolResult.Text(name);
        }, ToolRisk.ReadOnly);
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(Reader("a"), Reader("b"))));
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("a", new { }), ("b", new { })), Turns.Text("ok"));
        await f.StartAsync();

        var run = (await f.SubmitAsync(thread, "read")).TaskId!.Value;
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);

        maxRunning.ShouldBe(2);
    }

    [Fact]
    public async Task A_changed_agent_version_adds_a_notice_at_the_next_run()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("one"), Turns.Text("two"));
        await f.StartAsync();
        await f.WaitForEndAsync((await f.SubmitAsync(thread, "first")).TaskId!.Value);

        f.NewVersion(agent, f.Store.Versions[agent.CurrentVersionId].Config with { Instructions = "Be brief." });
        await f.WaitForEndAsync((await f.SubmitAsync(thread, "second")).TaskId!.Value);

        var notice = (await f.EntriesAsync(thread)).OfType(EntryTypes.Notice).Single().Payload<NoticePayload>();
        notice.Code.ShouldBe("agent_config_changed");
        notice.Text.ShouldContain("version 1 → 2");
        f.Models.For(RuntimeFixture.Primary).Requests[1].Messages[0].Text.ShouldContain("Be brief.");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
