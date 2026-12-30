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
using Otomo.Core.Mentions;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Mentions;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Threads;
using Otomo.Server.Api;
using Otomo.Server.Runtime;

namespace Otomo.Server.Endpoints;

public sealed record ThreadDto(
    Guid Id,
    Guid AgentId,
    string Title,
    ThreadOrigin Origin,
    bool Pinned,
    DateTimeOffset? LastEntryAt,
    Guid? ActiveRunId,
    bool Archived,
    DateTimeOffset CreatedAt,
    Guid? ParentThreadId = null,
    Guid? ParentAgentId = null);

/// <summary>
/// The thread a delegation or a mention came from (spec 17 §7, spec 23 §5.1: the child thread's breadcrumb); <c>origin</c> is
/// the child thread's (<c>Delegation</c> or <c>Mention</c>).
/// </summary>
public sealed record ThreadParentDto(Guid ThreadId, string Title, Guid AgentId, string AgentName, string AgentSlug, ThreadOrigin? Origin = null);

/// <summary>A guest of a host thread (spec 23 §5.1).</summary>
public sealed record ThreadGuestDto(
    Guid AgentId, string Name, string Slug, string AvatarSeed, Guid GuestThreadId, int TurnCount, DateTimeOffset? LastTurnAt);

/// <summary>A guest turn that runs or waits right now (spec 23 §5.1).</summary>
public sealed record ActiveGuestTurnDto(Guid AgentId, Guid RunId, Guid GuestThreadId);

public sealed record PlanItemDto(string Text, PlanItemStatus Status);

public sealed record PlanDto(IReadOnlyList<PlanItemDto> Items, DateTimeOffset UpdatedAt);

/// <summary>A thread with its active run and plan (spec 06 §5.1).</summary>
public sealed record ThreadDetailDto(
    Guid Id,
    Guid AgentId,
    string Title,
    ThreadOrigin Origin,
    bool Pinned,
    DateTimeOffset? LastEntryAt,
    Guid? ActiveRunId,
    bool Archived,
    DateTimeOffset CreatedAt,
    RunDto? ActiveRun,
    PlanDto? Plan,
    Guid? ParentThreadId = null,
    ThreadParentDto? Parent = null,
    IReadOnlyList<ThreadGuestDto>? Guests = null,
    IReadOnlyList<ActiveGuestTurnDto>? ActiveGuestTurns = null);

public sealed record CreateThreadRequest([property: StringLength(ThreadService.MaxTitleLength)] string? Title = null);

public sealed record UpdateThreadRequest([property: StringLength(ThreadService.MaxTitleLength)] string? Title = null, bool? Pinned = null);

/// <summary>A message for a new thread; <c>requestId</c> makes the request idempotent.</summary>
public sealed record CreateThreadSubmissionRequest(
    [property: Required, StringLength(128, MinimumLength = 1)] string RequestId,
    [property: StringLength(ThreadService.MaxTextLength)] string? Text = null,
    Guid[]? Attachments = null,
    [property: StringLength(ThreadService.MaxTitleLength)] string? Title = null,
    bool? ParseMentions = null);

/// <summary>
/// A message for a thread: <c>steer</c> reaches the active run before its next model call, <c>queue</c> waits for it to end.
/// <c>parseMentions</c>: <c>@slug</c> mentions address other agents (spec 23 §6.4); only the user's composers send it.
/// </summary>
public sealed record ThreadSubmissionRequest(
    [property: Required, StringLength(128, MinimumLength = 1)] string RequestId,
    [property: StringLength(ThreadService.MaxTextLength)] string? Text = null,
    Guid[]? Attachments = null,
    SubmissionMode? Mode = null,
    bool? ParseMentions = null,
    UiActionDto? UiAction = null);

/// <summary>
/// A click in a UI of this thread that sends a message (spec 27 §4.1, §5.7): <c>text</c> is the action's message. The server
/// checks the source and the sizes (<c>422 ui_source_invalid</c>, <c>422 ui_action_invalid</c>) and always queues it.
/// </summary>
public sealed record UiActionDto(
    [property: Required] UiSourceDto Source,
    [property: Required] string Action,
    [property: Required] string Label,
    string? FormName = null,
    JsonElement? FormState = null,
    JsonElement? Context = null)
{
    public static UiActionDto From(UiActionPayload p) =>
        new(UiSourceDto.From(p.Source), p.Action, p.Label, p.FormName, p.FormState, p.Context);

    public UiActionPayload ToPayload() => new()
    {
        Source = Source.ToPayload(),
        Action = Action,
        Label = Label,
        FormName = string.IsNullOrEmpty(FormName) ? null : FormName,
        FormState = FormState is { ValueKind: not JsonValueKind.Null } f ? f : null,
        Context = Context is { ValueKind: not JsonValueKind.Null } c ? c : null,
    };
}

/// <summary>Where the clicked UI is: <c>entrySeq</c> and <c>blockIndex</c> for a message, <c>artifactId</c> and <c>versionNumber</c> for an artifact.</summary>
public sealed record UiSourceDto(
    UiSourceKind Kind,
    long? EntrySeq = null,
    int? BlockIndex = null,
    Guid? ArtifactId = null,
    int? VersionNumber = null)
{
    public static UiSourceDto From(UiSourceRef s) => new(s.Kind, s.EntrySeq, s.BlockIndex, s.ArtifactId, s.VersionNumber);

    public UiSourceRef ToPayload() => new()
    {
        Kind = Kind,
        EntrySeq = EntrySeq,
        BlockIndex = BlockIndex,
        ArtifactId = ArtifactId,
        VersionNumber = VersionNumber,
    };
}

/// <summary>
/// <c>runId</c> is the host's run (also a deferred one), null only when a message with mentions does not address the host.
/// The mention fields are set only for requests with <c>parseMentions</c> (spec 23 §5.1).
/// </summary>
public sealed record NewThreadSubmissionDto(
    Guid ThreadId,
    Guid SubmissionId,
    Guid? RunId,
    IReadOnlyList<MentionRef>? Mentions = null,
    IReadOnlyList<IgnoredMention>? IgnoredMentions = null,
    IReadOnlyList<GuestTurnRef>? GuestTurns = null,
    bool? HostAddressed = null);

/// <summary>As <see cref="NewThreadSubmissionDto"/>, for a message to an existing thread.</summary>
public sealed record SubmissionDto(
    Guid SubmissionId,
    Guid? RunId,
    bool AttachedToActiveRun,
    IReadOnlyList<MentionRef>? Mentions = null,
    IReadOnlyList<IgnoredMention>? IgnoredMentions = null,
    IReadOnlyList<GuestTurnRef>? GuestTurns = null,
    bool? HostAddressed = null);

public sealed record EntriesPageDto(IReadOnlyList<EntryDto> Items, bool HasMore);

/// <summary>Threads, their entries and submissions (spec 06 §5.1).</summary>
internal static class ThreadEndpoints
{
    public const int DefaultEntryLimit = 100;
    public const int MaxEntryLimit = 500;

    public static void MapThreadEndpoints(this IEndpointRouteBuilder app)
    {
        var agents = app.MapGroup("/api/agents/{agentId:guid}").WithTags("Threads");
        agents.MapGet("/threads", ListAsync).WithName("Threads_List")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapPost("/threads", CreateAsync).WithValidation().WithName("Threads_Create").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapPost("/submissions", CreateAndSubmitAsync).WithValidation().WithName("Threads_CreateAndSubmit")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        var threads = app.MapGroup("/api/threads").WithTags("Threads");
        threads.MapGet("/{id:guid}", GetAsync).WithName("Threads_Get").ProducesProblem(StatusCodes.Status404NotFound);
        threads.MapPatch("/{id:guid}", UpdateAsync).WithValidation().WithName("Threads_Update").ProducesProblem(StatusCodes.Status404NotFound);
        threads.MapPost("/{id:guid}/archive", ArchiveAsync).WithName("Threads_Archive").ProducesProblem(StatusCodes.Status404NotFound);
        threads.MapPost("/{id:guid}/unarchive", UnarchiveAsync).WithName("Threads_Unarchive").ProducesProblem(StatusCodes.Status404NotFound);
        threads.MapDelete("/{id:guid}", DeleteAsync).WithName("Threads_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        threads.MapGet("/{id:guid}/entries", EntriesAsync).WithName("Threads_Entries")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        threads.MapPost("/{id:guid}/stop", StopAsync).WithName("Threads_Stop").ProducesProblem(StatusCodes.Status404NotFound);
        threads.MapPost("/{id:guid}/submissions", SubmitAsync).WithValidation().WithName("Threads_Submit")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// The agent's threads (<c>role=host</c>, the default), or the host threads it joined as a guest (<c>role=guest</c>,
    /// spec 23 §5.1), newest turn first.
    /// </summary>
    private static async Task<Ok<CursorPage<ThreadDto>>> ListAsync(
        Guid agentId, bool? archived, int? limit, string? cursor, string? role, OtomoDbContext db, ThreadService threads, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var guest = role switch
        {
            null or "host" => false,
            "guest" => true,
            _ => throw OtomoException.Validation("invalid_role", "role must be host or guest."),
        };
        await threads.RequireAgentAsync(agentId, ct);
        if (guest)
        {
            return TypedResults.Ok(await JoinedAsync(agentId, archived, page, db, ct));
        }
        var query = db.Threads.AsNoTracking().Where(t => t.AgentId == agentId)
            .Where(t => archived == true ? t.ArchivedAt != null : t.ArchivedAt == null);
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(t => (t.LastEntryAt ?? t.CreatedAt) < afterTime
                || ((t.LastEntryAt ?? t.CreatedAt) == afterTime && t.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(t => t.LastEntryAt ?? t.CreatedAt).ThenByDescending(t => t.Id).Take(page.Limit + 1).ToListAsync(ct);
        var active = await ActiveRunsAsync(db, [.. rows.Select(t => t.Id)], ct);
        var parentIds = rows.Where(t => t.ParentThreadId is not null).Select(t => t.ParentThreadId!.Value).Distinct().ToList();
        var parentAgents = parentIds.Count == 0 ? [] : await db.Threads.AsNoTracking().Where(t => parentIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.AgentId, ct);
        return TypedResults.Ok(page.ToPage(rows, t => Cursor.From(t.LastEntryAt ?? t.CreatedAt, t.Id),
            t => ToDto(t, active.GetValueOrDefault(t.Id), t.ParentThreadId is { } p ? parentAgents.GetValueOrDefault(p) : null)));
    }

    private static async Task<CursorPage<ThreadDto>> JoinedAsync(Guid agentId, bool? archived, PageRequest page, OtomoDbContext db, CancellationToken ct)
    {
        var query =
            from g in db.ThreadGuests.AsNoTracking()
            where g.AgentId == agentId
            join t in db.Threads.AsNoTracking() on g.ThreadId equals t.Id
            where archived == true ? t.ArchivedAt != null : t.ArchivedAt == null
            select new { Thread = t, At = g.LastTurnAt ?? g.FirstMentionedAt };
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(x => x.At < afterTime || (x.At == afterTime && x.Thread.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(x => x.At).ThenByDescending(x => x.Thread.Id).Take(page.Limit + 1).ToListAsync(ct);
        var active = await ActiveRunsAsync(db, [.. rows.Select(x => x.Thread.Id)], ct);
        return page.ToPage(rows, x => Cursor.From(x.At, x.Thread.Id), x => ToDto(x.Thread, active.GetValueOrDefault(x.Thread.Id)));
    }

    private static async Task<Created<ThreadDto>> CreateAsync(Guid agentId, CreateThreadRequest request, ThreadService threads, CancellationToken ct)
    {
        var thread = await threads.CreateAsync(agentId, request.Title, ct);
        return TypedResults.Created($"/api/threads/{thread.Id}", ToDto(thread, null));
    }

    private static async Task<Accepted<NewThreadSubmissionDto>> CreateAndSubmitAsync(
        Guid agentId, CreateThreadSubmissionRequest request, ThreadService threads, CancellationToken ct)
    {
        var outcome = await threads.CreateAndSubmitAsync(
            agentId, request.RequestId, request.Text, request.Attachments, request.Title, ct, request.ParseMentions == true);
        var m = outcome.Mentions;
        return TypedResults.Accepted(Location(outcome), new NewThreadSubmissionDto(
            outcome.ThreadId, outcome.SubmissionId, outcome.RunId, m?.Mentions, m?.IgnoredMentions, m?.GuestTurns, m?.HostAddressed));
    }

    private static async Task<Ok<ThreadDetailDto>> GetAsync(Guid id, OtomoDbContext db, ThreadService threads, DurableHarness harness, CancellationToken ct)
    {
        var thread = await threads.RequireThreadAsync(id, ct);
        var activeRunId = (await ActiveRunsAsync(db, [id], ct)).GetValueOrDefault(id);
        var activeRun = activeRunId is { } runId ? await db.Runs.AsNoTracking().SingleAsync(r => r.Id == runId, ct) : null;
        var plan = await harness.ReadStateDocAsync<PlanDoc>(id, ThreadDocs.Plan, ct);
        var parent = thread.ParentThreadId is { } parentId
            ? await db.Threads.AsNoTracking().Where(t => t.Id == parentId)
                .Join(db.Agents.AsNoTracking(), t => t.AgentId, a => a.Id, (t, a) => new ThreadParentDto(t.Id, t.Title, a.Id, a.Name, a.Slug, thread.Origin))
                .FirstOrDefaultAsync(ct)
            : null;
        var guestRows = await db.ThreadGuests.AsNoTracking().Where(g => g.ThreadId == id)
            .Join(db.Agents.AsNoTracking(), g => g.AgentId, a => a.Id, (g, a) => new { Guest = g, Agent = a })
            .ToListAsync(ct);
        var guests = guestRows
            .OrderBy(x => x.Guest.FirstMentionedAt).ThenBy(x => x.Agent.Slug, StringComparer.Ordinal)
            .Select(x => new ThreadGuestDto(x.Agent.Id, x.Agent.Name, x.Agent.Slug, x.Agent.Appearance.ForAgent(x.Agent.Id).AvatarSeed!,
                x.Guest.GuestThreadId, x.Guest.TurnCount, x.Guest.LastTurnAt))
            .ToList();
        var guestThreadIds = guestRows.Select(x => x.Guest.GuestThreadId).ToList();
        var activeGuestTurns = guestThreadIds.Count == 0 ? [] : await db.Runs.AsNoTracking()
            .Where(r => guestThreadIds.Contains(r.ThreadId) && r.Origin == RunOrigin.Mention
                && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput))
            .OrderBy(r => r.CreatedAt)
            .Select(r => new ActiveGuestTurnDto(r.AgentId, r.Id, r.ThreadId))
            .ToListAsync(ct);
        return TypedResults.Ok(new ThreadDetailDto(
            thread.Id, thread.AgentId, thread.Title, thread.Origin, thread.Pinned, thread.LastEntryAt, activeRunId, thread.ArchivedAt is not null,
            thread.CreatedAt,
            activeRun is null ? null : RunEndpoints.ToDto(activeRun, null, null),
            plan is null ? null : new PlanDto([.. plan.Items.Select(i => new PlanItemDto(i.Text, i.Status))], plan.UpdatedAt),
            thread.ParentThreadId,
            parent,
            guests,
            activeGuestTurns));
    }

    private static async Task<Ok<ThreadDto>> UpdateAsync(
        Guid id, UpdateThreadRequest request, OtomoDbContext db, ThreadService threads, DurableHarness harness, CancellationToken ct)
    {
        var thread = await threads.RequireThreadAsync(id, ct);
        var title = request.Title is null ? null : ThreadService.NormalizeTitle(request.Title);
        thread.Title = title ?? thread.Title;
        thread.Pinned = request.Pinned ?? thread.Pinned;
        await harness.CommitAsync(tx =>
        {
            tx.Project(new ThreadChanged(id, Title: title, Pinned: request.Pinned));
            ThreadEvents.EmitThreadUpdated(tx, thread);
        }, ct);
        return TypedResults.Ok(await ReloadAsync(db, id, ct));
    }

    private static async Task<NoContent> ArchiveAsync(
        Guid id, ThreadService threads, DurableHarness harness, TimeProvider time, Otomo.Runtime.SessionSecrets.ISessionSecretStore secrets, CancellationToken ct)
    {
        var result = await SetArchivedAsync(id, true, threads, harness, time, ct);
        // Archiving a thread forgets its session secrets (spec 30 §6.8).
        secrets.RemoveThread(id);
        return result;
    }

    private static Task<NoContent> UnarchiveAsync(Guid id, ThreadService threads, DurableHarness harness, TimeProvider time, CancellationToken ct) =>
        SetArchivedAsync(id, false, threads, harness, time, ct);

    private static async Task<NoContent> SetArchivedAsync(Guid id, bool archived, ThreadService threads, DurableHarness harness, TimeProvider time, CancellationToken ct)
    {
        var thread = await threads.RequireThreadAsync(id, ct);
        var now = time.GetUtcNow();
        thread.ArchivedAt = archived ? thread.ArchivedAt ?? now : null;
        await harness.CommitAsync(tx =>
        {
            tx.Project(new ThreadChanged(id, Archived: archived, At: now));
            ThreadEvents.EmitThreadUpdated(tx, thread);
        }, ct);
        return TypedResults.NoContent();
    }

    /// <summary>Deletes the thread with its transcript and runs; refused while a run (or another task) of it is active.</summary>
    private static async Task<NoContent> DeleteAsync(
        Guid id, OtomoDbContext db, ThreadService threads, DurableHarness harness, Otomo.Runtime.SessionSecrets.ISessionSecretStore secrets, CancellationToken ct)
    {
        await threads.RequireThreadAsync(id, ct);
        if ((await ActiveRunsAsync(db, [id], ct)).ContainsKey(id))
        {
            throw OtomoException.Conflict("thread_busy", "The thread has an active run. Stop it before deleting the thread.");
        }
        try
        {
            await harness.DeleteConversationAsync(id, ct);
        }
        catch (InvalidOperationException)
        {
            throw OtomoException.Conflict("thread_busy", "The thread still has work in progress. Try again in a moment.");
        }
        await db.Threads.Where(t => t.Id == id).ExecuteDeleteAsync(ct);
        secrets.RemoveThread(id);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Entries in sequence order. <c>afterSeq</c> pages forward (reconnects), <c>beforeSeq</c> pages backward (scrolling up);
    /// without either, the latest entries. Sequence numbers have no gaps.
    /// </summary>
    private static async Task<Ok<EntriesPageDto>> EntriesAsync(
        Guid id, long? afterSeq, long? beforeSeq, int? limit, ThreadService threads, IDurableStorage storage, CancellationToken ct)
    {
        var size = limit ?? DefaultEntryLimit;
        if (size is < 1 or > MaxEntryLimit)
        {
            throw OtomoException.Validation("invalid_limit", $"limit must be between 1 and {MaxEntryLimit}.");
        }
        if (afterSeq is < 0 || beforeSeq is < 1 || (afterSeq is not null && beforeSeq is not null))
        {
            throw OtomoException.Validation("invalid_range", "Give afterSeq (≥ 0) or beforeSeq (≥ 1), not both.");
        }
        await threads.RequireThreadAsync(id, ct);
        if (afterSeq is { } after)
        {
            var forward = await storage.ReadEntriesAsync(id, after, size + 1, ct);
            return TypedResults.Ok(new EntriesPageDto([.. forward.Take(size).Select(EntryDto.From)], forward.Count > size));
        }
        var before = beforeSeq ?? (await storage.GetConversationAsync(id, ct))?.NextSeq ?? 1;
        var start = Math.Max(0, before - 1 - size);
        var count = (int)(before - 1 - start);
        var items = count <= 0 ? [] : await storage.ReadEntriesAsync(id, start, count, ct);
        return TypedResults.Ok(new EntriesPageDto([.. items.Select(EntryDto.From)], start > 0));
    }

    private static async Task<Accepted<SubmissionDto>> SubmitAsync(Guid id, ThreadSubmissionRequest request, ThreadService threads, CancellationToken ct)
    {
        var outcome = await threads.SubmitAsync(
            id, request.RequestId, request.Text, request.Attachments, request.Mode ?? SubmissionMode.Steer, ct, request.ParseMentions == true,
            request.UiAction?.ToPayload());
        var m = outcome.Mentions;
        return TypedResults.Accepted(Location(outcome), new SubmissionDto(
            outcome.SubmissionId, outcome.RunId, outcome.AttachedToActiveRun, m?.Mentions, m?.IgnoredMentions, m?.GuestTurns, m?.HostAddressed));
    }

    /// <summary>
    /// Stops the thread's work (spec 23 §6.5): first its mention tasks, whose abort closes the guest turns and cancels the
    /// deferred host runs, then, once they have ended, the runs that are still active or queued, including a host run started
    /// meanwhile. Guest runs are children of the mention tasks and stop with them.
    /// </summary>
    private static async Task<Accepted> StopAsync(
        Guid id, OtomoDbContext db, ThreadService threads, DurableHarness harness, IDurableStorage storage, TimeProvider time, CancellationToken ct)
    {
        await threads.RequireThreadAsync(id, ct);
        const string reason = "Stopped by the user.";
        var mentions = (await storage.ListTasksAsync(new TaskQuery(NonTerminalOnly: true, ConversationId: id, Limit: 500), ct))
            .Where(t => t.Kind == MentionTaskDefinition.Kind).Select(t => t.Id).ToList();
        foreach (var taskId in mentions)
        {
            await harness.CancelTaskAsync(taskId, reason, ct);
        }
        // Bounded by tries, not the clock: tests run on a fake one.
        for (var tries = 0; mentions.Count > 0 && tries < StopWaitTries; tries++)
        {
            var open = new List<Guid>();
            foreach (var taskId in mentions)
            {
                if (await storage.GetTaskAsync(taskId, ct) is { } task && !task.Status.IsTerminal())
                {
                    open.Add(taskId);
                }
            }
            mentions = open;
            if (mentions.Count > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            }
        }
        var runs = await db.Runs.AsNoTracking()
            .Where(r => r.ThreadId == id && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput))
            .OrderBy(r => r.CreatedAt).ToListAsync(ct);
        foreach (var run in runs)
        {
            if (await storage.GetTaskAsync(run.Id, ct) is { } task)
            {
                await harness.CancelTaskAsync(task.Id, reason, ct);
            }
            else
            {
                await QueuedRuns.CancelAsync(harness, storage, time, id, run.Id, run.AgentId, ct);
            }
        }
        return TypedResults.Accepted((string?)null);
    }

    /// <summary>How often (every 50 ms) a stop looks whether the thread's mention tasks ended before it stops the runs.</summary>
    private const int StopWaitTries = 100;

    /// <summary>The host's run, or the thread when the message addressed only guests.</summary>
    private static string Location(SubmissionOutcome outcome) =>
        outcome.RunId is { } runId ? $"/api/runs/{runId}" : $"/api/threads/{outcome.ThreadId}";

    /// <summary>
    /// The active run per thread: the earliest run that has not ended (runs queued behind it were created later).
    /// </summary>
    internal static async Task<Dictionary<Guid, Guid?>> ActiveRunsAsync(OtomoDbContext db, Guid[] threadIds, CancellationToken ct)
    {
        var open = await db.Runs.AsNoTracking()
            .Where(r => threadIds.Contains(r.ThreadId)
                && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput))
            .Select(r => new { r.ThreadId, r.Id, r.CreatedAt })
            .ToListAsync(ct);
        return open.GroupBy(r => r.ThreadId).ToDictionary(g => g.Key, g => (Guid?)g.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).First().Id);
    }

    private static async Task<ThreadDto> ReloadAsync(OtomoDbContext db, Guid id, CancellationToken ct)
    {
        var thread = await db.Threads.AsNoTracking().SingleAsync(t => t.Id == id, ct);
        return ToDto(thread, (await ActiveRunsAsync(db, [id], ct)).GetValueOrDefault(id));
    }

    internal static ThreadDto ToDto(AgentThread t, Guid? activeRunId, Guid? parentAgentId = null) =>
        new(t.Id, t.AgentId, t.Title, t.Origin, t.Pinned, t.LastEntryAt, activeRunId, t.ArchivedAt is not null, t.CreatedAt, t.ParentThreadId, parentAgentId);
}
