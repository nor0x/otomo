using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>ST-01: workspace name and settings, with the ETag, and the time zone's effect on cron schedules.</summary>
public sealed class WorkspaceSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<(WorkspaceDto Workspace, int Stamp)> GetAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/workspace", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return ((await response.Content.ReadFromJsonAsync<WorkspaceDto>(OtomoJson.Options, Ct))!, OutputTypeEndpointTests.Stamp(response));
    }

    internal static Task<HttpResponseMessage> PutAsync(HttpClient client, object body, int? stamp)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/workspace") { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        if (stamp is { } s)
        {
            request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue($"\"{s}\""));
        }
        return client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Name_and_settings_are_saved_with_the_etag_and_validated()
    {
        await using var app = new OtomoAppFactory();
        var client = await app.AuthenticatedClientAsync();
        var (workspace, stamp) = await GetAsync(client);
        workspace.Name.ShouldBe("My workspace");
        workspace.Settings.RetentionDays.ShouldBe(30);
        workspace.ServerTimeZone.ShouldNotBeNullOrEmpty();

        (await PutAsync(client, new { name = "Lab", settings = workspace.Settings }, null)).StatusCode.ShouldBe((HttpStatusCode)428);
        await (await PutAsync(client, new { name = "Lab", settings = new { timeZone = "Mars/Olympus", retentionDays = 30 } }, stamp))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_time_zone");
        await (await PutAsync(client, new { name = "Lab", settings = new { retentionDays = 0 } }, stamp))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_retention");
        await (await PutAsync(client, new { name = "Lab", settings = new { defaultModel = new { connectionId = Guid.CreateVersion7(), modelId = "x" }, retentionDays = 30 } }, stamp))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_default_model");
        await (await PutAsync(client, new { name = "Lab", settings = new { smallTaskModel = new { connectionId = Guid.CreateVersion7(), modelId = "x" }, retentionDays = 30 } }, stamp))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_small_task_model");
        await (await PutAsync(client, new { name = "Lab", settings = new { defaultSandboxTemplateId = Guid.CreateVersion7(), retentionDays = 30 } }, stamp))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_default_sandbox_template");

        var saved = await PutAsync(client, new { name = " Lab ", settings = new { timeZone = "Europe/Berlin", retentionDays = 14 } }, stamp);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var (after, newStamp) = await GetAsync(client);
        after.Name.ShouldBe("Lab");
        after.Settings.TimeZone.ShouldBe("Europe/Berlin");
        after.Settings.RetentionDays.ShouldBe(14);
        newStamp.ShouldNotBe(stamp);

        // The old ETag no longer matches.
        await (await PutAsync(client, new { name = "Other", settings = after.Settings }, stamp))
            .ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
    }

    [Fact]
    public async Task A_time_zone_change_moves_the_next_fire_time_of_an_existing_cron_trigger()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (_, stamp) = await GetAsync(client);
        (await PutAsync(client, new { name = "My workspace", settings = new { timeZone = "UTC", retentionDays = 30 } }, stamp)).EnsureSuccessStatusCode();

        var (job, _) = await JobEndpointTests.CreateJobAsync(client, agentId);
        // One trigger in the workspace zone, one with its own zone that must not move.
        var workspaceZoned = await JobEndpointTests.AddTriggerAsync(client, job.Id, new { kind = "Cron", cronExpression = "0 8 * * *" });
        var ownZoned = await JobEndpointTests.AddTriggerAsync(client, job.Id, new { kind = "Cron", cronExpression = "0 8 * * *", timeZone = "UTC" });
        workspaceZoned.NextFireAt!.Value.UtcDateTime.Hour.ShouldBe(8);
        var firstTask = await TaskOfAsync(app, workspaceZoned.Id);
        var ownTask = await TaskOfAsync(app, ownZoned.Id);

        var (_, stamp2) = await GetAsync(client);
        (await PutAsync(client, new { name = "My workspace", settings = new { timeZone = "Asia/Tokyo", retentionDays = 30 } }, stamp2)).EnsureSuccessStatusCode();

        var after = await JobEndpointTests.GetJobAsync(client, job.Id);
        var moved = after.Triggers.Single(t => t.Id == workspaceZoned.Id);
        moved.NextFireAt!.Value.UtcDateTime.Hour.ShouldBe(23); // 08:00 in Tokyo is 23:00 UTC
        after.Triggers.Single(t => t.Id == ownZoned.Id).NextFireAt!.Value.UtcDateTime.Hour.ShouldBe(8);

        // The trigger got a new cron task; the old one ends. The trigger with its own zone keeps its task.
        var newTask = await TaskOfAsync(app, workspaceZoned.Id);
        newTask.ShouldNotBe(firstTask);
        var harness = app.Services.GetRequiredService<DurableHarness>();
        await RuntimeTestApp.WaitUntilAsync(async () => (await harness.GetTaskAsync(firstTask!.Value, Ct))!.Status.IsTerminal(), "the old cron task to end");
        (await TaskOfAsync(app, ownZoned.Id)).ShouldBe(ownTask);
    }

    private static async Task<Guid?> TaskOfAsync(OtomoAppFactory app, Guid triggerId)
    {
        await using var db = app.CreateDbContext();
        return (await db.JobTriggers.AsNoTracking().SingleAsync(t => t.Id == triggerId, Ct)).DurableTaskId;
    }
}
