using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Persistence;
using Otomo.Server.Hosting;

namespace Otomo.Server.Auth;

/// <summary>
/// Authenticates <c>Bearer ote_...</c> as the owner, only in embedded mode and only from a client on this computer
/// (spec 03 §5.5, D47). In server mode the token is always rejected. While the desktop app lets other devices connect,
/// the server listens on every interface (spec 21 NA-11), so the token alone must not be enough.
/// </summary>
internal sealed class EmbeddedTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<OtomoServerOptions> server)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = AuthTokens.GetBearerToken(Context);
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }
        var expected = server.Value.Auth.EmbeddedToken;
        if (server.Value.Mode != OtomoHostMode.Embedded || string.IsNullOrEmpty(expected))
        {
            return AuthenticateResult.Fail("Embedded tokens are only accepted in embedded mode.");
        }
        if (!IsLoopbackClient(Context))
        {
            return AuthenticateResult.Fail("Embedded tokens are accepted only from this computer.");
        }
        if (!AuthTokens.FixedTimeEquals(token, expected))
        {
            return AuthenticateResult.Fail("The embedded token is invalid.");
        }

        var db = Context.RequestServices.GetRequiredService<OtomoDbContext>();
        var ownerId = await SetupState.FindOwnerIdAsync(db, Context.RequestAborted);
        if (ownerId is null)
        {
            return AuthenticateResult.Fail("The owner does not exist yet.");
        }
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, ownerId.Value.ToString())], OtomoAuth.EmbeddedScheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <summary>
    /// The connection comes from a loopback address (127.0.0.0/8, ::1, or IPv4-mapped 127.x). An unknown address (a
    /// Unix socket, a host that sets none) is not loopback. Embedded mode never honors forwarded headers (D47), so this
    /// is the TCP peer.
    /// </summary>
    internal static bool IsLoopbackClient(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return false;
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return IPAddress.IsLoopback(address);
    }
}
