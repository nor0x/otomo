using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Inputs;
using Otomo.Server.Api;
using Otomo.Server.Auth;

namespace Otomo.Server.Endpoints;

/// <summary>A question or approval (spec 15 §4); <c>payload</c> is a <c>QuestionPayload</c> or <c>ApprovalPayload</c>.</summary>
public sealed record InputRequestDto(
    Guid Id,
    Guid AgentId,
    string AgentName,
    Guid ThreadId,
    string ThreadTitle,
    Guid RunId,
    Guid? ToolCallId,
    InputRequestKind Kind,
    InputRequestStatus Status,
    JsonElement Payload,
    JsonElement? Response,
    Guid? AnsweredByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? AnsweredAt,
    string? DelegatedByAgentName = null,
    InputRequestHostThreadDto? HostThread = null);

/// <summary>The host conversation of a guest's request (spec 23 §6.5): the inbox says "in Ada's conversation".</summary>
public sealed record InputRequestHostThreadDto(Guid ThreadId, string Title, string AgentName);

/// <summary><c>response</c> is a <c>QuestionResponse</c> or <c>ApprovalResponse</c> (spec 15 §4).</summary>
public sealed record AnswerInputRequest(JsonElement Response);

public sealed record InputRequestCountDto(int Pending);

/// <summary>
/// The value of a session secret (spec 30 §5.2) and, optionally, how long to keep it (else the agent's choice). The value is
/// never stored, logged or returned, unless <c>KeepForAgent</c> asks to keep it as a secret variable of the agent
/// (spec 32 §6.7): then it is stored encrypted as a workspace secret.
/// </summary>
public sealed record ProvideSecretRequest(string Value, int? TtlMinutes = null, bool KeepForAgent = false)
{
    /// <summary>Never prints the value.</summary>
    public override string ToString() => $"ProvideSecretRequest {{ TtlMinutes = {TtlMinutes}, KeepForAgent = {KeepForAgent} }}";
}

/// <summary>Input requests: the inbox, answering and dismissing (spec 15 §5.2, HL-06).</summary>
internal static class InputRequestEndpoints
{
    public static void MapInputRequestEndpoints(this IEndpointRouteBuilder app)
    {
        var requests = app.MapGroup("/api/input-requests").WithTags("InputRequests");
        requests.MapGet("/", ListAsync).WithName("InputRequests_List").ProducesProblem(StatusCodes.Status400BadRequest);
        requests.MapGet("/count", CountAsync).WithName("InputRequests_Count");
        requests.MapGet("/{id:guid}", GetAsync).WithName("InputRequests_Get").ProducesProblem(StatusCodes.Status404NotFound);
        requests.MapPost("/{id:guid}/answer", AnswerAsync).WithName("InputRequests_Answer")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        requests.MapPost("/{id:guid}/cancel", CancelAsync).WithName("InputRequests_Cancel")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        requests.MapPost("/{id:guid}/secret", ProvideSecretAsync).WithName("InputRequests_ProvideSecret")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Ok<CursorPage<InputRequestDto>>> ListAsync(
        InputRequestStatus? status, InputRequestKind? kind, Guid? agentId, Guid? threadId, int? limit, string? cursor, OtomoDbContext db, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var query = db.InputRequests.AsNoTracking();
        if (status is { } s)
        {
            query = query.Where(r => r.Status == s);
        }
        if (kind is { } k)
        {
            query = query.Where(r => r.Kind == k);
        }
        if (agentId is { } a)
        {
            query = query.Where(r => r.AgentId == a);
        }
        if (threadId is { } t)
        {
            query = query.Where(r => r.ThreadId == t);
        }
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(r => r.CreatedAt < afterTime || (r.CreatedAt == afterTime && r.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(page.Limit + 1).ToListAsync(ct);
        var names = await NamesAsync(db, rows, ct);
        return TypedResults.Ok(page.ToPage(rows, r => Cursor.From(r.CreatedAt, r.Id), r => ToDto(r, names)));
    }

    private static async Task<Ok<InputRequestCountDto>> CountAsync(OtomoDbContext db, CancellationToken ct) =>
        TypedResults.Ok(new InputRequestCountDto(await db.InputRequests.CountAsync(r => r.Status == InputRequestStatus.Pending, ct)));

    private static async Task<Ok<InputRequestDto>> GetAsync(Guid id, OtomoDbContext db, CancellationToken ct) =>
        TypedResults.Ok(await LoadAsync(db, id, ct));

    /// <summary>Only an authenticated user answers (D16): agents, MCP clients and the bridge never reach <c>/api</c>.</summary>
    private static async Task<Ok<InputRequestDto>> AnswerAsync(
        Guid id, AnswerInputRequest request, ClaimsPrincipal user, IInputRequestService inputs, OtomoDbContext db, CancellationToken ct)
    {
        await inputs.AnswerAsync(id, request.Response, RequireUser(user), ct);
        return TypedResults.Ok(await LoadAsync(db, id, ct));
    }

    private static async Task<Ok<InputRequestDto>> CancelAsync(Guid id, ClaimsPrincipal user, IInputRequestService inputs, OtomoDbContext db, CancellationToken ct)
    {
        await inputs.CancelAsync(id, RequireUser(user), ct);
        return TypedResults.Ok(await LoadAsync(db, id, ct));
    }

    /// <summary>
    /// Provides the value of a secret request (spec 30 §5.2, §6.2). Only a signed-in user can (D16); the value goes into the
    /// session secret store only, and the request is answered with <c>{ provided: true, expiresAt }</c>.
    /// </summary>
    private static async Task<NoContent> ProvideSecretAsync(
        Guid id, ProvideSecretRequest request, ClaimsPrincipal user, IInputRequestService inputs, CancellationToken ct)
    {
        var userId = RequireUser(user);
        if (request.Value is null)
        {
            throw OtomoException.Validation("invalid_secret_value", "The secret is empty.");
        }
        await inputs.ProvideSecretAsync(id, request.Value, request.TtlMinutes, request.KeepForAgent, userId, ct);
        return TypedResults.NoContent();
    }

    internal static Guid RequireUser(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw new OtomoException("user_required", "Only a signed-in user can answer input requests.", StatusCodes.Status403Forbidden);

    private static async Task<InputRequestDto> LoadAsync(OtomoDbContext db, Guid id, CancellationToken ct)
    {
        var row = await db.InputRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw OtomoException.NotFound("input_request_not_found", "The input request does not exist.");
        return ToDto(row, await NamesAsync(db, [row], ct));
    }

    /// <summary><c>DelegatedBy</c>: run ID → the name of the agent whose run started it (spec 17 §6.2 step 9).</summary>
    private sealed record Names(
        Dictionary<Guid, string> Agents, Dictionary<Guid, string> Threads, Dictionary<Guid, string> DelegatedBy, Dictionary<Guid, InputRequestHostThreadDto> Hosts);

    private static async Task<Names> NamesAsync(OtomoDbContext db, IReadOnlyList<InputRequest> rows, CancellationToken ct)
    {
        var agentIds = rows.Select(r => r.AgentId).Distinct().ToList();
        var threadIds = rows.Select(r => r.ThreadId).Distinct().ToList();
        var agents = await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        var threads = await db.Threads.AsNoTracking().Where(t => threadIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Title, ct);
        var runIds = rows.Select(r => r.RunId).Distinct().ToList();
        // Guest threads (spec 23 §4.2) name their host thread.
        var hosts = await (
            from guest in db.Threads.AsNoTracking()
            where threadIds.Contains(guest.Id) && guest.Origin == ThreadOrigin.Mention && guest.ParentThreadId != null
            join host in db.Threads.AsNoTracking() on guest.ParentThreadId equals host.Id
            join agent in db.Agents.AsNoTracking() on host.AgentId equals agent.Id
            select new { guest.Id, Host = new InputRequestHostThreadDto(host.Id, host.Title, agent.Name) }).ToDictionaryAsync(x => x.Id, x => x.Host, ct);
        var delegatedBy = await (
            from child in db.Runs.AsNoTracking()
            where runIds.Contains(child.Id) && child.ParentRunId != null
            join parent in db.Runs.AsNoTracking() on child.ParentRunId equals parent.Id
            join agent in db.Agents.AsNoTracking() on parent.AgentId equals agent.Id
            select new { child.Id, agent.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return new Names(agents, threads, delegatedBy, hosts);
    }

    private static InputRequestDto ToDto(InputRequest r, Names names) => new(
        r.Id, r.AgentId, names.Agents.GetValueOrDefault(r.AgentId, ""), r.ThreadId, names.Threads.GetValueOrDefault(r.ThreadId, ""), r.RunId,
        r.ToolCallId, r.Kind, r.Status, r.Payload, r.Response, r.AnsweredByUserId, r.CreatedAt, r.ExpiresAt, r.AnsweredAt,
        names.DelegatedBy.GetValueOrDefault(r.RunId), names.Hosts.GetValueOrDefault(r.ThreadId));
}
