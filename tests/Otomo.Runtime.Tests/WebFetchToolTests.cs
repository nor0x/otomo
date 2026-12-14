using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Knowledge;
using Otomo.Knowledge.Extraction;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Builtin;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-11: <c>web_fetch</c> with its SSRF guard, limits and conversions.</summary>
public sealed class WebFetchToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Resolves names from a table; IP literals resolve to themselves.</summary>
    private sealed class TableResolver(Dictionary<string, IPAddress[]>? table = null) : IHostResolver
    {
        public List<string> Lookups { get; } = [];

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Lookups.Add(host);
            return Task.FromResult(IPAddress.TryParse(host, out var ip) ? [ip] : table?.GetValueOrDefault(host) ?? []);
        }
    }

    /// <summary>A one-file HTTP server on 127.0.0.1 that answers every request with the same response.</summary>
    private sealed class TinyServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public TinyServer(string contentType, byte[] body, int status = 200)
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _requests);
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
                    var header = $"HTTP/1.1 {status} X\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);
                    await stream.WriteAsync(body, _stop.Token);
                }
            });
        }

        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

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

    private sealed class OwnedTool(WebFetchTool tool, PublicHttpFetcher fetcher) : IDisposable
    {
        public WebFetchTool Tool => tool;

        public void Dispose() => fetcher.Dispose();
    }

    private static OwnedTool Tool(IHostResolver? resolver = null, bool allowPrivate = false, long maxBytes = 10 * 1024 * 1024)
    {
        var options = Options.Create(new RuntimeOptions { WebFetch = new WebFetchOptions { AllowPrivateNetworks = allowPrivate, MaxBytes = maxBytes } });
        var fetcher = new PublicHttpFetcher(options, resolver ?? new TableResolver(), TestClock.Create());
        var extractor = new XbergDocumentExtractor(Options.Create(new KnowledgeOptions()), NullLogger<XbergDocumentExtractor>.Instance);
        return new OwnedTool(new WebFetchTool(options, fetcher, extractor), fetcher);
    }

    private static async Task<ToolResult> FetchAsync(OwnedTool tool, object args)
    {
        var invocation = new ToolInvocation(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
            new AgentConfig(), JsonSerializer.SerializeToElement(args), null!);
        return await tool.Tool.ExecuteAsync(invocation, Ct);
    }

    private static string Text(ToolResult result) => string.Join("\n", result.Content.Select(c => c.Text));

    [Fact]
    public async Task A_loopback_address_is_blocked_before_connecting()
    {
        await using var server = new TinyServer("text/plain", "secret"u8.ToArray());
        using var tool = Tool();

        var result = await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/admin" });

        result.Status.ShouldBe(ToolResultStatus.Error);
        Text(result).ShouldStartWith("Error (blocked_destination):");
        server.Requests.ShouldBe(0);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    public async Task A_hostname_that_resolves_to_a_private_address_is_blocked(string address)
    {
        var resolver = new TableResolver(new() { ["rebind.example.test"] = [IPAddress.Parse("93.184.216.34"), IPAddress.Parse(address)] });
        using var tool = Tool(resolver);

        var result = await FetchAsync(tool, new { url = "http://rebind.example.test/" });

        Text(result).ShouldStartWith("Error (blocked_destination):");
        Text(result).ShouldContain(address);
        resolver.Lookups.ShouldBe(["rebind.example.test"]);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void IsPrivate_classifies_addresses(string address, bool expected) =>
        WebFetchTool.IsPrivate(IPAddress.Parse(address)).ShouldBe(expected);

    [Fact]
    public async Task Invalid_urls_are_rejected()
    {
        using var tool = Tool();
        Text(await FetchAsync(tool, new { url = "ftp://example.com/file" })).ShouldStartWith("Error (invalid_url):");
        Text(await FetchAsync(tool, new { url = "not a url" })).ShouldStartWith("Error (invalid_url):");
    }

    [Fact]
    public async Task Private_networks_can_be_allowed_and_text_is_returned_with_a_header()
    {
        await using var server = new TinyServer("text/plain; charset=utf-8", Encoding.UTF8.GetBytes("hello from the server"));
        using var tool = Tool(allowPrivate: true);

        var result = await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/hello.txt" });

        result.Status.ShouldBe(ToolResultStatus.Ok, Text(result));
        var text = Text(result);
        text.ShouldContain($"URL: http://127.0.0.1:{server.Port}/hello.txt");
        text.ShouldContain("Status: 200");
        text.ShouldContain("Content-Type: text/plain");
        text.ShouldContain("hello from the server");
    }

    [Fact]
    public async Task Long_content_is_truncated_and_large_bodies_are_refused()
    {
        var body = Encoding.UTF8.GetBytes(new string('x', 5_000));
        await using var server = new TinyServer("text/plain", body);
        using (var tool = Tool(allowPrivate: true))
        {
            var text = Text(await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/", maxChars = 1000 }));
            text.ShouldContain("[truncated: 4000 more characters");
        }
        using (var small = Tool(allowPrivate: true, maxBytes: 1000))
        {
            Text(await FetchAsync(small, new { url = $"http://127.0.0.1:{server.Port}/" })).ShouldStartWith("Error (response_too_large):");
        }
    }

    [Fact]
    public async Task Binary_content_is_refused()
    {
        await using var server = new TinyServer("application/octet-stream", [0, 1, 2, 3]);
        using var tool = Tool(allowPrivate: true);
        Text(await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/blob" })).ShouldStartWith("Error (unsupported_content_type):");
    }

    [Fact]
    public async Task Html_is_converted_to_markdown_or_returned_raw_on_request()
    {
        const string html = "<html><head><title>T</title></head><body><h1>Big title</h1><p>Some <b>bold</b> text.</p></body></html>";
        await using var server = new TinyServer("text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
        using var tool = Tool(allowPrivate: true);

        Text(await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/", format = "html" })).ShouldContain("<h1>Big title</h1>");
        var markdown = Text(await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/" }));
        markdown.ShouldContain("# Big title");
        markdown.ShouldContain("**bold**");
        markdown.ShouldNotContain("<p>");
        var plain = Text(await FetchAsync(tool, new { url = $"http://127.0.0.1:{server.Port}/", format = "text" }));
        plain.ShouldContain("Big title");
        plain.ShouldNotContain("**bold**");
    }
}
