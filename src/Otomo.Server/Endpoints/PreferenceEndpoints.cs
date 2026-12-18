using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Preferences;

namespace Otomo.Server.Endpoints;

/// <summary>A preference document of the signed-in user; <c>isDefault</c> while nothing was saved yet.</summary>
public sealed record PreferenceDto(string Key, JsonElement Value, bool IsDefault);

/// <summary>User preferences (spec 20 §5, ST-02): one JSON document per key, validated against its schema.</summary>
internal static class PreferenceEndpoints
{
    public static void MapPreferenceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/preferences").WithTags("Preferences");
        group.MapGet("/schemas/{key}", GetSchema).WithName("Preferences_GetSchema").ProducesProblem(StatusCodes.Status404NotFound);
        group.MapGet("/{key}", GetAsync).WithName("Preferences_Get").ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPut("/{key}", PutAsync).WithName("Preferences_Put")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status428PreconditionRequired);
    }

    private static Guid UserId(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw OtomoException.Forbidden("unauthorized", "Sign in to read preferences.");

    /// <summary>The JSON Schema of a preference (the UI and <c>update_layout</c>'s description use it).</summary>
    private static ContentHttpResult GetSchema(string key) =>
        TypedResults.Text(PreferenceSchemas.SchemaText(key), "application/schema+json");

    private static async Task<Ok<PreferenceDto>> GetAsync(string key, ClaimsPrincipal user, HttpResponse response, PreferenceService service, CancellationToken ct)
    {
        var stored = await service.GetAsync(UserId(user), key, ct);
        ETags.Set(response, stored.Stamp);
        return TypedResults.Ok(new PreferenceDto(stored.Key, stored.Value, stored.IsDefault));
    }

    /// <summary>Replaces the document; <c>If-Match</c> is required (<c>"0"</c> while the defaults are shown).</summary>
    private static async Task<Ok<PreferenceDto>> PutAsync(
        string key, JsonElement value, ClaimsPrincipal user, HttpRequest http, HttpResponse response, PreferenceService service, CancellationToken ct)
    {
        var userId = UserId(user);
        var current = await service.GetAsync(userId, key, ct);
        var stamp = ETags.RequireIfMatch(http, current.Stamp);
        var saved = await service.SaveAsync(userId, key, value, stamp, ct);
        ETags.Set(response, saved.Stamp);
        return TypedResults.Ok(new PreferenceDto(saved.Key, saved.Value, saved.IsDefault));
    }
}
