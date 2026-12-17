using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Core.Mentions;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Providers;
using Otomo.Providers.Fake;
using Otomo.Runtime;
using Otomo.Runtime.Mentions;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Records the mention tasks the router starts, without running them (AF-12 tests the router alone).</summary>
internal sealed class RecordingMentionStarter : IMentionTaskStarter
{
    public ConcurrentQueue<MentionTaskStart> Starts { get; } = new();

    public Guid Start(CommitBuilder tx, MentionTaskStart start)
    {
        Starts.Enqueue(start);
        return Guid.CreateVersion7();
    }
}

/// <summary>
/// Spec 23 AF-12: mentions in submissions. Only the user's messages sent with <c>parseMentions</c> address other agents;
/// job prompts, webhook payloads and retried runs never do. A message for guests starts a mention task; a mentioned host gets a
/// deferred run.
/// </summary>
public sealed class MentionSubmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Workspace(OtomoAppFactory App, HttpClient Client, Guid Host, Guid Researcher, Guid Sleeper, RecordingMentionStarter Starter);

    private static ScriptedModels Answering()
    {
        var models = new ScriptedModels();
        models.For(ModelId).Responder = (_, _) => Turns.Text("Done.");
        return models;
    }

    /// <summary>Helper (host, slug <c>helper</c>), Researcher (<c>researcher</c>) and a disabled Sleeper (<c>sleeper</c>).</summary>
    private static async Task<Workspace> SetUpAsync(ScriptedModels? models = null, bool mentions = true)
    {
        var starter = new RecordingMentionStarter();
        var app = Create(models ?? Answering());
        // The recording starter replaces the mention task; without it, the server has none.
        app.ExtraServices += services =>
        {
            services.RemoveAll<IMentionTaskStarter>();
            if (mentions)
            {
                services.AddSingleton<IMentionTaskStarter>(starter);
            }
        };
        var (client, host) = await RuntimeTestApp.SetUpAsync(app);
        var researcher = await CreateAgentAsync(client, name: "Researcher");
        var sleeper = await CreateAgentAsync(client, name: "Sleeper");
        await using (var db = app.CreateDbContext())
        {
            await db.Agents.Where(a => a.Id == sleeper).ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false), Ct);
        }
        return new Workspace(app, client, host, researcher, sleeper, starter);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Guid threadId, string text, bool parse = true, string? requestId = null) =>
        await client.PostAsJsonAsync($"/api/threads/{threadId}/submissions",
            new { requestId = requestId ?? Guid.NewGuid().ToString("N"), text, parseMentions = parse }, OtomoJson.Options, Ct);

    private static async Task<SubmissionDto> AcceptedAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SubmissionDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<List<(EntryDto Entry, UserMessagePayload Message)>> UserMessagesAsync(HttpClient client, Guid threadId) =>
        [.. (await EntriesAsync(client, threadId)).Items.Where(e => e.Type == EntryTypes.UserMessage)
            .Select(e => (e, e.Payload.Deserialize<UserMessagePayload>(OtomoJson.Options)!))];

    [Fact]
    public async Task Guests_get_a_mention_task_and_a_mentioned_host_a_deferred_run()
    {
        var w = await SetUpAsync();
        await using var app = w.App;
        var thread = await CreateThreadAsync(w.Client, w.Host);
        const string text = "@Researcher look it up, @sleeper too, @nobody — then @helper sums up";

        var response = await PostAsync(w.Client, thread.Id, text, requestId: "mention-1");
        var sent = await AcceptedAsync(response);

        sent.RunId.ShouldNotBeNull();
        response.Headers.Location!.ToString().ShouldBe($"/api/runs/{sent.RunId}");
        sent.AttachedToActiveRun.ShouldBeFalse();
        sent.HostAddressed.ShouldBe(true);
        sent.Mentions!.Select(m => (m.AgentId, m.Slug, text.Substring(m.Start, m.Length)))
            .ShouldBe([(w.Researcher, "researcher", "@Researcher"), (w.Host, "helper", "@helper")]);
        sent.IgnoredMentions.ShouldBe([new IgnoredMention("sleeper", MentionIgnoreReasons.Disabled), new IgnoredMention("nobody", MentionIgnoreReasons.NotFound)]);
        sent.GuestTurns.ShouldBe([new GuestTurnRef(w.Researcher, null)]);

        var start = w.Starter.Starts.ShouldHaveSingleItem();
        (start.HostThreadId, start.HostAgentId, start.HostRunId).ShouldBe((thread.Id, w.Host, sent.RunId));
        start.Guests.ShouldBe([w.Researcher]);

        // The message carries the deferred run and its mentions; the run waits for the mention task and does not start.
        var (entry, message) = (await UserMessagesAsync(w.Client, thread.Id)).ShouldHaveSingleItem();
        entry.RunId.ShouldBe(sent.RunId);
        entry.Id.ShouldBe(start.MentionEntryId);
        message.AddressesHost.ShouldBeTrue();
        message.Mentions.Select(m => m.AgentId).ShouldBe([w.Researcher, w.Host]);
        await Task.Delay(300, Ct);
        var harness = app.Services.GetRequiredService<DurableHarness>();
        (await harness.GetTaskAsync(sent.RunId.Value, Ct)).ShouldBeNull();
        (await w.Client.GetFromJsonAsync<RunDto>($"/api/runs/{sent.RunId}", OtomoJson.Options, Ct))!.Status.ShouldBe(RunStatus.Queued);
        w.Starter.Starts.Count.ShouldBe(1);

        // A repeat of the request returns the stored answer and starts nothing.
        var again = await AcceptedAsync(await PostAsync(w.Client, thread.Id, text, requestId: "mention-1"));
        (again.RunId, again.HostAddressed, again.GuestTurns!.Count, again.IgnoredMentions!.Count).ShouldBe((sent.RunId, true, 1, 2));
        w.Starter.Starts.Count.ShouldBe(1);

        // Cancelling a deferred run ends it; the mention task then does not start it.
        (await w.Client.PostAsJsonAsync($"/api/runs/{sent.RunId}/cancel", new { }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await WaitForRunAsync(w.Client, sent.RunId.Value, RunStatus.Cancelled)).StartedAt.ShouldBeNull();
    }

    [Fact]
    public async Task A_message_only_for_guests_starts_no_host_run()
    {
        var w = await SetUpAsync();
        await using var app = w.App;
        var thread = await CreateThreadAsync(w.Client, w.Host);

        var response = await PostAsync(w.Client, thread.Id, "@researcher what do you think?");
        var sent = await AcceptedAsync(response);

        sent.RunId.ShouldBeNull();
        sent.HostAddressed.ShouldBe(false);
        response.Headers.Location!.ToString().ShouldBe($"/api/threads/{thread.Id}");
        w.Starter.Starts.ShouldHaveSingleItem().HostRunId.ShouldBeNull();
        var (entry, message) = (await UserMessagesAsync(w.Client, thread.Id)).ShouldHaveSingleItem();
        entry.RunId.ShouldBeNull();
        message.AddressesHost.ShouldBeFalse();
        await using var db = app.CreateDbContext();
        (await db.Runs.CountAsync(r => r.ThreadId == thread.Id, Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Only_user_messages_sent_with_parseMentions_mention_anyone()
    {
        // The first model call fails, so the retry below has a failed run to retry.
        var calls = 0;
        var models = new ScriptedModels();
        models.For(ModelId).Responder = (_, _) => Interlocked.Increment(ref calls) == 1
            ? new ScriptedTurn { Error = new ScriptedError(ModelCallErrorKind.Unavailable) }
            : Turns.Text("Done.");
        var w = await SetUpAsync(models);
        await using var app = w.App;
        var thread = await CreateThreadAsync(w.Client, w.Host);

        // A message sent with parseMentions whose guest is disabled: the host answers (and fails once).
        var first = await AcceptedAsync(await PostAsync(w.Client, thread.Id, "@sleeper please check"));
        first.IgnoredMentions.ShouldBe([new IgnoredMention("sleeper", MentionIgnoreReasons.Disabled)]);
        var failed = await WaitForRunAsync(w.Client, first.RunId!.Value, RunStatus.Failed);

        // Retrying it after the guest was enabled resubmits the stored text, which never mentions anyone.
        await using (var db = app.CreateDbContext())
        {
            await db.Agents.Where(a => a.Id == w.Sleeper).ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, true), Ct);
        }
        var retry = await w.Client.PostAsJsonAsync($"/api/runs/{failed.Id}/retry", new { requestId = "retry-1" }, OtomoJson.Options, Ct);
        retry.StatusCode.ShouldBe(HttpStatusCode.Accepted, await retry.Content.ReadAsStringAsync(Ct));
        await WaitForRunAsync(w.Client, (await retry.Content.ReadFromJsonAsync<RetryRunDto>(OtomoJson.Options, Ct))!.RunId, RunStatus.Completed);

        // Without parseMentions: as today.
        var plain = await AcceptedAsync(await PostAsync(w.Client, thread.Id, "@researcher are you there?", parse: false));
        (plain.Mentions, plain.IgnoredMentions, plain.GuestTurns, plain.HostAddressed).ShouldBe((null, null, null, null));
        await WaitForRunAsync(w.Client, plain.RunId!.Value, RunStatus.Completed);
        var created = await w.Client.PostAsJsonAsync($"/api/agents/{w.Host}/submissions",
            new { requestId = "new-thread", text = "@researcher hello" }, OtomoJson.Options, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync(Ct));
        var newThread = (await created.Content.ReadFromJsonAsync<NewThreadSubmissionDto>(OtomoJson.Options, Ct))!;
        newThread.GuestTurns.ShouldBeNull();
        await WaitForRunAsync(w.Client, newThread.RunId!.Value, RunStatus.Completed);

        // A job prompt and a webhook payload that contain @researcher.
        var (job, _) = await JobEndpointTests.CreateJobAsync(w.Client, w.Host, new { agentId = w.Host, name = "Asker", promptTemplate = "Ask @researcher about {{payload}}" });
        var trigger = await JobEndpointTests.AddTriggerAsync(w.Client, job.Id, new { kind = "Webhook" });
        var jobRun = await JobTriggerTests.RunAsync(w.Client, job.Id);
        var jobDone = await JobTriggerTests.WaitForStatusAsync(w.Client, job.Id, jobRun.JobRunId, JobRunStatus.Succeeded);
        using var anonymous = app.CreateClient();
        var hook = await anonymous.PostAsync(new Uri(trigger.WebhookUrl!).AbsolutePath,
            new StringContent("""{"note":"@researcher and @sleeper, take over"}""", System.Text.Encoding.UTF8, "application/json"), Ct);
        hook.StatusCode.ShouldBe(HttpStatusCode.Accepted, await hook.Content.ReadAsStringAsync(Ct));
        var hookDone = await JobTriggerTests.WaitForStatusAsync(w.Client, job.Id,
            (await hook.Content.ReadFromJsonAsync<WebhookAcceptedDto>(OtomoJson.Options, Ct))!.JobRunId, JobRunStatus.Succeeded);

        w.Starter.Starts.ShouldBeEmpty();
        foreach (var threadId in new[] { thread.Id, newThread.ThreadId, jobDone.ThreadId!.Value, hookDone.ThreadId!.Value })
        {
            var messages = await UserMessagesAsync(w.Client, threadId);
            messages.ShouldNotBeEmpty();
            messages.ShouldAllBe(m => m.Message.Mentions.Length == 0 && m.Message.AddressesHost && m.Entry.RunId != null);
            messages.ShouldAllBe(m => m.Message.Text.Contains("@researcher") || m.Message.Text.Contains("@sleeper"));
        }
        (await UserMessagesAsync(w.Client, thread.Id)).Select(m => m.Message.Text).ShouldBe(["@sleeper please check", "@sleeper please check", "@researcher are you there?"]);
    }

    [Fact]
    public async Task Without_the_mention_task_parseMentions_is_ignored_and_mentions_are_not_offered()
    {
        var w = await SetUpAsync(mentions: false);
        await using var app = w.App;
        var thread = await CreateThreadAsync(w.Client, w.Host);

        var sent = await AcceptedAsync(await PostAsync(w.Client, thread.Id, "@researcher hi"));
        sent.GuestTurns.ShouldBeNull();
        await WaitForRunAsync(w.Client, sent.RunId!.Value, RunStatus.Completed);
        var meta = await w.Client.GetFromJsonAsync<JsonElement>("/api/meta", Ct);
        // Absent (or null), as on older servers.
        (meta.GetProperty("features").TryGetProperty("mentions", out var flag) ? flag.ValueKind : JsonValueKind.Undefined)
            .ShouldBeOneOf(JsonValueKind.Undefined, JsonValueKind.Null);

        var withMentions = await SetUpAsync();
        await using var other = withMentions.App;
        var offered = await withMentions.Client.GetFromJsonAsync<JsonElement>("/api/meta", Ct);
        offered.GetProperty("features").GetProperty("mentions").GetString().ShouldBe("available");
    }

    [Fact]
    public async Task The_agent_list_says_who_can_be_mentioned()
    {
        var w = await SetUpAsync();
        await using var app = w.App;
        (await w.Client.PostAsync($"/api/agents/{w.Researcher}/archive", null, Ct)).EnsureSuccessStatusCode();

        var active = (await w.Client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents", OtomoJson.Options, Ct))!.Items;
        active.Single(a => a.Id == w.Host).Mentionable.ShouldBeTrue();
        active.Single(a => a.Id == w.Sleeper).Mentionable.ShouldBeFalse();
        var archived = (await w.Client.GetFromJsonAsync<CursorPage<AgentSummaryDto>>("/api/agents?archived=true", OtomoJson.Options, Ct))!.Items;
        archived.Single(a => a.Id == w.Researcher).Mentionable.ShouldBeFalse();
    }

    public static TheoryData<DatabaseProvider> Providers => TestDatabase.Providers;

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Deleting_a_host_or_guest_thread_deletes_only_its_guest_rows(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        await using var app = database.Provider == DatabaseProvider.Sqlite
            ? new OtomoAppFactory()
            : new OtomoAppFactory(new Dictionary<string, string?>
            {
                ["Otomo:Database:Provider"] = "Postgres",
                ["Otomo:Database:ConnectionString"] = database.ConnectionString,
                ["Otomo:Knowledge:Backend"] = "Sqlite",
            });
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var host = await CreateAgentAsync(client, name: "Host");
        var guest = await CreateAgentAsync(client, name: "Guest");
        var other = await CreateAgentAsync(client, name: "Other");
        var hostThread = await CreateThreadAsync(client, host);
        var guestThread = await CreateThreadAsync(client, guest);
        var otherThread = await CreateThreadAsync(client, other);
        var now = app.Clock.GetUtcNow();
        await using (var db = app.CreateDbContext())
        {
            var workspaceId = (await db.Agents.SingleAsync(a => a.Id == host, Ct)).WorkspaceId;
            db.ThreadGuests.AddRange(
                new ThreadGuest { WorkspaceId = workspaceId, ThreadId = hostThread.Id, AgentId = guest, GuestThreadId = guestThread.Id, FirstMentionedAt = now },
                new ThreadGuest { WorkspaceId = workspaceId, ThreadId = hostThread.Id, AgentId = other, GuestThreadId = otherThread.Id, FirstMentionedAt = now });
            await db.SaveChangesAsync(Ct);
        }

        // Deleting a guest thread deletes its row; the host thread and the other guest stay.
        (await client.DeleteAsync($"/api/threads/{guestThread.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using (var db = app.CreateDbContext())
        {
            (await db.ThreadGuests.Select(g => g.AgentId).ToListAsync(Ct)).ShouldBe([other]);
        }

        // Deleting the host thread deletes its rows and leaves the guest threads.
        (await client.DeleteAsync($"/api/threads/{hostThread.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using (var db = app.CreateDbContext())
        {
            (await db.ThreadGuests.CountAsync(Ct)).ShouldBe(0);
            (await db.Threads.AnyAsync(t => t.Id == otherThread.Id, Ct)).ShouldBeTrue();
        }
    }
}
