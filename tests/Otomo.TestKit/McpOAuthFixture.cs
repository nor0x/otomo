using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Otomo.TestKit;

/// <summary>
/// An OAuth-protected MCP server on <c>127.0.0.1</c> (spec 13 §6.3, MC-06): protected resource metadata, an authorization
/// server with dynamic client registration, authorization code + PKCE (S256) and refresh tokens, and the fixture tools at
/// <c>/mcp</c> for valid access tokens. <c>/authorize</c> approves at once and redirects with the code.
/// </summary>
public sealed class McpOAuthFixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, (string Challenge, string RedirectUri, string ClientId)> _codes = new();
    private readonly ConcurrentDictionary<string, string> _accessTokens = new();
    private readonly ConcurrentDictionary<string, string> _refreshTokens = new();
    private int _counter;

    private McpOAuthFixture(WebApplication app, Uri baseUri)
    {
        _app = app;
        BaseUri = baseUri;
    }

    public Uri BaseUri { get; }

    public Uri Endpoint => new(BaseUri, "/mcp");

    private int _registrations;
    private int _codeExchanges;
    private int _refreshes;

    public int Registrations => _registrations;
    public int CodeExchanges => _codeExchanges;
    public int Refreshes => _refreshes;

    /// <summary>Refresh requests get <c>invalid_grant</c>.</summary>
    public bool RefreshFails { get; set; }

    /// <summary>Lifetime of new access tokens in seconds.</summary>
    public int AccessTokenLifetime { get; set; } = 3600;

    /// <summary>Makes every issued access token invalid (as if it expired).</summary>
    public void ExpireAccessTokens() => _accessTokens.Clear();

    public IReadOnlyCollection<string> ValidAccessTokens => [.. _accessTokens.Keys];

    public static async Task<McpOAuthFixture> StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddMcpServer(o => o.ServerInfo = new Implementation { Name = "otomo-oauth-fixture", Version = "1.0.0" })
            .WithHttpTransport().WithTools(McpFixtures.Tools());
        var app = builder.Build();
        McpOAuthFixture? self = null;
        string Base() => self!.BaseUri.ToString().TrimEnd('/');

        app.MapGet("/.well-known/oauth-protected-resource/{**rest}", () => Results.Json(new Dictionary<string, object>
        {
            ["resource"] = Base() + "/mcp",
            ["authorization_servers"] = new[] { Base() },
            ["scopes_supported"] = new[] { "mcp" },
            ["bearer_methods_supported"] = new[] { "header" },
        }));
        app.MapGet("/.well-known/oauth-authorization-server/{**rest}", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = Base(),
            ["authorization_endpoint"] = Base() + "/authorize",
            ["token_endpoint"] = Base() + "/token",
            ["registration_endpoint"] = Base() + "/register",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["scopes_supported"] = new[] { "mcp" },
        }));
        app.MapPost("/register", async (HttpContext context) =>
        {
            Interlocked.Increment(ref self!._registrations);
            var body = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body);
            var redirects = body.RootElement.TryGetProperty("redirect_uris", out var r) ? r.Clone() : default;
            return Results.Json(new Dictionary<string, object?>
            {
                ["client_id"] = "client-" + Interlocked.Increment(ref self._counter),
                ["client_id_issued_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["redirect_uris"] = redirects.ValueKind == System.Text.Json.JsonValueKind.Undefined ? null : redirects,
                ["token_endpoint_auth_method"] = "none",
                ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                ["response_types"] = new[] { "code" },
            }, statusCode: StatusCodes.Status201Created);
        });
        app.MapGet("/authorize", (HttpContext context) =>
        {
            var q = context.Request.Query;
            if (q["response_type"] != "code" || q["code_challenge_method"] != "S256" || string.IsNullOrEmpty(q["code_challenge"]) || string.IsNullOrEmpty(q["redirect_uri"]))
            {
                return Results.BadRequest("invalid authorization request");
            }
            var code = "code-" + Interlocked.Increment(ref self!._counter);
            self._codes[code] = (q["code_challenge"]!, q["redirect_uri"]!, q["client_id"]!);
            var separator = q["redirect_uri"].ToString().Contains('?', StringComparison.Ordinal) ? "&" : "?";
            return Results.Redirect($"{q["redirect_uri"]}{separator}code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(q["state"].ToString())}");
        });
        app.MapPost("/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            string Issue()
            {
                var access = "at-" + Interlocked.Increment(ref self!._counter);
                var refresh = "rt-" + Interlocked.Increment(ref self._counter);
                self._accessTokens[access] = refresh;
                self._refreshTokens[refresh] = access;
                return System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["access_token"] = access,
                    ["token_type"] = "Bearer",
                    ["expires_in"] = self.AccessTokenLifetime,
                    ["refresh_token"] = refresh,
                    ["scope"] = "mcp",
                });
            }
            switch (form["grant_type"].ToString())
            {
                case "authorization_code":
                    {
                        if (!self!._codes.TryRemove(form["code"].ToString(), out var grant) || grant.RedirectUri != form["redirect_uri"])
                        {
                            return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                        }
                        var verifier = form["code_verifier"].ToString();
                        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                        if (challenge != grant.Challenge)
                        {
                            return Results.Json(new { error = "invalid_grant", error_description = "PKCE verification failed" }, statusCode: 400);
                        }
                        Interlocked.Increment(ref self._codeExchanges);
                        return Results.Content(Issue(), "application/json");
                    }
                case "refresh_token":
                    {
                        Interlocked.Increment(ref self!._refreshes);
                        if (self.RefreshFails || !self._refreshTokens.TryRemove(form["refresh_token"].ToString(), out var old))
                        {
                            return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                        }
                        self._accessTokens.TryRemove(old, out _);
                        return Results.Content(Issue(), "application/json");
                    }
                default:
                    return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
            }
        });
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                var header = context.Request.Headers.Authorization.ToString();
                if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || !self!._accessTokens.ContainsKey(header["Bearer ".Length..]))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Base()}/.well-known/oauth-protected-resource/mcp\", scope=\"mcp\"";
                    return;
                }
            }
            await next(context);
        });
        app.MapMcp("/mcp");
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new McpOAuthFixture(app, new Uri(address.TrimEnd('/') + "/"));
        return self;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
