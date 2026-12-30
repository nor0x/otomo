namespace Otomo.Runtime.SessionSecrets;

/// <summary>One of an agent's secret variables (spec 32): its name and whether its secret can be used.</summary>
public sealed record AgentSecretVariable(string Name, bool Available);

/// <summary>An agent's secret variables for one command or launch: name → value, and the names whose secret is missing.</summary>
public sealed record AgentSecretValues(IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Missing)
{
    public static AgentSecretValues None { get; } = new(new Dictionary<string, string>(), []);
}

/// <summary>
/// Agent secret variables (spec 32 §5, §6.1): the agent's <c>Sandbox.SecretEnv</c> of its <b>current</b> config version,
/// resolved at the moment of use, so a saved change applies to the next command. Scoped (it reads the database).
/// A secret that was deleted, can't be decrypted, or is a model provider's key (D5) is missing, never delivered.
/// </summary>
public interface IAgentSecretEnv
{
    /// <summary>The names and whether each is usable, without decrypting anything (context block, approval chips).</summary>
    Task<IReadOnlyList<AgentSecretVariable>> ListAsync(Guid agentId, CancellationToken ct);

    /// <summary>The values for one command or CLI launch of the agent in <paramref name="threadId"/>.</summary>
    Task<AgentSecretValues> ResolveAsync(Guid agentId, Guid threadId, CancellationToken ct);
}

/// <summary>One resolved agent secret variable, for <see cref="IAgentSecretRedaction.Register"/>.</summary>
public sealed record AgentSecretRegistration(string Name, Guid SecretId, string Value);

/// <summary>
/// The redaction registrations of agent secret variables (spec 32 §6.5): every value delivered in a thread is replaced
/// with <c>[secret:NAME]</c> in that thread's output, with the encodings of spec 30 §6.6, until 24 hours after its last
/// use, or earlier when the secret or the agent's variables change.
/// </summary>
public interface IAgentSecretRedaction
{
    /// <summary>
    /// The agent's variables as just resolved for one command or launch in the thread. Registrations of the agent in the
    /// thread that are not among them (removed variable, other secret, new value) end.
    /// </summary>
    void Register(Guid threadId, Guid agentId, IReadOnlyList<AgentSecretRegistration> values);

    /// <summary>Ends the agent's registrations in every thread (its variables were saved or it was deleted).</summary>
    void ForgetAgent(Guid agentId);
}

/// <summary>
/// "Keep for this agent" on a secret card (spec 32 §6.7): stores a provided value as a workspace secret and saves a new
/// agent config version that maps the variable name to it. Scoped (it writes the database).
/// </summary>
public interface IAgentSecretKeeper
{
    /// <summary>
    /// Returns the agent's name. When the config can't be saved the new secret is deleted again and it throws
    /// <c>409 agent_config_changed</c>.
    /// </summary>
    Task<string> KeepAsync(Guid agentId, string name, string value, CancellationToken ct);
}

/// <summary>Logs missing agent secret variables once per run and name (spec 32 §6.1).</summary>
public static partial class AgentSecretLog
{
    private const int MaxRemembered = 10_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid RunId, string Name), byte> Logged = new();

    public static void Missing(IServiceProvider services, Guid agentId, Guid runId, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(names);
        if (Logged.Count > MaxRemembered)
        {
            Logged.Clear();
        }
        var fresh = names.Where(n => Logged.TryAdd((runId, n), 0)).ToList();
        if (fresh.Count > 0 && services.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory)) is Microsoft.Extensions.Logging.ILoggerFactory factory)
        {
            LogMissing(factory.CreateLogger("Otomo.Runtime.AgentSecretEnv"), agentId, runId, string.Join(", ", fresh));
        }
    }

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Agent {AgentId}, run {RunId}: secret variables {Names} are not set because their secret is missing")]
    private static partial void LogMissing(Microsoft.Extensions.Logging.ILogger logger, Guid agentId, Guid runId, string names);
}
