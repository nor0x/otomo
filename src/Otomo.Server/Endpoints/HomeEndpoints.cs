using System.Net.WebSockets;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Net.Http.Headers;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Home;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Endpoints;

/// <summary>Home designs (spec 26 §5.1): packs (list, read, write the local pack, validate, versions, restore, clone, delete), the catalog, home data and computer snapshots.</summary>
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
        packs.MapPost("/{id:guid}/preview", PreviewAsync).WithName("Home_PreviewDesign")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        packs.MapPost("/{id:guid}/versions/{number:int}/restore", RestoreAsync).WithName("Home_RestorePackVersion")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        packs.MapDelete("/{id:guid}", DeleteAsync).WithName("Home_DeletePack")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        var home = app.MapGroup("/api/home").WithTags("Home");
        home.MapGet("/catalog", () => TypedResults.Ok(HomeCatalog.Catalog)).WithName("Home_Catalog");
        home.MapGet("/data", DataAsync).WithName("Home_Data").ProducesProblem(StatusCodes.Status400BadRequest);
        home.MapGet("/assets/{sha256:regex(^[0-9a-f]{{64}}$)}", AssetAsync).WithName("Home_GetAsset")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream").ProducesProblem(StatusCodes.Status404NotFound);

        home.MapGet("/blocks/{packId:guid}/{version:int}/{name}/frame", BlockFrameAsync).WithName("Home_GetBlockFrame")
            .Produces<string>(contentType: "text/html").ProducesProblem(StatusCodes.Status404NotFound);
        home.MapGet("/block-storage", GetBlockStorageAsync).WithName("Home_GetBlockStorage").ProducesProblem(StatusCodes.Status400BadRequest);
        home.MapPut("/block-storage", SetBlockStorageAsync).WithName("Home_SetBlockStorage").ProducesProblem(StatusCodes.Status400BadRequest);
        app.MapGet("/api/agents/{id:guid}/computer/snapshot", ScreenSnapshotAsync).WithTags("Agents").WithName("Agents_ComputerSnapshot")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg").ProducesProblem(StatusCodes.Status404NotFound);

        app.Map("/ws/agents/{id:guid}/computer/screen", WatchScreenAsync).ExcludeFromDescription();

        var designs = app.MapGroup("/api/home/designs").WithTags("Home");
        designs.MapGet("/resolve", ResolveAsync).WithName("Home_ResolveDesign")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        designs.MapPost("/clone", CloneAsync).WithName("Home_CloneDesign")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static HomeActor Actor(ClaimsPrincipal user) => new(user.GetUserId(), null);

    /// <summary>Block storage belongs to a user; a caller without one (an agent's token) has none.</summary>
    private static Guid UserOf(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw new OtomoException("unauthenticated", "Sign in first.", 401);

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

    /// <summary>An asset of a pack by hash (§5.1): immutable, <c>nosniff</c>, SVG only as passive content.</summary>
    private static async Task<IResult> AssetAsync(string sha256, HttpContext http, HomePackService service, CancellationToken ct)
    {
        var (content, mediaType) = await service.OpenAssetAsync(sha256, ct);
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        http.Response.Headers[HeaderNames.ContentSecurityPolicy] = ArtifactEndpoints.PassiveContentCsp;
        http.Response.Headers[HeaderNames.CacheControl] = "private, max-age=31536000, immutable";
        return TypedResults.Stream(content, mediaType);
    }

    /// <summary>
    /// The frame document of a script block (§5.6): its HTML with its own files and the SDK inlined. It runs in
    /// <c>&lt;iframe sandbox="allow-scripts"&gt;</c>; the header repeats the sandbox, and the policy allows no network.
    /// A pack version never changes, so the document is cached.
    /// </summary>
    private static async Task<IResult> BlockFrameAsync(Guid packId, int version, string name, HttpContext http, HomePackService service, CancellationToken ct)
    {
        var html = await service.ScriptBlockFrameAsync(packId, version, name, ct);
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        http.Response.Headers[HeaderNames.ContentSecurityPolicy] = "sandbox allow-scripts; " + HomePackService.FramePolicy;
        http.Response.Headers[HeaderNames.CacheControl] = "private, max-age=31536000, immutable";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return TypedResults.Content(html, "text/html; charset=utf-8");
    }

    /// <summary>What a script block stored for the current user (§5.6); <c>instance</c> is the design reference and block ID.</summary>
    private static async Task<Ok<HomeBlockStorageDto>> GetBlockStorageAsync(string instance, ClaimsPrincipal user, HomePackService service, CancellationToken ct) =>
        TypedResults.Ok(await service.GetBlockStorageAsync(UserOf(user), instance, ct));

    /// <summary>Stores a script block's value for the current user: JSON of at most 64 KB; <c>null</c> removes it.</summary>
    private static async Task<NoContent> SetBlockStorageAsync(string instance, SetHomeBlockStorageRequest request, ClaimsPrincipal user, HomePackService service, CancellationToken ct)
    {
        await service.SetBlockStorageAsync(UserOf(user), instance, request.Value, ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// A design ready for the home surface (§6.1): the design, its theme's tokens, background and fonts, and the
    /// sanitized, scoped CSS. <c>version</c> picks a version of the design's pack.
    /// </summary>
    private static async Task<Ok<HomeResolvedDesignDto>> ResolveAsync([FromQuery(Name = "ref")] string reference, int? version, HomePackService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ResolveDesignAsync(reference, version, ct));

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
    /// <summary>
    /// A design of the local pack resolved as if the body's files were saved (§6.4, the code editor's live preview):
    /// the same answer as <c>GET /api/home/designs/resolve</c>, nothing is stored.
    /// </summary>
    private static async Task<Ok<HomeResolvedDesignDto>> PreviewAsync(Guid id, string design, WriteHomeFilesRequest request, HomePackService service, CancellationToken ct) =>
        TypedResults.Ok(await service.PreviewDesignAsync(id, design, request, ct));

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

    /// <summary>The home data for the signed-in user (spec 26 §5.3); <c>?scopes=agents,inbox</c> limits it.</summary>
    private static async Task<Ok<HomeDataDto>> DataAsync(string? scopes, ClaimsPrincipal user, HomeDataService service, CancellationToken ct)
    {
        var userId = user.GetUserId() ?? throw OtomoException.Forbidden("user_required", "Home data is for a signed-in user.");
        return TypedResults.Ok(await service.GetAsync(userId, HomeDataService.ParseScopes(scopes), ct));
    }

    /// <summary>
    /// A JPEG of the agent computer's screen, at most 640 px wide (spec 26 §6.8). Only a sandbox that is already running
    /// with a display answers: this never starts or wakes one, and the sandbox does not count it as activity.
    /// </summary>
    private static async Task<IResult> ScreenSnapshotAsync(Guid id, HttpContext http, OtomoDbContext db, SandboxManager manager, CancellationToken ct)
    {
        var sandboxId = await db.Agents.Where(a => a.Id == id).Select(a => new { a.SandboxId }).FirstOrDefaultAsync(ct)
            ?? throw OtomoException.NotFound("agent_not_found", "There is no such agent.");
        var session = sandboxId.SandboxId is { } sid ? manager.TryGetLiveSession(sid) : null;
        if (session is null)
        {
            throw NoScreen();
        }
        try
        {
            var jpeg = await session.Browser.ScreenSnapshotAsync(640, ct);
            http.Response.Headers.CacheControl = "no-store";
            return TypedResults.File(jpeg, "image/jpeg");
        }
        catch (OtomoException ex) when (ex.ErrorCode is "display_unavailable" or "display_not_running" or "sandbox_unavailable" or "capture_failed" or "capture_timeout")
        {
            throw NoScreen();
        }
    }

    /// <summary>
    /// The agent computer's screen for watching (spec 26 §6.8): only from a sandbox that already runs with a display,
    /// view-only, and never counted as activity, so it neither starts nor keeps awake a sandbox.
    /// </summary>
    private static async Task WatchScreenAsync(Guid id, HttpContext http, OtomoDbContext db, SandboxManager manager, IConfiguration configuration, CancellationToken ct)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await Problems.Result(400, "websocket_required", "WebSocket required", "Open this endpoint as a WebSocket.").ExecuteAsync(http);
            return;
        }
        if (!SandboxEndpoints.IsAllowedOrigin(http, configuration))
        {
            await Problems.Result(403, "origin_not_allowed", "Origin not allowed", "The screen opens only from otomo's own pages.").ExecuteAsync(http);
            return;
        }
        WebSocket upstream;
        try
        {
            var agent = await db.Agents.Where(a => a.Id == id).Select(a => new { a.SandboxId }).FirstOrDefaultAsync(ct)
                ?? throw OtomoException.NotFound("agent_not_found", "There is no such agent.");
            var session = (agent.SandboxId is { } sid ? manager.TryGetLiveSession(sid) : null) ?? throw NoScreen();
            upstream = await session.Browser.WatchScreenAsync(ct);
        }
        catch (OtomoException ex)
        {
            var problem = ex.ErrorCode is "display_unavailable" or "display_not_running" or "sandbox_unavailable" ? NoScreen() : ex;
            await Problems.Result(problem.StatusCode, problem.ErrorCode, "Screen unavailable", problem.Message).ExecuteAsync(http);
            return;
        }
        using (upstream)
        using (var downstream = await http.WebSockets.AcceptWebSocketAsync())
        {
            await WebSocketRelay.RunAsync(downstream, upstream, onFrame: null, fromClient: _ => false, http.RequestAborted);
        }
    }

    private static OtomoException NoScreen() =>
        OtomoException.NotFound("no_screen", "The agent's computer is not running or has no screen.");

    private static async Task<NoContent> DeleteAsync(Guid id, HomePackService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }
}
