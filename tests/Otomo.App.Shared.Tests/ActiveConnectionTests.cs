using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Profiles;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class ActiveConnectionTests
{
    [Fact]
    public void Has_no_connection_until_one_is_set()
    {
        var active = new ActiveConnection();
        active.Current.ShouldBeNull();
        active.ServerOrigin.ShouldBeNull();

        active.Set(new NativeConnection("https://otomo.example.com/base/", "otd_x", "p1"));
        active.ServerOrigin.ShouldBe("https://otomo.example.com");

        active.Clear();
        active.Current.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("/relative")]
    [InlineData("app://0.0.0.1")]
    [InlineData("ftp://example.com")]
    public void Refuses_base_urls_that_are_not_http(string baseUrl) =>
        Should.Throw<ArgumentException>(() => new ActiveConnection().Set(new NativeConnection(baseUrl, null, null)));

    [Fact]
    public void The_token_stays_out_of_ToString() =>
        new NativeConnection("http://127.0.0.1:1", "ote_secret", "local").ToString().ShouldNotContain("ote_secret");

    [Fact]
    public void The_app_version_is_the_informational_version() =>
        OtomoAppVersion.Informational.ShouldStartWith("0.1.0");
}
