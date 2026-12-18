using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Server.Endpoints;
using Otomo.Server.Mcp;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>MC-06: OAuth sign-in, token storage, refresh and needs-reauth against a local OAuth-protected MCP server (spec 13 §6.3).</summary>
public sealed class McpOAuthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(OtomoJson.Options, Ct))!;
    }

    /// <summary>The user opens the authorization URL; the fixture approves and redirects back to otomo's callback.</summary>
    private static async Task<Uri> SignInAsync(HttpClient client, Guid serverId)
    {
        var start = await ReadAsync<McpServerEndpoints.OAuthStartResult>(await client.PostAsJsonAsync($"/api/mcp-servers/{serverId}/oauth/start", new { }, Ct));
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var authorize = await browser.GetAsync(start.AuthorizationUrl, Ct);
        authorize.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var callback = authorize.Headers.Location!;
        callback.AbsolutePath.ShouldBe("/api/mcp-servers/oauth/callback");
        using var done = await client.GetAsync(callback.PathAndQuery, Ct);
        return done.RequestMessage!.RequestUri!;
    }

    private static async Task<McpTestResult> TestAsync(HttpClient client, Guid id) =>
        await ReadAsync<McpTestResult>(await client.PostAsJsonAsync($"/api/mcp-servers/{id}/test", new { }, OtomoJson.Options, Ct));

    private static async Task<string> StoredTokensAsync(OtomoAppFactory app, Guid serverId)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Persistence.OtomoDbContext>();
        var secretId = (await db.McpServers.AsNoTracking().SingleAsync(s => s.Id == serverId, Ct)).OAuthTokenSecretId!.Value;
        (await db.Secrets.AsNoTracking().SingleAsync(s => s.Id == secretId, Ct)).Kind.ShouldBe(SecretKind.OAuthToken);
        return await scope.ServiceProvider.GetRequiredService<ISecretStore>().RevealAsync(secretId, "test", Ct);
    }

    [Fact]
    public async Task Connect_stores_tokens_refreshes_them_and_asks_again_when_refresh_fails()
    {
        await using var fixture = await McpOAuthFixture.StartAsync(Ct);
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var server = await ReadAsync<McpServerDto>(await client.PostAsJsonAsync("/api/mcp-servers",
            new { name = "secure", transport = "Http", url = fixture.Endpoint.ToString(), auth = "OAuth" }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        (server.Status, server.OAuthConnected).ShouldBe(("needs_reauth", false));
        (await TestAsync(client, server.Id)).ErrorCode.ShouldBe("mcp_auth_required");

        var landed = await SignInAsync(client, server.Id);
        landed.PathAndQuery.ShouldBe($"/settings/mcp?oauth=connected&server={server.Id}");
        (fixture.Registrations, fixture.CodeExchanges).ShouldBe((1, 1));

        var connected = await ReadAsync<McpServerDto>(await client.GetAsync($"/api/mcp-servers/{server.Id}", Ct));
        (connected.Status, connected.OAuthConnected, connected.ToolCount).ShouldBe(("connected", true, 9));
        var stored = await StoredTokensAsync(app, server.Id);
        var accessToken = fixture.ValidAccessTokens.ShouldHaveSingleItem();
        stored.ShouldContain(accessToken);
        stored.ShouldContain("client-"); // the registered client is kept for refreshes
        (await client.GetStringAsync("/api/mcp-servers", Ct)).ShouldNotContain(accessToken);

        // Tools work with the stored token.
        (await TestAsync(client, server.Id)).Ok.ShouldBeTrue();

        // The access token expires: the SDK refreshes it and the new one is stored.
        fixture.ExpireAccessTokens();
        var afterExpiry = await TestAsync(client, server.Id);
        afterExpiry.Ok.ShouldBeTrue(afterExpiry.Error);
        fixture.Refreshes.ShouldBeGreaterThanOrEqualTo(1);
        var refreshed = fixture.ValidAccessTokens.ShouldHaveSingleItem();
        refreshed.ShouldNotBe(accessToken);
        (await StoredTokensAsync(app, server.Id)).ShouldContain(refreshed);

        // Refresh fails: the server needs a new sign-in.
        fixture.RefreshFails = true;
        fixture.ExpireAccessTokens();
        var failed = await TestAsync(client, server.Id);
        (failed.Ok, failed.ErrorCode).ShouldBe((false, "mcp_auth_required"));
        (await ReadAsync<McpServerDto>(await client.GetAsync($"/api/mcp-servers/{server.Id}", Ct))).Status.ShouldBe("needs_reauth");

        // Signing in again fixes it.
        fixture.RefreshFails = false;
        (await SignInAsync(client, server.Id)).Query.ShouldContain("oauth=connected");
        (await TestAsync(client, server.Id)).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task Callbacks_need_a_known_unused_state_and_tokens_can_be_forgotten()
    {
        await using var fixture = await McpOAuthFixture.StartAsync(Ct);
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var server = await ReadAsync<McpServerDto>(await client.PostAsJsonAsync("/api/mcp-servers",
            new { name = "secure", transport = "Http", url = fixture.Endpoint.ToString(), auth = "OAuth" }, OtomoJson.Options, Ct), HttpStatusCode.Created);

        using (var forged = await client.GetAsync("/api/mcp-servers/oauth/callback?code=x&state=forged", Ct))
        {
            forged.RequestMessage!.RequestUri!.Query.ShouldBe("?oauth=error&reason=oauth_state_invalid");
        }

        var start = await ReadAsync<McpServerEndpoints.OAuthStartResult>(await client.PostAsJsonAsync($"/api/mcp-servers/{server.Id}/oauth/start", new { }, Ct));
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var callback = (await browser.GetAsync(start.AuthorizationUrl, Ct)).Headers.Location!;
        (await client.GetAsync(callback.PathAndQuery, Ct)).RequestMessage!.RequestUri!.Query.ShouldContain("oauth=connected");
        (await client.GetAsync(callback.PathAndQuery, Ct)).RequestMessage!.RequestUri!.Query.ShouldBe("?oauth=error&reason=oauth_state_invalid"); // used once

        // A denied sign-in.
        var second = await ReadAsync<McpServerEndpoints.OAuthStartResult>(await client.PostAsJsonAsync($"/api/mcp-servers/{server.Id}/oauth/start", new { }, Ct));
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(second.AuthorizationUrl).Query)["state"].ToString();
        (await client.GetAsync($"/api/mcp-servers/oauth/callback?error=access_denied&state={Uri.EscapeDataString(state)}", Ct))
            .RequestMessage!.RequestUri!.Query.ShouldBe("?oauth=error&reason=oauth_denied");

        // Forget.
        int secretsBefore;
        await using (var db = app.CreateDbContext())
        {
            secretsBefore = await db.Secrets.CountAsync(Ct);
        }
        (await client.DeleteAsync($"/api/mcp-servers/{server.Id}/oauth", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var forgotten = await ReadAsync<McpServerDto>(await client.GetAsync($"/api/mcp-servers/{server.Id}", Ct));
        (forgotten.OAuthConnected, forgotten.Status).ShouldBe((false, "needs_reauth"));
        await using (var db = app.CreateDbContext())
        {
            (await db.Secrets.CountAsync(Ct)).ShouldBe(secretsBefore - 1);
        }

        // OAuth must be the server's auth type.
        var plain = await ReadAsync<McpServerDto>(await client.PostAsJsonAsync("/api/mcp-servers",
            new { name = "plain", transport = "Http", url = fixture.Endpoint.ToString() }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        var refused = await client.PostAsJsonAsync($"/api/mcp-servers/{plain.Id}/oauth/start", new { }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString().ShouldBe("oauth_not_enabled");
    }
}
