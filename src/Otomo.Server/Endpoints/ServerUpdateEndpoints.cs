using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Otomo.Server.Updates;

namespace Otomo.Server.Endpoints;

/// <summary>The server update notice (spec 25 §5.2, D69): newer otomo releases, for the owner.</summary>
internal static class ServerUpdateEndpoints
{
    public static void MapServerUpdateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/server-update").WithTags("Server updates");
        group.MapGet("", (ServerUpdateChecker checker) => TypedResults.Ok(checker.Current)).WithName("ServerUpdate_Get");
        group.MapPost("/check", async (ServerUpdateChecker checker, CancellationToken ct) => TypedResults.Ok(await checker.CheckNowAsync(ct)))
            .WithName("ServerUpdate_Check")
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
