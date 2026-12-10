using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Persistence;
using Otomo.Server.Hosting;

namespace Otomo.Server.Auth;

/// <summary>
/// Authenticates <c>Bearer ote_...</c> as the owner, only in embedded mode (spec 03 §5.5).
/// In server mode the token is always rejected.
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
}
