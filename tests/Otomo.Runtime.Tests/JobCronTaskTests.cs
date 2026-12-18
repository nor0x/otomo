using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Runtime.Jobs;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>
/// JB-04: <c>otomo.job.cron</c> on the in-memory harness with a fake clock — next occurrences in the trigger's zone across
/// both daylight saving changes of Europe/Berlin, missed occurrences, and the end of a schedule.
/// </summary>
public sealed class JobCronTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeJobStore : IJobStore
    {
        public ConcurrentDictionary<Guid, Job> Jobs { get; } = new();
        public ConcurrentDictionary<Guid, JobTrigger> Triggers { get; } = new();

        public Task<Job?> GetJobAsync(Guid jobId, CancellationToken ct) => Task.FromResult(Jobs.GetValueOrDefault(jobId));

        public Task<JobTrigger?> GetTriggerAsync(Guid triggerId, CancellationToken ct) => Task.FromResult(Triggers.GetValueOrDefault(triggerId));

        public Task<JobRun?> GetJobRunAsync(Guid jobRunId, CancellationToken ct) => Task.FromResult<JobRun?>(null);

        public Task<JobRun?> FindJobRunAsync(Guid jobId, string occurrenceKey, CancellationToken ct) => Task.FromResult<JobRun?>(null);

        public Task<JobRun?> GetPreviousRunAsync(Guid jobId, Guid jobRunId, CancellationToken ct) => Task.FromResult<JobRun?>(null);

        public Task<Run?> GetRunAsync(Guid runId, CancellationToken ct) => Task.FromResult<Run?>(null);
    }

    /// <summary>Records the occurrences; one job run per key, like the real service.</summary>
    private sealed class RecordingJobService : IJobService
    {
        public ConcurrentQueue<JobOccurrence> Fired { get; } = new();
        private readonly ConcurrentDictionary<string, JobRun> _runs = new(StringComparer.Ordinal);

        public Task<JobRun> TriggerAsync(Guid jobId, JobTriggerKind kind, string occurrenceKey, System.Text.Json.Nodes.JsonObject input, CancellationToken ct) =>
            TriggerAsync(new JobOccurrence(jobId, kind, occurrenceKey, input), ct);

        public Task<JobRun> TriggerAsync(JobOccurrence occurrence, CancellationToken ct) =>
            Task.FromResult(_runs.GetOrAdd(occurrence.OccurrenceKey, key =>
            {
                Fired.Enqueue(occurrence);
                return new JobRun { JobId = occurrence.JobId, OccurrenceKey = key, TriggerKind = occurrence.Kind };
            }));

        public Task<JobRun> CancelAsync(Guid jobId, Guid jobRunId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        public FakeJobStore Jobs { get; } = new();
        public RecordingJobService Service { get; } = new();
        public RuntimeFixture F { get; }
        public Job Job { get; } = new() { Name = "Brief", PromptTemplate = "p" };
        public JobTrigger Trigger { get; }
        public Guid TaskId { get; } = Guid.CreateVersion7();

        public Scenario(string cron, string? zone, DateTimeOffset start, int missedWindowMinutes = 60)
        {
            F = new RuntimeFixture(services =>
            {
                services.AddSingleton<IJobStore>(Jobs);
                services.AddSingleton<IJobService>(Service);
                services.Configure<JobOptions>(o => o.MissedFireWindowMinutes = missedWindowMinutes);
            });
            F.Clock.SetUtcNow(start);
            Job.AgentId = Guid.CreateVersion7();
            Trigger = new JobTrigger { JobId = Job.Id, Kind = JobTriggerKind.Cron, CronExpression = cron, TimeZone = zone, DurableTaskId = TaskId };
            Jobs.Jobs[Job.Id] = Job;
            Jobs.Triggers[Trigger.Id] = Trigger;
        }

        public async Task StartAsync()
        {
            await F.StartAsync();
            var definition = F.Services.GetRequiredService<JobCronTaskDefinition>();
            await F.Harness.StartTaskAsync(definition, JobCronTaskDefinition.NewState(Job.Id, Trigger.Id), new StartTaskOptions(TaskId: TaskId), Ct);
        }

        /// <summary>The instant the task sleeps until, once it sleeps for its next occurrence.</summary>
        public async Task<DateTimeOffset> NextWakeAsync(DateTimeOffset? after = null)
        {
            var task = await F.WaitForTaskAsync(TaskId,
                t => t.Status == DurableTaskStatus.Sleeping && t.Phase == "fire" && t.WakeAt is { } at && (after is null || at > after),
                "to sleep for its next occurrence");
            return task.WakeAt!.Value;
        }

        /// <summary>Moves the clock to the next occurrence (plus <paramref name="late"/>) and waits until it fired.</summary>
        public async Task<(DateTimeOffset Scheduled, JobOccurrence Fired)> FireNextAsync(TimeSpan? late = null)
        {
            var count = Service.Fired.Count;
            var wake = await NextWakeAsync();
            F.Clock.SetUtcNow(wake + (late ?? TimeSpan.Zero));
            await RuntimeFixture.WaitUntilAsync(() => Service.Fired.Count > count, "the occurrence to fire");
            return (wake, Service.Fired.ToArray()[count]);
        }

        public ValueTask DisposeAsync() => F.DisposeAsync();
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public async Task Daily_occurrences_keep_their_local_time_across_the_spring_change()
    {
        // Europe/Berlin moves from UTC+1 to UTC+2 on Sunday 2027-03-28 at 02:00.
        await using var s = new Scenario("0 8 * * *", "Europe/Berlin", Utc(2027, 3, 26, 12));
        await s.StartAsync();

        var fired = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var (_, occurrence) = await s.FireNextAsync();
            fired.Add(occurrence.OccurrenceKey);
            occurrence.Kind.ShouldBe(JobTriggerKind.Cron);
            occurrence.TriggerId.ShouldBe(s.Trigger.Id);
            JobInput.From(occurrence.Input).Missed.ShouldBeFalse();
        }

        fired.ShouldBe(["2027-03-27T07:00:00Z", "2027-03-28T06:00:00Z", "2027-03-29T06:00:00Z", "2027-03-30T06:00:00Z"]);
    }

    [Fact]
    public async Task A_time_skipped_by_the_spring_change_fires_once_at_the_change()
    {
        // 02:30 does not exist on 2027-03-28 in Berlin: Cronos fires at 03:00 CEST (01:00 UTC) instead.
        await using var s = new Scenario("30 2 * * *", "Europe/Berlin", Utc(2027, 3, 26, 12));
        await s.StartAsync();

        var fired = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            fired.Add((await s.FireNextAsync()).Fired.OccurrenceKey);
        }

        fired.ShouldBe(["2027-03-27T01:30:00Z", "2027-03-28T01:00:00Z", "2027-03-29T00:30:00Z"]);
    }

    [Fact]
    public async Task Daily_occurrences_keep_their_local_time_across_the_autumn_change_and_a_repeated_hour_fires_once()
    {
        // Europe/Berlin moves back from UTC+2 to UTC+1 on Sunday 2027-10-31 at 03:00; 02:00–03:00 happens twice.
        await using var s = new Scenario("30 2 * * *", "Europe/Berlin", Utc(2027, 10, 29, 12));
        await s.StartAsync();

        var fired = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            fired.Add((await s.FireNextAsync()).Fired.OccurrenceKey);
        }

        fired.ShouldBe(["2027-10-30T00:30:00Z", "2027-10-31T00:30:00Z", "2027-11-01T01:30:00Z"]);
    }

    [Fact]
    public async Task Hourly_occurrences_fire_every_hour_through_the_autumn_change()
    {
        await using var s = new Scenario("0 * * * *", "Europe/Berlin", Utc(2027, 10, 30, 23, 30));
        await s.StartAsync();

        var fired = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            fired.Add((await s.FireNextAsync()).Fired.OccurrenceKey);
        }

        // 02:00 CEST, 02:00 CET (the repeated hour) and 03:00 CET are all real hours.
        fired.ShouldBe(["2027-10-31T00:00:00Z", "2027-10-31T01:00:00Z", "2027-10-31T02:00:00Z", "2027-10-31T03:00:00Z"]);
    }

    [Fact]
    public async Task Without_its_own_zone_a_trigger_uses_the_workspace_zone()
    {
        await using var s = new Scenario("0 9 * * 1-5", null, Utc(2027, 1, 1, 12));
        s.F.Store.Workspace.Settings = s.F.Store.Workspace.Settings with { TimeZone = "America/New_York" };
        await s.StartAsync();

        // Friday 2027-01-01 at 12:00 UTC is 07:00 in New York: next is 09:00 EST that day, then Monday.
        (await s.FireNextAsync()).Fired.OccurrenceKey.ShouldBe("2027-01-01T14:00:00Z");
        (await s.FireNextAsync()).Fired.OccurrenceKey.ShouldBe("2027-01-04T14:00:00Z");
    }

    [Fact]
    public async Task A_late_wake_within_the_window_fires_normally()
    {
        await using var s = new Scenario("0 8 * * *", "UTC", Utc(2027, 1, 1, 0));
        await s.StartAsync();

        var (scheduled, fired) = await s.FireNextAsync(late: TimeSpan.FromMinutes(59));

        fired.OccurrenceKey.ShouldBe("2027-01-01T08:00:00Z");
        scheduled.ShouldBe(Utc(2027, 1, 1, 8));
        JobInput.From(fired.Input).Missed.ShouldBeFalse();
    }

    [Fact]
    public async Task Missed_occurrences_fire_once_for_the_latest_with_trigger_missed()
    {
        await using var s = new Scenario("0 * * * *", "UTC", Utc(2027, 1, 1, 7, 30));
        await s.StartAsync();

        // The server was down from 07:30 to 11:20: 08:00, 09:00, 10:00 and 11:00 were missed.
        var (scheduled, fired) = await s.FireNextAsync(late: new TimeSpan(3, 20, 0));

        scheduled.ShouldBe(Utc(2027, 1, 1, 8));
        fired.OccurrenceKey.ShouldBe("2027-01-01T11:00:00Z");
        JobInput.From(fired.Input).Missed.ShouldBeTrue();
        // Then it goes on with the next one.
        (await s.NextWakeAsync(after: Utc(2027, 1, 1, 11))).ShouldBe(Utc(2027, 1, 1, 12));
        s.Service.Fired.Count.ShouldBe(1);
        var (_, next) = await s.FireNextAsync();
        next.OccurrenceKey.ShouldBe("2027-01-01T12:00:00Z");
        JobInput.From(next.Input).Missed.ShouldBeFalse();
    }

    [Fact]
    public async Task The_next_fire_time_is_projected_while_waiting_and_after_firing()
    {
        await using var s = new Scenario("0 8 * * *", "UTC", Utc(2027, 1, 1, 0));
        await s.StartAsync();

        await s.FireNextAsync();
        await s.NextWakeAsync(after: Utc(2027, 1, 1, 8));

        s.F.Projected<JobTriggerScheduled>().Select(p => p.NextFireAt).ShouldBe([Utc(2027, 1, 1, 8), Utc(2027, 1, 2, 8)]);
        s.F.Projected<JobTriggerScheduled>().ShouldAllBe(p => p.TriggerId == s.Trigger.Id && p.DurableTaskId == s.TaskId);
        var fired = s.F.Projected<JobTriggerFired>().ShouldHaveSingleItem();
        fired.FiredAt.ShouldBe(Utc(2027, 1, 1, 8));
        fired.NextFireAt.ShouldBe(Utc(2027, 1, 2, 8));
    }

    [Fact]
    public async Task The_schedule_ends_when_the_trigger_is_disabled_or_another_task_takes_over()
    {
        await using var s = new Scenario("0 8 * * *", "UTC", Utc(2027, 1, 1, 0));
        await s.StartAsync();
        var wake = await s.NextWakeAsync();

        s.Trigger.Enabled = false;
        s.F.Clock.SetUtcNow(wake);

        (await s.F.WaitForEndAsync(s.TaskId)).Status.ShouldBe(DurableTaskStatus.Completed);
        s.Service.Fired.ShouldBeEmpty();

        await using var other = new Scenario("0 8 * * *", "UTC", Utc(2027, 1, 1, 0));
        await other.StartAsync();
        var otherWake = await other.NextWakeAsync();
        other.Trigger.DurableTaskId = Guid.CreateVersion7();
        other.F.Clock.SetUtcNow(otherWake);
        (await other.F.WaitForEndAsync(other.TaskId)).Status.ShouldBe(DurableTaskStatus.Completed);
        other.Service.Fired.ShouldBeEmpty();
    }
}
