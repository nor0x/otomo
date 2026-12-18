using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Runtime.Inputs;

namespace Otomo.Server.Agents;

/// <summary>
/// "Always allow" from an approval card (spec 15 §6.3): adds the patterns to the agent's allow list by saving a new agent
/// version through <see cref="AgentService.SaveConfigAsync"/>, the single write path of agent configs.
/// </summary>
internal sealed class ApprovalRuleStore(OtomoDbContext db, AgentService agents) : IApprovalRuleStore
{
    public const string ChangeNote = "Approval rule added from chat";

    public async Task AddAllowPatternsAsync(Guid agentId, IReadOnlyList<string> patterns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var version = await db.AgentVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == agent.CurrentVersionId, ct)
            ?? throw OtomoException.NotFound("agent_not_found", "The agent has no configuration.");
        var config = version.Config;
        var missing = patterns.Where(p => !config.Approval.Allow.Contains(p, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
        if (missing.Length == 0)
        {
            return;
        }
        config = config with { Approval = config.Approval with { Allow = [.. config.Approval.Allow, .. missing] } };
        await agents.SaveConfigAsync(agent, config, ChangeNote, ct);
    }
}
