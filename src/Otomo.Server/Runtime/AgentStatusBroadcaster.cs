using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Server.Realtime;

namespace Otomo.Server.Runtime;

/// <summary>
/// <c>agent.status</c> event data (spec 03 §5.7). <c>LastErrorCode</c> is the code of the agent's last failed run until a
/// run completes; <c>DelegatingToAgentIds</c> the targets of its active <c>wait</c>-mode delegations (spec 23 §5.1).
/// </summary>
public sealed record AgentStatusEventData(
    Guid AgentId,
    AgentStatus Status,
    int ActiveRunCount,
    int PendingInputCount,
    string? CurrentActivity,
    string? LastErrorCode = null,
    IReadOnlyList<Guid>? DelegatingToAgentIds = null);

/// <summary>
/// Publishes <c>agent.status</c> after commits that changed an agent's runtime state (spec 06 §6.1 <c>finish</c>). The
/// projection marks the agent while its transaction is still open, so each marked agent is published on the next two
/// commit notifications: the second read is certain to see the committed state.
/// </summary>
internal sealed class AgentStatusBroadcaster(AgentStatusChanges changes, IServiceScopeFactory scopes, ILogger<AgentStatusBroadcaster> log)
    : BackgroundService, IOutboxListener
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private IReadOnlyList<Guid> _recheck = [];

    public void OnOutboxWritten()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                var marked = changes.Take();
                var ids = marked.Concat(_recheck).Distinct().ToList();
                _recheck = marked;
                if (ids.Count > 0)
                {
                    await PublishAsync(ids, stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Publishing agent status failed");
            }
        }
    }

    private async Task PublishAsync(IReadOnlyList<Guid> agentIds, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
        var states = await db.AgentRuntimeStates.AsNoTracking().Where(s => agentIds.Contains(s.AgentId)).ToListAsync(ct);
        var delegating = await DelegatingToAsync(db, agentIds, ct);
        foreach (var s in states)
        {
            await publisher.PublishAsync(Topics.Workspace, "agent.status",
                new AgentStatusEventData(s.AgentId, s.Status, s.ActiveRunCount, s.PendingInputCount, s.CurrentActivity, s.LastErrorCode,
                    delegating.TryGetValue(s.AgentId, out var targets) ? targets : []), ct);
        }
    }

    /// <summary>
    /// The agents each of <paramref name="agentIds"/> waits on (spec 23 §5.1): the agents of active child runs of its active
    /// runs that have a <c>delegate_to_agent</c> call still running. A <c>wait</c>-mode call runs until its child ends;
    /// an <c>async</c> one ends as soon as the child is started.
    /// </summary>
    internal static async Task<Dictionary<Guid, IReadOnlyList<Guid>>> DelegatingToAsync(
        OtomoDbContext db, IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var pairs = await (
            from run in db.Runs.AsNoTracking()
            where agentIds.Contains(run.AgentId) && (run.Status == RunStatus.Running || run.Status == RunStatus.WaitingForInput)
            where db.ToolCalls.Any(c => c.RunId == run.Id && c.ToolName == Orchestration.DelegateToAgentTool.Name && c.Status == ToolCallStatus.Running)
            from child in db.Runs.AsNoTracking()
            where child.ParentRunId == run.Id
                && (child.Status == RunStatus.Queued || child.Status == RunStatus.Running || child.Status == RunStatus.WaitingForInput)
            select new { run.AgentId, Target = child.AgentId }).Distinct().ToListAsync(ct);
        return pairs.GroupBy(p => p.AgentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)[.. g.Select(p => p.Target).Distinct().Order()]);
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
