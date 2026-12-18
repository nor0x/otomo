using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Observability;

namespace Otomo.Server.Endpoints;

/// <summary>Diagnostics (spec 18 OB-06) and durable task diagnostics (spec 07 DH-12): the non-terminal tasks, and cancelling one.</summary>
internal static class DiagnosticsEndpoints
{
    public static void MapDiagnosticsEndpoints(this IEndpointRouteBuilder app)
    {
        var diagnostics = app.MapGroup("/api/diagnostics").WithTags("Diagnostics");
        diagnostics.MapGet("", GetAsync).WithName("Diagnostics_Get");
        diagnostics.MapGet("/bundle", BundleAsync).WithName("Diagnostics_Bundle")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip")
            .ProducesProblem(StatusCodes.Status403Forbidden);

        var tasks = app.MapGroup("/api/diagnostics/tasks").WithTags("Diagnostics");
        tasks.MapGet("", ListTasksAsync).WithName("Diagnostics_ListTasks").ProducesProblem(StatusCodes.Status400BadRequest);
        tasks.MapPost("/{id:guid}/cancel", CancelTaskAsync)
            .WithValidation()
            .WithName("Diagnostics_CancelTask")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>Versions, data dir, database and storage sizes, sandbox engine, scheduler statistics and uptime (spec 18 §5.3).</summary>
    private static async Task<Ok<DiagnosticsDto>> GetAsync(DiagnosticsService diagnostics, CancellationToken ct) =>
        TypedResults.Ok(await diagnostics.GetAsync(ct));

    /// <summary>The diagnostics bundle (spec 18 §7): needs a fresh authentication (D35), like a backup download.</summary>
    private static async Task<FileContentHttpResult> BundleAsync(
        ClaimsPrincipal user, Reauthentication reauthentication, DiagnosticsService diagnostics, CancellationToken ct)
    {
        reauthentication.Require(user);
        var (name, content) = await diagnostics.CreateBundleAsync(ct);
        return TypedResults.File(content, "application/zip", name);
    }

    private static async Task<Ok<CursorPage<DurableTaskDto>>> ListTasksAsync(DurableHarness harness, int? limit, string? cursor, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var after = page.After;
        var rows = await harness.ListTasksAsync(new TaskQuery(
            NonTerminalOnly: true,
            AfterCreatedAt: after is null ? null : new DateTimeOffset(after.SortKey, TimeSpan.Zero),
            AfterId: after?.Id,
            Limit: page.Limit + 1), ct);
        return TypedResults.Ok(page.ToPage(rows, t => Cursor.From(t.CreatedAt, t.Id), ToDto));
    }

    private static async Task<Accepted> CancelTaskAsync(Guid id, CancelTaskRequest? request, DurableHarness harness, CancellationToken ct)
    {
        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "Cancelled from diagnostics." : request.Reason.Trim();
        return await harness.CancelTaskAsync(id, reason, ct) switch
        {
            CancelResult.Requested => TypedResults.Accepted((string?)null),
            CancelResult.AlreadyTerminal => throw OtomoException.Conflict("task_finished", "The task has already finished."),
            _ => throw OtomoException.NotFound("task_not_found", "The task does not exist."),
        };
    }

    private static DurableTaskDto ToDto(TaskSnapshot t) => new(
        t.Id, t.Kind, t.KindVersion, t.Status, t.Phase, t.ConversationId, t.ParentTaskId, t.RestartCount, t.WakeAt,
        t.CancelRequested, t.Priority, t.Error?.Code, t.Error?.Message, t.CreatedAt, t.UpdatedAt);
}
