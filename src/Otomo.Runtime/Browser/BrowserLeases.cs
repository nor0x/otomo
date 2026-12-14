using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core.Abstractions;

namespace Otomo.Runtime.Browser;

// The driver lease of an agent's browser (spec 10 §6.1, D17): who may send input to it right now.

/// <summary>Who drives an agent's browser.</summary>
public enum BrowserDriver { None, Agent, User }

/// <summary>An agent's lease: the driver, the user who took control (when <see cref="Driver"/> is <c>User</c>) and since when.</summary>
public sealed record BrowserLease(BrowserDriver Driver, Guid? UserId = null, DateTimeOffset? Since = null)
{
    public static BrowserLease Free { get; } = new(BrowserDriver.None);
}

/// <summary><c>browser.lease</c> on <c>agent:&lt;id&gt;</c>: the lease changed. <c>Reason</c> is <c>idle</c> for the automatic release.</summary>
public sealed record BrowserLeaseEventData(Guid AgentId, BrowserDriver Driver, Guid? UserId, DateTimeOffset? Since, string? Reason = null);

public static class BrowserLeaseEvents
{
    public const string Changed = "browser.lease";

    /// <summary>The reason of an automatic release after <see cref="IBrowserLeaseService.IdleTimeout"/> without input.</summary>
    public const string IdleReason = "idle";
}

/// <summary>
/// The driver leases, in memory and per agent, so they reset when the server restarts (D17). Agent tools hold the lease
/// for one call unless the user holds it; a user takes control and gives it back; a user who sends no input for
/// <see cref="IdleTimeout"/> loses it.
/// </summary>
public interface IBrowserLeaseService
{
    TimeSpan IdleTimeout { get; }

    BrowserLease Get(Guid agentId);

    /// <summary>Takes the lease for one agent tool call; null when the user holds it. Disposing the handle releases it.</summary>
    Task<IAsyncDisposable?> TryAcquireForAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>The user takes control (also from another user); agent calls fail from now on with <c>browser_taken_over</c>.</summary>
    Task<BrowserLease> TakeOverAsync(Guid agentId, Guid userId, CancellationToken ct);

    /// <summary>Gives control back; false when <paramref name="userId"/> does not hold the lease.</summary>
    Task<bool> GiveBackAsync(Guid agentId, Guid userId, CancellationToken ct);

    bool IsHeldBy(Guid agentId, Guid userId);

    /// <summary>Input from the user who holds the lease: restarts the idle clock.</summary>
    void Touch(Guid agentId, Guid userId);
}

public sealed partial class BrowserLeaseService(TimeProvider time, IServiceScopeFactory scopes, ILogger<BrowserLeaseService> log) : IBrowserLeaseService, IDisposable
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<Guid, State> _leases = new();

    public TimeSpan IdleTimeout { get; init; } = DefaultIdleTimeout;

    public BrowserLease Get(Guid agentId)
    {
        if (!_leases.TryGetValue(agentId, out var state))
        {
            return BrowserLease.Free;
        }
        lock (state)
        {
            return state.Lease;
        }
    }

    public async Task<IAsyncDisposable?> TryAcquireForAgentAsync(Guid agentId, CancellationToken ct)
    {
        var state = _leases.GetOrAdd(agentId, _ => new State());
        BrowserLease? changed = null;
        lock (state)
        {
            if (state.Lease.Driver == BrowserDriver.User)
            {
                return null;
            }
            if (state.AgentCalls++ == 0)
            {
                state.Lease = changed = new BrowserLease(BrowserDriver.Agent, null, time.GetUtcNow());
            }
        }
        if (changed is not null)
        {
            await PublishAsync(agentId, changed, null, ct);
        }
        return new AgentHandle(this, agentId, state);
    }

    public async Task<BrowserLease> TakeOverAsync(Guid agentId, Guid userId, CancellationToken ct)
    {
        var state = _leases.GetOrAdd(agentId, _ => new State());
        BrowserLease lease;
        lock (state)
        {
            if (state.Lease.Driver == BrowserDriver.User && state.Lease.UserId == userId)
            {
                state.LastActivity = time.GetUtcNow();
                return state.Lease;
            }
            var now = time.GetUtcNow();
            state.Lease = lease = new BrowserLease(BrowserDriver.User, userId, now);
            state.LastActivity = now;
            state.Generation++;
            state.Timer?.Dispose();
            var generation = state.Generation;
            state.Timer = time.CreateTimer(_ => OnIdleTimer(agentId, state, generation), null, IdleTimeout, Timeout.InfiniteTimeSpan);
        }
        await PublishAsync(agentId, lease, null, ct);
        return lease;
    }

    public async Task<bool> GiveBackAsync(Guid agentId, Guid userId, CancellationToken ct)
    {
        if (!_leases.TryGetValue(agentId, out var state))
        {
            return false;
        }
        BrowserLease lease;
        lock (state)
        {
            if (state.Lease.Driver != BrowserDriver.User || state.Lease.UserId != userId)
            {
                return false;
            }
            lease = ReleaseUser(state);
        }
        await PublishAsync(agentId, lease, null, ct);
        return true;
    }

    public bool IsHeldBy(Guid agentId, Guid userId)
    {
        if (!_leases.TryGetValue(agentId, out var state))
        {
            return false;
        }
        lock (state)
        {
            return state.Lease.Driver == BrowserDriver.User && state.Lease.UserId == userId;
        }
    }

    public void Touch(Guid agentId, Guid userId)
    {
        if (!_leases.TryGetValue(agentId, out var state))
        {
            return;
        }
        lock (state)
        {
            if (state.Lease.Driver == BrowserDriver.User && state.Lease.UserId == userId)
            {
                state.LastActivity = time.GetUtcNow();
            }
        }
    }

    /// <summary>Releases the user's lease when the idle time has passed, otherwise waits for the rest of it.</summary>
    private void OnIdleTimer(Guid agentId, State state, int generation)
    {
        BrowserLease lease;
        lock (state)
        {
            if (state.Generation != generation || state.Lease.Driver != BrowserDriver.User)
            {
                return;
            }
            var idle = time.GetUtcNow() - state.LastActivity;
            if (idle < IdleTimeout)
            {
                state.Timer?.Change(IdleTimeout - idle, Timeout.InfiniteTimeSpan);
                return;
            }
            LogIdleRelease(agentId, state.Lease.UserId);
            lease = ReleaseUser(state);
        }
        _ = PublishAsync(agentId, lease, BrowserLeaseEvents.IdleReason, CancellationToken.None);
    }

    /// <summary>Under the state's lock: the user's lease ends; agent calls that were already running keep theirs.</summary>
    private BrowserLease ReleaseUser(State state)
    {
        state.Generation++;
        state.Timer?.Dispose();
        state.Timer = null;
        state.Lease = state.AgentCalls > 0 ? new BrowserLease(BrowserDriver.Agent, null, time.GetUtcNow()) : BrowserLease.Free;
        return state.Lease;
    }

    private async Task ReleaseAgentAsync(Guid agentId, State state)
    {
        BrowserLease? changed = null;
        lock (state)
        {
            if (--state.AgentCalls == 0 && state.Lease.Driver == BrowserDriver.Agent)
            {
                state.Lease = changed = BrowserLease.Free;
            }
        }
        if (changed is not null)
        {
            await PublishAsync(agentId, changed, null, CancellationToken.None);
        }
    }

    private async Task PublishAsync(Guid agentId, BrowserLease lease, string? reason, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IEventPublisher>() is { } events)
            {
                await events.PublishAsync(RuntimeTopics.Agent(agentId), BrowserLeaseEvents.Changed,
                    new BrowserLeaseEventData(agentId, lease.Driver, lease.UserId, lease.Since, reason), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Events are a convenience for open live views; the lease itself is decided already.
            LogPublishFailed(ex, agentId);
        }
    }

    public void Dispose()
    {
        foreach (var state in _leases.Values)
        {
            lock (state)
            {
                state.Timer?.Dispose();
                state.Timer = null;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The browser lease of agent {AgentId} went back from user {UserId} after the idle time")]
    private partial void LogIdleRelease(Guid agentId, Guid? userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not publish the browser lease of agent {AgentId}")]
    private partial void LogPublishFailed(Exception ex, Guid agentId);

    private sealed class State
    {
        public BrowserLease Lease { get; set; } = BrowserLease.Free;
        public int AgentCalls { get; set; }
        public DateTimeOffset LastActivity { get; set; }
        public int Generation { get; set; }
        public ITimer? Timer { get; set; }
    }

    private sealed class AgentHandle(BrowserLeaseService owner, Guid agentId, State state) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await owner.ReleaseAgentAsync(agentId, state);
            }
        }
    }
}
