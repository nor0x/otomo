using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Secrets;

namespace Otomo.Server.Endpoints;

/// <summary>Secrets (spec 20 §5, ST-07): metadata and usages only; values are write-only.</summary>
internal static class SecretEndpoints
{
    public static void MapSecretEndpoints(this IEndpointRouteBuilder app)
    {
        var secrets = app.MapGroup("/api/secrets").WithTags("Secrets");
        secrets.MapGet("", ListAsync).WithName("Secrets_List");
        secrets.MapGet("/{id:guid}", GetAsync).WithName("Secrets_Get").ProducesProblem(StatusCodes.Status404NotFound);
        secrets.MapPost("", CreateAsync).WithValidation().WithName("Secrets_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        secrets.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("Secrets_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        secrets.MapDelete("/{id:guid}", DeleteAsync).WithName("Secrets_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
    }

    private static async Task<Ok<IReadOnlyList<SecretDto>>> ListAsync(SecretService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListAsync(ct));

    private static async Task<Ok<SecretDto>> GetAsync(Guid id, HttpResponse response, SecretService service, CancellationToken ct)
    {
        var secret = await service.FindAsync(id, tracking: false, ct);
        ETags.Set(response, secret.ConcurrencyStamp);
        return TypedResults.Ok(await service.ToDtoAsync(secret, ct));
    }

    private static async Task<Created<SecretDto>> CreateAsync(
        SecretCreateRequest request, ClaimsPrincipal user, HttpResponse response, SecretService service, CancellationToken ct)
    {
        var secret = await service.CreateAsync(request, user.GetUserId(), ct);
        ETags.Set(response, secret.ConcurrencyStamp);
        return TypedResults.Created($"/api/secrets/{secret.Id}", await service.ToDtoAsync(secret, ct));
    }

    private static async Task<Ok<SecretDto>> UpdateAsync(
        Guid id, SecretUpdateRequest request, HttpRequest http, HttpResponse response, SecretService service, CancellationToken ct)
    {
        var secret = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, secret.ConcurrencyStamp);
        await service.UpdateAsync(secret, request, ct);
        ETags.Set(response, secret.ConcurrencyStamp);
        return TypedResults.Ok(await service.ToDtoAsync(secret, ct));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, HttpRequest http, SecretService service, CancellationToken ct)
    {
        var secret = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, secret.ConcurrencyStamp);
        await service.DeleteAsync(secret, ct);
        return TypedResults.NoContent();
    }
}
