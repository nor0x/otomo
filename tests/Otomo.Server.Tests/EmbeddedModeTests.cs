using System.Net;
using System.Net.Http.Headers;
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
