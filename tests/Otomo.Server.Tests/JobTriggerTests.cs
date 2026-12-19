using System.Diagnostics;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Runtime.Tools;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>
/// JB-03: <c>TriggerAsync</c> through <c>POST /api/jobs/{id}/run</c> — one job run per occurrence, the Skip, Queue and Allow
/// policies, disabled jobs, cancelling, and workspace scoping.
/// </summary>
public sealed class JobTriggerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Scripted models for job runs: a prompt with <c>HOLD</c> calls the <c>hold</c> tool, which waits for the gate; after a
    /// tool result (and for everything else, e.g. titles) the model answers with text.
    /// </summary>
    internal sealed class HoldingModels
    {
        public ScriptedModels Models { get; } = new();
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Holding;

        public HoldingModels()
        {
            Models.For(RuntimeTestApp.ModelId).Responder = (messages, _) =>
                messages[^1].Role == ChatRole.Tool ? Turns.Text("Done.")
                : messages.Any(m => m.Role == ChatRole.User && m.Text.Contains("HOLD", StringComparison.Ordinal)) ? Turns.Tool("hold")
                : Turns.Text("Done.");
        }

        public IAgentTool Tool => new LambdaTool("hold", async (_, ct) =>
        {
            Interlocked.Increment(ref Holding);
            await Gate.Task.WaitAsync(ct);
            return ToolResult.Text("released");
        }, ToolRisk.ReadOnly);
    }

    internal static async Task<JobRunStartedDto> RunAsync(HttpClient client, Guid jobId, string? requestId = null, object? variables = null)
    {
        var response = await client.PostAsJsonAsync($"/api/jobs/{jobId}/run",
            new { requestId = requestId ?? Guid.NewGuid().ToString("N"), variables }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JobRunStartedDto>(OtomoJson.Options, Ct))!;
    }

    internal static async Task<JobRunDto> GetRunAsync(HttpClient client, Guid jobId, Guid jobRunId) =>
        await JobEndpointTests.OkAsync<JobRunDto>(await client.GetAsync($"/api/jobs/{jobId}/runs/{jobRunId}", Ct));

    internal static async Task<JobRunDto> WaitForJobRunAsync(HttpClient client, Guid jobId, Guid jobRunId, Func<JobRunDto, bool> condition, string what)
    {
        JobRunDto? last = null;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            last = await GetRunAsync(client, jobId, jobRunId);
            if (condition(last))
            {
                return last;
            }
            // Generous for slow CI runners (Windows); a run that is done returns at once.
            if (watch.Elapsed > TimeSpan.FromSeconds(60))
            {
                throw new TimeoutException($"Job run {jobRunId} did not become {what}; last: {last.Status} {last.ErrorMessage}");
            }
            await Task.Delay(20, Ct);
        }
    }

    internal static Task<JobRunDto> WaitForStatusAsync(HttpClient client, Guid jobId, Guid jobRunId, JobRunStatus status) =>
        WaitForJobRunAsync(client, jobId, jobRunId, r => r.Status == status, status.ToString());

    private static async Task<(OtomoAppFactory App, HttpClient Client, Guid AgentId, HoldingModels Models)> StartAsync()
    {
        var models = new HoldingModels();
        var app = RuntimeTestApp.Create(models.Models, [models.Tool]);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        return (app, client, agentId, models);
    }

    private static async Task<Guid> HoldingJobAsync(HttpClient client, Guid agentId, JobConcurrencyPolicy policy)
    {
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId,
            new { agentId, name = "Holder", promptTemplate = "HOLD and report.", concurrencyPolicy = policy });
        return job.Id;
    }

    [Fact]
    public async Task A_manual_run_with_the_same_request_id_returns_the_same_job_run()
    {
        var (app, client, agentId, models) = await StartAsync();
        await using var _ = app;
        models.Gate.SetResult();
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId);

        var first = await RunAsync(client, job.Id, "req-1", new { topic = "rust" });
        var again = await RunAsync(client, job.Id, "req-1", new { topic = "go" });
        again.JobRunId.ShouldBe(first.JobRunId);
        await WaitForStatusAsync(client, job.Id, first.JobRunId, JobRunStatus.Succeeded);
        (await RunAsync(client, job.Id, "req-1")).JobRunId.ShouldBe(first.JobRunId);
        app.Clock.Advance(TimeSpan.FromSeconds(1));

        var parallel = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RunAsync(client, job.Id, "req-2")));
        parallel.Select(p => p.JobRunId).Distinct().Count().ShouldBe(1);
        parallel[0].JobRunId.ShouldNotBe(first.JobRunId);
        await WaitForStatusAsync(client, job.Id, parallel[0].JobRunId, JobRunStatus.Succeeded);

        await using var db = app.CreateDbContext();
        var runs = await db.JobRuns.Where(r => r.JobId == job.Id).ToListAsync(Ct);
        runs.Select(r => r.OccurrenceKey).Order(StringComparer.Ordinal).ShouldBe(["manual:req-1", "manual:req-2"]);
        (await db.Runs.CountAsync(r => r.JobRunId == first.JobRunId, Ct)).ShouldBe(1);
        var history = await JobEndpointTests.OkAsync<CursorPage<JobRunDto>>(await client.GetAsync($"/api/jobs/{job.Id}/runs", Ct));
        history.Items.Select(r => r.Id).ShouldBe([parallel[0].JobRunId, first.JobRunId]);
        history.Items.ShouldAllBe(r => r.TriggerKind == JobTriggerKind.Manual && r.CostMicroUsd > 0 && r.DurationMs >= 0);
    }

    [Fact]
    public async Task Skip_skips_an_occurrence_while_a_run_of_the_job_is_active()
    {
        var (app, client, agentId, models) = await StartAsync();
        await using var _ = app;
        var jobId = await HoldingJobAsync(client, agentId, JobConcurrencyPolicy.Skip);

        var first = await RunAsync(client, jobId);
        await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Running);
        var second = await RunAsync(client, jobId);

        second.Status.ShouldBe(JobRunStatus.Skipped);
        var skipped = await GetRunAsync(client, jobId, second.JobRunId);
        skipped.ErrorMessage.ShouldBe("Another run of this job was still active.");
        skipped.ThreadId.ShouldBeNull();
        skipped.CompletedAt.ShouldNotBeNull();

        models.Gate.SetResult();
        await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Succeeded);
        var third = await RunAsync(client, jobId);
        third.Status.ShouldBe(JobRunStatus.Queued);
        await WaitForStatusAsync(client, jobId, third.JobRunId, JobRunStatus.Succeeded);
    }

    [Fact]
    public async Task Queue_starts_the_next_job_run_when_the_active_one_ends()
    {
        var (app, client, agentId, models) = await StartAsync();
        await using var _ = app;
        var jobId = await HoldingJobAsync(client, agentId, JobConcurrencyPolicy.Queue);

        var first = await RunAsync(client, jobId);
        await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Running);
        var second = await RunAsync(client, jobId);
        var third = await RunAsync(client, jobId);

        second.Status.ShouldBe(JobRunStatus.Queued);
        var harness = app.Services.GetRequiredService<Otomo.Durable.DurableHarness>();
        (await harness.GetTaskAsync(second.JobRunId, Ct)).ShouldBeNull();
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref models.Holding) == 1), "the first run to hold");
        (await GetRunAsync(client, jobId, second.JobRunId)).Status.ShouldBe(JobRunStatus.Queued);

        models.Gate.SetResult();
        var done = new[]
        {
            await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Succeeded),
            await WaitForStatusAsync(client, jobId, second.JobRunId, JobRunStatus.Succeeded),
            await WaitForStatusAsync(client, jobId, third.JobRunId, JobRunStatus.Succeeded),
        };
        // One after another, in order.
        done[1].StartedAt!.Value.ShouldBeGreaterThanOrEqualTo(done[0].CompletedAt!.Value);
        done[2].StartedAt!.Value.ShouldBeGreaterThanOrEqualTo(done[1].CompletedAt!.Value);
        done.Select(d => d.ThreadId).Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public async Task Allow_runs_occurrences_side_by_side()
    {
        var (app, client, agentId, models) = await StartAsync();
        await using var _ = app;
        var jobId = await HoldingJobAsync(client, agentId, JobConcurrencyPolicy.Allow);

        var first = await RunAsync(client, jobId);
        var second = await RunAsync(client, jobId);

        await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Running);
        await WaitForStatusAsync(client, jobId, second.JobRunId, JobRunStatus.Running);
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref models.Holding) == 2), "both runs to hold");
        models.Gate.SetResult();
        await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Succeeded);
        await WaitForStatusAsync(client, jobId, second.JobRunId, JobRunStatus.Succeeded);
    }

    [Fact]
    public async Task Disabled_jobs_and_agents_record_skipped_runs()
    {
        var (app, client, agentId, models) = await StartAsync();
        await using var _ = app;
        models.Gate.SetResult();
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId);

        (await client.PutAsJsonAsync($"/api/jobs/{job.Id}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();
        var disabled = await RunAsync(client, job.Id);
        (await client.PutAsJsonAsync($"/api/jobs/{job.Id}/enabled", new { enabled = true }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/agents/{agentId}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();
        var agentOff = await RunAsync(client, job.Id);

        disabled.Status.ShouldBe(JobRunStatus.Skipped);
        (await GetRunAsync(client, job.Id, disabled.JobRunId)).ErrorMessage.ShouldBe("The job is disabled.");
        agentOff.Status.ShouldBe(JobRunStatus.Skipped);
        (await GetRunAsync(client, job.Id, agentOff.JobRunId)).ErrorMessage.ShouldBe("The job's agent is disabled or archived.");
        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Cancelling_a_running_job_run_cancels_its_run_and_starts_the_queued_one()
    {
        var (app, client, agentId, models) = await StartAsync();
        await using var _ = app;
        var jobId = await HoldingJobAsync(client, agentId, JobConcurrencyPolicy.Queue);
        var first = await RunAsync(client, jobId);
        var running = await WaitForJobRunAsync(client, jobId, first.JobRunId, r => r.RunId is not null && r.Status == JobRunStatus.Running, "running");
        var second = await RunAsync(client, jobId);
        var third = await RunAsync(client, jobId);
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref models.Holding) == 1), "the first run to hold");

        // A waiting one first: it has no task, it just ends.
        var cancelThird = await client.PostAsync($"/api/jobs/{jobId}/runs/{third.JobRunId}/cancel", null, Ct);
        cancelThird.StatusCode.ShouldBe(HttpStatusCode.Accepted, await cancelThird.Content.ReadAsStringAsync(Ct));
        (await GetRunAsync(client, jobId, third.JobRunId)).Status.ShouldBe(JobRunStatus.Cancelled);

        (await client.PostAsync($"/api/jobs/{jobId}/runs/{first.JobRunId}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForStatusAsync(client, jobId, first.JobRunId, JobRunStatus.Cancelled);
        (await RuntimeTestApp.WaitForRunAsync(client, running.RunId!.Value)).Status.ShouldBe(RunStatus.Cancelled);

        models.Gate.SetResult();
        await WaitForStatusAsync(client, jobId, second.JobRunId, JobRunStatus.Succeeded);
        (await GetRunAsync(client, jobId, third.JobRunId)).Status.ShouldBe(JobRunStatus.Cancelled);
        await (await client.PostAsync($"/api/jobs/{jobId}/runs/{first.JobRunId}/cancel", null, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "job_run_ended");

        await using var db = app.CreateDbContext();
        (await db.Notifications.CountAsync(n => n.Kind == NotificationKind.JobFailed, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task One_workspace_cannot_run_or_see_the_runs_of_another_workspaces_job()
    {
        var (app, client, agentId, _) = await StartAsync();
        await using var _ = app;
        var (jobId, triggerId) = await JobEndpointTests.OtherWorkspaceJobAsync(app);
        Guid jobRunId;
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(await JobEndpointTests.OtherWorkspaceIdAsync(app))))
        {
            var run = new JobRun { JobId = jobId, TriggerId = triggerId, TriggerKind = JobTriggerKind.Webhook, OccurrenceKey = "d1", Status = JobRunStatus.Queued };
            db.JobRuns.Add(run);
            await db.SaveChangesAsync(Ct);
            jobRunId = run.Id;
        }

        await (await client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new { requestId = "x" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.GetAsync($"/api/jobs/{jobId}/runs", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.GetAsync($"/api/jobs/{jobId}/runs/{jobRunId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.PostAsync($"/api/jobs/{jobId}/runs/{jobRunId}/cancel", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");

        // Not through a job of this workspace either.
        var (mine, _) = await JobEndpointTests.CreateJobAsync(client, agentId);
        await (await client.PostAsync($"/api/jobs/{mine.Id}/runs/{jobRunId}/cancel", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_run_not_found");
        await (await client.GetAsync($"/api/jobs/{mine.Id}/runs/{jobRunId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_run_not_found");

        await using var other = app.CreateDbContext(new FixedWorkspaceContext(await JobEndpointTests.OtherWorkspaceIdAsync(app)));
        (await other.JobRuns.CountAsync(Ct)).ShouldBe(1);
        (await other.JobRuns.SingleAsync(Ct)).Status.ShouldBe(JobRunStatus.Queued);
    }
}
