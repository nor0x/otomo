using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>SS-03: <c>request_secret</c>, providing and declining, and the thread's secret list (spec 30 §5.1, §5.2, §6.2).</summary>
public sealed class SessionSecretServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A random value per test run, so it can only be found where the code put it.
    private static readonly string Value = "s3ss10n-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    private static readonly object Ask = new { name = "GITHUB_TOKEN", reason = "I need a token with `repo` scope to push the branch.", allowedHosts = new[] { "api.github.com" }, ttlMinutes = 120 };

    private static async Task<InputRequestDto> PendingAsync(HttpClient client, Guid threadId)
    {
        InputRequestDto? found = null;
        await WaitUntilAsync(async () =>
        {
            var page = (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?status=Pending&threadId={threadId}", OtomoJson.Options, Ct))!;
            found = page.Items.Count > 0 ? page.Items[0] : null;
            return found is not null;
        }, "a pending request");
        return found!;
    }

    private static Task<HttpResponseMessage> ProvideAsync(HttpClient client, Guid id, string value, int? ttlMinutes = null) =>
        client.PostAsJsonAsync($"/api/input-requests/{id}/secret", new { value, ttlMinutes }, OtomoJson.Options, Ct);

    /// <summary>The tool result as the model sees it.</summary>
    private static JsonElement.ArrayEnumerator Items(JsonElement page) =>
        (page.ValueKind == JsonValueKind.Array ? page : page.GetProperty("items")).EnumerateArray();

    private static string ToolText(Otomo.TestKit.FakeChatRequest request) =>
        request.Messages.Last(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;

    /// <summary>The JSON inside the <c>&lt;tool_output&gt;</c> wrapper the model sees.</summary>
    private static JsonElement ToolResult(Otomo.TestKit.FakeChatRequest request)
    {
        var text = request.Messages.Last(m => m.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        start.ShouldBeGreaterThanOrEqualTo(0, text);
        return JsonElement.Parse(text[start..(end + 1)]);
    }

    private static OtomoAppFactory CreateApp(ScriptedModels models, RecordingEventPublisher? events = null)
    {
        var app = Create(models);
        if (events is not null)
        {
            var scripted = app.ExtraServices;
            app.ExtraServices = s =>
            {
                scripted?.Invoke(s);
                s.Replace(ServiceDescriptor.Singleton<IEventPublisher>(events));
            };
        }
        return app;
    }

    [Fact]
    public async Task The_agent_asks_the_user_provides_and_the_tool_returns_provided_without_the_value()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", Ask), Turns.Text("Pushed."));
        var events = new RecordingEventPublisher();
        await using var app = CreateApp(models, events);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Push the fix")).RunId;

        var pending = await PendingAsync(client, thread.Id);
        pending.Kind.ShouldBe(InputRequestKind.Secret);
        pending.Payload.GetProperty("name").GetString().ShouldBe("GITHUB_TOKEN");
        pending.Payload.GetProperty("allowedHosts").EnumerateArray().Select(h => h.GetString()).ShouldBe(["api.github.com"]);
        pending.Payload.GetProperty("replaces").GetBoolean().ShouldBeFalse();
        (await WaitForRunAsync(client, runId, RunStatus.WaitingForInput)).Status.ShouldBe(RunStatus.WaitingForInput);

        // The notification names the secret but never carries the agent's reason (spec 30 §6.9).
        var notifications = await client.GetFromJsonAsync<JsonElement>("/api/notifications", OtomoJson.Options, Ct);
        var notification = Items(notifications).Single(n => n.GetProperty("kind").GetString() == "InputRequested");
        notification.GetProperty("title").GetString().ShouldEndWith("needs a secret");
        notification.GetProperty("body").GetString().ShouldBe("GITHUB_TOKEN — open the conversation to provide it");

        // The generic answer path never takes a secret, and bad values or lifetimes are refused.
        await (await client.PostAsJsonAsync($"/api/input-requests/{pending.Id}/answer", new { response = new { provided = true, value = Value } }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "use_secret_endpoint");
        await (await ProvideAsync(client, pending.Id, "")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_secret_value");
        await (await ProvideAsync(client, pending.Id, "abc\u0007def")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_secret_value");
        await (await ProvideAsync(client, pending.Id, new string('x', 16_385))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_secret_value");
        await (await ProvideAsync(client, pending.Id, Value, ttlMinutes: 1)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_ttl");
        await (await ProvideAsync(client, pending.Id, Value, ttlMinutes: 1441)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_ttl");
        (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldBeEmpty();

        var provided = await ProvideAsync(client, pending.Id, Value);
        provided.StatusCode.ShouldBe(HttpStatusCode.NoContent, await provided.Content.ReadAsStringAsync(Ct));
        await WaitForRunAsync(client, runId, RunStatus.Completed);
        await (await ProvideAsync(client, pending.Id, Value)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "not_pending");

        var result = ToolResult(models.For(ModelId).Requests[1]);
        result.GetProperty("status").GetString().ShouldBe("provided");
        result.GetProperty("name").GetString().ShouldBe("GITHUB_TOKEN");
        result.GetProperty("use").GetString()!.ShouldContain("{{secret:GITHUB_TOKEN}}");
        result.GetRawText().ShouldNotContain(Value);

        var answered = (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{pending.Id}", OtomoJson.Options, Ct))!;
        answered.Status.ShouldBe(InputRequestStatus.Answered);
        answered.Response!.Value.GetProperty("provided").GetBoolean().ShouldBeTrue();
        answered.Response.Value.TryGetProperty("expiresAt", out _).ShouldBeTrue();

        var list = (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!;
        var secret = list.ShouldHaveSingleItem();
        (secret.Name, secret.AgentId, secret.AllowedHosts.Single()).ShouldBe(("GITHUB_TOKEN", agentId, "api.github.com"));
        (secret.ExpiresAt - secret.ProvidedAt).ShouldBe(TimeSpan.FromMinutes(120));

        // The value is nowhere it was not put: not in the database and harness files, entries, the API or the event stream.
        var entries = await EntriesAsync(client, thread.Id);
        JsonSerializer.Serialize(entries, OtomoJson.Options).ShouldNotContain(Value);
        (await client.GetStringAsync($"/api/input-requests?threadId={thread.Id}", Ct)).ShouldNotContain(Value);
        (await client.GetStringAsync($"/api/threads/{thread.Id}/session-secrets", Ct)).ShouldNotContain(Value);
        lock (events.Events)
        {
            events.Events.ShouldNotBeEmpty();
            events.Events.ShouldAllBe(e => !JsonSerializer.Serialize(e.Data, e.Data.GetType(), OtomoJson.Options).Contains(Value, StringComparison.Ordinal));
            events.Events.ShouldContain(e => e.Type == "sessionSecret.provided");
        }
        FilesContaining(app.DataDir, Value).ShouldBeEmpty();

        // Forget.
        (await client.DeleteAsync($"/api/threads/{thread.Id}/session-secrets/{agentId}/GITHUB_TOKEN", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldBeEmpty();
        await (await client.DeleteAsync($"/api/threads/{thread.Id}/session-secrets/{agentId}/GITHUB_TOKEN", Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "session_secret_not_found");
    }

    [Fact]
    public async Task Declining_returns_declined_and_stores_nothing()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", Ask), Turns.Text("Okay, I won't push."));
        await using var app = CreateApp(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "Push the fix")).RunId;

        var pending = await PendingAsync(client, thread.Id);
        (await client.PostAsync($"/api/input-requests/{pending.Id}/cancel", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await WaitForRunAsync(client, runId, RunStatus.Completed);

        var result = ToolResult(models.For(ModelId).Requests[1]);
        (result.GetProperty("status").GetString(), result.GetProperty("name").GetString()).ShouldBe(("declined", "GITHUB_TOKEN"));
        var declined = (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{pending.Id}", OtomoJson.Options, Ct))!;
        declined.Status.ShouldBe(InputRequestStatus.Cancelled);
        declined.Response!.Value.GetRawText().ShouldBe("""{"provided":false}""");
        (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldBeEmpty();
        await (await ProvideAsync(client, pending.Id, Value)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "not_pending");
    }

    [Theory]
    [InlineData("PATH", "invalid_secret_name")]
    [InlineData("OTOMO_TOKEN", "invalid_secret_name")]
    [InlineData("ANTHROPIC_API_KEY", "invalid_secret_name")]
    [InlineData("LD_PRELOAD", "invalid_secret_name")]
    public async Task Reserved_names_are_refused_without_asking(string name, string code)
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", new { name, reason = "needed", allowedHosts = new[] { "api.example.com" } }), Turns.Text("Sorry."));
        await using var app = CreateApp(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "go")).RunId, RunStatus.Completed);

        ToolText(models.For(ModelId).Requests[1]).ShouldContain(code);
        (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?threadId={thread.Id}", OtomoJson.Options, Ct))!.Items.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{ "name": "TOKEN", "reason": "x", "allowedHosts": ["https://api.example.com/x"] }""")]
    [InlineData("""{ "name": "TOKEN", "reason": "x", "allowedHosts": ["10.0.0.5"] }""")]
    [InlineData("""{ "name": "TOKEN", "reason": "x", "allowedHosts": ["*.com"] }""")]
    [InlineData("""{ "name": "TOKEN", "reason": "x" }""")]
    public async Task Bad_hosts_and_unusable_secrets_are_refused_without_asking(string args)
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", JsonElement.Parse(args)), Turns.Text("Sorry."));
        await using var app = CreateApp(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "go")).RunId, RunStatus.Completed);

        ToolText(models.For(ModelId).Requests[1]).ShouldContain("invalid_arguments");
        (await client.GetFromJsonAsync<CursorPage<InputRequestDto>>($"/api/input-requests?threadId={thread.Id}", OtomoJson.Options, Ct))!.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_available_secret_is_returned_without_asking_unless_the_agent_replaces_it()
    {
        var models = new ScriptedModels();
        models.Script(
            Turns.Tool("request_secret", Ask), Turns.Text("Got it."),
            Turns.Tool("request_secret", Ask), Turns.Text("Still have it."),
            Turns.Tool("request_secret", new { name = "GITHUB_TOKEN", reason = "The token was rejected.", allowedHosts = new[] { "api.github.com" }, replace = true }), Turns.Text("Replaced."));
        await using var app = CreateApp(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);

        var first = (await SubmitAsync(client, thread.Id, "one")).RunId;
        (await ProvideAsync(client, (await PendingAsync(client, thread.Id)).Id, Value)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitForRunAsync(client, first, RunStatus.Completed);

        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "two")).RunId, RunStatus.Completed);
        ToolResult(models.For(ModelId).Requests[3]).GetProperty("status").GetString().ShouldBe("available");

        var third = (await SubmitAsync(client, thread.Id, "three")).RunId;
        var replacing = await PendingAsync(client, thread.Id);
        replacing.Payload.GetProperty("replaces").GetBoolean().ShouldBeTrue();
        (await ProvideAsync(client, replacing.Id, Value + "-new", ttlMinutes: 60)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitForRunAsync(client, third, RunStatus.Completed);
        ToolResult(models.For(ModelId).Requests[5]).GetProperty("status").GetString().ShouldBe("provided");

        var secret = (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldHaveSingleItem();
        (secret.ExpiresAt - secret.ProvidedAt).ShouldBe(TimeSpan.FromMinutes(60));
    }

    [Fact]
    public async Task Only_a_signed_in_user_can_provide_a_secret()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", Ask), Turns.Text("Done."));
        await using var app = CreateApp(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        await SubmitAsync(client, thread.Id, "go");
        var pending = await PendingAsync(client, thread.Id);

        using var anonymous = app.CreateWebClient();
        (await anonymous.PostAsJsonAsync($"/api/input-requests/{pending.Id}/secret", new { value = Value }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var forged = app.CreateWebClient();
        forged.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "otomo-agent-token-that-is-not-a-device");
        (await forged.PostAsJsonAsync($"/api/input-requests/{pending.Id}/secret", new { value = Value }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/threads/{thread.Id}/session-secrets", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await client.GetFromJsonAsync<InputRequestDto>($"/api/input-requests/{pending.Id}", OtomoJson.Options, Ct))!.Status.ShouldBe(InputRequestStatus.Pending);
        (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldBeEmpty();
    }

    [Fact]
    public async Task Archiving_a_thread_forgets_its_secrets()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("request_secret", Ask), Turns.Text("Done."));
        await using var app = CreateApp(models);
        var (client, agentId) = await SetUpAsync(app);
        var thread = await CreateThreadAsync(client, agentId);
        var runId = (await SubmitAsync(client, thread.Id, "go")).RunId;
        (await ProvideAsync(client, (await PendingAsync(client, thread.Id)).Id, Value)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await WaitForRunAsync(client, runId, RunStatus.Completed);
        (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldHaveSingleItem();

        (await client.PostAsync($"/api/threads/{thread.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await client.GetFromJsonAsync<SessionSecretDto[]>($"/api/threads/{thread.Id}/session-secrets", OtomoJson.Options, Ct))!.ShouldBeEmpty();
    }

    /// <summary>Files under <paramref name="dir"/> (database, WAL, harness storage, logs) that contain the value's bytes.</summary>
    internal static List<string> FilesContaining(string dir, string value)
    {
        var needles = new[] { Encoding.UTF8.GetBytes(value), Encoding.Unicode.GetBytes(value) };
        var found = new List<string>();
        foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            byte[] bytes;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                bytes = copy.ToArray();
            }
            catch (IOException)
            {
                continue;
            }
            if (needles.Any(n => bytes.AsSpan().IndexOf(n) >= 0))
            {
                found.Add(Path.GetRelativePath(dir, path));
            }
        }
        return found;
    }
}
