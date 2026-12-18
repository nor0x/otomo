using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;

namespace Otomo.Server.Orchestration;

/// <summary>An agent another agent may delegate to, with its live status (spec 17 §5.2).</summary>
public sealed record DelegatableAgent(Agent Agent, AgentRuntimeState? State);

/// <summary>Why a delegation is not allowed: a tool error for the model.</summary>
public sealed record DelegationRefusal(string Code, string Message);

/// <summary>
/// Who an agent may delegate to and whether a delegation from a run is allowed (spec 17 §6.2 step 1): delegation enabled,
/// target allowed, enabled, not archived and on the native harness, depth within <c>MaxDepth</c> (hard cap 5), no cycle over
/// the <c>ParentRunId</c> chain and at most 10 active child runs per parent run. Reads go through the workspace filter.
/// </summary>
public sealed class DelegationDirectory(OtomoDbContext db)
{
    /// <summary>Delegation depth never goes beyond this, whatever <c>Delegation.MaxDepth</c> says (spec 17 §8).</summary>
    public const int HardMaxDepth = 5;

    /// <summary>Active child runs one parent run may have at the same time (spec 17 §8).</summary>
    public const int MaxActiveChildRuns = 10;

    /// <summary>The longest <c>ParentRunId</c> chain that is walked; longer ones are refused (they cannot be valid).</summary>
    private const int MaxChain = 32;

    /// <summary>The agents <paramref name="callerId"/> may delegate to, by name (none when delegation is off).</summary>
    public async Task<IReadOnlyList<DelegatableAgent>> ListAsync(Guid callerId, DelegationSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.Enabled)
        {
            return [];
        }
        var query = db.Agents.AsNoTracking()
            .Where(a => a.Id != callerId && a.Enabled && a.ArchivedAt == null && a.HarnessKind == HarnessKind.Native);
        if (settings.AllowedAgentIds.Length > 0)
        {
            var allowed = settings.AllowedAgentIds;
            query = query.Where(a => allowed.Contains(a.Id));
        }
        var agents = await query.OrderBy(a => a.Name).ThenBy(a => a.Slug).ToListAsync(ct);
        var ids = agents.Select(a => a.Id).ToList();
        var states = await db.AgentRuntimeStates.AsNoTracking().Where(s => ids.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, ct);
        return [.. agents.Select(a => new DelegatableAgent(a, states.GetValueOrDefault(a.Id)))];
    }

    /// <summary>The delegatable agent with this slug (a leading <c>@</c> is ignored), or null.</summary>
    public async Task<DelegatableAgent?> FindAsync(Guid callerId, DelegationSettings settings, string? slug, CancellationToken ct)
    {
        var key = NormalizeSlug(slug);
        if (key.Length == 0)
        {
            return null;
        }
        return (await ListAsync(callerId, settings, ct)).FirstOrDefault(a => string.Equals(a.Agent.Slug, key, StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeSlug(string? slug) => (slug ?? "").Trim().TrimStart('@').Trim();

    /// <summary>
    /// Null when the run <paramref name="runId"/> of <paramref name="callerId"/> may start a child run on
    /// <paramref name="targetId"/>; otherwise why not. Depth: the root run is depth 0; the child gets the parent's depth + 1,
    /// which must not exceed the smallest <c>MaxDepth</c> of the agents in the chain, nor <see cref="HardMaxDepth"/>.
    /// </summary>
    public async Task<DelegationRefusal?> CheckRunAsync(Guid runId, Guid callerId, Guid targetId, CancellationToken ct)
    {
        var chain = await ChainAsync(runId, ct);
        if (chain is null)
        {
            return new DelegationRefusal("delegation_depth_exceeded", "The chain of delegations is too long.");
        }
        if (chain.Count == 0 || chain[0].AgentId != callerId)
        {
            return new DelegationRefusal("run_not_found", "Delegations need one of your active runs.");
        }
        if (chain.Any(r => r.AgentId == targetId))
        {
            return new DelegationRefusal("delegation_cycle",
                "That agent is already part of this chain of delegations (it delegated to you, directly or through others). Do the work yourself or ask the user.");
        }
        var versionIds = chain.Select(r => r.AgentVersionId).Distinct().ToList();
        var configs = await db.AgentVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id)).Select(v => v.Config).ToListAsync(ct);
        var maxDepth = Math.Min(HardMaxDepth, configs.Count == 0 ? 0 : configs.Min(c => c.Delegation.MaxDepth));
        var childDepth = chain.Count; // the caller's run has depth chain.Count - 1
        if (childDepth > maxDepth)
        {
            return new DelegationRefusal("delegation_depth_exceeded",
                $"Delegations may go at most {maxDepth} level(s) deep here, and this one would be level {childDepth}. Do the work yourself.");
        }
        var active = await db.Runs.AsNoTracking().CountAsync(r => r.ParentRunId == runId
            && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput), ct);
        if (active >= MaxActiveChildRuns)
        {
            return new DelegationRefusal("too_many_delegations",
                $"This run already has {MaxActiveChildRuns} delegations in progress. Wait for one to finish first.");
        }
        return null;
    }

    /// <summary>The run and its ancestors, the run first; null when the chain is longer than any valid one.</summary>
    private async Task<List<Run>?> ChainAsync(Guid runId, CancellationToken ct)
    {
        var chain = new List<Run>();
        Guid? next = runId;
        while (next is { } id)
        {
            if (chain.Count >= MaxChain || chain.Any(r => r.Id == id))
            {
                return null;
            }
            var run = await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (run is null)
            {
                break;
            }
            chain.Add(run);
            next = run.ParentRunId;
        }
        return chain;
    }
}
