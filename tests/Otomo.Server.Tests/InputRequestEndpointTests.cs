using System.Net;
using System.Text.Json;
using Otomo.Core;
using Otomo.Runtime.Tools;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>HL-06: the inbox, answering, dismissing and the notification center over HTTP.</summary>
public sealed class InputRequestEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LambdaTool Deploy() => new("deploy", (_, _) => ValueTask.FromResult(ToolResult.Text("deployed")), risk: ToolRisk.External);

    private static async Task<CursorPage<InputRequestDto>> InboxAsync(HttpClient client, string query = "?status=Pending")
    {
        var response = await client.GetAsync("/api/input-requests" + query, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<CursorPage<InputRequestDto>>(OtomoJson.Options, Ct))!;
    }

    private static async Task<InputRequestDto> WaitForPendingAsync(HttpClient client, Guid threadId)
    {
        InputRequestDto? found = null;
        await WaitUntilAsync(async () =>
        {
            var items = (await InboxAsync(client, $"?status=Pending&threadId={threadId}")).Items;
            found = items.Count > 0 ? items[0] : null;
            return found is not null;
        }, "a pending request");
        return found!;
    }

    [Fact]
    public async Task The_inbox_lists_pending_requests_and_answering_resumes_the_run()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("deploy", new { target = "prod" }), Turns.Text("done"));
        await using var app = Create(models, [Deploy()]);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        var thread = await CreateThreadAsync(client, agentId, "Release");
        var runId = (await SubmitAsync(client, thread.Id, "ship it")).RunId;

        var pending = await WaitForPendingAsync(client, thread.Id);
        pending.Kind.ShouldBe(InputRequestKind.Approval);
        pending.AgentName.ShouldBe("Helper");
        pending.ThreadTitle.ShouldBe("Release");
        pending.RunId.ShouldBe(runId);
        pending.Payload.GetProperty("toolName").GetString().ShouldBe("deploy");
        pending.Payload.GetProperty("arguments").GetProperty("target").GetString().ShouldBe("prod");
        (await client.GetFromJsonAsync<InputRequestCountDto>("/api/input-requests/count", OtomoJson.Options, Ct))!.Pending.ShouldBe(1);
        (await InboxAsync(client, $"?agentId={Guid.CreateVersion7()}")).Items.ShouldBeEmpty();
        (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{pending.Id}", OtomoJson.Options, Ct))!.Id.ShouldBe(pending.Id);

        // An empty response never approves.
        var invalid = await client.PostAsJsonAsync($"/api/input-requests/{pending.Id}/answer", new { response = new { } }, OtomoJson.Options, Ct);
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString().ShouldBe("invalid_response");

        var answered = await client.PostAsJsonAsync($"/api/input-requests/{pending.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
        answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync(Ct));
        var dto = (await answered.Content.ReadFromJsonAsync<InputRequestDto>(OtomoJson.Options, Ct))!;
        dto.Status.ShouldBe(InputRequestStatus.Answered);
        dto.AnsweredByUserId.ShouldNotBeNull();
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var again = await client.PostAsJsonAsync($"/api/input-requests/{pending.Id}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString().ShouldBe("not_pending");
        (await InboxAsync(client)).Items.ShouldBeEmpty();
        (await InboxAsync(client, "?status=Answered")).Items.ShouldHaveSingleItem();
        (await client.GetAsync($"/api/input-requests/{Guid.CreateVersion7()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Dismissing_a_question_tells_the_agent()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Which region?" }), Turns.Text("ok"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "analyze")).RunId;

        var pending = await WaitForPendingAsync(client, thread.Id);
        pending.Kind.ShouldBe(InputRequestKind.Question);
        var cancelled = await client.PostAsync($"/api/input-requests/{pending.Id}/cancel", null, Ct);
        cancelled.StatusCode.ShouldBe(HttpStatusCode.OK, await cancelled.Content.ReadAsStringAsync(Ct));

        await WaitForRunAsync(client, runId, RunStatus.Completed);
        var entries = (await EntriesAsync(client, thread.Id)).Items;
        entries.Single(e => e.Type == Otomo.Core.Entries.EntryTypes.ToolResult).Payload.GetProperty("content")[0].GetProperty("text").GetString()
            .ShouldBe("The user dismissed the request.");
    }

    [Fact]
    public async Task Notifications_can_be_listed_and_marked_read()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("ask_user", new { question = "Which region?" }), Turns.Text("ok"));
        await using var app = Create(models);
        var (client, agentId) = await SetUpAsync(app, approvals: true);
        var thread = await CreateThreadAsync(client, agentId);
        await SubmitAsync(client, thread.Id, "analyze");
        await WaitForPendingAsync(client, thread.Id);

        var page = (await client.GetFromJsonAsync<NotificationPageDto>("/api/notifications", OtomoJson.Options, Ct))!;
        var notification = page.Items.ShouldHaveSingleItem();
        notification.Kind.ShouldBe(NotificationKind.InputRequested);
        notification.Title.ShouldBe("Helper asks a question");
        notification.Route.ShouldBe($"/agents/{agentId}/threads/{thread.Id}");
        page.UnreadCount.ShouldBe(1);

        (await client.PostAsync($"/api/notifications/{notification.Id}/read", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<NotificationPageDto>("/api/notifications?unread=true", OtomoJson.Options, Ct))!.Items.ShouldBeEmpty();
        (await client.PostAsync("/api/notifications/read-all", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync($"/api/notifications/{Guid.CreateVersion7()}/read", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Anonymous_callers_cannot_answer()
    {
        await using var app = Create(new ScriptedModels());
        using (await app.AuthenticatedClientAsync()) { }
        using var anonymous = app.CreateWebClient();
        var response = await anonymous.PostAsJsonAsync($"/api/input-requests/{Guid.CreateVersion7()}/answer", new { response = new { decision = "approve" } }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
