using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-03: the thread submission router (the HTTP side is covered by the server tests).</summary>
public sealed class SubmissionRouterTests
{
    private static Task<SubmitResult> SubmitAsync(RuntimeFixture f, Guid thread, string type, string text, SubmissionMode? mode = null) =>
        f.Harness.SubmitAsync(thread, new SubmissionRequest(Guid.NewGuid().ToString("N"), type,
            new ThreadSubmission { Text = text, Mode = mode, RunId = Guid.CreateVersion7() }.ToJson()), RuntimeFixture.Ct);

    [Fact]
    public async Task A_job_prompt_queues_behind_the_active_run_and_notifies_when_done()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = new TestTool("block", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return ToolResult.Text("ok");
        });
        await using var f = new RuntimeFixture(s => s.AddSingleton<IToolProvider>(new TestToolProvider(block)));
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(("block", new { })), Turns.Text("user run done"), Turns.Text("job done"));
        await f.StartAsync();

        var userRun = (await f.SubmitAsync(thread, "work")).TaskId!.Value;
        await RuntimeFixture.WaitUntilAsync(() => f.Projected<ToolCallChanged>().Any(c => c.Status == ToolCallStatus.Running), "the tool");
        var job = await SubmitAsync(f, thread, SubmissionTypes.JobPrompt, "nightly report");
        job.TaskId.ShouldBe(userRun); // attached: queued, not steered
        var queued = (await f.DocAsync<QueueDoc>(thread, ThreadDocs.Queue))!.Items.Single();
        queued.Origin.ShouldBe(RunOrigin.Job);

        release.SetResult();
        (await f.WaitForEndAsync(userRun)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.WaitForEndAsync(queued.RunId)).Status.ShouldBe(DurableTaskStatus.Completed);

        var jobMessage = (await f.EntriesAsync(thread)).OfType(EntryTypes.UserMessage).Single(e => e.RunId == queued.RunId).Payload<UserMessagePayload>();
        jobMessage.SubmittedBy.ShouldBe(SubmissionSource.Job);
        f.Projected<RunCreated>().Single(r => r.RunId == queued.RunId).Origin.ShouldBe(RunOrigin.Job);
        // A non-user run notifies on completion; the quick user run does not.
        f.Projected<NotificationRequested>().Single().Kind.ShouldBe(NotificationKind.RunCompleted);
    }

    [Fact]
    public async Task Unknown_types_disabled_agents_external_harnesses_and_missing_threads_are_rejected()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        await f.StartAsync();

        static string? Code(SubmitResult r) => r.Status == SubmissionStatus.Rejected ? r.Result?["code"]?.GetValue<string>() : null;

        Code(await SubmitAsync(f, thread, "made.up", "x")).ShouldBe("unknown_submission_type");
        Code(await SubmitAsync(f, Guid.CreateVersion7(), SubmissionTypes.UserMessage, "x")).ShouldBe("thread_not_found");

        agent.Enabled = false;
        Code(await SubmitAsync(f, thread, SubmissionTypes.UserMessage, "x")).ShouldBe("agent_disabled");
        agent.Enabled = true;
        agent.ArchivedAt = f.Clock.GetUtcNow();
        Code(await SubmitAsync(f, thread, SubmissionTypes.UserMessage, "x")).ShouldBe("agent_disabled");
        agent.ArchivedAt = null;

        var external = f.CreateAgent(new AgentConfig { Harness = new HarnessConfig { Kind = HarnessKind.ExternalCli } }, "Cli");
        external.HarnessKind = HarnessKind.ExternalCli;
        var cliThread = await f.CreateThreadAsync(external);
        Code(await SubmitAsync(f, cliThread, SubmissionTypes.UserMessage, "x")).ShouldBe("harness_not_supported");

        (await f.EntriesAsync(thread)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_request_id_is_routed_once()
    {
        await using var f = new RuntimeFixture();
        var agent = f.CreateAgent();
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("once"));
        await f.StartAsync();

        var first = await f.SubmitAsync(thread, "hi", requestId: "same");
        var second = await f.SubmitAsync(thread, "hi", requestId: "same");
        second.Duplicate.ShouldBeTrue();
        second.SubmissionId.ShouldBe(first.SubmissionId);
        (await f.WaitForEndAsync(first.TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        (await f.EntriesAsync(thread)).OfType(EntryTypes.UserMessage).Count().ShouldBe(1);
        f.Projected<RunCreated>().Count().ShouldBe(1);
    }
}
