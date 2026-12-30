using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Persistence;
using Otomo.Runtime.SessionSecrets;

namespace Otomo.Server.Agents;

/// <summary>
/// Agent secret variables (spec 32 §6.1): reads the agent's current config and decrypts its secrets through the secret
/// store, which logs the purpose (never the value) and keeps <c>LastUsedAt</c> (debounced). Every resolved value is
/// registered for redaction in the thread (§6.5).
/// </summary>
public sealed partial class AgentSecretEnvService(OtomoDbContext db, ISecretStore secrets, ILogger<AgentSecretEnvService> log, IAgentSecretRedaction? redaction = null) : IAgentSecretEnv
{
    public async Task<IReadOnlyList<AgentSecretVariable>> ListAsync(Guid agentId, CancellationToken ct)
    {
        var map = await CurrentAsync(agentId, ct);
        if (map.Count == 0)
        {
            return [];
        }
        var usable = await UsableAsync(map, ct);
        return [.. map.Keys.Order(StringComparer.Ordinal).Select(name => new AgentSecretVariable(name, usable.Contains(map[name])))];
    }

    public async Task<AgentSecretValues> ResolveAsync(Guid agentId, Guid threadId, CancellationToken ct)
    {
        var map = await CurrentAsync(agentId, ct);
        if (map.Count == 0)
        {
            redaction?.Register(threadId, agentId, []);
            return AgentSecretValues.None;
        }
        var usable = await UsableAsync(map, ct);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var registrations = new List<AgentSecretRegistration>();
        var missing = new List<string>();
        foreach (var (name, secretId) in map.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!usable.Contains(secretId))
            {
                missing.Add(name);
                continue;
            }
            try
            {
                values[name] = await secrets.RevealAsync(secretId, $"agent {agentId}: env {name}", ct);
                registrations.Add(new AgentSecretRegistration(name, secretId, values[name]));
            }
            catch (Exception ex) when (ex is OtomoException or System.Security.Cryptography.CryptographicException)
            {
                LogRevealFailed(agentId, name, ex.GetType().Name);
                missing.Add(name);
            }
        }
        // Registered before the values are handed out, so the first output that echoes one is already redacted (§6.5).
        redaction?.Register(threadId, agentId, registrations);
        return new AgentSecretValues(values, missing);
    }

    private async Task<Dictionary<string, Guid>> CurrentAsync(Guid agentId, CancellationToken ct)
    {
        var config = await (
            from agent in db.Agents.AsNoTracking()
            join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
            where agent.Id == agentId
            select version.Config).FirstOrDefaultAsync(ct);
        return config is null ? [] : config.Normalize().Sandbox.SecretEnv;
    }

    /// <summary>The referenced secrets that exist and are not a model provider's key (D5, checked again at use).</summary>
    private async Task<HashSet<Guid>> UsableAsync(Dictionary<string, Guid> map, CancellationToken ct)
    {
        var ids = map.Values.Distinct().ToArray();
        var existing = await db.Secrets.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct);
        var modelKeys = await db.ProviderConnections.AsNoTracking()
            .Where(c => c.ApiKeySecretId != null && ids.Contains(c.ApiKeySecretId.Value)).Select(c => c.ApiKeySecretId!.Value).ToListAsync(ct);
        return [.. existing.Except(modelKeys)];
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not decrypt the secret of variable {Name} of agent {AgentId}: {Error}")]
    private partial void LogRevealFailed(Guid agentId, string name, string error);
}
