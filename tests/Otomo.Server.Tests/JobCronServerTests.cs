using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>JB-04 on the real server: cron triggers start and stop their tasks, and a schedule survives a restart (SQLite).</summary>
public sealed class JobCronServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ScriptedModels AnsweringModels()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = (_, _) => Turns.Text("Done.");
        return models;
    }

    private static async Task<Guid?> TaskOfAsync(OtomoAppFactory app, Guid triggerId)
    {
        await using var db = app.CreateDbContext();
        return (await db.JobTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId, Ct)).DurableTaskId;
    }

    [Fact]
    public async Task Cron_triggers_get_a_task_that_stops_when_the_job_or_trigger_is_disabled()
    {
        await using var app = RuntimeTestApp.Create(AnsweringModels());
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var harness = app.Services.GetRequiredService<DurableHarness>();
        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId);
        var trigger = await JobEndpointTests.AddTriggerAsync(client, job.Id, new { kind = "Cron", cronExpression = "0 8 * * *", timeZone = "UTC" });

        var first = await TaskOfAsync(app, trigger.Id);
        first.ShouldNotBeNull();
        (await harness.GetTaskAsync(first.Value, Ct))!.Kind.ShouldBe("otomo.job.cron");

        // A changed expression gets a new task; the old one is cancelled.
        var changed = await client.PutAsJsonAsync($"/api/jobs/{job.Id}/triggers/{trigger.Id}",
            new { kind = "Cron", cronExpression = "0 9 * * *", timeZone = "UTC" }, OtomoJson.Options, Ct);
        changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(Ct));
        var second = await TaskOfAsync(app, trigger.Id);
        second.ShouldNotBe(first);
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(first.Value, Ct))!.Status.IsTerminal(), "the old task to end");
        (await JobEndpointTests.GetJobAsync(client, job.Id)).NextFireAt!.Value.Hour.ShouldBe(9);

        (await client.PutAsJsonAsync($"/api/jobs/{job.Id}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(second!.Value, Ct))!.Status.IsTerminal(), "the task to end");
        (await TaskOfAsync(app, trigger.Id)).ShouldBeNull();
        var disabled = await JobEndpointTests.GetJobAsync(client, job.Id);
        disabled.NextFireAt.ShouldBeNull();
        disabled.Triggers.Single().NextFireAt.ShouldBeNull();

        (await client.PutAsJsonAsync($"/api/jobs/{job.Id}/enabled", new { enabled = true }, OtomoJson.Options, Ct)).EnsureSuccessStatusCode();
        var third = await TaskOfAsync(app, trigger.Id);
        third.ShouldNotBeNull();
        (await harness.GetTaskAsync(third.Value, Ct))!.Status.IsTerminal().ShouldBeFalse();

        (await client.DeleteAsync($"/api/jobs/{job.Id}/triggers/{trigger.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(third.Value, Ct))!.Status.IsTerminal(), "the task of the deleted trigger to end");
    }

    [Fact]
    public async Task A_cron_schedule_survives_a_restart_and_fires_at_the_right_time()
    {
        var dataDir = Directory.CreateTempSubdirectory("otomo-cron-").FullName;
        try
        {
            var models = AnsweringModels();
            var settings = new Dictionary<string, string?> { ["Otomo:DataDir"] = dataDir };
            Guid jobId, triggerId;
            DateTimeOffset next;
            await using (var first = RuntimeTestApp.Create(models, settings: settings))
            {
                var (client, agentId) = await RuntimeTestApp.SetUpAsync(first);
                var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId,
                    new { agentId, name = "Hourly", promptTemplate = "Check {{trigger.kind}} at {{now}}." });
                var trigger = await JobEndpointTests.AddTriggerAsync(client, job.Id, new { kind = "Cron", cronExpression = "0 * * * *", timeZone = "UTC" });
                (jobId, triggerId, next) = (job.Id, trigger.Id, trigger.NextFireAt!.Value);
                await first.Services.GetRequiredService<DurableHarness>().StopAsync(Ct);
            }

            await using var second = RuntimeTestApp.Create(models, settings: settings);
            using var client2 = second.CreateWebClient();
            (await client2.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword }, Ct))
                .EnsureSuccessStatusCode();
            if (second.Clock.GetUtcNow() < next)
            {
                // Nothing fires before the occurrence.
                var runs = await JobEndpointTests.OkAsync<CursorPage<JobRunDto>>(await client2.GetAsync($"/api/jobs/{jobId}/runs", Ct));
                runs.Items.ShouldBeEmpty();
            }

            second.Clock.SetUtcNow(next);
            JobRunDto? fired = null;
            await RuntimeTestApp.WaitUntilAsync(async () =>
            {
                var page = await JobEndpointTests.OkAsync<CursorPage<JobRunDto>>(await client2.GetAsync($"/api/jobs/{jobId}/runs", Ct));
                fired = page.Items.SingleOrDefault();
                return fired is not null;
            }, "the occurrence to fire");
            fired!.OccurrenceKey.ShouldBe(next.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
            fired.TriggerId.ShouldBe(triggerId);
            fired.TriggerKind.ShouldBe(JobTriggerKind.Cron);
            fired.Missed.ShouldBeFalse();
            var done = await JobTriggerTests.WaitForStatusAsync(client2, jobId, fired.Id, JobRunStatus.Succeeded);
            var entries = await RuntimeTestApp.EntriesAsync(client2, done.ThreadId!.Value);
            entries.Items[0].Payload.GetProperty("text").GetString().ShouldStartWith("Check cron at ");

            var after = (await JobEndpointTests.GetJobAsync(client2, jobId)).Triggers.ShouldHaveSingleItem();
            after.LastFiredAt.ShouldBe(next);
            after.NextFireAt.ShouldBe(next.AddHours(1));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(dataDir, recursive: true);
            }
            catch (IOException)
            {
                // Harmless leftover in the temp folder.
            }
        }
    }
}
