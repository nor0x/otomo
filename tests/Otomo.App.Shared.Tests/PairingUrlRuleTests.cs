using Otomo.App.Shared.Profiles;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public sealed class PairingUrlRuleTests
{
    [Theory]
    [InlineData("https://otomo.example", PairingUrlKind.Https)]
    [InlineData("https://8.8.8.8:8443/otomo", PairingUrlKind.Https)]
    [InlineData("http://127.0.0.1:5280", PairingUrlKind.LoopbackHttp)]
    [InlineData("http://127.10.0.1", PairingUrlKind.LoopbackHttp)]
    [InlineData("http://localhost:5280", PairingUrlKind.LoopbackHttp)]
    [InlineData("http://LOCALHOST", PairingUrlKind.LoopbackHttp)]
    [InlineData("http://[::1]:5280", PairingUrlKind.LoopbackHttp)]
    [InlineData("http://10.1.2.3", PairingUrlKind.PrivateHttp)]
    [InlineData("http://172.16.0.1", PairingUrlKind.PrivateHttp)]
    [InlineData("http://172.31.255.255", PairingUrlKind.PrivateHttp)]
    [InlineData("http://192.168.178.20:5280", PairingUrlKind.PrivateHttp)]
    [InlineData("http://100.64.0.1", PairingUrlKind.PrivateHttp)]
    [InlineData("http://100.127.255.254", PairingUrlKind.PrivateHttp)]
    [InlineData("http://169.254.10.10", PairingUrlKind.PrivateHttp)]
    [InlineData("http://[fd00::1]", PairingUrlKind.PrivateHttp)]
    [InlineData("http://[fe80::1]", PairingUrlKind.PrivateHttp)]
    [InlineData("http://[::ffff:192.168.1.1]", PairingUrlKind.PrivateHttp)]
    [InlineData("http://172.32.0.1", PairingUrlKind.Refused)]
    [InlineData("http://100.128.0.1", PairingUrlKind.Refused)]
    [InlineData("http://192.169.0.1", PairingUrlKind.Refused)]
    [InlineData("http://8.8.8.8", PairingUrlKind.Refused)]
    [InlineData("http://[2001:db8::1]", PairingUrlKind.Refused)]
    [InlineData("http://otomo.example", PairingUrlKind.Refused)]
    [InlineData("http://nas.local", PairingUrlKind.Refused)]
    [InlineData("http://localhost.evil.example", PairingUrlKind.Refused)]
    [InlineData("ws://127.0.0.1", PairingUrlKind.Refused)]
    [InlineData("file:///etc/passwd", PairingUrlKind.Refused)]
    public void Classifies_urls(string url, PairingUrlKind kind) => PairingUrlRule.Classify(new Uri(url)).ShouldBe(kind);

    [Theory]
    [InlineData("https://otomo.example/", "https://otomo.example")]
    [InlineData("https://Otomo.Example:443/otomo/", "https://otomo.example/otomo")]
    [InlineData("http://127.0.0.1:5280", "http://127.0.0.1:5280")]
    public void Base_urls_lose_the_trailing_slash(string url, string expected) => PairingUrlRule.BaseUrl(new Uri(url)).ShouldBe(expected);
}
