using System.Buffers.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Server.Api;
using Otomo.Server.Auth;

namespace Otomo.Server.Endpoints;

/// <summary>
/// Passkeys (spec 03 §5.5, API-11, D57): optional passwordless sign-in in the browser with ASP.NET Core Identity's
/// WebAuthn support. The ceremonies keep their state in Identity's short-lived two-factor cookie, so they work for
/// cookie sessions only: the native apps' bundled origin cannot be a WebAuthn relying party. Adding and removing a
/// passkey needs a fresh authentication (D35); a passkey sign-in is a sign-in, not a fresh authentication.
/// Credential IDs travel as base64url; no key material is ever returned or logged.
/// </summary>
internal static class PasskeyEndpoints
{
    public const int MaxPasskeys = 20;

    public static void MapPasskeyEndpoints(this IEndpointRouteBuilder app)
    {
        var passkey = app.MapGroup("/api/auth/passkey").WithTags("Auth");
        passkey.MapPost("/register/options", RegisterOptionsAsync)
            .WithName("Passkey_RegisterOptions").ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict);
        passkey.MapPost("/register", RegisterAsync)
            .WithValidation().WithName("Passkey_Register")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status403Forbidden);
        passkey.MapPost("/login/options", LoginOptionsAsync)
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth).WithName("Passkey_LoginOptions");
        passkey.MapPost("/login", LoginAsync)
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth).WithValidation().WithName("Passkey_Login")
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status429TooManyRequests);

        var passkeys = app.MapGroup("/api/auth/passkeys").WithTags("Auth");
        passkeys.MapGet("", ListAsync).WithName("Passkey_List");
        passkeys.MapPatch("/{id}", RenameAsync).WithValidation().WithName("Passkey_Rename").ProducesProblem(StatusCodes.Status404NotFound);
        passkeys.MapDelete("/{id}", RemoveAsync).WithName("Passkey_Remove")
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>Creation options for <c>navigator.credentials.create()</c>; needs a cookie session and a fresh authentication.</summary>
    private static async Task<Ok<JsonElement>> RegisterOptionsAsync(
        HttpContext http, UserManager<User> users, SignInManager<User> signIn, Reauthentication reauthentication)
    {
        RequireBrowser(http);
        reauthentication.Require(http.User);
        var user = await AuthEndpoints.RequireUserAsync(http, users);
        if ((await users.GetPasskeysAsync(user)).Count >= MaxPasskeys)
        {
            throw OtomoException.Conflict("passkey_limit", $"An account can have at most {MaxPasskeys} passkeys. Remove one first.");
        }
        var options = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = await users.GetUserIdAsync(user),
            Name = user.Email ?? user.DisplayName,
            DisplayName = user.DisplayName,
        });
        return TypedResults.Ok(Parse(options));
    }

    /// <summary>Checks the new credential against the options this session asked for and stores it.</summary>
    private static async Task<Created<PasskeyDto>> RegisterAsync(
        PasskeyRegisterRequest request,
        HttpContext http,
        UserManager<User> users,
        SignInManager<User> signIn,
        Reauthentication reauthentication,
        TimeProvider time,
        ILogger<PasskeyLog> logger)
    {
        RequireBrowser(http);
        reauthentication.Require(http.User);
        var user = await AuthEndpoints.RequireUserAsync(http, users);
        var json = CredentialJson(request.Credential);
        var result = await NoCeremonyAsNullAsync(() => signIn.PerformPasskeyAttestationAsync(json));
        if (result is not { Succeeded: true } || result.UserEntity.Id != await users.GetUserIdAsync(user))
        {
            logger.LogInformation("A passkey registration was refused");
            throw OtomoException.Validation("passkey_invalid", "The passkey could not be added. Try again.");
        }
        var passkey = result.Passkey;
        if (await users.FindByPasskeyIdAsync(passkey.CredentialId) is not null)
        {
            throw OtomoException.Conflict("already_exists", "This passkey is already added.");
        }
        passkey.Name = NameOrDefault(request.Name, time);
        Check(await users.AddOrUpdatePasskeyAsync(user, passkey));
        logger.LogInformation("A passkey was added");
        return TypedResults.Created("/api/auth/passkeys", ToDto(passkey));
    }

    /// <summary>Request options for <c>navigator.credentials.get()</c> with a discoverable credential (no user named).</summary>
    private static async Task<Ok<JsonElement>> LoginOptionsAsync(SignInManager<User> signIn) =>
        TypedResults.Ok(Parse(await signIn.MakePasskeyRequestOptionsAsync(user: null)));

    /// <summary>Signs in with a passkey: the same cookie as a password sign-in, with the same lockout.</summary>
    private static async Task<NoContent> LoginAsync(
        PasskeyLoginRequest request,
        HttpContext http,
        UserManager<User> users,
        SignInManager<User> signIn,
        TimeProvider time,
        ILogger<PasskeyLog> logger)
    {
        var json = CredentialJson(request.Credential);
        var assertion = await NoCeremonyAsNullAsync(() => signIn.PerformPasskeyAssertionAsync(json));
        if (assertion is not { Succeeded: true })
        {
            logger.LogInformation("A passkey sign-in was refused");
            throw new OtomoException("invalid_credentials", "This passkey is not accepted here.", 401);
        }
        var user = assertion.User;
        if (await users.IsLockedOutAsync(user))
        {
            throw new OtomoException("locked_out", "Too many failed sign-ins. Try again in a few minutes.", 429);
        }
        if (!await signIn.CanSignInAsync(user))
        {
            throw new OtomoException("invalid_credentials", "This passkey is not accepted here.", 401);
        }
        // Keeps the authenticator's signature counter for the next assertion.
        Check(await users.AddOrUpdatePasskeyAsync(user, assertion.Passkey));
        await users.ResetAccessFailedCountAsync(user);
        await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        await signIn.SignInAsync(user, request.RememberMe, authenticationMethod: "passkey");
        user.LastLoginAt = time.GetUtcNow();
        await users.UpdateAsync(user);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<PasskeyDto[]>> ListAsync(HttpContext http, UserManager<User> users)
    {
        var user = await AuthEndpoints.RequireUserAsync(http, users);
        var passkeys = await users.GetPasskeysAsync(user);
        return TypedResults.Ok(passkeys.OrderBy(p => p.CreatedAt).Select(ToDto).ToArray());
    }

    private static async Task<Ok<PasskeyDto>> RenameAsync(string id, PasskeyRenameRequest request, HttpContext http, UserManager<User> users, TimeProvider time)
    {
        var user = await AuthEndpoints.RequireUserAsync(http, users);
        var passkey = await FindAsync(users, user, id);
        passkey.Name = NameOrDefault(request.Name, time);
        Check(await users.AddOrUpdatePasskeyAsync(user, passkey));
        return TypedResults.Ok(ToDto(passkey));
    }

    private static async Task<NoContent> RemoveAsync(
        string id, HttpContext http, UserManager<User> users, Reauthentication reauthentication, ILogger<PasskeyLog> logger)
    {
        reauthentication.Require(http.User);
        var user = await AuthEndpoints.RequireUserAsync(http, users);
        var passkey = await FindAsync(users, user, id);
        Check(await users.RemovePasskeyAsync(user, passkey.CredentialId));
        logger.LogInformation("A passkey was removed");
        return TypedResults.NoContent();
    }

    private static async Task<UserPasskeyInfo> FindAsync(UserManager<User> users, User user, string id)
    {
        byte[] credentialId;
        try
        {
            credentialId = Base64Url.DecodeFromChars(id);
        }
        catch (FormatException)
        {
            throw NotFound();
        }
        return await users.GetPasskeyAsync(user, credentialId) ?? throw NotFound();
    }

    private static OtomoException NotFound() => OtomoException.NotFound("passkey_not_found", "The passkey does not exist.");

    /// <summary>The ceremonies need the browser's own origin and a cookie session (D57).</summary>
    private static void RequireBrowser(HttpContext http)
    {
        if (http.User.GetAuthKind() != "cookie")
        {
            throw OtomoException.Forbidden("passkey_browser_only", "Add passkeys in a browser signed in to this server.");
        }
    }

    private static string NameOrDefault(string? name, TimeProvider time) =>
        string.IsNullOrWhiteSpace(name) ? $"Passkey {time.GetUtcNow():yyyy-MM-dd}" : name.Trim();

    /// <summary>The credential as the browser serialized it; anything but a JSON object is refused before Identity reads it.</summary>
    /// <summary>
    /// Identity throws when no ceremony is underway (the options were never asked for, or their state cookie expired):
    /// for the caller that is a refused passkey, not a server error.
    /// </summary>
    private static async Task<T?> NoCeremonyAsNullAsync<T>(Func<Task<T>> perform) where T : class
    {
        try
        {
            return await perform();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string CredentialJson(JsonElement credential)
    {
        if (credential.ValueKind != JsonValueKind.Object)
        {
            var error = OtomoException.Validation("validation_failed", "The credential must be a JSON object.");
            error.Details["errors"] = new Dictionary<string, string[]> { ["credential"] = ["The credential must be a JSON object."] };
            throw error;
        }
        return credential.GetRawText();
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static PasskeyDto ToDto(UserPasskeyInfo p) =>
        new(Base64Url.EncodeToString(p.CredentialId), p.Name ?? "Passkey", p.CreatedAt, p.IsBackedUp);

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new OtomoException("passkey_failed", string.Join(" ", result.Errors.Select(e => e.Description)), 500);
        }
    }
}

/// <summary>The log category of passkey events (never with key material or credential IDs).</summary>
internal sealed class PasskeyLog;
