using System.Collections.Concurrent;

namespace Otomo.Server.Sandboxes;

/// <summary>What a terminal opened for an external CLI is for (spec 08 §6.1 step 3, §6.6).</summary>
public enum TerminalPurpose { SignIn, Resume }

/// <summary>
/// A command a terminal session runs when its WebSocket opens; the agent (<see cref="AgentId"/>) or CLI account
/// (<see cref="CliAccountId"/>, spec 28) is re-checked when it closes. <see cref="EnvFiles"/> are read in the sandbox (spec 28 §5.2).
/// </summary>
public sealed record TerminalLaunch(Guid SandboxId, string Session, string Command, TerminalPurpose Purpose, Guid? AgentId, DateTimeOffset ExpiresAt)
{
    public Guid? CliAccountId { get; init; }
    public IReadOnlyDictionary<string, string>? EnvFiles { get; init; }
}

/// <summary>
/// Commands the server, never the client, chooses for terminal sessions: the CLI's sign-in command and the interactive
/// resume of a vendor session. An endpoint registers one and returns the session name; the terminal WebSocket for that
/// session then starts it. Unused launches expire after 10 minutes.
/// </summary>
public sealed class TerminalLaunches(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<(Guid, string), TerminalLaunch> _launches = new();

    public TerminalLaunch Register(Guid sandboxId, string session, string command, TerminalPurpose purpose, Guid? agentId,
        Guid? cliAccountId = null, IReadOnlyDictionary<string, string>? envFiles = null)
    {
        var now = time.GetUtcNow();
        foreach (var (key, old) in _launches)
        {
            if (old.ExpiresAt <= now)
            {
                _launches.TryRemove(key, out _);
            }
        }
        var launch = new TerminalLaunch(sandboxId, session, command, purpose, agentId, now + Lifetime) { CliAccountId = cliAccountId, EnvFiles = envFiles };
        _launches[(sandboxId, session)] = launch;
        return launch;
    }

    /// <summary>The launch for a session that is being opened; it is used once.</summary>
    public TerminalLaunch? Take(Guid sandboxId, string session) =>
        _launches.TryRemove((sandboxId, session), out var launch) && launch.ExpiresAt > time.GetUtcNow() ? launch : null;
}
