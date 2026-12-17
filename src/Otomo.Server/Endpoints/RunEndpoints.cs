using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Threads;
using Otomo.Server.Api;
using Otomo.Server.Observability;
using Otomo.Server.Runtime;

namespace Otomo.Server.Endpoints;

public sealed record RunStepDto(
    Guid Id,
    int Index,
    Guid ConnectionId,
    string ModelId,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd,
    string? FinishReason,
    long? AssistantEntrySeq);

public sealed record ToolCallDto(
    Guid Id,
    Guid StepId,
    string ToolName,
    ToolSource Source,
    JsonElement Arguments,
    ToolCallStatus Status,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? ResultPreview,
    long? ResultEntrySeq);

/// <summary>A run; <c>steps</c> and <c>toolCalls</c> only on <c>GET /api/runs/{id}</c> (spec 06 §5.1).</summary>
public sealed record RunDto(
    Guid Id,
    Guid AgentId,
    Guid AgentVersionId,
    Guid ThreadId,
    RunOrigin Origin,
    Guid? ParentRunId,
    RunStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? ErrorCode,
    string? ErrorMessage,
    int StepCount,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd,
    IReadOnlyList<RunStepDto>? Steps,
    IReadOnlyList<ToolCallDto>? ToolCalls);

public sealed record CancelRunRequest([property: StringLength(500)] string? Reason = null);

public sealed record RetryRunRequest([property: Required, StringLength(128, MinimumLength = 1)] string RequestId);

public sealed record RetryRunDto(Guid RunId);

/// <summary>Runs: details, cancel, retry and the agent's run list (spec 06 §5.1, RT-14).</summary>
internal static class RunEndpoints
{
    public static void MapRunEndpoints(this IEndpointRouteBuilder app)
    {
        var runs = app.MapGroup("/api/runs").WithTags("Runs");
        runs.MapGet("/{id:guid}", GetAsync).WithName("Runs_Get").ProducesProblem(StatusCodes.Status404NotFound);
        runs.MapGet("/{id:guid}/trace", GetTraceAsync).WithName("Runs_GetTrace").ProducesProblem(StatusCodes.Status404NotFound);
        runs.MapPost("/{id:guid}/cancel", CancelAsync).WithValidation().WithName("Runs_Cancel")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        runs.MapPost("/{id:guid}/retry", RetryAsync).WithValidation().WithName("Runs_Retry")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        app.MapGet("/api/agents/{agentId:guid}/runs", ListAsync).WithTags("Runs").WithName("Runs_List")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Ok<RunDto>> GetAsync(Guid id, OtomoDbContext db, CancellationToken ct)
    {
        var run = await FindAsync(db, id, ct);
        var steps = await db.RunSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Index).ToListAsync(ct);
        var calls = await db.ToolCalls.AsNoTracking().Where(c => c.RunId == id).OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync(ct);
        return TypedResults.Ok(ToDto(run, steps, calls));
    }

    /// <summary>The run's trace (spec 18 OB-04): its steps, model calls, tool calls, waits, restarts and errors.</summary>
    private static async Task<Ok<RunTraceDto>> GetTraceAsync(Guid id, RunTraceService traces, CancellationToken ct) =>
        TypedResults.Ok(await traces.GetAsync(id, ct));

    /// <summary>Cancels a running run (its task and tools), or takes a queued one off the thread's queue.</summary>
    private static async Task<Accepted> CancelAsync(
        Guid id, CancelRunRequest? request, OtomoDbContext db, DurableHarness harness, IDurableStorage storage, TimeProvider time, CancellationToken ct)
    {
        var run = await FindAsync(db, id, ct);
        if (run.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled or RunStatus.Interrupted)
        {
            throw OtomoException.Conflict("run_finished", "The run has already ended.");
        }
        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "Cancelled by the user." : request.Reason.Trim();
        if (await harness.GetTaskAsync(id, ct) is null)
        {
            if (await QueuedRuns.CancelAsync(harness, storage, time, run.ThreadId, run.Id, run.AgentId, ct))
            {
                return TypedResults.Accepted((string?)null);
            }
            if (await harness.GetTaskAsync(id, ct) is null)
            {
                // Neither queued nor started: end the stale row.
                var now = time.GetUtcNow();
                await harness.CommitAsync(tx =>
                {
                    tx.Project(new RunFinished(run.Id, RunStatus.Cancelled, now, null, null, 0, 0, 0, 0, 0));
                    ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(run.Id, run.ThreadId, run.AgentId, RunStatus.Cancelled));
                }, ct);
                return TypedResults.Accepted((string?)null);
            }
            // It started at the same moment: cancel its task.
        }
        return await harness.CancelTaskAsync(id, reason, ct) switch
        {
            CancelResult.Requested => TypedResults.Accepted((string?)null),
            CancelResult.AlreadyTerminal => throw OtomoException.Conflict("run_finished", "The run has already ended."),
            _ => throw OtomoException.NotFound("run_not_found", "The run does not exist."),
        };
    }

    /// <summary>Submits the user message that started the run again, queued behind any active run.</summary>
    private static async Task<Accepted<RetryRunDto>> RetryAsync(
        Guid id, RetryRunRequest request, OtomoDbContext db, IDurableStorage storage, ThreadService threads, CancellationToken ct)
    {
        var run = await FindAsync(db, id, ct);
        var entries = await Otomo.Runtime.Tasks.RunContextLoader.ReadEntriesAsync(storage, run.ThreadId, 0, ct);
        var message = entries.FirstOrDefault(e => e.Type == EntryTypes.UserMessage && e.RunId == id) is { } entry
            ? EntryJson.Read<UserMessagePayload>(entry.Payload)
            : null;
        if (message is null)
        {
            throw OtomoException.Conflict("run_not_retryable", "The message that started this run is not in the thread anymore.");
        }
        var outcome = await threads.SubmitAsync(run.ThreadId, request.RequestId, message.Text, message.Attachments, SubmissionMode.Queue, ct);
        return TypedResults.Accepted($"/api/runs/{outcome.RunId}", new RetryRunDto(outcome.RequireRunId()));
    }

    private static async Task<Ok<CursorPage<RunDto>>> ListAsync(
        Guid agentId, RunStatus? status, Guid? threadId, int? limit, string? cursor, OtomoDbContext db, ThreadService threads, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        await threads.RequireAgentAsync(agentId, ct);
        var query = db.Runs.AsNoTracking().Where(r => r.AgentId == agentId);
        if (threadId is { } thread)
        {
            query = query.Where(r => r.ThreadId == thread);
        }
        if (status is { } s)
        {
            query = query.Where(r => r.Status == s);
        }
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(r => r.CreatedAt < afterTime || (r.CreatedAt == afterTime && r.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(page.Limit + 1).ToListAsync(ct);
        return TypedResults.Ok(page.ToPage(rows, r => Cursor.From(r.CreatedAt, r.Id), r => ToDto(r, null, null)));
    }

    private static async Task<Run> FindAsync(OtomoDbContext db, Guid id, CancellationToken ct) =>
        await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw OtomoException.NotFound("run_not_found", "The run does not exist.");

    internal static RunDto ToDto(Run r, IReadOnlyList<RunStep>? steps, IReadOnlyList<ToolCall>? calls) => new(
        r.Id, r.AgentId, r.AgentVersionId, r.ThreadId, r.Origin, r.ParentRunId, r.Status, r.CreatedAt, r.StartedAt, r.CompletedAt,
        r.ErrorCode, r.ErrorMessage, r.StepCount, r.InputTokens, r.OutputTokens, r.CachedInputTokens, r.CostMicroUsd,
        steps?.Select(s => new RunStepDto(s.Id, s.Index, s.ConnectionId, s.ModelId, s.StartedAt, s.CompletedAt, s.InputTokens, s.OutputTokens,
            s.CachedInputTokens, s.CostMicroUsd, s.FinishReason, s.AssistantEntrySeq)).ToList(),
        calls?.Select(c => new ToolCallDto(c.Id, c.StepId, c.ToolName, c.Source, c.ArgumentsJson, c.Status, c.StartedAt, c.CompletedAt,
            c.ResultPreview, c.ResultEntrySeq)).ToList());
}
