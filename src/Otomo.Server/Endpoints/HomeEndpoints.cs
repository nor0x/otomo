using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Home;

namespace Otomo.Server.Endpoints;

/// <summary>Home packs (spec 26 §5.1, HD-02, HD-03): list, read, write the local pack, validate, versions, restore, clone and delete.</summary>
internal static class HomeEndpoints
{
    public static void MapHomeEndpoints(this IEndpointRouteBuilder app)
    {
        var packs = app.MapGroup("/api/home/packs").WithTags("Home");
        packs.MapGet("", ListAsync).WithName("Home_ListPacks").ProducesProblem(StatusCodes.Status400BadRequest);
        packs.MapGet("/{id:guid}", GetAsync).WithName("Home_GetPack").ProducesProblem(StatusCodes.Status404NotFound);
        packs.MapGet("/{id:guid}/versions", VersionsAsync).WithName("Home_ListPackVersions").ProducesProblem(StatusCodes.Status404NotFound);
        packs.MapGet("/{id:guid}/versions/{version}/files/{**path}", FileAsync).WithName("Home_GetPackFile")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
        packs.MapPut("/{id:guid}/files", WriteAsync).WithName("Home_WritePackFiles")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        packs.MapPost("/{id:guid}/validate", ValidateAsync).WithName("Home_ValidatePack")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        packs.MapPost("/{id:guid}/versions/{number:int}/restore", RestoreAsync).WithName("Home_RestorePackVersion")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        packs.MapDelete("/{id:guid}", DeleteAsync).WithName("Home_DeletePack")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        var designs = app.MapGroup("/api/home/designs").WithTags("Home");
        designs.MapPost("/clone", CloneAsync).WithName("Home_CloneDesign")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static HomeActor Actor(ClaimsPrincipal user) => new(user.GetUserId(), null);

    /// <summary>The built-in pack first (on the first page), then the local and installed packs, most recently changed first.</summary>
    private static async Task<Ok<CursorPage<HomePackSummaryDto>>> ListAsync(int? limit, string? cursor, HomePackService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListAsync(PageRequest.From(limit, cursor), ct));

    private static async Task<Ok<HomePackDto>> GetAsync(Guid id, HttpResponse response, HomePackService service, CancellationToken ct)
    {
        var (pack, stamp) = await service.GetAsync(id, ct);
        ETags.Set(response, stamp);
        return TypedResults.Ok(pack);
    }

    private static async Task<Ok<IReadOnlyList<HomePackVersionDto>>> VersionsAsync(Guid id, HomePackService service, CancellationToken ct) =>
        TypedResults.Ok(await service.VersionsAsync(id, ct));

    /// <summary>
    /// One file of a version (<c>version</c> is a number or <c>current</c>). Served passive: <c>nosniff</c> and a sandbox
    /// CSP, so an SVG opened directly runs nothing. Numbered versions never change and are cached.
    /// </summary>
    private static async Task<IResult> FileAsync(Guid id, string version, string path, HttpContext http, HomePackService service, CancellationToken ct)
    {
        var (content, mediaType) = await service.OpenFileAsync(id, version, path, ct);
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        http.Response.Headers[HeaderNames.ContentSecurityPolicy] = ArtifactEndpoints.PassiveContentCsp;
        http.Response.Headers[HeaderNames.CacheControl] = version == "current" ? "no-cache" : "private, max-age=31536000, immutable";
        return TypedResults.Stream(content, mediaType);
    }

    /// <summary>Writes files of the local pack as a new version; <c>If-Match</c> is required.</summary>
    private static async Task<Ok<HomePackWriteResultDto>> WriteAsync(
        Guid id, WriteHomeFilesRequest request, ClaimsPrincipal user, HttpRequest http, HttpResponse response, HomePackService service, CancellationToken ct)
    {
        var stamp = ETags.RequireIfMatch(http, await service.StampAsync(id, ct));
        var (result, saved) = await service.WriteAsync(id, request, stamp, Actor(user), ct);
        ETags.Set(response, saved);
        return TypedResults.Ok(result);
    }

    /// <summary>Checks the pack with the same changes a write takes, and saves nothing (spec 26 §6.3).</summary>
    private static async Task<Ok<HomePackValidationDto>> ValidateAsync(Guid id, WriteHomeFilesRequest request, HomePackService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ValidateAsync(id, request, ct));

    private static async Task<Ok<HomePackWriteResultDto>> RestoreAsync(
        Guid id, int number, ClaimsPrincipal user, HttpResponse response, HomePackService service, CancellationToken ct)
    {
        var (result, saved) = await service.RestoreAsync(id, number, Actor(user), ct);
        ETags.Set(response, saved);
        return TypedResults.Ok(result);
    }

    private static async Task<Created<CloneHomeDesignResultDto>> CloneAsync(
        CloneHomeDesignRequest request, ClaimsPrincipal user, HomePackService service, CancellationToken ct)
    {
        var result = await service.CloneAsync(request, Actor(user), ct);
        return TypedResults.Created($"/api/home/designs/{Uri.EscapeDataString(result.Ref)}", result);
    }

    private static async Task<NoContent> DeleteAsync(Guid id, HomePackService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }
}
