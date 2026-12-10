using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Persistence;

namespace Otomo.Server.Auth;

/// <summary>Authenticates <c>Bearer otd_...</c> device tokens (spec 03 §5.5).</summary>
internal sealed class DeviceTokenHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    TimeProvider time)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private static readonly TimeSpan LastSeenDebounce = TimeSpan.FromMinutes(1);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = AuthTokens.GetBearerToken(Context);
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }
        if (!token.StartsWith(OtomoAuth.DeviceTokenPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.Fail("Unknown token type.");
        }

        var db = Context.RequestServices.GetRequiredService<OtomoDbContext>();
        var hash = AuthTokens.Hash(token);
        var device = await db.Devices.FirstOrDefaultAsync(d => d.TokenHash == hash, Context.RequestAborted);
        if (device is null || device.RevokedAt is not null)
        {
            return AuthenticateResult.Fail("The device token is invalid or revoked.");
        }
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == device.UserId, Context.RequestAborted);
        if (user is null)
        {
            return AuthenticateResult.Fail("The device's user no longer exists.");
        }

        var now = time.GetUtcNow();
        if (device.LastSeenAt is null || now - device.LastSeenAt >= LastSeenDebounce)
        {
            device.LastSeenAt = now;
            await db.SaveChangesAsync(Context.RequestAborted);
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.DisplayName),
                new Claim(OtomoAuth.DeviceIdClaim, device.Id.ToString()),
            ],
            OtomoAuth.DeviceScheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}
