using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Otomo.TestKit;

/// <summary>A request the <see cref="MockHttpServer"/> received.</summary>
public sealed record ReceivedRequest(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public string Text => System.Text.Encoding.UTF8.GetString(Body);

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// An HTTP server for tests that records every request and answers with <see cref="StatusFor"/> (default 200) — for
/// outgoing calls such as webhooks and Web Push.
/// </summary>
public sealed class MockHttpServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private MockHttpServer(WebApplication app) => _app = app;

    public ConcurrentQueue<ReceivedRequest> Requests { get; } = new();

    /// <summary>Custom answers per request path (recorded like the others); they take precedence over <see cref="StatusFor"/>.</summary>
    public ConcurrentDictionary<string, Func<HttpContext, Task>> Handlers { get; } = new(StringComparer.Ordinal);

    /// <summary>The status code per request path; others get 200.</summary>
    public ConcurrentDictionary<string, int> StatusFor { get; } = new(StringComparer.Ordinal);

    public Uri BaseUrl { get; private set; } = new("http://127.0.0.1/");

    public string Url(string path) => new Uri(BaseUrl, path.TrimStart('/')).ToString();

    public static async Task<MockHttpServer> StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new MockHttpServer(app);
        app.Run(async http =>
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
            var headers = http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            if (http.Request.ContentType is { } type)
            {
                headers["Content-Type"] = type;
            }
            server.Requests.Enqueue(new ReceivedRequest(http.Request.Method, http.Request.Path.Value ?? "/", http.Request.QueryString.Value ?? "", headers, buffer.ToArray()));
            if (server.Handlers.TryGetValue(http.Request.Path.Value ?? "/", out var handler))
            {
                await handler(http);
                return;
            }
            http.Response.StatusCode = server.StatusFor.GetValueOrDefault(http.Request.Path.Value ?? "/", StatusCodes.Status200OK);
            await http.Response.WriteAsync("{}", http.RequestAborted);
        });
        await app.StartAsync(ct);
        var address = app.Services.GetService(typeof(IServer)) is IServer s ? s.Features.Get<IServerAddressesFeature>()!.Addresses.First() : "http://127.0.0.1";
        server.BaseUrl = new Uri(address.TrimEnd('/') + "/");
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
