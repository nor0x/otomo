using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Otomo.Server.Auth;

public static class OtomoAuth
{
    public const string PolicyScheme = "Otomo";
    public const string DeviceScheme = "DeviceToken";
    public const string EmbeddedScheme = "Embedded";
    public const string DeviceIdClaim = "otomo:device_id";
    public const string DeviceTokenPrefix = "otd_";
    public const string EmbeddedTokenPrefix = "ote_";
}

/// <summary>Token generation, hashing and extraction (spec 03 §5.5).</summary>
public static class AuthTokens
{
    /// <summary><paramref name="prefix"/> + 32 random bytes, base64url.</summary>
    public static string Generate(string prefix) => prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>SHA-256 hex; device tokens are stored only as this hash.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>
    /// The bearer token from <c>Authorization</c>, or from <c>access_token</c> on <c>/hubs/*</c> and <c>/ws/*</c>
    /// (browsers cannot set headers on WebSocket requests).
    /// </summary>
    public static string? GetBearerToken(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = header["Bearer ".Length..].Trim();
            return token.Length > 0 ? token : null;
        }
        var path = context.Request.Path;
        if (path.StartsWithSegments("/hubs") || path.StartsWithSegments("/ws"))
        {
            var query = context.Request.Query["access_token"].ToString();
            return query.Length > 0 ? query : null;
        }
        return null;
    }
}

public static class ClaimsPrincipalExtensions
{
    public static Guid? GetUserId(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true)
        {
            return null;
        }
        return Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    }

    public static Guid? GetDeviceId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(OtomoAuth.DeviceIdClaim), out var id) ? id : null;

    /// <summary><c>cookie</c>, <c>device</c> or <c>embedded</c>.</summary>
    public static string GetAuthKind(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.Identity?.AuthenticationType switch
        {
            OtomoAuth.DeviceScheme => "device",
            OtomoAuth.EmbeddedScheme => "embedded",
            _ => "cookie",
        };
    }
}
