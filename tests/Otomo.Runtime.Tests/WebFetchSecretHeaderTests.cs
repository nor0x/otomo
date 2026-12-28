using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Knowledge;
using Otomo.Knowledge.Extraction;
using Otomo.Runtime.SessionSecrets;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Builtin;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>SS-06: <c>{{secret:NAME}}</c> in <c>web_fetch</c> headers (spec 30 §6.5).</summary>
public sealed class WebFetchSecretHeaderTests
{
    private const string Value = "sample-header-value-for-fetch-tests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Thread = Guid.CreateVersion7();
    private static readonly Guid Agent = Guid.CreateVersion7();

    /// <summary>
    /// An HTTP server on 127.0.0.1 that records each request's path and headers. <c>/redirect-other</c> redirects to the
    /// same server under the name <c>localhost</c> (another origin), <c>/redirect-same</c> to <c>/landing</c>.
    /// </summary>
    private sealed class RecordingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public ConcurrentQueue<(string Path, Dictionary<string, string> Headers)> Requests { get; } = new();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public RecordingServer()
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var head = new StringBuilder();
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = await stream.ReadAsync(buffer, _stop.Token);
                        if (n == 0)
                        {
                            break;
                        }
                        head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }
                    var lines = head.ToString().Split("\r\n");
                    var path = lines[0].Split(' ')[1];
                    var headers = lines.Skip(1).Where(l => l.Contains(':', StringComparison.Ordinal))
                        .Select(l => l.Split(':', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
                    Requests.Enqueue((path, headers));
                    var response = path switch
                    {
                        "/redirect-other" => $"HTTP/1.1 302 Found\r\nLocation: http://localhost:{Port}/landing\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                        "/redirect-same" => "HTTP/1.1 302 Found\r\nLocation: /landing\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                        _ => "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok",
                    };
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopped.
            }
            _stop.Dispose();
        }
    }

    private sealed class LocalResolver : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult(IPAddress.TryParse(host, out var ip) ? [ip] : host == "localhost" ? [IPAddress.Loopback] : Array.Empty<IPAddress>());
    }

    private sealed class Setup : IDisposable
    {
        public required WebFetchTool Tool { get; init; }
        public required PublicHttpFetcher Fetcher { get; init; }
        public required SessionSecretStore Store { get; init; }

        public void Dispose()
        {
            Fetcher.Dispose();
            Store.Dispose();
        }
    }

    private static Setup Create()
    {
        var options = Options.Create(new RuntimeOptions { WebFetch = new WebFetchOptions { AllowPrivateNetworks = true } });
        var clock = TestClock.Create();
        var fetcher = new PublicHttpFetcher(options, new LocalResolver(), clock);
        var services = new ServiceCollection().AddSingleton<IEventPublisher>(new BrowserLeaseTests.RecordingEvents()).BuildServiceProvider();
        var store = new SessionSecretStore(clock, Options.Create(new SessionSecretOptions()), services.GetRequiredService<IServiceScopeFactory>());
        var extractor = new XbergDocumentExtractor(Options.Create(new KnowledgeOptions()), NullLogger<XbergDocumentExtractor>.Instance);
        return new Setup { Tool = new WebFetchTool(options, fetcher, extractor, store), Fetcher = fetcher, Store = store };
    }

    private static void Provide(Setup setup, string[] hosts, string name = "API_TOKEN", string value = Value, Guid? agent = null)
    {
        var now = TestClock.Create().GetUtcNow();
        setup.Store.Set(new SessionSecretInfo(name, Thread, agent ?? Agent, Guid.CreateVersion7(), now, now.AddHours(1), hosts), Encoding.UTF8.GetBytes(value));
    }

    private static async Task<ToolResult> FetchAsync(Setup setup, object args)
    {
        var invocation = new ToolInvocation(Guid.CreateVersion7(), Guid.CreateVersion7(), Thread, Agent, new AgentConfig(), JsonSerializer.SerializeToElement(args), null!);
        return await setup.Tool.ExecuteAsync(invocation, Ct);
    }

    private static string Text(ToolResult result) => string.Join("\n", result.Content.Select(c => c.Text));

    [Fact]
    public async Task The_secret_is_filled_in_for_an_allowed_host()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, ["127.0.0.1"]);

        var result = await FetchAsync(setup, new
        {
            url = $"http://127.0.0.1:{server.Port}/user",
            headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:API_TOKEN}}", ["Accept"] = "text/plain" },
        });

        result.Status.ShouldBe(ToolResultStatus.Ok, Text(result));
        var request = server.Requests.ShouldHaveSingleItem();
        request.Headers["Authorization"].ShouldBe($"Bearer {Value}");
        request.Headers["Accept"].ShouldBe("text/plain");
    }

    [Theory]
    [InlineData("api.example.com")]
    [InlineData("*.127.0.0.1")]
    public async Task Another_host_is_refused_and_nothing_is_sent(string allowed)
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, [allowed]);

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/", headers = new Dictionary<string, string> { ["X-Key"] = "{{secret:API_TOKEN}}" } });

        Text(result).ShouldStartWith("Error (secret_host_not_allowed):");
        Text(result).ShouldNotContain(Value);
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_secret_without_allowed_hosts_is_never_sent()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, []);

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/", headers = new Dictionary<string, string> { ["X-Key"] = "{{secret:API_TOKEN}}" } });

        Text(result).ShouldStartWith("Error (secret_host_not_allowed):");
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_redirect_to_another_origin_drops_the_secret_header_and_keeps_the_others()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, ["127.0.0.1"]);
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:API_TOKEN}}", ["X-Plain"] = "kept" };

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/redirect-other", headers });

        result.Status.ShouldBe(ToolResultStatus.Ok, Text(result));
        Text(result).ShouldContain($"URL: http://localhost:{server.Port}/landing");
        var requests = server.Requests.ToList();
        requests.Select(r => r.Path).ShouldBe(["/redirect-other", "/landing"]);
        requests[0].Headers["Authorization"].ShouldBe($"Bearer {Value}");
        requests[1].Headers.ShouldNotContainKey("Authorization");
        requests[1].Headers["X-Plain"].ShouldBe("kept");
    }

    [Fact]
    public async Task A_redirect_on_the_same_origin_keeps_the_secret_header()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, ["127.0.0.1"]);

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/redirect-same", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:API_TOKEN}}" } });

        result.Status.ShouldBe(ToolResultStatus.Ok, Text(result));
        server.Requests.Select(r => r.Headers.GetValueOrDefault("Authorization")).ShouldBe([$"Bearer {Value}", $"Bearer {Value}"]);
    }

    [Fact]
    public async Task Unknown_secrets_and_other_agents_secrets_are_not_available()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, ["127.0.0.1"], name: "GUEST_TOKEN", agent: Guid.CreateVersion7());

        foreach (var name in new[] { "API_TOKEN", "GUEST_TOKEN" })
        {
            var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/", headers = new Dictionary<string, string> { ["X-Key"] = $"{{{{secret:{name}}}}}" } });
            Text(result).ShouldStartWith("Error (secret_not_available):");
        }
        server.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Host", "example.com")]
    [InlineData("Content-Length", "5")]
    [InlineData("Bad Name", "x")]
    [InlineData("X-Split", "a\r\nX-Injected: b")]
    public async Task Reserved_names_and_bad_values_are_refused(string name, string value)
    {
        await using var server = new RecordingServer();
        using var setup = Create();

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/", headers = new Dictionary<string, string> { [name] = value } });

        Text(result).ShouldStartWith("Error (invalid_header):");
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_multi_line_secret_is_not_sent_in_a_header()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, ["127.0.0.1"], value: "line-one-of-value\nline-two-of-value");

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/", headers = new Dictionary<string, string> { ["X-Key"] = "{{secret:API_TOKEN}}" } });

        Text(result).ShouldStartWith("Error (secret_not_usable_in_header):");
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_placeholder_in_the_url_is_left_as_text_and_the_result_says_so()
    {
        await using var server = new RecordingServer();
        using var setup = Create();
        Provide(setup, ["127.0.0.1"]);

        var result = await FetchAsync(setup, new { url = $"http://127.0.0.1:{server.Port}/q?key={{{{secret:API_TOKEN}}}}" });

        result.Status.ShouldBe(ToolResultStatus.Ok, Text(result));
        Text(result).ShouldStartWith("Note: {{secret:…}} placeholders are filled in only in headers");
        server.Requests.ShouldHaveSingleItem().Path.ShouldNotContain(Value);
    }
}
