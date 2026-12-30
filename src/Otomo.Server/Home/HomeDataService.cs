using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Inputs;
using Otomo.Persistence;
using Otomo.Server.Observability;
using Otomo.Server.Orchestration;
using Otomo.Server.Preferences;
using Otomo.Server.Runtime;

namespace Otomo.Server.Home;

/// <summary>
/// Builds <see cref="HomeDataDto"/> (spec 26 §5.3) for the signed-in user from what otomo already records: the
/// agents with their runtime state, input requests, threads and runs, delegations (child runs of
/// <c>delegate_to_agent</c>), jobs, artifacts, knowledge bases, slash commands and usage. Only the scopes asked for
/// are loaded. Nothing secret is part of it: configurations, payloads and arguments stay on the server.
/// </summary>
public sealed class HomeDataService(OtomoDbContext db, PreferenceService preferences, UsageReportService usage, TimeProvider time)
{
    public const int InboxItems = 20;
    public const int RecentThreads = 50;
    public const int UpcomingJobs = 10;
    public const int RecentJobRuns = 10;
    public const int RecentArtifacts = 20;
    public const int TaskLength = 120;

    /// <summary>The scopes of <c>homeApi</c> 1.</summary>
    public static readonly FrozenSet<string> Scopes = HomeCatalog.Scopes.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Parses <c>?scopes=a,b</c>; empty means all. An unknown scope is <c>400 invalid_scope</c>.</summary>
    public static IReadOnlySet<string> ParseScopes(string? scopes)
    {
        if (string.IsNullOrWhiteSpace(scopes))
        {
            return Scopes;
        }
        var set = scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (set.FirstOrDefault(s => !Scopes.Contains(s)) is { } unknown)
        {
            throw OtomoException.Validation("invalid_scope", $"'{unknown}' is not a home data scope. Scopes: {string.Join(", ", HomeCatalog.Scopes)}.");
        }
        return set;
    }

    public async Task<HomeDataDto> GetAsync(Guid userId, IReadOnlySet<string> scopes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var now = time.GetUtcNow();
        var zone = await usage.ZoneAsync(ct);
        var today = UsageReportService.LocalMidnight(now, zone);
        return new HomeDataDto(
            scopes.Contains("user") ? await UserAsync(userId, now, zone, ct) : null,
            scopes.Contains("workspace") ? await WorkspaceAsync(ct) : null,
            scopes.Contains("now") ? now : null,
            scopes.Contains("agents") ? await AgentsAsync(userId, today, ct) : null,
            scopes.Contains("inbox") ? await InboxAsync(ct) : null,
            scopes.Contains("threads") ? await ThreadsAsync(ct) : null,
            scopes.Contains("delegations") ? await DelegationsAsync(now, ct) : null,
            scopes.Contains("jobs") ? await JobsAsync(ct) : null,
            scopes.Contains("artifacts") ? await ArtifactsAsync(ct) : null,
            scopes.Contains("knowledge") ? await KnowledgeAsync(ct) : null,
            scopes.Contains("prompts") ? await PromptsAsync(ct) : null,
            scopes.Contains("usage") ? await UsageAsync(ct) : null);
    }

    // ---- user, workspace ----

    private async Task<HomeUserDto> UserAsync(Guid userId, DateTimeOffset now, TimeZoneInfo zone, CancellationToken ct)
    {
        var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct) ?? "";
        var part = PartOfDay(TimeZoneInfo.ConvertTime(now, zone).Hour);
        return new HomeUserDto(name, part, Greeting(part), Locale, zone.Id);
    }

    /// <summary>Night is 0–5 h, morning to 12 h, afternoon to 18 h, evening after.</summary>
    public static string PartOfDay(int hour) => hour switch
    {
        < 5 => "night",
        < 12 => "morning",
        < 18 => "afternoon",
        _ => "evening",
    };

    /// <summary>The SPA's greetings (<c>room.greeting.*</c>) without the name; at night the room says good evening too.</summary>
    private static string Greeting(string part) => part switch
    {
        "morning" => "Good morning",
        "afternoon" => "Good afternoon",
        _ => "Good evening",
    };

    /// <summary>The UI's only locale so far (spec 19); there is no per-user locale or time zone, the workspace's zone is used.</summary>
    private const string Locale = "en";

    private async Task<HomeWorkspaceDto> WorkspaceAsync(CancellationToken ct) =>
        new(await db.Workspaces.AsNoTracking().Where(w => w.Id == db.CurrentWorkspaceId).Select(w => w.Name).FirstOrDefaultAsync(ct) ?? "");

    // ---- agents ----

    private async Task<IReadOnlyList<HomeAgentDto>> AgentsAsync(Guid userId, DateTimeOffset today, CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking().Where(a => a.ArchivedAt == null).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);
        var ids = agents.Select(a => a.Id).ToArray();
        var versionIds = agents.Select(a => a.CurrentVersionId).ToArray();
        var states = await db.AgentRuntimeStates.AsNoTracking().Where(s => ids.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, ct);
        var sandboxes = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId != null && ids.Contains(s.AgentId.Value)).ToDictionaryAsync(s => s.AgentId!.Value, s => s.Status, ct);
        var configs = await db.AgentVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.AgentId, v => v.Config, ct);
        var pending = await db.InputRequests.AsNoTracking().Where(r => r.Status == InputRequestStatus.Pending)
            .GroupBy(r => r.AgentId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var active = await db.Runs.AsNoTracking()
            .Where(r => r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput)
            .Select(r => new { r.AgentId, r.StartedAt, r.CreatedAt }).ToListAsync(ct);
        var since = active.GroupBy(r => r.AgentId).ToDictionary(g => g.Key, g => g.Min(r => r.StartedAt ?? r.CreatedAt));
        var delegating = await AgentStatusBroadcaster.DelegatingToAsync(db, ids, ct);
        var threads = await db.Threads.AsNoTracking().Where(t => t.ArchivedAt == null)
            .GroupBy(t => t.AgentId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var runsToday = await db.Runs.AsNoTracking().Where(r => r.CreatedAt >= today)
            .GroupBy(r => r.AgentId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var usageToday = await db.UsageRecords.AsNoTracking().Where(u => u.CreatedAt >= today && u.AgentId != null)
            .GroupBy(u => u.AgentId!.Value)
            .Select(g => new { g.Key, Tokens = g.Sum(u => u.InputTokens + u.OutputTokens), Cost = g.Sum(u => u.CostMicroUsd) })
            .ToDictionaryAsync(g => g.Key, g => (g.Tokens, g.Cost), ct);
        var order = await RailOrderAsync(userId, ct);

        var result = new List<HomeAgentDto>(agents.Count);
        foreach (var agent in agents)
        {
            var state = states.GetValueOrDefault(agent.Id);
            var config = configs.GetValueOrDefault(agent.Id);
            var status = !agent.Enabled ? AgentStatus.Disabled : state?.Status ?? AgentStatus.Idle;
            var waiting = Math.Max(pending.GetValueOrDefault(agent.Id), state?.PendingInputCount ?? 0);
            var hasComputer = config?.Sandbox.Enabled == true;
            var (tokens, cost) = usageToday.GetValueOrDefault(agent.Id);
            result.Add(new HomeAgentDto(
                agent.Id,
                agent.Slug,
                agent.Name,
                agent.Description,
                status,
                Group(agent.Enabled, status, waiting, state?.ActiveRunCount ?? 0),
                agent.Enabled ? state?.CurrentActivity : null,
                since.TryGetValue(agent.Id, out var start) ? start : null,
                state?.LastActivityAt,
                agent.Appearance.ForAgent(agent.Id).AvatarSeed ?? agent.Id.ToString("N"),
                waiting,
                delegating.GetValueOrDefault(agent.Id) ?? [],
                hasComputer,
                Screen(hasComputer, config, sandboxes.TryGetValue(agent.Id, out var sandbox) ? sandbox : null),
                new HomeAgentStatsDto(threads.GetValueOrDefault(agent.Id), runsToday.GetValueOrDefault(agent.Id), tokens, UsageReportService.ToUsd(cost))));
        }
        return RailOrder(result, order);
    }

    /// <summary>The room's grouping (spec 23, <c>room.ts</c> <c>groupOf</c>).</summary>
    public static string Group(bool enabled, AgentStatus status, int pending, int activeRuns)
    {
        if (pending > 0 || status == AgentStatus.WaitingForInput)
        {
            return "needsYou";
        }
        if (!enabled || status == AgentStatus.Disabled)
        {
            return "resting";
        }
        if (status == AgentStatus.Error)
        {
            return "needsYou";
        }
        return status == AgentStatus.Running || activeRuns > 0 ? "working" : "around";
    }

    /// <summary>
    /// A screen is <c>live</c> while the sandbox runs with a headful browser (the only display, spec 10), <c>asleep</c>
    /// while a computer that has one is suspended or stopped, and <c>none</c> otherwise.
    /// </summary>
    private static string Screen(bool hasComputer, AgentConfig? config, SandboxStatus? sandbox)
    {
        if (!hasComputer || config?.Browser.Mode != BrowserMode.Headful)
        {
            return "none";
        }
        return sandbox switch
        {
            SandboxStatus.Running => "live",
            SandboxStatus.Suspended or SandboxStatus.Stopped or SandboxStatus.Provisioning => "asleep",
            _ => "none",
        };
    }

    /// <summary>The user's rail order (<c>layout.rail.agentIds</c>, spec 23): listed agents first, the rest after.</summary>
    private async Task<IReadOnlyList<Guid>> RailOrderAsync(Guid userId, CancellationToken ct)
    {
        var layout = (await preferences.GetAsync(userId, PreferenceSchemas.Layout, ct)).Value;
        if (layout.ValueKind == JsonValueKind.Object && layout.TryGetProperty("rail", out var rail) && rail.ValueKind == JsonValueKind.Object
            && rail.TryGetProperty("agentIds", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            return [.. list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String && e.TryGetGuid(out _)).Select(e => e.GetGuid())];
        }
        return [];
    }

    private static List<HomeAgentDto> RailOrder(List<HomeAgentDto> agents, IReadOnlyList<Guid> order)
    {
        var rank = order.Select((id, i) => (id, i)).GroupBy(p => p.id).ToDictionary(g => g.Key, g => g.First().i);
        return [.. agents.Select((a, i) => (a, i)).OrderBy(p => rank.TryGetValue(p.a.Id, out var r) ? r : order.Count + p.i).Select(p => p.a)];
    }

    // ---- inbox ----

    private async Task<HomeInboxDto> InboxAsync(CancellationToken ct)
    {
        var query = db.InputRequests.AsNoTracking().Where(r => r.Status == InputRequestStatus.Pending);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(InboxItems).ToListAsync(ct);
        return new HomeInboxDto(count, [.. rows.Select(r => new HomeInboxItemDto(
            r.Id, r.Kind == InputRequestKind.Approval ? "approval" : "question", r.AgentId, Summary(r), r.CreatedAt))]);
    }

    /// <summary>What the room shows for a request: an approval's summary or "Wants to run …", a question's prompt, a secret's name.</summary>
    private static string Summary(InputRequest request)
    {
        try
        {
            if (request.Kind == InputRequestKind.Approval)
            {
                var approval = request.Payload.Deserialize<ApprovalPayload>(OtomoJson.Options);
                return Shorten(approval?.Summary is { Length: > 0 } summary ? summary : $"Wants to run {approval?.ToolName}");
            }
            if (request.Kind == InputRequestKind.Secret)
            {
                // The name only: the agent's reason is untrusted text (spec 30 §6.9).
                return $"Needs a secret: {request.Payload.Deserialize<SecretPayload>(OtomoJson.Options)?.Name}";
            }
            return Shorten(request.Payload.Deserialize<QuestionPayload>(OtomoJson.Options)?.Prompt ?? "");
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static string Shorten(string text, int max = 200)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    // ---- threads ----

    private async Task<HomeThreadsDto> ThreadsAsync(CancellationToken ct)
    {
        // Top-level threads: delegation and mention threads belong to their parent's conversation.
        var threads = await db.Threads.AsNoTracking().Where(t => t.ArchivedAt == null && t.ParentThreadId == null)
            .OrderByDescending(t => t.LastEntryAt ?? t.CreatedAt).ThenByDescending(t => t.Id).Take(RecentThreads).ToListAsync(ct);
        var ids = threads.Select(t => t.Id).ToArray();
        var guests = await db.ThreadGuests.AsNoTracking().Where(g => ids.Contains(g.ThreadId)).Select(g => new { g.ThreadId, g.AgentId }).ToListAsync(ct);
        var runs = await db.Runs.AsNoTracking().Where(r => ids.Contains(r.ThreadId))
            .Select(r => new { r.ThreadId, r.Status, r.CreatedAt, r.Id }).ToListAsync(ct);
        var latest = runs.GroupBy(r => r.ThreadId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).ToList());
        return new HomeThreadsDto([.. threads.Select(t => new HomeThreadDto(
            t.Id,
            t.Title,
            t.AgentId,
            [.. guests.Where(g => g.ThreadId == t.Id).Select(g => g.AgentId)],
            ThreadState(latest.GetValueOrDefault(t.Id)?.Select(r => r.Status).ToList()),
            t.LastEntryAt ?? t.CreatedAt,
            null))]);
    }

    /// <summary>Waiting or running while a run is active; failed when the latest run failed; idle otherwise.</summary>
    private static string ThreadState(List<RunStatus>? newestFirst)
    {
        if (newestFirst is null or { Count: 0 })
        {
            return "idle";
        }
        if (newestFirst.Contains(RunStatus.WaitingForInput))
        {
            return "waiting";
        }
        if (newestFirst.Any(s => s is RunStatus.Queued or RunStatus.Running))
        {
            return "running";
        }
        return newestFirst[0] is RunStatus.Failed or RunStatus.Interrupted ? "failed" : "idle";
    }

    // ---- delegations ----

    private async Task<IReadOnlyList<HomeDelegationDto>> DelegationsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var dayAgo = now.AddDays(-1);
        var children = await (
            from child in db.Runs.AsNoTracking()
            where child.Origin == RunOrigin.Delegation && child.ParentRunId != null
                && (child.Status == RunStatus.Queued || child.Status == RunStatus.Running || child.Status == RunStatus.WaitingForInput
                    || child.CreatedAt >= dayAgo)
            join parent in db.Runs.AsNoTracking() on child.ParentRunId equals parent.Id
            orderby child.CreatedAt descending, child.Id descending
            select new { child.Id, ParentRunId = child.ParentRunId!.Value, From = parent.AgentId, To = child.AgentId, child.Status, child.CreatedAt, child.StartedAt, child.CompletedAt })
            .Take(200).ToListAsync(ct);
        var parentIds = children.Select(c => c.ParentRunId).Distinct().ToArray();
        var calls = await db.ToolCalls.AsNoTracking().Where(c => parentIds.Contains(c.RunId) && c.ToolName == DelegateToAgentTool.Name)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Select(c => new { c.Id, c.RunId, c.ArgumentsJson }).ToListAsync(ct);
        var slugs = await db.Agents.AsNoTracking().Select(a => new { a.Id, a.Slug }).ToDictionaryAsync(a => a.Id, a => a.Slug, ct);

        // A child run has no link to the call that started it here: each child takes the first unused call of its parent
        // run that names its agent, oldest first (calls and children are made in the same order).
        var used = new HashSet<Guid>();
        var result = new List<HomeDelegationDto>(children.Count);
        foreach (var child in children.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id))
        {
            var slug = slugs.GetValueOrDefault(child.To) ?? "";
            var call = calls.FirstOrDefault(c => c.RunId == child.ParentRunId && !used.Contains(c.Id)
                    && string.Equals(DelegationDirectory.NormalizeSlug(Arg(c.ArgumentsJson, "agent")), slug, StringComparison.OrdinalIgnoreCase))
                ?? calls.FirstOrDefault(c => c.RunId == child.ParentRunId && !used.Contains(c.Id));
            if (call is not null)
            {
                used.Add(call.Id);
            }
            var task = Arg(call?.ArgumentsJson, "task")?.ReplaceLineEndings(" ").Trim() ?? "";
            result.Add(new HomeDelegationDto(
                child.Id,
                child.From,
                child.To,
                Arg(call?.ArgumentsJson, "mode") == "async" ? "async" : "wait",
                DelegationState(child.Status),
                task.Length <= TaskLength ? task : task[..TaskLength],
                child.StartedAt ?? child.CreatedAt,
                child.CompletedAt));
        }
        result.Reverse();
        return result;
    }

    private static string? Arg(JsonElement? args, string name) =>
        args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string DelegationState(RunStatus status) => status switch
    {
        RunStatus.Queued => "queued",
        RunStatus.Running => "running",
        RunStatus.WaitingForInput => "waiting",
        RunStatus.Completed => "succeeded",
        RunStatus.Cancelled => "cancelled",
        _ => "failed",
    };

    // ---- jobs, artifacts, knowledge, prompts ----

    private async Task<HomeJobsDto> JobsAsync(CancellationToken ct)
    {
        // Triggers and job runs have no workspace filter of their own: they are reached through the filtered jobs (D29).
        var next = await (
            from j in db.Jobs.AsNoTracking()
            where j.Enabled && j.ArchivedAt == null
            join t in db.JobTriggers.AsNoTracking() on j.Id equals t.JobId
            where t.Enabled && t.Kind == JobTriggerKind.Cron && t.NextFireAt != null
            select new { j.Id, j.Name, j.AgentId, t.NextFireAt }).ToListAsync(ct);
        var upcoming = next.OrderBy(n => n.NextFireAt).Take(UpcomingJobs).Select(n => new HomeUpcomingJobDto(n.Id, n.Name, n.AgentId, n.NextFireAt!.Value)).ToList();
        var runs = await (
            from r in db.JobRuns.AsNoTracking()
            join j in db.Jobs.AsNoTracking() on r.JobId equals j.Id
            where r.Status != JobRunStatus.Queued
            orderby r.CreatedAt descending, r.Id descending
            select new { r.JobId, r.Status, r.CompletedAt }).Take(RecentJobRuns).ToListAsync(ct);
        return new HomeJobsDto(upcoming, [.. runs.Select(r => new HomeJobRunDto(r.JobId, r.Status, r.CompletedAt))]);
    }

    private async Task<HomeArtifactsDto> ArtifactsAsync(CancellationToken ct)
    {
        var live = db.Artifacts.AsNoTracking().Where(a => a.ArchivedAt == null);
        var pinned = await live.Where(a => a.Pinned).OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Take(RecentArtifacts).ToListAsync(ct);
        var recent = await live.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Take(RecentArtifacts).ToListAsync(ct);
        static HomeArtifactDto Dto(Artifact a) => new(a.Id, a.Title, a.Kind, a.AgentId, a.UpdatedAt, null);
        return new HomeArtifactsDto([.. pinned.Select(Dto)], [.. recent.Select(Dto)]);
    }

    private async Task<HomeKnowledgeDto> KnowledgeAsync(CancellationToken ct)
    {
        var bases = await db.KnowledgeBases.AsNoTracking().OrderBy(b => b.Name).ToListAsync(ct);
        var versions = await (
            from a in db.Agents.AsNoTracking()
            where a.ArchivedAt == null
            join v in db.AgentVersions.AsNoTracking() on a.CurrentVersionId equals v.Id
            select new { a.Id, v.Config }).ToListAsync(ct);
        return new HomeKnowledgeDto([.. bases.Select(b => new HomeKnowledgeBaseDto(
            b.Id, b.Name, b.DocumentCount, null, b.UpdatedAt,
            [.. versions.Where(v => v.Config.Knowledge.KnowledgeBaseIds.Contains(b.Id)).Select(v => v.Id)]))]);
    }

    private async Task<IReadOnlyList<HomePromptDto>> PromptsAsync(CancellationToken ct) =>
        await db.SlashCommands.AsNoTracking().Where(c => c.Enabled).OrderBy(c => c.Name)
            .Select(c => new HomePromptDto(c.Id, c.Name, c.Description, c.AgentId)).ToListAsync(ct);

    // ---- usage ----

    private async Task<HomeUsageDto> UsageAsync(CancellationToken ct)
    {
        const string Currency = "USD";
        var summary = await usage.SummaryAsync(ct);
        var week = summary.Last7Days.From;
        var byAgent = await db.UsageRecords.AsNoTracking().Where(u => u.CreatedAt >= week && u.AgentId != null)
            .GroupBy(u => u.AgentId!.Value)
            .Select(g => new { g.Key, Tokens = g.Sum(u => u.InputTokens + u.OutputTokens), Cost = g.Sum(u => u.CostMicroUsd) })
            .ToListAsync(ct);
        static HomeUsageTotalsDto Totals(UsageTotalsDto t) => new(t.InputTokens + t.OutputTokens, t.CostUsd, Currency);
        return new HomeUsageDto(
            Totals(summary.Today),
            Totals(summary.Last7Days),
            [.. byAgent.OrderByDescending(a => a.Cost).ThenByDescending(a => a.Tokens).Select(a => new HomeAgentUsageDto(a.Key, a.Tokens, UsageReportService.ToUsd(a.Cost)))]);
    }
}
