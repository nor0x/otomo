using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Observability;

namespace Otomo.Server.Endpoints;

/// <summary>The database log (spec 18 §5.3, OB-07).</summary>
internal static class LogEndpoints
{
    public static void MapLogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/logs", ListAsync).WithTags("Logs").WithName("Logs_List")
            .WithDescription("Log events of the workspace and of the server, newest first. level is the lowest level shown; q searches message and category.")
            .ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task<Ok<CursorPage<LogEventDto>>> ListAsync(
        Guid? agentId, Guid? runId, Guid? sandboxId, string? level, string? q, DateTimeOffset? from, DateTimeOffset? to,
        int? limit, string? cursor, LogQueryService logs, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        return TypedResults.Ok(await logs.ListAsync(new LogQuery(agentId, runId, sandboxId, ParseLevel(level), q, from, to), page, ct));
    }

    private static LogLevelName? ParseLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return Enum.TryParse<LogLevelName>(value.Trim(), ignoreCase: true, out var level) && Enum.IsDefined(level)
            ? level
            : throw OtomoException.Validation("invalid_level", "level must be one of " + string.Join(", ", Enum.GetNames<LogLevelName>()) + ".");
    }
}
