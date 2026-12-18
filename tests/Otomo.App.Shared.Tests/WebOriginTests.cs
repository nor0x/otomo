using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class WebOriginTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5391/api/meta?x=1", "http://127.0.0.1:5391")]
    [InlineData("https://Otomo.Example.com/", "https://otomo.example.com")]
    [InlineData("https://otomo.example.com:443/a", "https://otomo.example.com")]
    [InlineData("https://user:secret@otomo.example.com/", "https://otomo.example.com")]
    [InlineData("http://[::1]:8080", "http://[::1]:8080")]
    public void Of_gives_scheme_host_and_port(string url, string origin) =>
        WebOrigin.Of(new Uri(url)).ShouldBe(origin);

    [Theory]
    [InlineData("app://0.0.0.1/")]
    [InlineData("ftp://example.com/")]
    [InlineData("file:///etc/passwd")]
    public void Of_is_null_for_other_schemes(string url) => WebOrigin.Of(new Uri(url)).ShouldBeNull();

    [Theory]
    [InlineData("app://0.0.0.1/agents/1?x=2#y", "app://0.0.0.1")]
    [InlineData("blob:app://0.0.0.1/6c1f1d3e-9d", "app://0.0.0.1")]
    [InlineData("https://example.com/path", "https://example.com")]
    public void OfNavigation_handles_custom_schemes_and_blobs(string url, string origin) =>
        WebOrigin.OfNavigation(url).ShouldBe(origin);

    [Theory]
    [InlineData("about:blank")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("app://0.0.0.1@evil.example/")]
    [InlineData("not a url")]
    public void OfNavigation_is_null_without_a_plain_host(string url) => WebOrigin.OfNavigation(url).ShouldBeNull();
}
