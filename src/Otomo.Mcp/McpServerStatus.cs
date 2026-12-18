using System.Collections.Concurrent;

namespace Otomo.Mcp;

/// <summary>The last known connection state per server (connected or error, with the error), kept in memory (spec 13 §7: connected, error, needs re-auth).</summary>
public sealed class McpServerStatus
{
    private readonly ConcurrentDictionary<Guid, (string State, string? Error)> _states = new();

    public (string State, string? Error) Get(Guid serverId) => _states.TryGetValue(serverId, out var s) ? s : ("unknown", null);

    public void Connected(Guid serverId) => _states[serverId] = ("connected", null);

    public void Failed(Guid serverId, string error) => _states[serverId] = ("error", error);

    public void NeedsReauth(Guid serverId) => _states[serverId] = ("needs_reauth", "Sign in again to this server.");

    public void Forget(Guid serverId) => _states.TryRemove(serverId, out _);
}
