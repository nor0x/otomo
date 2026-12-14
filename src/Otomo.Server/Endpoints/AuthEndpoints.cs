using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Hosting;

namespace Otomo.Server.Endpoints;

internal static class AuthEndpoints
{
    public const string SetupTokenHeader = "X-Otomo-Setup-Token";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/setup", SetupAsync)
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth).WithValidation()
            .WithName("Setup_Create").WithTags("Auth")
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status403Forbidden);

        var auth = app.MapGroup("/api/auth").WithTags("Auth");
        auth.MapPost("/login", LoginAsync)
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth).WithValidation()
            .WithName("Auth_Login").ProducesProblem(StatusCodes.Status401Unauthorized);
        auth.MapPost("/logout", LogoutAsync).WithName("Auth_Logout");
        auth.MapPost("/confirm", ConfirmAsync)
            .RequireRateLimiting(RateLimits.Auth).WithValidation()
            .WithName("Auth_Confirm").ProducesProblem(StatusCodes.Status401Unauthorized);
        auth.MapPost("/token", CreateTokenAsync)
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth).WithValidation()
            .WithName("Auth_Token").ProducesProblem(StatusCodes.Status401Unauthorized);

        var me = app.MapGroup("/api/me").WithTags("Auth");
        me.MapGet("", GetMeAsync).WithName("Me_Get");
        me.MapPut("/password", ChangePasswordAsync).WithValidation().WithName("Me_ChangePassword")
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static async Task<Created<MeDto>> SetupAsync(
        SetupRequest request,
        HttpContext http,
        OtomoDbContext db,
        UserManager<User> users,
        SignInManager<User> signIn,
        SetupState setup,
        IOptions<OtomoServerOptions> options,
        TimeProvider time,
        ILogger<SetupState> logger,
        CancellationToken ct)
    {
        var requiredToken = options.Value.Auth.SetupToken ?? setup.GeneratedSetupToken;
        if (requiredToken is not null)
        {
            var given = http.Request.Headers[SetupTokenHeader].ToString();
            if (!AuthTokens.FixedTimeEquals(given, requiredToken))
            {
                throw OtomoException.Forbidden("setup_token_invalid", $"Setup needs the {SetupTokenHeader} header with the setup token.");
            }
        }

        await setup.Lock.WaitAsync(ct);
        try
        {
            if (!await setup.NeedsSetupAsync(db, ct))
            {
                throw OtomoException.Conflict("already_set_up", "otomo is already set up.");
            }
            var user = new User { UserName = request.Email, Email = request.Email, DisplayName = request.DisplayName.Trim(), CreatedAt = time.GetUtcNow() };
            ThrowOnErrors(await users.CreateAsync(user, request.Password));
            db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = WellKnownIds.DefaultWorkspace, UserId = user.Id, Role = WorkspaceRole.Owner });
            await db.SaveChangesAsync(ct);
            setup.MarkSetUp();
            logger.LogInformation("Owner account created");

            await signIn.SignInAsync(user, isPersistent: false);
            return TypedResults.Created("/api/me", new MeDto(user.Id, user.DisplayName, user.Email, WellKnownIds.DefaultWorkspace, "cookie", true));
        }
        finally
        {
            setup.Lock.Release();
        }
    }

    private static async Task<NoContent> LoginAsync(LoginRequest request, UserManager<User> users, SignInManager<User> signIn, TimeProvider time)
    {
        var user = await users.FindByEmailAsync(request.Email.Trim()) ?? throw InvalidCredentials();
        var result = await signIn.PasswordSignInAsync(user, request.Password, request.RememberMe, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            throw InvalidCredentials();
        }
        user.LastLoginAt = time.GetUtcNow();
        await users.UpdateAsync(user);
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> LogoutAsync(HttpContext http, SignInManager<User> signIn)
    {
        if (http.User.GetAuthKind() == "cookie")
        {
            await signIn.SignOutAsync();
        }
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Fresh authentication (D35): checks the signed-in user's password (rate limited, counts towards lockout) and marks
    /// the session fresh for 10 minutes — the cookie is re-issued with the confirmation time, a device is remembered.
    /// </summary>
    private static async Task<Ok<AuthConfirmedDto>> ConfirmAsync(
        ConfirmRequest request, HttpContext http, UserManager<User> users, SignInManager<User> signIn, Reauthentication reauthentication)
    {
        var user = await RequireUserAsync(http, users);
        if (http.User.GetAuthKind() != "embedded")
        {
            var result = await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
            if (!result.Succeeded)
            {
                throw result.IsLockedOut
                    ? new OtomoException("locked_out", "Too many wrong passwords. Try again in a few minutes.", 429)
                    : new OtomoException("invalid_credentials", "The password is wrong.", 401);
            }
            if (http.User.GetAuthKind() == "device" && http.User.GetDeviceId() is { } device)
            {
                reauthentication.ConfirmDevice(device);
            }
            else
            {
                var current = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                await signIn.SignInWithClaimsAsync(user, current.Properties ?? new AuthenticationProperties(), [reauthentication.ClaimForNow()]);
            }
        }
        return TypedResults.Ok(new AuthConfirmedDto(reauthentication.WindowFromNow()));
    }

    private static async Task<Ok<DeviceTokenDto>> CreateTokenAsync(
        TokenRequest request, UserManager<User> users, SignInManager<User> signIn, OtomoDbContext db, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(request.Email.Trim()) ?? throw InvalidCredentials();
        var result = await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            throw InvalidCredentials();
        }
        return TypedResults.Ok(await DeviceEndpoints.CreateDeviceAsync(db, user.Id, request.DeviceName, request.Platform, ct));
    }

    private static async Task<Ok<MeDto>> GetMeAsync(HttpContext http, UserManager<User> users, CancellationToken ct)
    {
        var user = await RequireUserAsync(http, users);
        return TypedResults.Ok(new MeDto(
            user.Id, user.DisplayName, user.Email, WellKnownIds.DefaultWorkspace, http.User.GetAuthKind(), await users.HasPasswordAsync(user)));
    }

    private static async Task<NoContent> ChangePasswordAsync(ChangePasswordRequest request, HttpContext http, UserManager<User> users)
    {
        if (http.User.GetAuthKind() == "device")
        {
            throw OtomoException.Forbidden("device_not_allowed", "Change the password from the browser or the desktop app.");
        }
        var user = await RequireUserAsync(http, users);
        if (await users.HasPasswordAsync(user))
        {
            if (string.IsNullOrEmpty(request.CurrentPassword))
            {
                throw ValidationError("currentPassword", "The current password is required.");
            }
            var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
            if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch)))
            {
                throw ValidationError("currentPassword", "The current password is wrong.");
            }
            ThrowOnErrors(result);
        }
        else
        {
            ThrowOnErrors(await users.AddPasswordAsync(user, request.NewPassword));
        }
        return TypedResults.NoContent();
    }

    internal static async Task<User> RequireUserAsync(HttpContext http, UserManager<User> users)
    {
        var id = http.User.GetUserId() ?? throw new OtomoException("unauthenticated", "Sign in first.", 401);
        return await users.Users.FirstOrDefaultAsync(u => u.Id == id)
            ?? throw new OtomoException("unauthenticated", "The signed-in user no longer exists.", 401);
    }

    private static OtomoException InvalidCredentials() =>
        new("invalid_credentials", "The email or password is wrong.", 401);

    private static OtomoException ValidationError(string field, string message)
    {
        var error = OtomoException.Validation("validation_failed", message);
        error.Details["errors"] = new Dictionary<string, string[]> { [field] = [message] };
        return error;
    }

    private static void ThrowOnErrors(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            var messages = result.Errors.Select(e => e.Description).ToArray();
            var field = result.Errors.All(e => e.Code.StartsWith("Password", StringComparison.Ordinal)) ? "password" : "email";
            var error = OtomoException.Validation("validation_failed", string.Join(" ", messages));
            error.Details["errors"] = new Dictionary<string, string[]> { [field] = messages };
            throw error;
        }
    }
}
