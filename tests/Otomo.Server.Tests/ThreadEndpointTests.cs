using System.Net;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>RT-01: thread endpoints and the entries API.</summary>
public sealed class ThreadEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Threads_can_be_created_listed_renamed_pinned_archived_and_deleted()
    {
        var models = new ScriptedModels();
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);

        var first = await CreateThreadAsync(client, agentId, "First");
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await CreateThreadAsync(client, agentId, null);
        first.Title.ShouldBe("First");
        first.Origin.ShouldBe(ThreadOrigin.User);
        first.ActiveRunId.ShouldBeNull();
        second.Title.ShouldBe("");

        var page = (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{agentId}/threads?limit=1", OtomoJson.Options, Ct))!;
        page.Items.Single().Id.ShouldBe(second.Id); // newest first
        var rest = (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{agentId}/threads?limit=1&cursor={page.NextCursor}", OtomoJson.Options, Ct))!;
        rest.Items.Single().Id.ShouldBe(first.Id);
        rest.NextCursor.ShouldBeNull();

        var patched = await client.PatchAsJsonAsync($"/api/threads/{first.Id}", new { title = "Renamed", pinned = true }, OtomoJson.Options, Ct);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        var renamed = (await patched.Content.ReadFromJsonAsync<ThreadDto>(OtomoJson.Options, Ct))!;
        renamed.Title.ShouldBe("Renamed");
        renamed.Pinned.ShouldBeTrue();

        (await client.PostAsync($"/api/threads/{first.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{agentId}/threads", OtomoJson.Options, Ct))!.Items.Select(t => t.Id).ShouldBe([second.Id]);
        var archived = (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{agentId}/threads?archived=true", OtomoJson.Options, Ct))!;
        archived.Items.Single().Archived.ShouldBeTrue();

        var detail = (await client.GetFromJsonAsync<ThreadDetailDto>($"/api/threads/{first.Id}", OtomoJson.Options, Ct))!;
        detail.Title.ShouldBe("Renamed");
        detail.ActiveRun.ShouldBeNull();
        detail.Plan.ShouldBeNull();

        (await client.DeleteAsync($"/api/threads/{first.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync($"/api/threads/{first.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "thread_not_found");
        await (await client.GetAsync($"/api/agents/{Guid.CreateVersion7()}/threads", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "agent_not_found");
    }

    [Fact]
    public async Task Entries_page_forward_backward_and_from_the_end()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("one"), Turns.Text("two"), Turns.Text("three"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        foreach (var text in new[] { "a", "b", "c" })
        {
            var submitted = await SubmitAsync(client, thread.Id, text);
            await WaitForRunAsync(client, submitted.RunId, RunStatus.Completed);
        }

        var latest = await EntriesAsync(client, thread.Id, "?limit=2");
        latest.Items.Select(e => e.Seq).ShouldBe([5L, 6L]);
        latest.HasMore.ShouldBeTrue();
        latest.Items[1].Type.ShouldBe(EntryTypes.AssistantMessage);
        latest.Items[1].State.ShouldBe(EntryState.Sealed);
        latest.Items[1].Payload.GetProperty("text").GetString().ShouldBe("three");

        var older = await EntriesAsync(client, thread.Id, "?beforeSeq=5&limit=10");
        older.Items.Select(e => e.Seq).ShouldBe([1L, 2L, 3L, 4L]);
        older.HasMore.ShouldBeFalse();

        var forward = await EntriesAsync(client, thread.Id, "?afterSeq=2&limit=3");
        forward.Items.Select(e => e.Seq).ShouldBe([3L, 4L, 5L]);
        forward.HasMore.ShouldBeTrue();
        forward.Items[0].Payload.GetProperty("text").GetString().ShouldBe("b");

        (await EntriesAsync(client, thread.Id, "?afterSeq=6")).Items.ShouldBeEmpty();
        await (await client.GetAsync($"/api/threads/{thread.Id}/entries?afterSeq=1&beforeSeq=3", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_range");
        await (await client.GetAsync($"/api/threads/{thread.Id}/entries?limit=501", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_limit");

        var listed = (await client.GetFromJsonAsync<CursorPage<ThreadDto>>($"/api/agents/{agentId}/threads", OtomoJson.Options, Ct))!.Items.Single();
        listed.LastEntryAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_thread_with_an_active_run_cannot_be_deleted()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var models = new ScriptedModels();
        models.Script(Turns.Tool("block"), Turns.Text("done"));
        var tool = new LambdaTool("block", async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Otomo.Runtime.Tools.ToolResult.Text("released");
        });
        await using var app = Create(models, [tool]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "go");
        await WaitForRunAsync(client, submitted.RunId, RunStatus.Running);

        var detail = (await client.GetFromJsonAsync<ThreadDetailDto>($"/api/threads/{thread.Id}", OtomoJson.Options, Ct))!;
        detail.ActiveRunId.ShouldBe(submitted.RunId);
        detail.ActiveRun!.Status.ShouldBe(RunStatus.Running);
        await (await client.DeleteAsync($"/api/threads/{thread.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "thread_busy");

        release.SetResult(true);
        await WaitForRunAsync(client, submitted.RunId, RunStatus.Completed);
    }

    [Fact]
    public async Task Thread_endpoints_need_authentication()
    {
        await using var app = Create(new ScriptedModels());
        using (await app.AuthenticatedClientAsync()) { }
        using var client = app.CreateWebClient();
        (await client.GetAsync($"/api/threads/{Guid.CreateVersion7()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.GetAsync($"/api/agents/{Guid.CreateVersion7()}/threads", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
