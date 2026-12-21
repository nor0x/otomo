using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Core;
using Otomo.Server.Observability;

namespace Otomo.Server.Endpoints;

/// <summary>Usage reports (spec 18 §5.3, OB-05).</summary>
internal static class UsageEndpoints
{
    public static void MapUsageEndpoints(this IEndpointRouteBuilder app)
    {
        var usage = app.MapGroup("/api/usage").WithTags("Usage");
        usage.MapGet("", GetAsync).WithName("Usage_Get")
            .WithDescription("Usage over [from, to) (default: the last 30 days), grouped by day, agent, model, purpose or source (connection or CLI account), optionally split by agent, model, purpose or source, optionally of one agent only (agentId).")
            .ProducesProblem(StatusCodes.Status400BadRequest);
        usage.MapGet("/summary", SummaryAsync).WithName("Usage_Summary");
    }

    private static async Task<Ok<UsageReportDto>> GetAsync(
        DateTimeOffset? from, DateTimeOffset? to, string? groupBy, string? splitBy, Guid? agentId, UsageReportService usage, CancellationToken ct)
    {
        var by = Parse(groupBy, "groupBy") ?? UsageGroupBy.Day;
        var split = Parse(splitBy, "splitBy");
        return TypedResults.Ok(await usage.ReportAsync(from, to, by, split, agentId, ct));
    }

    private static async Task<Ok<UsageSummaryDto>> SummaryAsync(UsageReportService usage, CancellationToken ct) =>
        TypedResults.Ok(await usage.SummaryAsync(ct));

    private static UsageGroupBy? Parse(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        return Enum.TryParse<UsageGroupBy>(value.Trim(), ignoreCase: true, out var by) && Enum.IsDefined(by)
            ? by
            : throw OtomoException.Validation("invalid_" + (name == "groupBy" ? "group_by" : "split_by"), $"{name} must be day, agent, model, purpose or source.");
    }
}
