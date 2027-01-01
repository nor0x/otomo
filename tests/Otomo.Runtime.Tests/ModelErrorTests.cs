using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Providers;
using Otomo.Providers.Fake;
using Otomo.Runtime.Projections;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-08: fallback models, compaction on context-too-long, and failures that end the run.</summary>
public sealed class ModelErrorTests
{
    private static AgentConfig WithFallback => new() { Model = new ModelSelection { Primary = RuntimeFixture.Primary, Fallbacks = [RuntimeFixture.Fallback] } };

    private static async Task<(Guid Thread, Guid Run)> StartAsync(RuntimeFixture f, AgentConfig? config = null, string text = "hi")
    {
        var agent = f.CreateAgent(config);
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();
        return (thread, (await f.SubmitAsync(thread, text)).TaskId!.Value);
    }

    [Theory]
    [InlineData(ModelCallErrorKind.RateLimited)]
    [InlineData(ModelCallErrorKind.Unavailable)]
    [InlineData(ModelCallErrorKind.QuotaExceeded)]
    public async Task A_rate_limited_or_unavailable_model_falls_back_to_the_next_one(ModelCallErrorKind kind)
    {
        await using var f = new RuntimeFixture();
        f.Models.Script(RuntimeFixture.Primary, Turns.Error(kind));
        f.Models.Script(RuntimeFixture.Fallback, Turns.Text("from the fallback"));
        var (thread, run) = await StartAsync(f, WithFallback);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var entries = await f.EntriesAsync(thread);
        entries.Select(e => e.Type).ShouldBe([EntryTypes.UserMessage, EntryTypes.AssistantMessage, EntryTypes.Notice, EntryTypes.AssistantMessage]);
        entries[1].Payload<AssistantMessagePayload>().State.ShouldBe(AssistantMessageState.Aborted);
        entries[2].Payload<NoticePayload>().Code.ShouldBe("model_fallback");
        var answer = entries[3].Payload<AssistantMessagePayload>();
        answer.Text.ShouldBe("from the fallback");
        answer.Model.ShouldBe(RuntimeFixture.Fallback);
        f.Projected<RunStepStarted>().Select(s => s.Index).ShouldBe([0, 1]);
        f.Projected<RunStepCompleted>().First().FinishReason.ShouldBe("error");
        f.Projected<RunFinished>().Single().Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task When_every_model_is_unavailable_the_run_fails_as_retryable()
    {
        await using var f = new RuntimeFixture();
        f.Models.Script(RuntimeFixture.Primary, Turns.Error(ModelCallErrorKind.Unavailable));
        f.Models.Script(RuntimeFixture.Fallback, Turns.Error(ModelCallErrorKind.RateLimited));
        var (thread, run) = await StartAsync(f, WithFallback);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var error = (await f.EntriesAsync(thread)).OfType(EntryTypes.Error).Single().Payload<ErrorPayload>();
        error.Code.ShouldBe("provider_unavailable");
        error.Retryable.ShouldBeTrue();
        var finished = f.Projected<RunFinished>().Single();
        finished.Status.ShouldBe(RunStatus.Failed);
        finished.ErrorCode.ShouldBe("provider_unavailable");
        f.Projected<NotificationRequested>().Single().Kind.ShouldBe(NotificationKind.RunFailed);
    }

    [Fact]
    public async Task A_used_up_budget_without_fallback_fails_the_run_as_not_retryable()
    {
        await using var f = new RuntimeFixture();
        f.Models.Script(RuntimeFixture.Primary, Turns.Error(ModelCallErrorKind.QuotaExceeded));
        var (thread, run) = await StartAsync(f);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var error = (await f.EntriesAsync(thread)).OfType(EntryTypes.Error).Single().Payload<ErrorPayload>();
        error.Code.ShouldBe("provider_quota_exceeded");
        error.Retryable.ShouldBeFalse();
        f.Projected<RunFinished>().Single().ErrorCode.ShouldBe("provider_quota_exceeded");
    }

    [Fact]
    public async Task An_auth_failure_fails_the_run_without_trying_the_fallback()
    {
        await using var f = new RuntimeFixture();
        f.Models.Script(RuntimeFixture.Primary, Turns.Error(ModelCallErrorKind.AuthFailed));
        var (thread, run) = await StartAsync(f, WithFallback);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.Error).Single().Payload<ErrorPayload>().Code.ShouldBe("provider_auth_failed");
        f.Projected<RunFinished>().Single().ErrorCode.ShouldBe("provider_auth_failed");
        f.Models.For(RuntimeFixture.Fallback).Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Context_too_long_compacts_once_and_retries()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent(new AgentConfig { Model = new ModelSelection { Primary = RuntimeFixture.Primary }, Context = new ContextSettings { KeepRecentTurns = 1 } });
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("first answer"), Turns.Text("second answer"));
        await f.StartAsync();
        foreach (var text in new[] { "first question", "second question" })
        {
            (await f.WaitForEndAsync((await f.SubmitAsync(thread, text)).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        }

        f.Models.Script(RuntimeFixture.Primary,
            Turns.Error(ModelCallErrorKind.ContextTooLong),
            Turns.Text("SUMMARY: two questions answered."),
            Turns.Text("third answer"));
        var run = (await f.SubmitAsync(thread, "third question")).TaskId!.Value;
        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);

        var entries = await f.EntriesAsync(thread);
        var compaction = entries.OfType(EntryTypes.Compaction).Single().Payload<CompactionPayload>();
        compaction.Summary.ShouldBe("SUMMARY: two questions answered.");
        entries.OfType(EntryTypes.AssistantMessage).Last().Payload<AssistantMessagePayload>().Text.ShouldBe("third answer");
        var last = f.Models.For(RuntimeFixture.Primary).Requests[^1];
        last.Messages[1].Text.ShouldStartWith("[Summary of earlier conversation]\nSUMMARY: two questions answered.");
        last.Texts().ShouldNotContain("first question");
        last.Texts().ShouldContain("third question");
        f.Models.Calls.Select(c => c.Context.Purpose).ShouldContain(ModelPurpose.Compaction);
    }

    [Fact]
    public async Task Context_too_long_with_nothing_to_compact_fails_the_run()
    {
        await using var f = new RuntimeFixture();
        f.Models.Script(RuntimeFixture.Primary, Turns.Error(ModelCallErrorKind.ContextTooLong));
        var (thread, run) = await StartAsync(f);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        f.Projected<RunFinished>().Single().ErrorCode.ShouldBe("context_too_long");
        (await f.EntriesAsync(thread)).OfType(EntryTypes.Error).Single().Payload<ErrorPayload>().Message.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_model_error_mid_stream_seals_the_partial_answer_as_aborted()
    {
        await using var f = new RuntimeFixture();
        f.Models.Script(RuntimeFixture.Primary, new ScriptedTurn
        {
            Text = ["partial ", "answer"],
            Error = new ScriptedError(ModelCallErrorKind.InvalidRequest),
            ErrorAfterChunks = 1,
        });
        var (thread, run) = await StartAsync(f);

        (await f.WaitForEndAsync(run)).Status.ShouldBe(DurableTaskStatus.Completed);
        var entries = await f.EntriesAsync(thread);
        entries.ShouldAllBe(e => e.State == EntryState.Sealed);
        var partial = entries.OfType(EntryTypes.AssistantMessage).Single().Payload<AssistantMessagePayload>();
        partial.State.ShouldBe(AssistantMessageState.Aborted);
        partial.Text.ShouldBe("partial ");
        f.Projected<RunFinished>().Single().ErrorCode.ShouldBe("model_error");
    }
}
