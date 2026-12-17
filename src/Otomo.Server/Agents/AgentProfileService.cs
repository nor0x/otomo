using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Persistence;
using Otomo.Server.Artifacts;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;

namespace Otomo.Server.Agents;

public sealed record ProfileModelDto(string ConnectionName, string ModelId, string DisplayName);

public sealed record ProfileKnowledgeBaseDto(Guid Id, string Name, int DocumentCount, KnowledgeBaseStatus Status);

public sealed record ProfileKnowsDto(IReadOnlyList<ProfileKnowledgeBaseDto> KnowledgeBases, bool AutoRetrieve, bool AllowWrite);

public sealed record ProfileSkillDto(Guid Id, string Name, string Description);

/// <summary>A tool group: <c>files</c>, <c>shell</c>, <c>web</c>, <c>browser</c>, <c>knowledge</c>, <c>output</c> or <c>agents</c>.</summary>
public sealed record ProfileToolGroupDto(string Group, bool Enabled);

public sealed record ProfileMcpServerDto(Guid Id, string Name, int ToolCount);

public sealed record ProfileCanDto(IReadOnlyList<ProfileSkillDto> Skills, IReadOnlyList<ProfileToolGroupDto> ToolGroups, IReadOnlyList<ProfileMcpServerDto> McpServers);

public sealed record ProfileOutputTypeDto(Guid Id, string Name, OutputKind Kind);

public sealed record ProfileMakesDto(ProfileOutputTypeDto? OutputType, IReadOnlyList<ArtifactDto> RecentArtifacts, int ArtifactCount);

public sealed record ProfileRoutineDto(Guid Id, string Name, bool Enabled, DateTimeOffset? NextFireAt, JobRunStatus? LastRunStatus);

public sealed record ProfileDelegationDto(bool Enabled, IReadOnlyList<Guid> AllowedAgentIds);

public sealed record ProfileColleagueDto(Guid AgentId, string Name, string Slug, string AvatarSeed, int Mentions, int Delegations);

public sealed record ProfileWorksWithDto(bool ColleaguesEnabled, ProfileDelegationDto Delegation, IReadOnlyList<ProfileColleagueDto> Recent);

/// <summary>The agent's sandbox; <c>status</c> is null until the sandbox is first created.</summary>
public sealed record ProfileSandboxDto(SandboxStatus? Status, string TemplateName);

public sealed record ProfileComputerDto(ProfileSandboxDto? Sandbox, BrowserMode BrowserMode);

/// <summary><c>cost7d</c> is null when the agent used no model in the last 7 days.</summary>
public sealed record ProfileStatsDto(int Threads, int Runs7d, decimal? Cost7d);

/// <summary>
/// An agent's profile (spec 23 §5.2): who it is, what it knows, can and makes, its routines, who it works with and its
/// computer. Names, descriptions and counts only: no secret values or names, no MCP server URLs.
/// </summary>
public sealed record AgentProfileDto(
    AgentDto Agent,
    ProfileModelDto? Model,
    HarnessKind Harness,
    ProfileKnowsDto Knows,
    ProfileCanDto Can,
    ProfileMakesDto Makes,
    IReadOnlyList<ProfileRoutineDto> Routines,
    ProfileWorksWithDto WorksWith,
    ProfileComputerDto Computer,
    ProfileStatsDto Stats);

/// <summary>Builds <see cref="AgentProfileDto"/> from relational queries only (no JSON queries on entries).</summary>
internal sealed class AgentProfileService(OtomoDbContext db, ArtifactService artifacts, TimeProvider time)
{
    /// <summary>Agents shown in <c>worksWith.recent</c>.</summary>
    public const int RecentColleagues = 8;

    /// <summary>Artifacts shown in <c>makes.recentArtifacts</c>.</summary>
    public const int RecentArtifacts = 3;

    private static readonly string[] FileTools = ["read_file", "write_file", "edit_file", "list_files", "search_files"];

    public async Task<AgentProfileDto> BuildAsync(AgentDto agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var config = agent.CurrentVersion.Config;
        var now = time.GetUtcNow();
        return new AgentProfileDto(
            agent,
            agent.HarnessKind == HarnessKind.Native ? await ModelAsync(config, ct) : null,
            agent.HarnessKind,
            await KnowsAsync(config, ct),
            await CanAsync(config, ct),
            await MakesAsync(agent.Id, config, ct),
            await RoutinesAsync(agent.Id, ct),
            new ProfileWorksWithDto(
                // ColleaguesConfig arrives with spec 23 AF-14; until then every agent knows its colleagues (its default).
                ColleaguesEnabled: true,
                new ProfileDelegationDto(config.Delegation.Enabled, config.Delegation.AllowedAgentIds),
                await RecentColleaguesAsync(agent.Id, now.AddDays(-30), ct)),
            await ComputerAsync(agent.Id, config, ct),
            await StatsAsync(agent.Id, now.AddDays(-7), ct));
    }

    private async Task<ProfileModelDto?> ModelAsync(AgentConfig config, CancellationToken ct)
    {
        var model = config.Model.Primary;
        if (model is null)
        {
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.Workspace.WorkspaceId, ct);
            model = workspace?.Settings.DefaultModel;
        }
        if (model is null)
        {
            return null;
        }
        var connection = await db.ProviderConnections.AsNoTracking().Where(c => c.Id == model.ConnectionId).Select(c => c.Name).FirstOrDefaultAsync(ct);
        if (connection is null)
        {
            return null;
        }
        var displayName = await db.ModelInfos.AsNoTracking()
            .Where(m => m.ConnectionId == model.ConnectionId && m.ModelId == model.ModelId).Select(m => m.DisplayName).FirstOrDefaultAsync(ct);
        return new ProfileModelDto(connection, model.ModelId, string.IsNullOrEmpty(displayName) ? model.ModelId : displayName);
    }

    private async Task<ProfileKnowsDto> KnowsAsync(AgentConfig config, CancellationToken ct)
    {
        var ids = config.Knowledge.KnowledgeBaseIds;
        var bases = await db.KnowledgeBases.AsNoTracking().Where(k => ids.Contains(k.Id))
            .Select(k => new ProfileKnowledgeBaseDto(k.Id, k.Name, k.DocumentCount, k.Status)).ToListAsync(ct);
        return new ProfileKnowsDto(InConfigOrder(bases, ids, b => b.Id), config.Knowledge.AutoRetrieve, config.Knowledge.AllowWrite);
    }

    private async Task<ProfileCanDto> CanAsync(AgentConfig config, CancellationToken ct)
    {
        var skillIds = config.SkillIds;
        var skills = await db.Skills.AsNoTracking().Where(s => skillIds.Contains(s.Id))
            .Select(s => new ProfileSkillDto(s.Id, s.Name, s.Description)).ToListAsync(ct);

        var serverIds = config.McpServers.Select(b => b.McpServerId).ToArray();
        var servers = await db.McpServers.AsNoTracking().Where(s => serverIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name, s.ToolCache }).ToListAsync(ct);
        var mcp = config.McpServers.Select(binding => servers.FirstOrDefault(s => s.Id == binding.McpServerId) is { } server
                ? new ProfileMcpServerDto(server.Id, server.Name, binding.AllowedTools is { } allowed
                    ? server.ToolCache.Count(t => allowed.Contains(t.Name, StringComparer.Ordinal))
                    : server.ToolCache.Length)
                : null)
            .OfType<ProfileMcpServerDto>().ToList();

        return new ProfileCanDto(InConfigOrder(skills, skillIds, s => s.Id), ToolGroups(config), mcp);
    }

    /// <summary>The tool groups of spec 23 §5.2, from the same settings that give the runtime its tools (spec 06 §5.4).</summary>
    internal static IReadOnlyList<ProfileToolGroupDto> ToolGroups(AgentConfig config)
    {
        var builtins = config.Tools.EnabledBuiltins;
        var sandbox = config.Sandbox.Enabled;
        return
        [
            new("files", sandbox && FileTools.Any(builtins.Contains)),
            new("shell", sandbox && builtins.Contains("shell")),
            new("web", builtins.Contains("web_fetch")),
            new("browser", config.Browser.Mode != BrowserMode.Off),
            new("knowledge", config.Knowledge.KnowledgeBaseIds.Length > 0),
            new("output", builtins.Contains("publish_artifact")),
            new("agents", config.Delegation.Enabled),
        ];
    }

    private async Task<ProfileMakesDto> MakesAsync(Guid agentId, AgentConfig config, CancellationToken ct)
    {
        ProfileOutputTypeDto? outputType = null;
        if (config.OutputTypeId is { } outputTypeId)
        {
            outputType = await db.OutputTypes.AsNoTracking().Where(o => o.Id == outputTypeId)
                .Select(o => new ProfileOutputTypeDto(o.Id, o.Name, o.Kind)).FirstOrDefaultAsync(ct);
        }
        var (rows, current) = await artifacts.ListAsync(
            new ArtifactQuery(agentId, null, null, null, null, false), PageRequest.From(RecentArtifacts, null), ct);
        var count = await db.Artifacts.AsNoTracking().CountAsync(a => a.AgentId == agentId && a.ArchivedAt == null, ct);
        return new ProfileMakesDto(
            outputType,
            [.. rows.Take(RecentArtifacts).Select(a => ArtifactEndpoints.ToDto(a, current.GetValueOrDefault(a.CurrentVersionId)))],
            count);
    }

    private async Task<IReadOnlyList<ProfileRoutineDto>> RoutinesAsync(Guid agentId, CancellationToken ct)
    {
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.AgentId == agentId && j.ArchivedAt == null)
            .OrderBy(j => j.Name).ThenBy(j => j.Id).Select(j => new { j.Id, j.Name, j.Enabled }).ToListAsync(ct);
        var jobIds = jobs.Select(j => j.Id).ToArray();
        var triggers = await db.JobTriggers.AsNoTracking()
            .Where(t => jobIds.Contains(t.JobId) && t.Enabled && t.NextFireAt != null)
            .Select(t => new { t.JobId, t.NextFireAt }).ToListAsync(ct);
        var lastRuns = await db.JobRuns.AsNoTracking()
            .Where(r => jobIds.Contains(r.JobId)
                && !db.JobRuns.Any(later => later.JobId == r.JobId
                    && (later.CreatedAt > r.CreatedAt || (later.CreatedAt == r.CreatedAt && later.Id.CompareTo(r.Id) > 0))))
            .Select(r => new { r.JobId, r.Status }).ToListAsync(ct);
        return [.. jobs.Select(j => new ProfileRoutineDto(
            j.Id, j.Name, j.Enabled,
            triggers.Where(t => t.JobId == j.Id).Min(t => t.NextFireAt),
            lastRuns.FirstOrDefault(r => r.JobId == j.Id)?.Status))];
    }

    /// <summary>
    /// Agents this one worked with since <paramref name="since"/>, both directions: delegations (a run with a parent
    /// run of the other agent) and guest runs (<c>Origin = Mention</c>, whose guest thread's parent is the host's thread).
    /// </summary>
    private async Task<IReadOnlyList<ProfileColleagueDto>> RecentColleaguesAsync(Guid agentId, DateTimeOffset since, CancellationToken ct)
    {
        var delegations = await (
            from child in db.Runs.AsNoTracking()
            join parent in db.Runs.AsNoTracking() on child.ParentRunId equals parent.Id
            where child.CreatedAt >= since && child.AgentId != parent.AgentId && (child.AgentId == agentId || parent.AgentId == agentId)
            select child.AgentId == agentId ? parent.AgentId : child.AgentId)
            .GroupBy(other => other).Select(g => new { AgentId = g.Key, Count = g.Count() }).ToListAsync(ct);
        var mentions = await (
            from run in db.Runs.AsNoTracking()
            where run.Origin == RunOrigin.Mention && run.CreatedAt >= since
            join guestThread in db.Threads.AsNoTracking() on run.ThreadId equals guestThread.Id
            join hostThread in db.Threads.AsNoTracking() on guestThread.ParentThreadId equals hostThread.Id
            where run.AgentId != hostThread.AgentId && (run.AgentId == agentId || hostThread.AgentId == agentId)
            select run.AgentId == agentId ? hostThread.AgentId : run.AgentId)
            .GroupBy(other => other).Select(g => new { AgentId = g.Key, Count = g.Count() }).ToListAsync(ct);
        if (delegations.Count == 0 && mentions.Count == 0)
        {
            return [];
        }
        var ids = delegations.Select(d => d.AgentId).Concat(mentions.Select(m => m.AgentId)).Distinct().ToArray();
        var agents = await db.Agents.AsNoTracking().Where(a => ids.Contains(a.Id)).ToListAsync(ct);
        return [.. agents
            .Select(a => new ProfileColleagueDto(a.Id, a.Name, a.Slug, a.Appearance.ForAgent(a.Id).AvatarSeed!,
                mentions.FirstOrDefault(m => m.AgentId == a.Id)?.Count ?? 0,
                delegations.FirstOrDefault(d => d.AgentId == a.Id)?.Count ?? 0))
            .OrderByDescending(c => c.Mentions + c.Delegations).ThenBy(c => c.Slug, StringComparer.Ordinal)
            .Take(RecentColleagues)];
    }

    private async Task<ProfileComputerDto> ComputerAsync(Guid agentId, AgentConfig config, CancellationToken ct)
    {
        if (!config.Sandbox.Enabled)
        {
            return new ProfileComputerDto(null, config.Browser.Mode);
        }
        var sandbox = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId == agentId)
            .Select(s => new { s.Status, s.TemplateId }).FirstOrDefaultAsync(ct);
        var templateId = sandbox?.TemplateId ?? config.Sandbox.TemplateId;
        if (templateId is null)
        {
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.Workspace.WorkspaceId, ct);
            templateId = workspace?.Settings.DefaultSandboxTemplateId ?? WellKnownIds.DefaultSandboxTemplate;
        }
        var templateName = await db.SandboxTemplates.AsNoTracking().Where(t => t.Id == templateId).Select(t => t.Name).FirstOrDefaultAsync(ct);
        return new ProfileComputerDto(new ProfileSandboxDto(sandbox?.Status, templateName ?? ""), config.Browser.Mode);
    }

    private async Task<ProfileStatsDto> StatsAsync(Guid agentId, DateTimeOffset since, CancellationToken ct)
    {
        var threads = await db.Threads.AsNoTracking().CountAsync(t => t.AgentId == agentId && t.ArchivedAt == null, ct);
        var runs = await db.Runs.AsNoTracking().CountAsync(r => r.AgentId == agentId && r.CreatedAt >= since, ct);
        var usage = db.UsageRecords.AsNoTracking().Where(u => u.AgentId == agentId && u.CreatedAt >= since);
        decimal? cost = await usage.AnyAsync(ct) ? await usage.SumAsync(u => u.CostMicroUsd, ct) / 1_000_000m : null;
        return new ProfileStatsDto(threads, runs, cost);
    }

    private static List<T> InConfigOrder<T>(List<T> rows, Guid[] order, Func<T, Guid> id) =>
        [.. rows.OrderBy(r => Array.IndexOf(order, id(r)))];
}
