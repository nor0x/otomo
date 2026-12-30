using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Mcp;
using Otomo.Persistence;
using Otomo.Runtime;

namespace Otomo.Server.Runtime;

/// <summary>The runtime's reads on top of <see cref="OtomoDbContext"/> (workspace-filtered, no tracking).</summary>
internal sealed class EfRuntimeStore(OtomoDbContext db, TimeProvider time, IMcpClientPool? pool = null) : IRuntimeStore
{
    public Task<Agent?> GetAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<AgentVersion?> GetAgentVersionAsync(Guid versionId, CancellationToken ct) =>
        db.AgentVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, ct);

    public async Task<IReadOnlyList<Agent>> GetAgentsBySlugsAsync(IReadOnlyCollection<string> slugs, CancellationToken ct) =>
        slugs.Count == 0 ? [] : await db.Agents.AsNoTracking().Where(a => slugs.Contains(a.Slug)).ToListAsync(ct);

    public async Task<IReadOnlyList<Agent>> GetAgentsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
        agentIds.Count == 0 ? [] : await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToListAsync(ct);

    public async Task<IReadOnlyList<Agent>> GetColleaguesAsync(Guid exceptAgentId, int limit, CancellationToken ct)
    {
        // Ordered in memory: database collations disagree on the order of slugs.
        var agents = await db.Agents.AsNoTracking()
            .Where(a => a.Id != exceptAgentId && a.Enabled && a.ArchivedAt == null && a.HarnessKind == HarnessKind.Native)
            .ToListAsync(ct);
        return [.. agents.OrderBy(a => a.Slug, StringComparer.Ordinal).Take(limit)];
    }

    public Task<Run?> GetRunAsync(Guid runId, CancellationToken ct) =>
        db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct);

    public async Task<IReadOnlyList<ThreadGuest>> GetThreadGuestsAsync(Guid threadId, CancellationToken ct) =>
        await db.ThreadGuests.AsNoTracking().Where(g => g.ThreadId == threadId).ToListAsync(ct);

    public Task<AgentThread?> GetThreadAsync(Guid threadId, CancellationToken ct) =>
        db.Threads.AsNoTracking().FirstOrDefaultAsync(t => t.Id == threadId, ct);

    public Task<Workspace?> GetWorkspaceAsync(CancellationToken ct) =>
        db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.CurrentWorkspaceId, ct);

    public async Task<string?> GetUserNameAsync(Guid? userId, CancellationToken ct)
    {
        if (userId is not { } id)
        {
            return null;
        }
        return await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<KnowledgeBase>> GetKnowledgeBasesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        await db.KnowledgeBases.AsNoTracking().Where(k => ids.Contains(k.Id)).OrderBy(k => k.Name).ToListAsync(ct);

    public async Task<IReadOnlyList<KnowledgeDocument>> ListKnowledgeDocumentsAsync(Guid knowledgeBaseId, CancellationToken ct) =>
        await db.KnowledgeDocuments.AsNoTracking().Where(d => d.KnowledgeBaseId == knowledgeBaseId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync(ct);

    public async Task<KnowledgeDocument?> GetKnowledgeDocumentAsync(Guid documentId, CancellationToken ct) =>
        await db.KnowledgeDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId, ct);

    public async Task<IReadOnlyList<Skill>> GetSkillsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        await db.Skills.AsNoTracking().Where(s => ids.Contains(s.Id) && s.Enabled).OrderBy(s => s.Name).ToListAsync(ct);

    /// <summary>Applies tool lists servers announced with <c>tools/list_changed</c> before returning (spec 13 §6.1).</summary>
    public async Task<IReadOnlyList<McpServer>> GetMcpServersAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var servers = await db.McpServers.AsNoTracking().Where(s => ids.Contains(s.Id)).OrderBy(s => s.Name).ToListAsync(ct);
        var changed = false;
        foreach (var server in servers)
        {
            if (pool?.TryTakeChangedTools(server.Id, out var tools) == true)
            {
                var tracked = await db.McpServers.FirstAsync(s => s.Id == server.Id, ct);
                tracked.ToolCache = server.ToolCache = tools;
                tracked.ToolCacheUpdatedAt = server.ToolCacheUpdatedAt = time.GetUtcNow();
                changed = true;
            }
        }
        if (changed)
        {
            await db.SaveChangesAsync(ct);
        }
        return servers;
    }

    public Task<OutputType?> GetOutputTypeAsync(Guid id, CancellationToken ct) =>
        db.OutputTypes.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct);

    public async Task<IReadOnlyCollection<string>> GetSandboxEnvNamesAsync(Guid agentId, Otomo.Core.Agents.AgentConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.Sandbox.Enabled)
        {
            return [];
        }
        // The template of the existing sandbox, else the configured one, else the workspace default (as the profile shows it).
        var templateId = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId == agentId).Select(s => (Guid?)s.TemplateId).FirstOrDefaultAsync(ct)
            ?? config.Sandbox.TemplateId;
        if (templateId is null)
        {
            var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.Workspace.WorkspaceId, ct);
            templateId = workspace?.Settings.DefaultSandboxTemplateId ?? Otomo.Core.WellKnownIds.DefaultSandboxTemplate;
        }
        var template = await db.SandboxTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == templateId, ct);
        return template is null ? [] : [.. template.EnvVars.Keys.Concat(template.SecretEnvVars.Keys).Distinct(StringComparer.Ordinal)];
    }

    public Task<InputRequest?> GetInputRequestAsync(Guid id, CancellationToken ct) =>
        db.InputRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
}

/// <summary>Sandbox availability from the server's features (spec 09 switches it on).</summary>
internal sealed class ServerRuntimeEnvironment(Microsoft.Extensions.Options.IOptions<Hosting.OtomoServerOptions> options, Sandboxes.SandboxEngine engine)
    : IRuntimeEnvironment
{
    public bool SandboxAvailable => Hosting.ServerFeatures.SandboxAvailable(options.Value, engine.Current);
}
