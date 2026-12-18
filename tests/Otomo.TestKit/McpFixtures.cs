using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Otomo.Sandbox;

namespace Otomo.TestKit;

/// <summary>
/// MCP test servers (spec 13 §10): tools covering every annotation combination, an image tool, a structured tool, an
/// error tool and an elicitation tool. Run them over a stream (<see cref="StdioHandler"/>, for <c>FakeSandboxSession.StdioHandler</c>)
/// or over HTTP (<see cref="McpHttpFixture"/>).
/// </summary>
public static class McpFixtures
{
    /// <summary>A 1×1 transparent PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <summary>Calls of every tool, as <c>name: arguments</c>, in order.</summary>
    public static McpServerTool[] Tools(ConcurrentQueue<string>? calls = null)
    {
        void Log(string name, object? args) => calls?.Enqueue($"{name}: {JsonSerializer.Serialize(args)}");
        return
        [
            McpServerTool.Create((string text) => { Log("echo", text); return text; },
                new() { Name = "echo", Description = "Echoes the text back.", ReadOnly = true, OpenWorld = false }),
            McpServerTool.Create((string path) => { Log("delete_item", path); return $"Deleted {path}."; },
                new() { Name = "delete_item", Description = "Deletes an item.", ReadOnly = false, Destructive = true }),
            McpServerTool.Create((string key, string value) => { Log("set_value", new { key, value }); return $"{key}={value}"; },
                new() { Name = "set_value", Description = "Sets a value; repeating it changes nothing.", ReadOnly = false, Destructive = false, Idempotent = true }),
            McpServerTool.Create((string query) => { Log("search_web", query); return $"Results for {query}"; },
                new() { Name = "search_web", Description = "Searches the web.", ReadOnly = true, OpenWorld = true }),
            McpServerTool.Create((string note) => { Log("plain", note); return $"Noted: {note}"; },
                new() { Name = "plain", Description = "A tool without annotations." }),
            McpServerTool.Create(() =>
            {
                Log("image", null);
                return new CallToolResult { Content = [new TextContentBlock { Text = "A tiny image." }, ImageContentBlock.FromBytes(Png, "image/png")] };
            }, new() { Name = "image", Description = "Returns an image.", ReadOnly = true }),
            McpServerTool.Create((int a, int b) =>
            {
                Log("add", new { a, b });
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = (a + b).ToString(System.Globalization.CultureInfo.InvariantCulture) }],
                    StructuredContent = JsonSerializer.SerializeToElement(new { sum = a + b }),
                };
            }, new() { Name = "add", Description = "Adds two numbers.", ReadOnly = true }),
            McpServerTool.Create(() =>
            {
                Log("fail", null);
                return new CallToolResult { Content = [new TextContentBlock { Text = "It failed on purpose." }], IsError = true };
            }, new() { Name = "fail", Description = "Always fails.", ReadOnly = true }),
            McpServerTool.Create(async (string question, McpServer server, CancellationToken ct) =>
            {
                Log("ask", question);
                var result = await server.ElicitAsync(new ElicitRequestParams
                {
                    Message = question,
                    RequestedSchema = new ElicitRequestParams.RequestSchema
                    {
                        Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                        {
                            ["answer"] = new ElicitRequestParams.StringSchema { Description = "Your answer" },
                        },
                        Required = ["answer"],
                    },
                }, ct);
                return result.Action == "accept" && result.Content is { } content && content.TryGetValue("answer", out var answer)
                    ? $"The user said: {answer}"
                    : $"The user chose: {result.Action}";
            }, new() { Name = "ask", Description = "Asks the user a question.", ReadOnly = true }),
        ];
    }

    public static McpServerOptions Options(ConcurrentQueue<string>? calls = null)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "otomo-fixture", Version = "1.0.0" },
            ToolCollection = [],
        };
        foreach (var tool in Tools(calls))
        {
            options.ToolCollection.Add(tool);
        }
        return options;
    }

    /// <summary>A <c>/v1/stdio</c> process for <c>FakeSandboxSession.StdioHandler</c>: an SDK server on the stream until the client closes.</summary>
    public static Func<StdioSpec, Stream, CancellationToken, Task> StdioHandler(ConcurrentQueue<string>? calls = null) => async (_, stream, ct) =>
    {
        var transport = new StreamServerTransport(stream, stream);
        await using var server = McpServer.Create(transport, Options(calls));
        await server.RunAsync(ct);
    };
}

/// <summary>
/// An MCP server over streamable HTTP on <c>127.0.0.1</c> with the fixture tools at <c>/mcp</c>. Optionally requires
/// <c>Authorization: Bearer {token}</c>; records the headers of every request.
/// </summary>
public sealed class McpHttpFixture : IAsyncDisposable
{
    private readonly WebApplication _app;

    private McpHttpFixture(WebApplication app, Uri endpoint)
    {
        _app = app;
        Endpoint = endpoint;
    }

    public Uri Endpoint { get; }

    public ConcurrentQueue<IHeaderDictionary> Requests { get; } = new();

    /// <summary>When set, requests without this bearer token get 401.</summary>
    public string? RequiredBearer { get; set; }

    public static Task<McpHttpFixture> StartAsync(CancellationToken ct = default) => StartAsync(0, ct);

    /// <summary>Starts on <paramref name="port"/> (0: any free port); the e2e mock process uses a fixed one.</summary>
    public static async Task<McpHttpFixture> StartAsync(int port, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, port));
        builder.Logging.ClearProviders();
        McpHttpFixture? self = null;
        var calls = new ConcurrentQueue<string>();
        // Stateful sessions: server-to-client requests (elicitation) need one; new-revision clients downgrade to them.
        builder.Services.AddMcpServer(o =>
        {
            o.ServerInfo = new Implementation { Name = "otomo-http-fixture", Version = "1.0.0" };
        }).WithHttpTransport(o => o.SessionMode = ModelContextProtocol.AspNetCore.HttpServerSessionMode.Stateful).WithTools(McpFixtures.Tools(calls));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            self?.Requests.Enqueue(new HeaderDictionary(context.Request.Headers.ToDictionary(h => h.Key, h => h.Value)));
            if (self?.RequiredBearer is { } token && context.Request.Headers.Authorization.ToString() != "Bearer " + token)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        app.MapMcp("/mcp");
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new McpHttpFixture(app, new Uri(address.TrimEnd('/') + "/mcp")) { _calls = calls };
        return self;
    }

    private ConcurrentQueue<string> _calls = new();

    /// <summary>The tool calls the server handled, in order.</summary>
    public IReadOnlyList<string> ToolCalls => [.. _calls];

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
