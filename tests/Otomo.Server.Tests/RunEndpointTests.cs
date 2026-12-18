using System.Net;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Runtime.Tools;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>RT-14: run details, cancel, retry and the agent's run list.</summary>
public sealed class RunEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LambdaTool Blocking(TaskCompletionSource release) => new("block", async (_, ct) =>
    {
        await release.Task.WaitAsync(ct);
        return ToolResult.Text("released");
    });

    [Fact]
    public async Task Cancelling_a_running_run_stops_it_and_its_tools()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var models = new ScriptedModels();
        models.Script(Turns.Tool("block"));
        await using var app = Create(models, [Blocking(release)]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var submitted = await SubmitAsync(client, thread.Id, "go");
        await WaitForRunAsync(client, submitted.RunId, r => r.ToolCalls?.Any(c => c.Status == ToolCallStatus.Running) == true);

        (await client.PostAsJsonAsync($"/api/runs/{submitted.RunId}/cancel", new { reason = "changed my mind" }, OtomoJson.Options, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Accepted);
        // The run and its tool task are cancelled independently; the tool call ends a moment later than the run.
        var run = await WaitForRunAsync(client, submitted.RunId,
            r => r.Status == RunStatus.Cancelled && r.ToolCalls!.Single().Status == ToolCallStatus.Cancelled);

        run.CompletedAt.ShouldNotBeNull();
        var entries = (await EntriesAsync(client, thread.Id)).Items;
        entries.ShouldAllBe(e => e.State == Otomo.Durable.EntryState.Sealed);
        entries.Single(e => e.Type == EntryTypes.ToolResult).Payload.GetProperty("status").GetString().ShouldBe("Cancelled");
        (await client.GetFromJsonAsync<ThreadDetailDto>($"/api/threads/{thread.Id}", OtomoJson.Options, Ct))!.ActiveRunId.ShouldBeNull();

        await (await client.PostAsJsonAsync($"/api/runs/{submitted.RunId}/cancel", new { }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "run_finished");
        await (await client.PostAsJsonAsync($"/api/runs/{Guid.CreateVersion7()}/cancel", new { }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "run_not_found");
    }

    [Fact]
    public async Task Cancelling_a_queued_run_takes_it_off_the_queue()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var models = new ScriptedModels();
        models.Script(Turns.Tool("block"), Turns.Text("first done"), Turns.Text("third done"));
        await using var app = Create(models, [Blocking(release)]);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var first = await SubmitAsync(client, thread.Id, "first");
        await WaitForRunAsync(client, first.RunId, RunStatus.Running);
        var second = await SubmitAsync(client, thread.Id, "second", mode: "queue");
        var third = await SubmitAsync(client, thread.Id, "third", mode: "queue");

        (await client.PostAsJsonAsync($"/api/runs/{second.RunId}/cancel", new { }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await WaitForRunAsync(client, second.RunId, RunStatus.Cancelled)).StartedAt.ShouldBeNull();

        release.SetResult();
        await WaitForRunAsync(client, first.RunId, RunStatus.Completed);
        await WaitForRunAsync(client, third.RunId, RunStatus.Completed);
        (await client.GetFromJsonAsync<RunDto>($"/api/runs/{second.RunId}", OtomoJson.Options, Ct))!.Status.ShouldBe(RunStatus.Cancelled);
        var requests = models.For(ModelId).Requests;
        requests.Count.ShouldBe(3);
        requests.ShouldAllBe(r => !r.Messages.Any(m => m.Text == "second"));
    }

    [Fact]
    public async Task Retry_submits_the_runs_message_again_as_a_new_run()
    {
        var models = new ScriptedModels();
        models.Script(new Otomo.Providers.Fake.ScriptedTurn { Error = new Otomo.Providers.Fake.ScriptedError(Otomo.Providers.ModelCallErrorKind.Unavailable) },
            Turns.Text("worked this time"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var failed = await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "please answer")).RunId, RunStatus.Failed);
        failed.ErrorCode.ShouldBe("provider_unavailable");

        var response = await client.PostAsJsonAsync($"/api/runs/{failed.Id}/retry", new { requestId = "retry-1" }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var retry = (await response.Content.ReadFromJsonAsync<RetryRunDto>(OtomoJson.Options, Ct))!;
        retry.RunId.ShouldNotBe(failed.Id);
        (await WaitForRunAsync(client, retry.RunId, RunStatus.Completed)).ThreadId.ShouldBe(thread.Id);
        var again = await client.PostAsJsonAsync($"/api/runs/{failed.Id}/retry", new { requestId = "retry-1" }, OtomoJson.Options, Ct);
        (await again.Content.ReadFromJsonAsync<RetryRunDto>(OtomoJson.Options, Ct))!.RunId.ShouldBe(retry.RunId);

        var users = (await EntriesAsync(client, thread.Id)).Items.Where(e => e.Type == EntryTypes.UserMessage).ToList();
        users.Select(e => e.Payload.GetProperty("text").GetString()).ShouldBe(["please answer", "please answer"]);
        users.Select(e => e.RunId).ShouldBe([failed.Id, retry.RunId]);
        await (await client.PostAsJsonAsync($"/api/runs/{Guid.CreateVersion7()}/retry", new { requestId = "x" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "run_not_found");
    }

    [Fact]
    public async Task Runs_are_listed_by_agent_newest_first_with_a_status_filter()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Text("a"), new Otomo.Providers.Fake.ScriptedTurn { Error = new Otomo.Providers.Fake.ScriptedError(Otomo.Providers.ModelCallErrorKind.AuthFailed) }, Turns.Text("c"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var ids = new List<Guid>();
        foreach (var text in new[] { "one", "two", "three" })
        {
            app.Clock.Advance(TimeSpan.FromSeconds(1));
            var run = (await SubmitAsync(client, thread.Id, text)).RunId;
            await WaitForRunAsync(client, run);
            ids.Add(run);
        }

        var page = (await client.GetFromJsonAsync<CursorPage<RunDto>>($"/api/agents/{agentId}/runs?limit=2", OtomoJson.Options, Ct))!;
        page.Items.Select(r => r.Id).ShouldBe([ids[2], ids[1]]);
        page.Items.ShouldAllBe(r => r.Steps == null && r.ToolCalls == null);
        var rest = (await client.GetFromJsonAsync<CursorPage<RunDto>>($"/api/agents/{agentId}/runs?limit=2&cursor={page.NextCursor}", OtomoJson.Options, Ct))!;
        rest.Items.Select(r => r.Id).ShouldBe([ids[0]]);
        rest.NextCursor.ShouldBeNull();

        var failed = (await client.GetFromJsonAsync<CursorPage<RunDto>>($"/api/agents/{agentId}/runs?status=Failed", OtomoJson.Options, Ct))!;
        failed.Items.Select(r => r.Id).ShouldBe([ids[1]]);

        // The thread filter (the chat's trace panel, spec 18 OB-07).
        var other = await CreateThreadAsync(client, agentId);
        var inThread = (await client.GetFromJsonAsync<CursorPage<RunDto>>($"/api/agents/{agentId}/runs?threadId={thread.Id}", OtomoJson.Options, Ct))!;
        inThread.Items.Select(r => r.Id).ShouldBe([ids[2], ids[1], ids[0]]);
        (await client.GetFromJsonAsync<CursorPage<RunDto>>($"/api/agents/{agentId}/runs?threadId={other.Id}", OtomoJson.Options, Ct))!.Items.ShouldBeEmpty();
        await (await client.GetAsync($"/api/agents/{Guid.CreateVersion7()}/runs", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "agent_not_found");
        await (await client.GetAsync($"/api/runs/{Guid.CreateVersion7()}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "run_not_found");
    }
}
