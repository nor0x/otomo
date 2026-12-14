using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Endpoints;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>JB-01: jobs and triggers over HTTP — CRUD with ETags, validation, archive, cron preview, render preview, scoping.</summary>
public sealed class JobEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<(JobDto Job, int Stamp)> CreateJobAsync(HttpClient client, Guid agentId, object? overrides = null, string name = "Morning brief")
    {
        var body = overrides ?? new { agentId, name, promptTemplate = "Summarize the news of {{date}} for {{topic}}." };
        var response = await client.PostAsJsonAsync("/api/jobs", body, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return ((await response.Content.ReadFromJsonAsync<JobDto>(OtomoJson.Options, Ct))!, OutputTypeEndpointTests.Stamp(response));
    }

    internal static async Task<JobTriggerDto> AddTriggerAsync(HttpClient client, Guid jobId, object body)
    {
        var response = await client.PostAsJsonAsync($"/api/jobs/{jobId}/triggers", body, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JobTriggerDto>(OtomoJson.Options, Ct))!;
    }

    internal static async Task<JobDto> GetJobAsync(HttpClient client, Guid jobId)
    {
        var response = await client.GetAsync($"/api/jobs/{jobId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JobDto>(OtomoJson.Options, Ct))!;
    }

    private static HttpRequestMessage Put(string url, object body, int? stamp)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        if (stamp is { } s)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{s}\""));
        }
        return request;
    }

    [Fact]
    public async Task Jobs_are_created_read_listed_and_updated_with_etags()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var other = await RuntimeTestApp.CreateAgentAsync(client, name: "Other");

        var (job, stamp) = await CreateJobAsync(client, agentId);
        job.Name.ShouldBe("Morning brief");
        job.ThreadPolicy.ShouldBe(JobThreadPolicy.NewThreadPerRun);
        job.ConcurrencyPolicy.ShouldBe(JobConcurrencyPolicy.Skip);
        job.MaxAttempts.ShouldBe(1);
        job.TimeoutMinutes.ShouldBe(60);
        job.Enabled.ShouldBeTrue();
        job.RunVariables.ShouldBe(["topic"]);
        job.UnknownPlaceholders.ShouldBeEmpty();
        job.Triggers.ShouldBeEmpty();
        (await GetJobAsync(client, job.Id)).Id.ShouldBe(job.Id);
        await CreateJobAsync(client, other, name: "Other job");

        var all = await OkAsync<CursorPage<JobDto>>(await client.GetAsync("/api/jobs", Ct));
        all.Items.Select(j => j.Name).ShouldBe(["Morning brief", "Other job"]);
        var mine = await OkAsync<CursorPage<JobDto>>(await client.GetAsync($"/api/jobs?agentId={agentId}", Ct));
        mine.Items.ShouldHaveSingleItem().Id.ShouldBe(job.Id);

        var update = new
        {
            agentId,
            name = "Evening brief",
            description = "Daily",
            promptTemplate = "Hello {{job.name}} {{job.nmae}}",
            concurrencyPolicy = "Queue",
            maxAttempts = 3,
            timeoutMinutes = 15,
        };
        (await client.SendAsync(Put($"/api/jobs/{job.Id}", update, null), Ct)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var updated = await client.SendAsync(Put($"/api/jobs/{job.Id}", update, stamp), Ct);
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(Ct));
        var dto = (await updated.Content.ReadFromJsonAsync<JobDto>(OtomoJson.Options, Ct))!;
        dto.Name.ShouldBe("Evening brief");
        dto.ConcurrencyPolicy.ShouldBe(JobConcurrencyPolicy.Queue);
        dto.MaxAttempts.ShouldBe(3);
        dto.UnknownPlaceholders.ShouldBe(["job.nmae"]);
        await (await client.SendAsync(Put($"/api/jobs/{job.Id}", update, stamp), Ct)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");

        var disabled = await client.PutAsJsonAsync($"/api/jobs/{job.Id}/enabled", new { enabled = false }, OtomoJson.Options, Ct);
        (await disabled.Content.ReadFromJsonAsync<JobDto>(OtomoJson.Options, Ct))!.Enabled.ShouldBeFalse();
        (await OkAsync<CursorPage<JobDto>>(await client.GetAsync("/api/jobs?enabled=false", Ct))).Items.ShouldHaveSingleItem().Id.ShouldBe(job.Id);
    }

    [Fact]
    public async Task Invalid_jobs_are_rejected()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);

        async Task Rejects(object body, string code) =>
            await (await client.PostAsJsonAsync("/api/jobs", body, OtomoJson.Options, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, code);

        await Rejects(new { agentId = Guid.NewGuid(), name = "x", promptTemplate = "p" }, "invalid_agent");
        await Rejects(new { agentId, name = " ", promptTemplate = "p" }, "validation_failed");
        await Rejects(new { agentId, name = "x", promptTemplate = " " }, "validation_failed");
        await Rejects(new { agentId, name = "x", promptTemplate = "p", threadPolicy = "FixedThread" }, "invalid_thread");
        await Rejects(new { agentId, name = "x", promptTemplate = "p", threadPolicy = "FixedThread", fixedThreadId = Guid.NewGuid() }, "invalid_thread");
        await Rejects(new { agentId, name = "x", promptTemplate = "p", outputTypeId = Guid.NewGuid() }, "invalid_output_type");
        await Rejects(new { agentId, name = "x", promptTemplate = "p", maxAttempts = 0 }, "validation_failed");
        await Rejects(new { agentId, name = "x", promptTemplate = "p", timeoutMinutes = 100_000 }, "validation_failed");

        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        var (fixedJob, _) = await CreateJobAsync(client, agentId, new { agentId, name = "fixed", promptTemplate = "p", threadPolicy = "FixedThread", fixedThreadId = thread.Id });
        fixedJob.FixedThreadId.ShouldBe(thread.Id);
    }

    [Fact]
    public async Task Jobs_are_archived_before_they_are_deleted()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await CreateJobAsync(client, agentId);
        await AddTriggerAsync(client, job.Id, new { kind = "Cron", cronExpression = "0 8 * * *", timeZone = "Europe/Berlin" });

        await (await client.DeleteAsync($"/api/jobs/{job.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "job_not_archived");
        (await client.PostAsync($"/api/jobs/{job.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await OkAsync<CursorPage<JobDto>>(await client.GetAsync("/api/jobs", Ct))).Items.ShouldBeEmpty();
        var archived = (await OkAsync<CursorPage<JobDto>>(await client.GetAsync("/api/jobs?archived=true", Ct))).Items.ShouldHaveSingleItem();
        archived.Archived.ShouldBeTrue();
        archived.NextFireAt.ShouldBeNull("archived jobs do not fire");

        (await client.PostAsync($"/api/jobs/{job.Id}/unarchive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await GetJobAsync(client, job.Id)).NextFireAt.ShouldNotBeNull();
        (await client.PostAsync($"/api/jobs/{job.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/jobs/{job.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync($"/api/jobs/{job.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await using var db = app.CreateDbContext();
        (await db.JobTriggers.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Triggers_are_added_changed_and_removed()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var monday = FirstMondayOfNextJanuary(app); // 06:00 UTC, 07:00 in Berlin
        app.Clock.SetUtcNow(monday);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await CreateJobAsync(client, agentId);

        var cron = await AddTriggerAsync(client, job.Id, new { kind = "Cron", cronExpression = "0 8 * * 1-5", timeZone = "Europe/Berlin" });
        cron.NextFireAt.ShouldBe(monday.AddHours(1));
        cron.WebhookUrl.ShouldBeNull();
        var manual = await AddTriggerAsync(client, job.Id, new { kind = "Manual" });
        manual.Kind.ShouldBe(JobTriggerKind.Manual);

        await (await client.PostAsJsonAsync($"/api/jobs/{job.Id}/triggers", new { kind = "Cron", cronExpression = "61 * * * *" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_cron");
        await (await client.PostAsJsonAsync($"/api/jobs/{job.Id}/triggers", new { kind = "Cron", cronExpression = "0 8 * * * *" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_cron");
        await (await client.PostAsJsonAsync($"/api/jobs/{job.Id}/triggers", new { kind = "Cron", cronExpression = "0 8 * * *", timeZone = "Mars/Olympus" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_time_zone");

        var changed = await client.PutAsJsonAsync($"/api/jobs/{job.Id}/triggers/{cron.Id}",
            new { kind = "Cron", cronExpression = "30 9 * * *", timeZone = "UTC" }, OtomoJson.Options, Ct);
        changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(Ct));
        (await changed.Content.ReadFromJsonAsync<JobTriggerDto>(OtomoJson.Options, Ct))!.NextFireAt.ShouldBe(monday.AddHours(3.5));
        await (await client.PutAsJsonAsync($"/api/jobs/{job.Id}/triggers/{cron.Id}", new { kind = "Webhook" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "trigger_kind_immutable");
        var off = await client.PutAsJsonAsync($"/api/jobs/{job.Id}/triggers/{cron.Id}",
            new { kind = "Cron", cronExpression = "30 9 * * *", timeZone = "UTC", enabled = false }, OtomoJson.Options, Ct);
        (await off.Content.ReadFromJsonAsync<JobTriggerDto>(OtomoJson.Options, Ct))!.NextFireAt.ShouldBeNull();

        var dto = await GetJobAsync(client, job.Id);
        dto.Triggers.Select(t => t.Kind).ShouldBe([JobTriggerKind.Cron, JobTriggerKind.Manual]);
        (await client.DeleteAsync($"/api/jobs/{job.Id}/triggers/{manual.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.DeleteAsync($"/api/jobs/{job.Id}/triggers/{manual.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "trigger_not_found");
        (await GetJobAsync(client, job.Id)).Triggers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Webhook_urls_are_shown_once_and_only_a_hash_is_stored()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels(), settings: new() { ["Otomo:PublicBaseUrl"] = "https://otomo.example.com/" });
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        var (job, _) = await CreateJobAsync(client, agentId);

        var hook = await AddTriggerAsync(client, job.Id, new { kind = "Webhook" });
        hook.WebhookUrl.ShouldNotBeNull();
        hook.WebhookUrl.ShouldStartWith($"https://otomo.example.com/api/hooks/{job.Id}/");
        var token = hook.WebhookUrl[(hook.WebhookUrl.LastIndexOf('/') + 1)..];
        token.Length.ShouldBe(43, "32 random bytes, base64url");

        (await GetJobAsync(client, job.Id)).Triggers.ShouldHaveSingleItem().WebhookUrl.ShouldBeNull();
        var listText = await (await client.GetAsync("/api/jobs", Ct)).Content.ReadAsStringAsync(Ct);
        listText.ShouldNotContain(token);
        await using (var db = app.CreateDbContext())
        {
            var stored = await db.JobTriggers.SingleAsync(Ct);
            stored.WebhookTokenHash.ShouldBe(AuthTokens.Hash(token));
            stored.WebhookTokenHash!.ShouldNotContain(token);
        }

        var rotated = await client.PostAsync($"/api/jobs/{job.Id}/triggers/{hook.Id}/rotate-token", null, Ct);
        var again = (await rotated.Content.ReadFromJsonAsync<JobTriggerDto>(OtomoJson.Options, Ct))!;
        again.WebhookUrl.ShouldNotBeNull();
        again.WebhookUrl.ShouldNotBe(hook.WebhookUrl);
        var manual = await AddTriggerAsync(client, job.Id, new { kind = "Manual" });
        await (await client.PostAsync($"/api/jobs/{job.Id}/triggers/{manual.Id}/rotate-token", null, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "not_a_webhook");
    }

    [Fact]
    public async Task Cron_preview_lists_the_next_five_occurrences_in_the_zone()
    {
        await using var app = new OtomoAppFactory();
        var change = LastSunday(app.Clock.GetUtcNow().Year + 1, 3); // Europe/Berlin moves to summer time
        app.Clock.SetUtcNow(change.AddDays(-3).AddHours(12)); // the Thursday before, at noon
        var client = await app.AuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync("/api/jobs/preview-cron", new { cronExpression = "0 8 * * *", timeZone = "Europe/Berlin" }, OtomoJson.Options, Ct);
        var preview = await OkAsync<CronPreviewDto>(response);
        preview.TimeZone.ShouldBe("Europe/Berlin");
        preview.Occurrences.ShouldBe([
            change.AddDays(-2).AddHours(7),
            change.AddDays(-1).AddHours(7),
            change.AddHours(6), // summer time from here on
            change.AddDays(1).AddHours(6),
            change.AddDays(2).AddHours(6),
        ]);
        await (await client.PostAsJsonAsync("/api/jobs/preview-cron", new { cronExpression = "every day" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_cron");
    }

    [Fact]
    public async Task Render_preview_fills_built_in_and_run_variables()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var monday = FirstMondayOfNextJanuary(app).AddHours(1); // 08:00 in Berlin
        app.Clock.SetUtcNow(monday);
        var (client, agentId) = await RuntimeTestApp.SetUpAsync(app);
        await using (var db = app.CreateDbContext())
        {
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Settings = workspace.Settings with { TimeZone = "Europe/Berlin" };
            await db.SaveChangesAsync(Ct);
        }
        var (job, _) = await CreateJobAsync(client, agentId, new
        {
            agentId,
            name = "Digest",
            promptTemplate = "{{job.name}} on {{weekday}} {{date}} at {{now}} via {{trigger.kind}} about {{topic}}; {{missing.value}}",
        });

        var preview = await OkAsync<RenderPreviewDto>(await client.PostAsJsonAsync($"/api/jobs/{job.Id}/render-preview",
            new { variables = new { topic = "rust" } }, OtomoJson.Options, Ct));
        var date = monday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        preview.Text.ShouldBe($"Digest on Monday {date} at {date}T08:00:00+01:00 via manual about rust; ");
        preview.Unknown.ShouldBe(["missing.value"]);
        preview.RunVariables.ShouldBe(["topic"]);

        var draft = await OkAsync<RenderPreviewDto>(await client.PostAsJsonAsync("/api/jobs/render-preview",
            new { promptTemplate = "Issue: {{payload.issue.title}}\n{{payload}}", jobName = "Hook", triggerKind = "Webhook", payload = new { issue = new { title = "Bug" } } },
            OtomoJson.Options, Ct));
        draft.Text.ShouldStartWith("Issue: <webhook_payload path=\"issue.title\">Bug</webhook_payload>\n<webhook_payload>\n{");
        draft.Text.ShouldEndWith("}\n</webhook_payload>");
        draft.Unknown.ShouldBeEmpty();
    }

    [Fact]
    public async Task One_workspace_cannot_read_or_change_another_workspaces_job()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        var (client, _) = await RuntimeTestApp.SetUpAsync(app);
        var (jobId, triggerId) = await OtherWorkspaceJobAsync(app);

        (await OkAsync<CursorPage<JobDto>>(await client.GetAsync("/api/jobs", Ct))).Items.ShouldBeEmpty();
        await (await client.GetAsync($"/api/jobs/{jobId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.SendAsync(Put($"/api/jobs/{jobId}", new { agentId = Guid.NewGuid(), name = "Mine", promptTemplate = "p" }, 1), Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.PutAsJsonAsync($"/api/jobs/{jobId}/enabled", new { enabled = false }, OtomoJson.Options, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.PostAsync($"/api/jobs/{jobId}/archive", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.DeleteAsync($"/api/jobs/{jobId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.PostAsJsonAsync($"/api/jobs/{jobId}/render-preview", new { }, OtomoJson.Options, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.PostAsJsonAsync($"/api/jobs/{jobId}/triggers", new { kind = "Manual" }, OtomoJson.Options, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "job_not_found");
        await (await client.PutAsJsonAsync($"/api/jobs/{jobId}/triggers/{triggerId}", new { kind = "Webhook" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "trigger_not_found");
        await (await client.PostAsync($"/api/jobs/{jobId}/triggers/{triggerId}/rotate-token", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "trigger_not_found");
        await (await client.DeleteAsync($"/api/jobs/{jobId}/triggers/{triggerId}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "trigger_not_found");

        await using var db = app.CreateDbContext(new FixedWorkspaceContext(await OtherWorkspaceIdAsync(app)));
        var job = await db.Jobs.SingleAsync(Ct);
        job.Name.ShouldBe("Secret job");
        job.Enabled.ShouldBeTrue();
        (await db.JobTriggers.CountAsync(Ct)).ShouldBe(1);
    }

    /// <summary>A job with a webhook trigger (token <c>other-token</c>) in a second workspace.</summary>
    internal static async Task<(Guid JobId, Guid TriggerId)> OtherWorkspaceJobAsync(OtomoAppFactory app)
    {
        Guid other;
        await using (var db = app.CreateDbContext())
        {
            var workspace = new Workspace { Slug = "other-" + Guid.NewGuid().ToString("N")[..6] };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync(Ct);
            other = workspace.Id;
        }
        await using (var db = app.CreateDbContext(new FixedWorkspaceContext(other)))
        {
            var agent = new Agent { Name = "Other", Slug = "other-agent" };
            db.Agents.Add(agent);
            var job = new Job { AgentId = agent.Id, Name = "Secret job", PromptTemplate = "secret" };
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            var trigger = new JobTrigger { JobId = job.Id, Kind = JobTriggerKind.Webhook, WebhookTokenHash = AuthTokens.Hash("other-token") };
            db.JobTriggers.Add(trigger);
            await db.SaveChangesAsync(Ct);
            return (job.Id, trigger.Id);
        }
    }

    /// <summary>06:00 UTC on the first Monday of next January (winter time in Europe), always ahead of the test clock.</summary>
    internal static DateTimeOffset FirstMondayOfNextJanuary(OtomoAppFactory app)
    {
        var day = new DateTimeOffset(app.Clock.GetUtcNow().Year + 1, 1, 1, 6, 0, 0, TimeSpan.Zero);
        while (day.DayOfWeek != DayOfWeek.Monday)
        {
            day = day.AddDays(1);
        }
        return day;
    }

    /// <summary>Midnight UTC of the last Sunday of a month (the EU's daylight saving changes are on the last Sundays of March and October).</summary>
    internal static DateTimeOffset LastSunday(int year, int month)
    {
        var day = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1).AddDays(-1);
        while (day.DayOfWeek != DayOfWeek.Sunday)
        {
            day = day.AddDays(-1);
        }
        return day;
    }

    internal static async Task<Guid> OtherWorkspaceIdAsync(OtomoAppFactory app)
    {
        await using var db = app.CreateDbContext();
        return await db.Workspaces.Where(w => w.Id != WellKnownIds.DefaultWorkspace).Select(w => w.Id).SingleAsync(Ct);
    }

    internal static async Task<T> OkAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }
}
