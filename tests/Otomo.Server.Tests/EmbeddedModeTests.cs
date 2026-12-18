using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-05: embedded mode auto-owner and embedded token.</summary>
public sealed class EmbeddedModeTests
{
    private const string Token = "ote_test-embedded-token";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Embedded_mode_creates_the_owner_and_accepts_the_token()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Mode"] = "Embedded", ["Otomo:Auth:EmbeddedToken"] = Token });
        using var client = app.CreateClient();

        var meta = await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct);
        meta!.Mode.ShouldBe("embedded");
        meta.NeedsSetup.ShouldBeFalse();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var me = await client.GetFromJsonAsync<MeResponse>("/api/me", Ct);
        me!.AuthKind.ShouldBe("embedded");
        me.HasPassword.ShouldBeFalse();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "ote_wrong");
        (await client.GetAsync("/api/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Embedded_owner_can_set_a_password_without_a_current_one()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Mode"] = "Embedded", ["Otomo:Auth:EmbeddedToken"] = Token });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        (await client.PutAsJsonAsync("/api/me/password", new { newPassword = "a long password" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<MeResponse>("/api/me", Ct))!.HasPassword.ShouldBeTrue();
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.10.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("10.77.0.1", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("100.100.77.1", false)]
    [InlineData("::ffff:192.168.1.20", false)]
    [InlineData("fe80::1", false)]
    public async Task Embedded_token_is_accepted_only_from_loopback_clients(string remote, bool accepted)
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Mode"] = "Embedded", ["Otomo:Auth:EmbeddedToken"] = Token });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        client.DefaultRequestHeaders.Add(OtomoAppFactory.RemoteAddressHeader, remote);
        var response = await client.GetAsync("/api/me", Ct);
        if (accepted)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        else
        {
            await response.ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
        }
    }

    [Fact]
    public async Task Shutdown_is_refused_to_a_client_on_another_machine()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Mode"] = "Embedded", ["Otomo:Auth:EmbeddedToken"] = Token });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        client.DefaultRequestHeaders.Add(OtomoAppFactory.RemoteAddressHeader, "192.168.1.20");
        (await client.PostAsync("/api/internal/shutdown", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Device_tokens_work_from_other_machines_in_embedded_mode()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Mode"] = "Embedded", ["Otomo:Auth:EmbeddedToken"] = Token });
        using var desktop = app.CreateClient();
        desktop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        desktop.DefaultRequestHeaders.Add("X-Otomo-Client", "test");
        var pairing = await (await desktop.PostAsJsonAsync("/api/devices/pairing", new { }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        using var phone = app.CreateClient();
        phone.DefaultRequestHeaders.Add(OtomoAppFactory.RemoteAddressHeader, "192.168.1.20");
        phone.DefaultRequestHeaders.Add("X-Otomo-Client", "android");
        var paired = await phone.PostAsJsonAsync("/api/devices/pair", new { code = pairing.GetProperty("code").GetString(), deviceName = "Phone", platform = "Android" }, Ct);
        paired.StatusCode.ShouldBe(HttpStatusCode.OK);
        var device = await paired.Content.ReadFromJsonAsync<JsonElement>(Ct);
        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", device.GetProperty("token").GetString());
        (await phone.GetFromJsonAsync<MeResponse>("/api/me", Ct))!.AuthKind.ShouldBe("device");
    }

    [Fact]
    public async Task Forwarded_headers_are_ignored_in_embedded_mode()
    {
        await using var app = new OtomoAppFactory(new()
        {
            ["Otomo:Mode"] = "Embedded",
            ["Otomo:Auth:EmbeddedToken"] = Token,
            ["Otomo:Proxy:Trusted"] = "true",
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        // A client on another machine that claims to be this computer.
        client.DefaultRequestHeaders.Add(OtomoAppFactory.RemoteAddressHeader, "192.168.1.20");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        (await client.GetAsync("/api/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void The_public_base_url_flag_sets_the_pairing_links_url()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
        Hosting.CommandLine.Apply(configuration, ["--public-base-url", "http://192.168.1.10:5280"], host: null);
        configuration["Otomo:PublicBaseUrl"].ShouldBe("http://192.168.1.10:5280");
    }

    [Fact]
    public async Task The_pairing_link_carries_the_public_base_url()
    {
        await using var app = new OtomoAppFactory(new()
        {
            ["Otomo:Mode"] = "Embedded",
            ["Otomo:Auth:EmbeddedToken"] = Token,
            ["Otomo:PublicBaseUrl"] = "http://192.168.1.10:5280",
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        client.DefaultRequestHeaders.Add("X-Otomo-Client", "test");
        var pairing = await (await client.PostAsJsonAsync("/api/devices/pairing", new { }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var link = new Uri(pairing.GetProperty("qrPayload").GetString()!);
        var url = System.Web.HttpUtility.ParseQueryString(link.Query)["url"]!;
        System.Text.Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(url)).ShouldBe("http://192.168.1.10:5280");
    }

    [Fact]
    public async Task Embedded_token_is_rejected_in_server_mode()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Auth:EmbeddedToken"] = Token });
        using (await app.AuthenticatedClientAsync()) { }
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        await (await client.GetAsync("/api/me", Ct)).ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task Shutdown_endpoint_does_not_exist_in_server_mode()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        (await client.PostAsync("/api/internal/shutdown", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
