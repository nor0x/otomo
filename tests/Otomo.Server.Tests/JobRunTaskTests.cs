using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Providers;
using Otomo.Providers.Fake;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// JB-05: <c>otomo.job.run</c> with scripted models — thread policies, the prompt, the output type override, retries with
/// backoff, the timeout, and the <c>JobFailed</c> notification.
/// </summary>
public sealed class JobRunTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UserText(IReadOnlyList<ChatMessage> messages) =>
        messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";

    private static async Task<UserMessagePayload> FirstMessageAsync(HttpClient client, Guid threadId)
    {
        var entries = await RuntimeTestApp.EntriesAsync(client, threadId);
        var entry = entries.Items.First(e => e.Type == EntryTypes.UserMessage);
        return entry.Payload.Deserialize<UserMessagePayload>(OtomoJson.Options)!;
    }

    [Fact]
    public async Task Each_run_gets_a_new_job_thread_with_the_rendered_prompt()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = (_, _) => Turns.Text("Done.");
        await using var app = RuntimeTestApp.Create(models);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new
        {
            agentId,
            name = "News",
            promptTemplate = "News about {{topic}} ({{trigger.kind}}, last: {{lastRun.status}}) {{missing}}.",
        });

        var first = await JobTriggerTests.RunAsync(client, job.Id, variables: new { topic = "rust" });
        var done = await JobTriggerTests.WaitForStatusAsync(client, job.Id, first.JobRunId, JobRunStatus.Succeeded);
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await JobTriggerTests.RunAsync(client, job.Id, variables: new { topic = "go" });
        var done2 = await JobTriggerTests.WaitForStatusAsync(client, job.Id, second.JobRunId, JobRunStatus.Succeeded);

        done.ThreadId.ShouldNotBeNull();
        done2.ThreadId.ShouldNotBe(done.ThreadId);
        done.Attempt.ShouldBe(1);
        (await FirstMessageAsync(client, done.ThreadId!.Value)).ShouldSatisfyAllConditions(
            m => m.Text.ShouldBe("News about rust (manual, last: ) ."),
            m => m.SubmittedBy.ShouldBe(SubmissionSource.Job));
        (await FirstMessageAsync(client, done2.ThreadId!.Value)).Text.ShouldBe("News about go (manual, last: succeeded) .");

        await using var db = app.CreateDbContext();
        var thread = await db.Threads.AsNoTracking().SingleAsync(t => t.Id == done.ThreadId, Ct);
        thread.Origin.ShouldBe(ThreadOrigin.Job);
        thread.JobId.ShouldBe(job.Id);
        thread.AgentId.ShouldBe(agentId);
        // The date in the workspace's zone (the test server's zone is UTC).
        thread.Title.ShouldBe(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"News · {done.StartedAt!.Value.UtcDateTime:yyyy-MM-dd}"));
        var run = await db.Runs.AsNoTracking().SingleAsync(r => r.Id == done.RunId, Ct);
        run.JobRunId.ShouldBe(first.JobRunId);
        run.Origin.ShouldBe(RunOrigin.Job);
        run.Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task A_fixed_thread_job_runs_in_its_thread_and_queues_behind_the_active_run()
    {
        var holding = new JobTriggerTests.HoldingModels();
        await using var app = RuntimeTestApp.Create(holding.Models, [holding.Tool]);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId, "Daily notes");
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new
        {
            agentId,
            name = "Notes",
            promptTemplate = "Add today's notes.",
            threadPolicy = "FixedThread",
            fixedThreadId = thread.Id,
        });

        // The user's run holds the thread; the job's run waits in the thread's queue.
        var userRun = (await RuntimeTestApp.SubmitAsync(client, thread.Id, "HOLD for me")).RunId;
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref holding.Holding) == 1), "the user's run to hold");
        var started = await JobTriggerTests.RunAsync(client, job.Id);
        var running = await JobTriggerTests.WaitForJobRunAsync(client, job.Id, started.JobRunId, r => r.RunId is not null, "submitted");
        running.ThreadId.ShouldBe(thread.Id);
        (await RuntimeTestApp.WaitForRunAsync(client, running.RunId!.Value, RunStatus.Queued)).Status.ShouldBe(RunStatus.Queued);

        holding.Gate.SetResult();
        await RuntimeTestApp.WaitForRunAsync(client, userRun, RunStatus.Completed);
        var done = await JobTriggerTests.WaitForStatusAsync(client, job.Id, started.JobRunId, JobRunStatus.Succeeded);
        done.ThreadId.ShouldBe(thread.Id);
        await using var db = app.CreateDbContext();
        (await db.Threads.CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task The_job_output_type_replaces_the_agents_for_its_runs()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = (_, _) => Turns.Text("# Brief\n\nAll good.");
        await using var app = RuntimeTestApp.Create(models);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (type, _) = await OutputTypeEndpointTests.CreateAsync(client, new
        {
            name = "Morning brief format",
            kind = "Markdown",
            contract = "Start with a heading.",
            validation = new { delivery = "Message" },
        });
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new { agentId, name = "Brief", promptTemplate = "Brief me.", outputTypeId = type.Id });

        var started = await JobTriggerTests.RunAsync(client, job.Id);
        await JobTriggerTests.WaitForStatusAsync(client, job.Id, started.JobRunId, JobRunStatus.Succeeded);

        var jobRequest = models.For(RuntimeTestApp.ModelId).Requests.First(r => UserText(r.Messages) == "Brief me.");
        jobRequest.Messages[0].Text.ShouldContain("Produce: Morning brief format (markdown)");
        jobRequest.Messages[0].Text.ShouldContain("Start with a heading.");

        // A chat with the agent does not get it.
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        var chat = (await RuntimeTestApp.SubmitAsync(client, thread.Id, "Hello")).RunId;
        await RuntimeTestApp.WaitForRunAsync(client, chat, RunStatus.Completed);
        models.For(RuntimeTestApp.ModelId).Requests.First(r => UserText(r.Messages) == "Hello").Messages[0].Text.ShouldNotContain("Morning brief format");
    }

    [Fact]
    public async Task Failed_runs_are_retried_with_a_growing_backoff_in_the_same_thread()
    {
        var models = new ScriptedModels();
        var calls = 0;
        models.For(RuntimeTestApp.ModelId).Responder = (messages, _) => UserText(messages) != "Try it."
            ? Turns.Text("Title")
            : Interlocked.Increment(ref calls) <= 2
                ? new ScriptedTurn { Error = new ScriptedError(ModelCallErrorKind.AuthFailed) }
                : Turns.Text("Worked.");
        await using var app = RuntimeTestApp.Create(models);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new { agentId, name = "Flaky", promptTemplate = "Try it.", maxAttempts = 3 });

        var started = await JobTriggerTests.RunAsync(client, job.Id);
        var waiting = await JobTriggerTests.WaitForJobRunAsync(client, job.Id, started.JobRunId, r => r.Attempt == 2, "at attempt 2");
        waiting.Status.ShouldBe(JobRunStatus.Running);
        waiting.ErrorMessage.ShouldNotBeNull();
        var firstRun = waiting.RunId!.Value;

        // Attempt 2 starts one minute later, attempt 3 two minutes after that.
        app.Clock.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(200, Ct);
        (await JobTriggerTests.GetRunAsync(client, job.Id, started.JobRunId)).RunId.ShouldBe(firstRun);
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        await JobTriggerTests.WaitForJobRunAsync(client, job.Id, started.JobRunId, r => r.Attempt == 3, "at attempt 3");
        app.Clock.Advance(TimeSpan.FromMinutes(2));
        var done = await JobTriggerTests.WaitForStatusAsync(client, job.Id, started.JobRunId, JobRunStatus.Succeeded);

        done.Attempt.ShouldBe(3);
        await using var db = app.CreateDbContext();
        var runs = await db.Runs.AsNoTracking().Where(r => r.JobRunId == started.JobRunId).ToListAsync(Ct);
        runs.Count.ShouldBe(3);
        runs.Count(r => r.Status == RunStatus.Failed).ShouldBe(2);
        runs.ShouldAllBe(r => r.ThreadId == done.ThreadId);
        (await db.Threads.CountAsync(Ct)).ShouldBe(1);
        (await db.Notifications.CountAsync(n => n.Kind == NotificationKind.JobFailed, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_job_run_fails_after_its_last_attempt_and_notifies()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = (_, _) => new ScriptedTurn { Error = new ScriptedError(ModelCallErrorKind.AuthFailed, "Bad key") };
        await using var app = RuntimeTestApp.Create(models);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new { agentId, name = "Doomed", promptTemplate = "Try.", maxAttempts = 2 });

        var started = await JobTriggerTests.RunAsync(client, job.Id);
        await JobTriggerTests.WaitForJobRunAsync(client, job.Id, started.JobRunId, r => r.Attempt == 2, "at attempt 2");
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        var failed = await JobTriggerTests.WaitForStatusAsync(client, job.Id, started.JobRunId, JobRunStatus.Failed);

        failed.Attempt.ShouldBe(2);
        failed.ErrorMessage.ShouldNotBeNullOrEmpty();
        await using var db = app.CreateDbContext();
        var notification = await db.Notifications.AsNoTracking().SingleAsync(n => n.Kind == NotificationKind.JobFailed, Ct);
        notification.Title.ShouldBe("Helper's job \"Doomed\" failed");
        notification.Route.ShouldBe($"/agents/{agentId}/threads/{failed.ThreadId}");
        var listed = await JobEndpointTests.GetJobAsync(client, job.Id);
        listed.LastRun!.Status.ShouldBe(JobRunStatus.Failed);
    }

    [Fact]
    public async Task A_run_that_takes_too_long_is_cancelled_and_the_job_run_fails()
    {
        var holding = new JobTriggerTests.HoldingModels();
        await using var app = RuntimeTestApp.Create(holding.Models, [holding.Tool]);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new { agentId, name = "Slow", promptTemplate = "HOLD forever.", timeoutMinutes = 5, maxAttempts = 3 });

        var started = await JobTriggerTests.RunAsync(client, job.Id);
        var running = await JobTriggerTests.WaitForJobRunAsync(client, job.Id, started.JobRunId, r => r.RunId is not null, "submitted");
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref holding.Holding) == 1), "the run to hold");
        app.Clock.Advance(TimeSpan.FromMinutes(5));

        var failed = await JobTriggerTests.WaitForStatusAsync(client, job.Id, started.JobRunId, JobRunStatus.Failed);
        failed.ErrorMessage.ShouldBe("The job run timed out after 5 minute(s).");
        failed.Attempt.ShouldBe(1);
        (await RuntimeTestApp.WaitForRunAsync(client, running.RunId!.Value)).Status.ShouldBe(RunStatus.Cancelled);
        await using var db = app.CreateDbContext();
        (await db.Notifications.CountAsync(n => n.Kind == NotificationKind.JobFailed, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task A_queued_run_that_times_out_or_is_cancelled_leaves_the_thread_queue()
    {
        var holding = new JobTriggerTests.HoldingModels();
        await using var app = RuntimeTestApp.Create(holding.Models, [holding.Tool]);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId, "Busy");
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId, new
        {
            agentId,
            name = "Waits",
            promptTemplate = "Later.",
            threadPolicy = "FixedThread",
            fixedThreadId = thread.Id,
            timeoutMinutes = 10,
            concurrencyPolicy = "Allow",
        });
        await RuntimeTestApp.SubmitAsync(client, thread.Id, "HOLD the thread");
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref holding.Holding) == 1), "the user's run to hold");

        // One times out while queued…
        var first = await JobTriggerTests.RunAsync(client, job.Id);
        var queued = await JobTriggerTests.WaitForJobRunAsync(client, job.Id, first.JobRunId, r => r.RunId is not null, "submitted");
        await RuntimeTestApp.WaitForRunAsync(client, queued.RunId!.Value, RunStatus.Queued);
        app.Clock.Advance(TimeSpan.FromMinutes(10));
        (await JobTriggerTests.WaitForStatusAsync(client, job.Id, first.JobRunId, JobRunStatus.Failed)).ErrorMessage.ShouldBe("The job run timed out after 10 minute(s).");
        (await RuntimeTestApp.WaitForRunAsync(client, queued.RunId!.Value)).Status.ShouldBe(RunStatus.Cancelled);

        // …another is cancelled from the thread (the run's own cancel): the job run ends as cancelled.
        var second = await JobTriggerTests.RunAsync(client, job.Id);
        var queued2 = await JobTriggerTests.WaitForJobRunAsync(client, job.Id, second.JobRunId, r => r.RunId is not null, "submitted");
        await RuntimeTestApp.WaitForRunAsync(client, queued2.RunId!.Value, RunStatus.Queued);
        (await client.PostAsJsonAsync($"/api/runs/{queued2.RunId}/cancel", new { }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await JobTriggerTests.WaitForStatusAsync(client, job.Id, second.JobRunId, JobRunStatus.Cancelled);

        holding.Gate.SetResult();
        var harness = app.Services.GetRequiredService<Otomo.Durable.DurableHarness>();
        var queue = await harness.ReadStateDocAsync<Otomo.Runtime.QueueDoc>(thread.Id, Otomo.Runtime.ThreadDocs.Queue, Ct);
        (queue?.Items ?? []).ShouldBeEmpty();
    }
}
