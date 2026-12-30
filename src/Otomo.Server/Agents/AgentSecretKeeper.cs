using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Persistence;
using Otomo.Runtime.SessionSecrets;

namespace Otomo.Server.Agents;

/// <summary>
/// "Keep for this agent" (spec 32 §6.7): the one path where a value given in a conversation is stored, encrypted, because
/// the user chose it. Creates a <c>Token</c> secret named <c>NAME (agent)</c> and saves a config version that maps the
/// name to it, attributed to the signed-in user. When the version can't be saved the secret is deleted again.
/// </summary>
public sealed partial class AgentSecretKeeper(
    OtomoDbContext db, ISecretStore secrets, AgentService agents, ILogger<AgentSecretKeeper> log) : IAgentSecretKeeper
{
    private const int MaxSecretName = 100;

    public async Task<string> KeepAsync(Guid agentId, string name, string value, CancellationToken ct)
    {
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw Changed("The agent no longer exists.");
        var current = await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
        var config = (current ?? new AgentConfig()).Normalize();
        if (!config.Sandbox.Enabled)
        {
            throw Changed($"{agent.Name} no longer has a sandbox.");
        }
        var secret = await secrets.CreateAsync(await FreeNameAsync(name, agent.Name, ct), value, SecretKind.Token,
            $"Kept for {agent.Name} from a conversation", ct);
        try
        {
            var env = new Dictionary<string, Guid>(config.Sandbox.SecretEnv, StringComparer.Ordinal) { [name] = secret.Id };
            var updated = config with { Sandbox = config.Sandbox with { SecretEnv = env } };
            await agents.SaveConfigAsync(agent, updated, $"Kept {name} from a conversation", ct);
            return agent.Name;
        }
        catch (Exception ex) when (ex is OtomoException or DbUpdateException)
        {
            // Nothing references the new secret: the version wasn't saved. Forget what the failed save left tracked first.
            db.ChangeTracker.Clear();
            await secrets.DeleteAsync(secret.Id, CancellationToken.None);
            LogNotKept(agentId, name, ex is OtomoException o ? o.ErrorCode : ex.GetType().Name);
            throw Changed($"{agent.Name}'s settings could not be saved ({ex.Message}). The value is provided for this conversation only.");
        }
    }

    /// <summary><c>NAME (agent)</c>, then <c>NAME (agent) 2</c>, … within the name limit.</summary>
    private async Task<string> FreeNameAsync(string name, string agentName, CancellationToken ct)
    {
        var baseName = $"{name} ({agentName})";
        if (baseName.Length > MaxSecretName - 4)
        {
            baseName = baseName[..(MaxSecretName - 5)] + "…";
        }
        var taken = (await db.Secrets.AsNoTracking().Where(s => s.Name.StartsWith(baseName)).Select(s => s.Name).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = baseName;
        for (var n = 2; taken.Contains(candidate); n++)
        {
            candidate = $"{baseName} {n}";
        }
        return candidate;
    }

    private static OtomoException Changed(string message) => OtomoException.Conflict("agent_config_changed", message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not keep variable {Name} for agent {AgentId}: {Error}")]
    private partial void LogNotKept(Guid agentId, string name, string error);
}
