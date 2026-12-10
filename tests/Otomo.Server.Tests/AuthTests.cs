using System.Net;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-03: setup, login, logout, me, setup gate.</summary>
public sealed class AuthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Routes_are_blocked_until_setup_and_meta_says_so()
    {
        await using var app = new OtomoAppFactory();
        using var client = app.CreateWebClient();

        var meta = await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct);
        meta!.NeedsSetup.ShouldBeTrue();
        meta.Mode.ShouldBe("server");
        meta.ApiVersion.ShouldBe(1);

        await (await client.GetAsync("/api/me", Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "setup_required");
        await (await client.PostAsJsonAsync("/api/auth/login", new { email = "a@b.c", password = "x" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Forbidden, "setup_required");
    }

    [Fact]
    public async Task Setup_works_once_and_signs_the_owner_in()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var me = await client.GetFromJsonAsync<MeResponse>("/api/me", Ct);
        me!.Email.ShouldBe(OtomoAppFactory.OwnerEmail);
        me.AuthKind.ShouldBe("cookie");
        me.HasPassword.ShouldBeTrue();

        (await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct))!.NeedsSetup.ShouldBeFalse();
        await (await client.PostAsJsonAsync("/api/setup", new { displayName = "Again", email = "x@example.com", password = "password123" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "already_set_up");
    }

    [Fact]
    public async Task Setup_validates_the_request()
    {
        await using var app = new OtomoAppFactory();
        using var client = app.CreateWebClient();
        var problem = await (await client.PostAsJsonAsync("/api/setup", new { displayName = "", email = "not-an-email", password = "short" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "validation_failed");
        problem.Errors!.Keys.ShouldBe(["displayName", "email", "password"], ignoreOrder: true);
    }

    [Fact]
    public async Task Setup_requires_the_setup_token_when_configured()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Auth:SetupToken"] = "let-me-in" });
        using var client = app.CreateWebClient();
        (await client.GetFromJsonAsync<MetaResponse>("/api/meta", Ct))!.SetupTokenRequired.ShouldBeTrue();

        var body = new { displayName = "Owner", email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword };
        await (await client.PostAsJsonAsync("/api/setup", body, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "setup_token_invalid");

        client.DefaultRequestHeaders.Add("X-Otomo-Setup-Token", "let-me-in");
        (await client.PostAsJsonAsync("/api/setup", body, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Login_sets_a_cookie_and_logout_clears_it()
    {
        await using var app = new OtomoAppFactory();
        using (await app.AuthenticatedClientAsync()) { }

        using var client = app.CreateWebClient();
        await (await client.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = "wrong password" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = OtomoAppFactory.OwnerPassword, rememberMe = true }, Ct);
        login.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        login.Headers.GetValues("Set-Cookie").ShouldContain(c => c.StartsWith("otomo.auth=", StringComparison.Ordinal) && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        (await client.GetAsync("/api/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsync("/api/auth/logout", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync("/api/me", Ct)).ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task Login_is_rate_limited()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Auth:RateLimitPerMinute"] = "3" });
        using (await app.AuthenticatedClientAsync()) { }
        using var client = app.CreateWebClient();
        var body = new { email = OtomoAppFactory.OwnerEmail, password = "wrong password" };
        // Setup used one of the 3 permits of this client IP.
        for (var i = 0; i < 2; i++)
        {
            (await client.PostAsJsonAsync("/api/auth/login", body, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        await (await client.PostAsJsonAsync("/api/auth/login", body, Ct)).ShouldBeProblemAsync(HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task Password_can_be_changed_with_the_current_password()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        await (await client.PutAsJsonAsync("/api/me/password", new { currentPassword = "nope nope", newPassword = "new password 1" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "validation_failed");
        (await client.PutAsJsonAsync("/api/me/password", new { currentPassword = OtomoAppFactory.OwnerPassword, newPassword = "new password 1" }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var fresh = app.CreateWebClient();
        (await fresh.PostAsJsonAsync("/api/auth/login", new { email = OtomoAppFactory.OwnerEmail, password = "new password 1" }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }
}

public sealed record MetaResponse(string ServerVersion, int ApiVersion, int MinClientApiVersion, string Mode, bool NeedsSetup, bool SetupTokenRequired);

public sealed record MeResponse(Guid UserId, string DisplayName, string? Email, Guid WorkspaceId, string AuthKind, bool HasPassword);
