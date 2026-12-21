using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;

namespace Otomo.Persistence.References;

/// <summary>
/// Scans the current versions of all agents for references to an item (spec 02 §4.12, DM-09).
/// References live inside JSON, so the check runs in memory.
/// </summary>
public sealed class ReferenceGuard(OtomoDbContext db) : IReferenceGuard
{
    public async Task EnsureUnreferencedAsync(ReferencedKind kind, Guid id, CancellationToken ct)
    {
        var agents = await FindAgentsReferencingAsync(kind, id, ct);
        if (agents.Count > 0)
        {
            var error = OtomoException.Conflict("in_use", $"This {Describe(kind)} is used by: {string.Join(", ", agents)}.");
            error.Details["agents"] = agents;
            throw error;
        }
    }

    /// <summary>Names of the agents whose current version references the item.</summary>
    public async Task<IReadOnlyList<string>> FindAgentsReferencingAsync(ReferencedKind kind, Guid id, CancellationToken ct)
    {
        var current = await (
            from agent in db.Agents.AsNoTracking()
            join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
            select new { agent.Name, version.Config }).ToListAsync(ct);

        return current
            .Where(a => References(a.Config, kind, id))
            .Select(a => a.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool References(AgentConfig config, ReferencedKind kind, Guid id)
    {
        ArgumentNullException.ThrowIfNull(config);
        return kind switch
        {
            ReferencedKind.Skill => config.SkillIds.Contains(id),
            ReferencedKind.McpServer => config.McpServers.Any(m => m.McpServerId == id),
            ReferencedKind.KnowledgeBase => config.Knowledge.KnowledgeBaseIds.Contains(id),
            ReferencedKind.OutputType => config.OutputTypeId == id,
            ReferencedKind.ProviderConnection =>
                config.Model.Primary?.ConnectionId == id
                || config.Model.Fallbacks.Any(f => f.ConnectionId == id)
                || config.Approval.AutoApproverModel?.ConnectionId == id,
            ReferencedKind.SandboxTemplate => config.Sandbox.TemplateId == id,
            ReferencedKind.Secret => config.Harness.ExternalCli?.ApiKeySecretId == id,
            ReferencedKind.Agent => config.Delegation.AllowedAgentIds.Contains(id),
            ReferencedKind.CliAccount => config.Harness.Kind == HarnessKind.ExternalCli && config.Harness.ExternalCli?.AccountId == id,
            _ => false,
        };
    }

    private static string Describe(ReferencedKind kind) => kind switch
    {
        ReferencedKind.McpServer => "MCP server",
        ReferencedKind.KnowledgeBase => "knowledge base",
        ReferencedKind.OutputType => "output type",
        ReferencedKind.ProviderConnection => "provider connection",
        ReferencedKind.SandboxTemplate => "sandbox template",
        ReferencedKind.CliAccount => "CLI account",
        _ => kind.ToString().ToLowerInvariant(),
    };
}
