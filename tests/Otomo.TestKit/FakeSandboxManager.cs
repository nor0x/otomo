using System.Collections.Concurrent;
using Otomo.Core;
using Otomo.Sandbox;
using Otomo.Sandbox.Fake;

namespace Otomo.TestKit;

/// <summary>
/// An <see cref="ISandboxManager"/> for runtime tests that do not need provisioning: each agent's sandbox is the
/// <see cref="FakeSandboxProvider"/> session whose ID is the agent ID.
/// </summary>
public sealed class FakeSandboxManager(FakeSandboxProvider provider) : ISandboxManager
{
    public FakeSandboxManager() : this(new FakeSandboxProvider()) { }

    public FakeSandboxProvider Provider { get; } = provider;

    /// <summary>Thrown by <see cref="GetSessionAsync"/> when set.</summary>
    public OtomoException? Failure { get; set; }

    public ConcurrentQueue<Guid> SessionRequests { get; } = new();

    public ConcurrentQueue<Guid> Touches { get; } = new();

    public FakeSandboxSession For(Guid agentId) => Provider.Session(agentId);

    public Task<ISandboxSession> GetSessionAsync(Guid agentId, CancellationToken ct)
    {
        SessionRequests.Enqueue(agentId);
        if (Failure is { } failure)
        {
            throw failure;
        }
        var session = Provider.Session(agentId);
        session.OnActivity ??= () => Touch(agentId);
        return Task.FromResult<ISandboxSession>(session);
    }

    public Task<Core.SandboxStatus> GetStatusAsync(Guid sandboxId, CancellationToken ct) => Task.FromResult(Core.SandboxStatus.Running);

    public void Touch(Guid sandboxId) => Touches.Enqueue(sandboxId);
}
