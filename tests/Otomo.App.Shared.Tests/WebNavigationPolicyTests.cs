using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class WebNavigationPolicyTests
{
    private string? _server;

    private WebNavigationPolicy Policy() => new("app://0.0.0.1", () => _server);

    [Theory]
    [InlineData("app://0.0.0.1/")]
    [InlineData("app://0.0.0.1/agents/1/threads/2?x=1")]
    [InlineData("blob:app://0.0.0.1/0b5f")]
    [InlineData("about:blank")]
    [InlineData("about:srcdoc")]
    public void The_bundled_origin_stays_in_the_web_view(string url) =>
        Policy().Decide(url, newWindow: false, userGesture: false).ShouldBe(NavigationDecision.Allow);

    [Fact]
    public void The_active_server_stays_in_the_web_view_only_while_it_is_active()
    {
        var policy = Policy();
        policy.Decide("http://127.0.0.1:5391/", false, false).ShouldBe(NavigationDecision.Block);

        _server = "http://127.0.0.1:5391";

        policy.Decide("http://127.0.0.1:5391/api/artifacts/1/versions/1/files/index.html", false, false).ShouldBe(NavigationDecision.Allow);
        policy.Decide("http://127.0.0.1:5392/", false, false).ShouldBe(NavigationDecision.Block);
        policy.AllowedOrigins().ShouldBe(["app://0.0.0.1", "http://127.0.0.1:5391"]);
    }

    [Theory]
    [InlineData("https://example.com/docs", false)]
    [InlineData("http://example.com/", false)]
    [InlineData("mailto:someone@example.com", false)]
    [InlineData("https://example.com/new-tab", true)]
    public void Other_pages_the_user_opens_go_to_the_external_browser(string url, bool newWindow) =>
        Policy().Decide(url, newWindow, userGesture: true).ShouldBe(NavigationDecision.OpenExternal);

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://example.com/popup")]
    public void Pages_never_open_the_external_browser_on_their_own(string url)
    {
        Policy().Decide(url, newWindow: false, userGesture: false).ShouldBe(NavigationDecision.Block);
        Policy().Decide(url, newWindow: true, userGesture: false).ShouldBe(NavigationDecision.Block);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("javascript:alert(1)")]
    [InlineData("vscode://open")]
    [InlineData("app://0.0.0.2/")]
    [InlineData("about:blank")]
    public void Other_schemes_are_blocked_even_when_the_user_clicks(string url) =>
        Policy().Decide(url, newWindow: url == "about:blank", userGesture: true).ShouldBe(NavigationDecision.Block);

    [Fact]
    public void A_new_window_on_an_allowed_origin_is_blocked() =>
        Policy().Decide("app://0.0.0.1/agents", newWindow: true, userGesture: true).ShouldBe(NavigationDecision.Block);
}
