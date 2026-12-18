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
            data = state.Models.Select(id => new { id, @object = "model", created = 1765400000, owned_by = "mock" }),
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

    private int _chatCalls;

    public int ChatCallCount => Volatile.Read(ref _chatCalls);

    internal void CountChatCall() => Interlocked.Increment(ref _chatCalls);
}
