using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Runtime.Tools.Builtin;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>
/// The SSRF guard shared by <c>web_fetch</c> and knowledge "Add URL" (spec 11 KN-04): private, loopback, link-local and
/// metadata destinations are refused on every connection, including after redirects and when DNS answers change.
/// </summary>
public sealed class PublicHttpFetcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers from a table; a name can give a different answer on each lookup (DNS rebinding).</summary>
    private sealed class ScriptedResolver : IHostResolver
    {
        private readonly Dictionary<string, Queue<IPAddress[]>> _answers = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Lookups { get; } = [];

        public ScriptedResolver Answer(string host, params string[][] answers)
        {
            _answers[host] = new Queue<IPAddress[]>(answers.Select(a => a.Select(IPAddress.Parse).ToArray()));
            return this;
        }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Lookups.Add(host);
            if (IPAddress.TryParse(host, out var ip))
            {
                return Task.FromResult(new[] { ip });
            }
            if (_answers.TryGetValue(host, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(queue.Count > 1 ? queue.Dequeue() : queue.Peek());
            }
            return Task.FromResult(Array.Empty<IPAddress>());
        }
    }

    /// <summary>The test server listens on 127.0.0.1: these tests treat only that address as public.</summary>
    private static bool OnlyTestServerIsPublic(IPAddress address) => !address.Equals(IPAddress.Loopback);

    private static PublicHttpFetcher Fetcher(IHostResolver resolver, Func<IPAddress, bool>? isPrivate = null) =>
        new(Options.Create(new RuntimeOptions()), resolver, TimeProvider.System, isPrivate ?? OnlyTestServerIsPublic);

    private static Task<FetchedContent> GetAsync(PublicHttpFetcher fetcher, string url, long maxBytes = 1_000_000) =>
        fetcher.GetAsync(new Uri(url), maxBytes, TimeSpan.FromSeconds(10), Ct);

    private static Func<HttpContext, Task> Redirect(string location) => http =>
    {
        http.Response.StatusCode = StatusCodes.Status302Found;
        http.Response.Headers.Location = location;
        http.Response.Headers.Connection = "close"; // the next hop needs a new connection, so a new address check
        return Task.CompletedTask;
    };

    private static Func<HttpContext, Task> Page(string html) => async http =>
    {
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.Connection = "close";
        await http.Response.WriteAsync(html, http.RequestAborted);
    };

    [Fact]
    public async Task A_public_page_is_fetched()
    {
        await using var server = await MockHttpServer.StartAsync(Ct);
        server.Handlers["/page"] = Page("<h1>Hello</h1>");
        using var fetcher = Fetcher(new ScriptedResolver());

        var page = await GetAsync(fetcher, server.Url("/page"));

        page.IsSuccess.ShouldBeTrue();
        page.MediaType.ShouldBe("text/html");
        Encoding.UTF8.GetString(page.Body).ShouldBe("<h1>Hello</h1>");
    }

    [Theory]
    [InlineData("http://127.0.0.1:9/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://10.0.0.1/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[::ffff:169.254.169.254]/")]
    public async Task Private_loopback_link_local_and_metadata_addresses_are_refused(string url)
    {
        using var fetcher = new PublicHttpFetcher(Options.Create(new RuntimeOptions()), new ScriptedResolver(), TimeProvider.System);

        var error = await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, url));

        error.ErrorCode.ShouldBe("blocked_destination");
    }

    [Fact]
    public async Task A_redirect_to_the_metadata_address_is_refused()
    {
        await using var server = await MockHttpServer.StartAsync(Ct);
        server.Handlers["/start"] = Redirect("http://169.254.169.254/latest/meta-data/iam/");
        using var fetcher = Fetcher(new ScriptedResolver());

        var error = await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, server.Url("/start")));

        error.ErrorCode.ShouldBe("blocked_destination");
        error.Message.ShouldContain("169.254.169.254");
        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_redirect_to_a_name_that_resolves_to_a_private_address_is_refused()
    {
        await using var server = await MockHttpServer.StartAsync(Ct);
        server.Handlers["/start"] = Redirect($"http://intranet.test:{server.BaseUrl.Port}/secret");
        var resolver = new ScriptedResolver().Answer("intranet.test", ["10.1.2.3"]);
        using var fetcher = Fetcher(resolver);

        var error = await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, server.Url("/start")));

        error.ErrorCode.ShouldBe("blocked_destination");
        resolver.Lookups.ShouldContain("intranet.test");
        server.Requests.Select(r => r.Path).ShouldBe(["/start"]);
    }

    [Fact]
    public async Task Dns_rebinding_between_connections_is_refused()
    {
        await using var server = await MockHttpServer.StartAsync(Ct);
        var port = server.BaseUrl.Port;
        server.Handlers["/start"] = Redirect($"http://rebind.test:{port}/page");
        server.Handlers["/page"] = Page("internal secrets");
        // First lookup: the public test server. Every later lookup: a private address.
        var resolver = new ScriptedResolver().Answer("rebind.test", ["127.0.0.1"], ["127.0.0.2"]);
        using var fetcher = Fetcher(resolver);

        var error = await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, $"http://rebind.test:{port}/start"));

        error.ErrorCode.ShouldBe("blocked_destination");
        error.Message.ShouldContain("127.0.0.2");
        resolver.Lookups.ShouldBe(["rebind.test", "rebind.test"]);
        server.Requests.Select(r => r.Path).ShouldBe(["/start"]);
    }

    [Fact]
    public async Task A_name_with_public_and_private_answers_is_refused()
    {
        await using var server = await MockHttpServer.StartAsync(Ct);
        var resolver = new ScriptedResolver().Answer("mixed.test", ["127.0.0.1", "192.168.0.10"]);
        using var fetcher = Fetcher(resolver);

        var error = await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, $"http://mixed.test:{server.BaseUrl.Port}/"));

        error.ErrorCode.ShouldBe("blocked_destination");
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Bodies_over_the_limit_and_non_http_urls_are_refused()
    {
        await using var server = await MockHttpServer.StartAsync(Ct);
        server.Handlers["/big"] = Page(new string('x', 5000));
        using var fetcher = Fetcher(new ScriptedResolver());

        (await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, server.Url("/big"), maxBytes: 1000))).ErrorCode.ShouldBe("response_too_large");
        (await Should.ThrowAsync<OtomoException>(() => GetAsync(fetcher, "file:///etc/passwd"))).ErrorCode.ShouldBe("invalid_url");
    }
}
