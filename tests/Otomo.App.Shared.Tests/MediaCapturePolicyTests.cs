using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>The microphone rule of the web hosts (spec 29 SP-09).</summary>
public class MediaCapturePolicyTests
{
    private string? _server = "https://otomo.example.com";

    private WebNavigationPolicy Navigation() => new("app://0.0.0.1", () => _server);

    [Theory]
    [InlineData("app://0.0.0.1")]
    [InlineData("app://0.0.0.1/")]
    [InlineData("https://otomo.example.com")]
    [InlineData("https://OTOMO.example.com:443")]
    [InlineData("https://otomo.example.com/agents/1")]
    public void The_spa_may_use_the_microphone(string origin) =>
        MediaCapturePolicy.Allows(Navigation(), origin, audio: true, video: false).ShouldBeTrue();

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("https://otomo.example.com:8443")]
    [InlineData("http://otomo.example.com")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData(null)]
    public void Other_origins_and_opaque_frames_may_not(string? origin) =>
        MediaCapturePolicy.Allows(Navigation(), origin, audio: true, video: false).ShouldBeFalse();

    [Fact]
    public void Only_audio_is_granted()
    {
        MediaCapturePolicy.Allows(Navigation(), "app://0.0.0.1", audio: true, video: true).ShouldBeFalse();
        MediaCapturePolicy.Allows(Navigation(), "app://0.0.0.1", audio: false, video: true).ShouldBeFalse();
        MediaCapturePolicy.Allows(Navigation(), "app://0.0.0.1", audio: false, video: false).ShouldBeFalse();
    }

    [Fact]
    public void A_server_that_is_no_longer_active_loses_the_microphone()
    {
        var navigation = Navigation();
        MediaCapturePolicy.Allows(navigation, "https://otomo.example.com", true, false).ShouldBeTrue();
        _server = "https://other.example.com";
        MediaCapturePolicy.Allows(navigation, "https://otomo.example.com", true, false).ShouldBeFalse();
    }
}
