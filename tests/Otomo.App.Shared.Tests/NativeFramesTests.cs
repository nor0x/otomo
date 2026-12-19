using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// D73: the frame route of the native web hosts serves only script block frames and artifact files of the active server,
/// fetched with its token, and every answer starts with <c>sandbox allow-scripts</c>.
/// </summary>
public sealed class NativeFramesTests
{
    private const string Origin = "app://0.0.0.1";
    private const string Pack = "01900000-0000-7000-8000-000000000001";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData($"app://0.0.0.1/_frame/api/home/blocks/{Pack}/3/radar/frame", $"/api/home/blocks/{Pack}/3/radar/frame")]
    [InlineData($"app://0.0.0.1/_frame/api/artifacts/{Pack}/versions/2/files/index.html", $"/api/artifacts/{Pack}/versions/2/files/index.html")]
    [InlineData($"app://0.0.0.1/_frame/api/artifacts/{Pack}/versions/2/files/css/my%20site.css", $"/api/artifacts/{Pack}/versions/2/files/css/my%20site.css")]
    [InlineData($"app://0.0.0.1/_frame/api/home/blocks/{Pack}/3/radar/frame?x=1", null)]
    [InlineData($"app://0.0.0.1/_frame/api/artifacts/{Pack}/versions/2/files/%2e%2e/%2e%2e/secrets", null)]
    [InlineData($"app://0.0.0.1/_frame/api/artifacts/{Pack}/versions/2/files/a%2Fb", null)]
    [InlineData("app://0.0.0.1/_frame/api/files/01900000-0000-7000-8000-000000000001", null)]
    [InlineData("app://0.0.0.1/_frame/api/auth/me", null)]
    [InlineData($"app://0.0.0.2/_frame/api/home/blocks/{Pack}/3/radar/frame", null)]
    [InlineData($"app://0.0.0.1/api/home/blocks/{Pack}/3/radar/frame", null)]
    public void Serves_only_block_frames_and_artifact_files(string url, string? expected) =>
        NativeFrames.ServerPath(url, Origin).ShouldBe(expected);

    [Fact]
    public void The_route_is_the_hosts_even_for_paths_it_refuses()
    {
        NativeFrames.IsFrameRequest("app://0.0.0.1/_frame/api/auth/me", Origin).ShouldBeTrue();
        NativeFrames.IsFrameRequest("app://0.0.0.1/agents", Origin).ShouldBeFalse();
        NativeFrames.IsFrameRequest("blob:app://0.0.0.1/_frame/x", Origin).ShouldBeFalse();
    }

    [Fact]
    public async Task Fetches_with_the_token_and_puts_the_sandbox_first()
    {
        HttpRequestMessage? seen = null;
        var frames = Create(request =>
        {
            seen = request;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<p>radar</p>", Encoding.UTF8, "text/html") };
            response.Headers.TryAddWithoutValidation("Content-Security-Policy", "sandbox allow-scripts; default-src 'none'");
            return response;
        });

        var answer = await frames.FetchAsync($"/api/home/blocks/{Pack}/3/radar/frame", Ct);

        seen!.RequestUri!.ToString().ShouldBe($"http://127.0.0.1:5391/base/api/home/blocks/{Pack}/3/radar/frame");
        seen.Headers.Authorization!.ToString().ShouldBe("Bearer ote_secret");
        answer.Status.ShouldBe(200);
        answer.ContentType.ShouldStartWith("text/html");
        Encoding.UTF8.GetString(answer.Body).ShouldBe("<p>radar</p>");
        answer.ContentSecurityPolicy.ShouldBe("sandbox allow-scripts, sandbox allow-scripts; default-src 'none'");
    }

    [Fact]
    public async Task Keeps_an_escaped_path_as_it_is()
    {
        Uri? seen = null;
        var frames = Create(request =>
        {
            seen = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("x") };
        });
        var answer = await frames.FetchAsync($"/api/artifacts/{Pack}/versions/2/files/my%20site.css", Ct);
        seen!.AbsoluteUri.ShouldEndWith("/files/my%20site.css");
        answer.ContentSecurityPolicy.ShouldBe(NativeFrames.SandboxPolicy);
    }

    [Fact]
    public async Task Refusals_redirects_and_large_answers_come_back_as_sandboxed_text()
    {
        var refused = await Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound)).FetchAsync($"/api/home/blocks/{Pack}/3/radar/frame", Ct);
        refused.Status.ShouldBe(404);
        refused.ContentType.ShouldStartWith("text/plain");
        refused.ContentSecurityPolicy.ShouldBe(NativeFrames.SandboxPolicy);

        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("https://evil.example/");
        (await Create(_ => redirect).FetchAsync($"/api/home/blocks/{Pack}/3/radar/frame", Ct)).Status.ShouldBe(502);

        var large = await Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[NativeFrames.MaxBytes + 1]) })
            .FetchAsync($"/api/artifacts/{Pack}/versions/2/files/big.bin", Ct);
        large.Status.ShouldBe(502);

        var offline = new NativeFrames(new HttpClient(new Handler(_ => throw new HttpRequestException("down"))), Connected(), new BridgeFakes.TestPlatform(), NullLogger<NativeFrames>.Instance);
        (await offline.FetchAsync($"/api/home/blocks/{Pack}/3/radar/frame", Ct)).Status.ShouldBe(502);

        var none = new NativeFrames(new HttpClient(new Handler(_ => throw new InvalidOperationException())), new ActiveConnection(), new BridgeFakes.TestPlatform(), NullLogger<NativeFrames>.Instance);
        (await none.FetchAsync($"/api/home/blocks/{Pack}/3/radar/frame", Ct)).Status.ShouldBe(503);
    }

    private static ActiveConnection Connected()
    {
        var connection = new ActiveConnection();
        connection.Set(new NativeConnection("http://127.0.0.1:5391/base/", "ote_secret", "local"));
        return connection;
    }

    private static NativeFrames Create(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new HttpClient(new Handler(answer)), Connected(), new BridgeFakes.TestPlatform(), NullLogger<NativeFrames>.Instance);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
