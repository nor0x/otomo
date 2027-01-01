using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Otomo.TestKit;

/// <summary>
/// A minimal OpenAI-compatible server for tests (spec 04 §10): <c>GET /v1/models</c>, <c>POST /v1/chat/completions</c>
/// (plain and streamed) and <c>POST /v1/embeddings</c>. Every answer is "Mock reply." with fixed usage.
/// </summary>
public sealed class MockOpenAIServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private MockOpenAIServer(WebApplication app, MockOpenAIState state)
    {
        _app = app;
        State = state;
    }

    public MockOpenAIState State { get; }

    /// <summary>The API root to use as a connection's base URL, e.g. <c>http://127.0.0.1:5291/v1</c>.</summary>
    public Uri BaseUrl { get; private set; } = new("http://127.0.0.1/v1");

    /// <summary>Starts on <paramref name="url"/>; port 0 picks a free port.</summary>
    public static async Task<MockOpenAIServer> StartAsync(string url = "http://127.0.0.1:0", MockOpenAIState? state = null, CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(url);
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new MockOpenAIServer(app, state ?? new MockOpenAIState());
        Map(app, server.State);
        await app.StartAsync(ct);
        var address = app.Services.GetService(typeof(IServer)) is IServer s ? s.Features.Get<IServerAddressesFeature>()!.Addresses.First() : url;
        server.BaseUrl = new Uri(address.TrimEnd('/') + "/v1");
        return server;
    }

    public static void Map(IEndpointRouteBuilder app, MockOpenAIState state)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(state);
        // A GitHub releases list for the server update notice (spec 25 SU-05): only a draft and a prerelease are newer
        // than any dev build, so a server that reads it is up to date and no banner shows in other e2e tests.
        app.MapGet("/github/releases", () => Results.Content("""
            [
              { "tag_name": "v99.0.0", "draft": true, "prerelease": false },
              { "tag_name": "v99.0.0-rc.1", "draft": false, "prerelease": true },
              { "tag_name": "v0.0.1", "draft": false, "prerelease": false, "published_at": "2026-01-01T00:00:00Z" }
            ]
            """, "application/json"));
        // npm's dist-tags for the CLI release check (spec 28 §6.12): the versions of the fake CLIs, so no account shows an
        // update in e2e tests.
        app.MapGet("/npm/-/package/{**package}", (string package) =>
            package.Contains("codex", StringComparison.Ordinal) ? Results.Content("""{"latest":"0.177.4"}""", "application/json")
            : package.Contains("claude-code", StringComparison.Ordinal) ? Results.Content("""{"latest":"2.1.346"}""", "application/json")
            : Results.NotFound());
        var v1 = app.MapGroup("/v1");
        v1.AddEndpointFilter(async (context, next) =>
        {
            var auth = context.HttpContext.Request.Headers.Authorization.ToString();
            if (state.RequiredApiKey is { } key && auth != "Bearer " + key)
            {
                return Results.Json(new { error = new { message = "Incorrect API key provided.", type = "invalid_request_error", code = "invalid_api_key" } },
                    statusCode: 401);
            }
            return await next(context);
        });
        v1.MapGet("/models", () => Results.Json(new
        {
            @object = "list",
            // capabilities as Mistral's /v1/models has them (spec 33 §6.3); other kinds ignore the field
            data = state.Models.Select(id => new
            {
                id,
                @object = "model",
                created = 1765400000,
                owned_by = "mock",
                capabilities = new { completion_chat = !id.Contains("embed", StringComparison.Ordinal), function_calling = true, embedding = id.Contains("embed", StringComparison.Ordinal) },
            }),
        }));
        v1.MapPost("/chat/completions", async (HttpContext http) =>
        {
            var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            state.CountChatCall();
            var model = body?["model"]?.GetValue<string>() ?? "mock";
            if (body?["stream"]?.GetValue<bool>() == true)
            {
                http.Response.ContentType = "text/event-stream";
                foreach (var chunk in new[] { "Mock ", "reply." })
                {
                    await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
                    {
                        id = "chatcmpl-mock",
                        @object = "chat.completion.chunk",
                        created = 1765400000,
                        model,
                        choices = new[] { new { index = 0, delta = new { role = "assistant", content = chunk }, finish_reason = (string?)null } },
                    }) + "\n\n", http.RequestAborted);
                }
                await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-mock",
                    @object = "chat.completion.chunk",
                    created = 1765400000,
                    model,
                    choices = Array.Empty<object>(),
                    usage = new { prompt_tokens = 10, completion_tokens = 2, total_tokens = 12 },
                }) + "\n\ndata: [DONE]\n\n", http.RequestAborted);
                return Results.Empty;
            }
            return Results.Json(new
            {
                id = "chatcmpl-mock",
                @object = "chat.completion",
                created = 1765400000,
                model,
                choices = new[] { new { index = 0, message = new { role = "assistant", content = "Mock reply." }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 10, completion_tokens = 2, total_tokens = 12 },
            });
        });
        v1.MapPost("/embeddings", async (HttpContext http) =>
        {
            var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            var inputs = body?["input"] is JsonArray array ? array.Count : 1;
            return Results.Json(new
            {
                @object = "list",
                data = Enumerable.Range(0, inputs).Select(i => new { @object = "embedding", index = i, embedding = new[] { 0.5f, 0.5f } }),
                model = body?["model"]?.GetValue<string>() ?? "mock-embed",
                usage = new { prompt_tokens = inputs * 2, total_tokens = inputs * 2 },
            });
        });
        // Speech to text (spec 29 §5.3): records the form fields and the file's size; answers "Mock transcript."
        v1.MapPost("/audio/transcriptions", async (HttpContext http) =>
        {
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            var file = form.Files.GetFile("file");
            state.Transcriptions.Enqueue(new MockTranscriptionRequest(
                form["model"].ToString(), form["language"].ToString() is { Length: > 0 } language ? language : null,
                file?.FileName, file?.Length ?? 0));
            return Results.Json(new { text = " Mock transcript. ", usage = new { type = "tokens", input_tokens = 20, output_tokens = 3, total_tokens = 23 } });
        }).DisableAntiforgery();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public sealed class MockOpenAIState
{
    /// <summary>When set, requests without <c>Authorization: Bearer &lt;key&gt;</c> get 401.</summary>
    public string? RequiredApiKey { get; set; }

    public List<string> Models { get; } = ["mock-chat", "mock-embed"];

    /// <summary>The transcription requests received (spec 29 §5.3).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<MockTranscriptionRequest> Transcriptions { get; } = new();

    private int _chatCalls;

    public int ChatCallCount => Volatile.Read(ref _chatCalls);

    internal void CountChatCall() => Interlocked.Increment(ref _chatCalls);
}

/// <summary>A <c>/v1/audio/transcriptions</c> request: the model, the language hint and the uploaded file.</summary>
public sealed record MockTranscriptionRequest(string Model, string? Language, string? FileName, long FileBytes);
