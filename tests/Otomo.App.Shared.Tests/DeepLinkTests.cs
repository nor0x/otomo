using System.Buffers.Text;
using System.Text;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary><see cref="DeepLink"/>: which <c>otomo://</c> links the app accepts (spec 21 §6.5, D42, D16).</summary>
public sealed class DeepLinkTests
{
    private static string PairLink(string url, string code = "K7QP-M3XD") =>
        $"otomo://pair?url={Base64Url.EncodeToString(Encoding.UTF8.GetBytes(url))}&code={code}";

    [Theory]
    [InlineData("otomo://open?route=/inbox", "/inbox")]
    [InlineData("otomo://open/?route=/inbox", "/inbox")]
    [InlineData("OTOMO://open?route=/inbox", "/inbox")]
    [InlineData("  otomo://open?route=/inbox \n", "/inbox")]
    [InlineData("otomo://open?route=%2Fagents%2Fa%2Fthreads%2Fb%3Fx%3D1", "/agents/a/threads/b?x=1")]
    [InlineData("otomo://open?route=/agents/a/threads/b&utm=1", "/agents/a/threads/b")]
    [InlineData("otomo://open?route=/", "/")]
    public void Open_links_with_an_app_route_are_accepted(string text, string route)
    {
        var link = DeepLink.Parse(text).ShouldBeOfType<DeepLink.Open>();

        link.Route.ShouldBe(route);
        link.ToSpaRoute().ShouldBe(route);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("otomo://open")]
    [InlineData("otomo://open?route=")]
    [InlineData("otomo://open?route=inbox")]
    [InlineData("otomo://open?route=//evil.example")]
    [InlineData("otomo://open?route=/%5Cevil.example")]
    [InlineData("otomo://open?route=https://evil.example/")]
    [InlineData("otomo://open?route=javascript:alert(1)")]
    [InlineData("otomo://open?route=/a+b")]
    [InlineData("otomo://open?route=/a%20b")]
    [InlineData("otomo://open?route=/a%0Ab")]
    [InlineData("otomo://open?route=/a&route=/b")]
    [InlineData("otomo://open/inbox?route=/inbox")]
    [InlineData("otomo://user@open?route=/inbox")]
    [InlineData("otomo://open:8080?route=/inbox")]
    [InlineData("otomo:open?route=/inbox")]
    [InlineData("https://open?route=/inbox")]
    [InlineData("otomo://settings?route=/inbox")]
    [InlineData("otomo://evil.example?route=/inbox")]
    public void Other_links_are_refused(string? text) => DeepLink.Parse(text).ShouldBeNull();

    [Fact]
    public void Links_longer_than_the_limit_are_refused()
    {
        var route = "/" + new string('a', 2047);
        DeepLink.Parse("otomo://open?route=" + route).ShouldNotBeNull();
        DeepLink.Parse("otomo://open?route=" + route + "&x=" + new string('x', DeepLink.MaxLength)).ShouldBeNull();
    }

    [Fact]
    public void A_pairing_link_as_the_server_writes_it_is_accepted_and_rebuilt_from_its_parts()
    {
        var link = DeepLink.Parse(PairLink("https://otomo.example/base/") + "&extra=<script>").ShouldBeOfType<DeepLink.Pair>();

        link.ServerUrl.ShouldBe("https://otomo.example/base");
        link.Code.ShouldBe("K7QP-M3XD");
        link.ToLink().ShouldBe(PairLink("https://otomo.example/base"));
        link.ToSpaRoute().ShouldBe("/connect?pair=" + Uri.EscapeDataString(PairLink("https://otomo.example/base")));
        SpaRoute.IsValid(link.ToSpaRoute()).ShouldBeTrue();
    }

    [Fact]
    public void A_pairing_link_to_a_private_http_address_is_accepted_the_bridge_asks_for_confirmation_later()
    {
        DeepLink.Parse(PairLink("http://192.168.1.20:5280")).ShouldBeOfType<DeepLink.Pair>().ServerUrl.ShouldBe("http://192.168.1.20:5280");
    }

    [Theory]
    [InlineData("ftp://otomo.example")]
    [InlineData("https://user:pw@otomo.example")]
    [InlineData("https://otomo.example/?token=1")]
    [InlineData("https://otomo.example/#x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("otomo.example")]
    [InlineData("")]
    public void A_pairing_link_with_a_bad_server_url_is_refused(string url) => DeepLink.Parse(PairLink(url)).ShouldBeNull();

    [Theory]
    [InlineData("abc")]
    [InlineData("K7QP M3XD")]
    [InlineData("K7QP_M3XD")]
    [InlineData("<script>")]
    [InlineData("123456789012345678901234567890123")]
    public void A_pairing_link_with_a_bad_code_is_refused(string code) => DeepLink.Parse(PairLink("https://otomo.example", code)).ShouldBeNull();

    [Theory]
    [InlineData("otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl+&code=K7QP-M3XD")]
    [InlineData("otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl===&code=K7QP-M3XD")]
    [InlineData("otomo://pair?url=_w&code=K7QP-M3XD")]
    [InlineData("otomo://pair?code=K7QP-M3XD")]
    [InlineData("otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl")]
    [InlineData("otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&code=K7QP-M3XD")]
    public void A_pairing_link_whose_url_is_not_base64url_utf8_is_refused(string text) => DeepLink.Parse(text).ShouldBeNull();

    [Fact]
    public void Open_links_round_trip_through_OpenLink()
    {
        var link = DeepLink.OpenLink("/agents/a/threads/b?x=1&y=2");

        link.ShouldBe("otomo://open?route=%2Fagents%2Fa%2Fthreads%2Fb%3Fx%3D1%26y%3D2");
        DeepLink.Parse(link).ShouldBe(new DeepLink.Open("/agents/a/threads/b?x=1&y=2"));
        DeepLink.OpenLink("//evil.example").ShouldBeNull();
        DeepLink.OpenLink(null).ShouldBeNull();
    }
}
