using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Profiles;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public sealed class NativeBridgeDispatcherTests : IDisposable
{
    private readonly BridgeFakes _fakes = new();
    private readonly ActiveConnection _connection;
    private readonly BridgeFakes.FakeLauncher _launcher;
    private readonly NativeBridgeDispatcher _dispatcher;

    public NativeBridgeDispatcherTests()
    {
        _connection = _fakes.Connection;
        _launcher = _fakes.Launcher;
        _dispatcher = _fakes.Dispatcher;
    }

    public void Dispose() => _fakes.Dispose();

    private Task<string> Call(string request, CancellationToken ct) => _fakes.Call(request, ct);

    private static JsonElement Reply(string json) => JsonElement.Parse(json);

    private static string ErrorCode(string json) => Reply(json).GetProperty("error").GetProperty("code").GetString()!;

    [Fact]
    public async Task GetConnection_without_an_active_profile_returns_an_empty_base_url()
    {
        var reply = await Call("""{"method":"getConnection","args":null}""", TestContext.Current.CancellationToken);

        reply.ShouldBe("""{"result":{"baseUrl":"","token":null,"profileId":null}}""");
    }

    [Fact]
    public async Task GetConnection_returns_the_active_connection()
    {
        _connection.Set(new NativeConnection("http://127.0.0.1:5391", "ote_test", "local"));

        var result = Reply(await Call("""{"method":"getConnection"}""", TestContext.Current.CancellationToken)).GetProperty("result");

        result.GetProperty("baseUrl").GetString().ShouldBe("http://127.0.0.1:5391");
        result.GetProperty("token").GetString().ShouldBe("ote_test");
        result.GetProperty("profileId").GetString().ShouldBe("local");
    }

    [Theory]
    [InlineData("not json", "bad_request")]
    [InlineData("[]", "bad_request")]
    [InlineData("""{"args":{}}""", "bad_request")]
    [InlineData("""{"method":""}""", "bad_request")]
    [InlineData("""{"method":"pushState"}""", "unknown_method")]
    [InlineData("""{"method":"onDeepLink"}""", "unknown_method")]
    [InlineData("""{"method":"GetConnection"}""", "unknown_method")]
    [InlineData("""{"method":"constructor"}""", "unknown_method")]
    public async Task Malformed_requests_and_unknown_methods_get_an_error(string request, string code) =>
        ErrorCode(await Call(request, TestContext.Current.CancellationToken)).ShouldBe(code);

    [Fact]
    public async Task Requests_over_the_limit_are_refused()
    {
        var padding = new string('a', NativeBridgeDispatcher.MaxRequestLength);
        var request = "{\"method\":\"openExternal\",\"args\":{\"url\":\"https://example.com/" + padding + "\"}}";

        ErrorCode(await Call(request, TestContext.Current.CancellationToken)).ShouldBe("bad_request");
        _launcher.Opened.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"method":"getConnection"}""")]
    [InlineData("""{"key":"","method":"getConnection"}""")]
    [InlineData("""{"key":"guess","method":"getConnection"}""")]
    [InlineData("""{"key":null,"method":"getConnection"}""")]
    public async Task Requests_without_the_bridge_key_are_refused(string request)
    {
        _connection.Set(new NativeConnection("http://127.0.0.1:5391", "ote_test", "local"));

        var reply = await _dispatcher.DispatchAsync(request, TestContext.Current.CancellationToken);

        ErrorCode(reply).ShouldBe("forbidden");
        reply.ShouldNotContain("ote_test");
    }

    [Fact]
    public void The_bridge_key_is_random_per_dispatcher()
    {
        var other = new NativeBridgeDispatcher(_fakes.Target, NullLogger<NativeBridgeDispatcher>.Instance);
        _dispatcher.Key.Length.ShouldBe(43);
        _dispatcher.Key.ShouldNotBe(other.Key);
    }

    [Fact]
    public async Task OpenExternal_hands_web_urls_to_the_launcher()
    {
        var reply = await Call("""{"method":"openExternal","args":{"url":"https://example.com/docs?q=1"}}""", TestContext.Current.CancellationToken);

        reply.ShouldBe("""{"result":null}""");
        _launcher.Opened.ShouldBe([new Uri("https://example.com/docs?q=1")]);
    }

    [Theory]
    [InlineData("""{"method":"openExternal","args":{"url":"javascript:alert(1)"}}""")]
    [InlineData("""{"method":"openExternal","args":{"url":"file:///etc/passwd"}}""")]
    [InlineData("""{"method":"openExternal","args":{"url":"/relative"}}""")]
    [InlineData("""{"method":"openExternal","args":{"url":42}}""")]
    [InlineData("""{"method":"openExternal","args":{}}""")]
    [InlineData("""{"method":"openExternal","args":"https://example.com"}""")]
    [InlineData("""{"method":"openExternal"}""")]
    public async Task OpenExternal_refuses_anything_but_web_and_mail_urls(string request)
    {
        ErrorCode(await Call(request, TestContext.Current.CancellationToken)).ShouldBe("invalid_argument");
        _launcher.Opened.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failing_call_answers_internal_error_without_the_exception_message()
    {
        _launcher.Failure = new InvalidOperationException("secret detail");

        var reply = await Call("""{"method":"openExternal","args":{"url":"https://example.com"}}""", TestContext.Current.CancellationToken);

        ErrorCode(reply).ShouldBe("internal_error");
        reply.ShouldNotContain("secret detail");
    }

    [Fact]
    public async Task A_cancelled_call_answers_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        ErrorCode(await Call("""{"method":"getConnection"}""", cts.Token)).ShouldBe("cancelled");
    }
}
