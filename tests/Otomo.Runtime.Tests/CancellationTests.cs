using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-09: cancelling a run and the run limits.</summary>
public sealed class CancellationTests
{
    private sealed class RecordingSink : IEphemeralSink
    {
        public ConcurrentQueue<string> Deltas { get; } = new();

        public ValueTask PublishDeltaAsync(Guid conversationId, long seq, object delta, CancellationToken ct)
        {
            Deltas.Enqueue(JsonSerializer.Serialize(delta, OtomoJson.Options));
            return default;
        }
    }

    /// <summary>Streams one chunk, then waits until the call is cancelled.</summary>
    private sealed class StallingChatClient : IChatClient
    {
        public TaskCompletionSource FirstChunkSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Hello ");
            FirstChunkSent.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "never");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Cancel_during_streaming_seals_the_entry_as_aborted_and_ends_the_run_cancelled()
    {
        var sink = new RecordingSink();
        await using var f = new RuntimeFixture(s => s.AddSingleton<IEphemeralSink>(sink));
        var model = new StallingChatClient();
        f.Models.Overrides[RuntimeFixture.Primary.ModelId] = model;
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "talk")).TaskId!.Value;

        await model.FirstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(15), RuntimeFixture.Ct);
        await RuntimeFixture.WaitUntilAsync(() => sink.Deltas.Any(d => d.Contains("Hello", StringComparison.Ordinal)), "the first chunk's delta");

        (await f.Harness.CancelTaskAsync(run, "stop", RuntimeFixture.Ct)).ShouldBe(CancelResult.Requested);
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Cancelled);

        var entries = await f.EntriesAsync(thread);
        entries.ShouldAllBe(e => e.State == EntryState.Sealed);
        var partial = entries.OfType(EntryTypes.AssistantMessage).Single().Payload<AssistantMessagePayload>();
        partial.State.ShouldBe(AssistantMessageState.Aborted);
        partial.Text.ShouldBe("Hello ");
        f.Projected<RunStepCompleted>().Single().FinishReason.ShouldBe("cancelled");
        var finished = f.Projected<RunFinished>().Single();
        finished.Status.ShouldBe(RunStatus.Cancelled);
        (await f.DocAsync<ActiveRunDoc>(thread, ThreadDocs.ActiveRun)).ShouldBeNull();
        (await f.EventsAsync()).Where(e => e.Type == RuntimeEvents.RunStatus && e.Topic == RuntimeTopics.Thread(thread))
            .Select(e => e.Data["status"]!.GetValue<string>()).Last().ShouldBe("Cancelled");
    }

    [Fact]
    public async Task Cancel_while_tools_run_cancels_them_and_gives_every_call_a_result()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = new TestTool("block", async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return ToolResult.Text("never");
        });
        var later = TestTool.Returning("later", "never runs");
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(block, later)));
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("block", new { }), ("later", new { })));
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "work")).TaskId!.Value;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), RuntimeFixture.Ct);

        await f.Harness.CancelTaskAsync(run, "stop", RuntimeFixture.Ct);
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Cancelled);

        var toolTasks = f.Projected<ToolCallCreated>().ToList();
        toolTasks.Count.ShouldBe(2);
        // The started tool's task is cancelled on its own, possibly a moment after the run.
        (await f.WaitForEndAsync(toolTasks[0].TaskId)).Status.ShouldBe(DurableTaskStatus.Cancelled);
        var results = (await f.EntriesAsync(thread)).OfType(EntryTypes.ToolResult).Select(e => e.Payload<ToolResultPayload>()).ToList();
        results.Select(r => r.ToolCallId).Order().ShouldBe(toolTasks.Select(t => t.ToolCallId.ToString()).Order());
        results.ShouldAllBe(r => r.Status == ToolResultStatus.Cancelled);
        f.Projected<ToolCallChanged>().GroupBy(c => c.ToolCallId).Select(g => g.Last().Status).ShouldAllBe(s => s == ToolCallStatus.Cancelled);
        f.Projected<RunFinished>().Single().Status.ShouldBe(RunStatus.Cancelled);
    }

    [Fact]
    public async Task The_step_limit_ends_the_run_with_an_explanation()
    {
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(TestTool.Returning("again", "ok"))));
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("again", new { })), Turns.Tools(("again", new { })), Turns.Tools(("again", new { })));
        var agent = f.CreateAgent(new AgentConfig { Model = new ModelSelection { Primary = RuntimeFixture.Primary }, Limits = new RunLimits { MaxSteps = 2 } });
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "loop")).TaskId!.Value;

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var finished = f.Projected<RunFinished>().Single();
        finished.Status.ShouldBe(RunStatus.Failed);
        finished.ErrorCode.ShouldBe("step_limit");
        finished.StepCount.ShouldBe(2);
        var error = (await f.EntriesAsync(thread)).OfType(EntryTypes.Error).Single().Payload<ErrorPayload>();
        error.Message.ShouldContain("Max steps");
        f.Models.For(RuntimeFixture.Primary).Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_cost_limit_ends_the_run_before_the_next_step()
    {
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(TestTool.Returning("again", "ok"))));
        f.Models.Infos[RuntimeFixture.Primary.ModelId] = new Otomo.Core.Entities.ModelInfo
        {
            ConnectionId = RuntimeFixture.ConnectionId,
            ModelId = RuntimeFixture.Primary.ModelId,
            SupportsTools = true,
            ContextWindow = 100_000,
            InputPricePerMTokMicroUsd = 10_000_000_000, // $10,000 per million input tokens: one step costs $1
            OutputPricePerMTokMicroUsd = 0,
        };
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("again", new { })), Turns.Text("unreachable"));
        var agent = f.CreateAgent(new AgentConfig { Model = new ModelSelection { Primary = RuntimeFixture.Primary }, Limits = new RunLimits { MaxCostUsd = 0.5m } });
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        var run = (await f.SubmitAsync(thread, "spend")).TaskId!.Value;

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        f.Projected<RunFinished>().Single().ErrorCode.ShouldBe("cost_limit");
        f.Models.For(RuntimeFixture.Primary).Requests.Count.ShouldBe(1);
    }
}
