using Otomo.Core.Entities;

namespace Otomo.Runtime;

/// <summary>
/// Reads of domain data the runtime needs. Implemented by the server on top of <c>OtomoDbContext</c> (this project may not
/// reference the persistence layer, spec 00 §3). Scoped; workspace-filtered.
/// </summary>
public interface IRuntimeStore
{
    Task<Agent?> GetAgentAsync(Guid agentId, CancellationToken ct);

    Task<AgentVersion?> GetAgentVersionAsync(Guid versionId, CancellationToken ct);

    Task<AgentThread?> GetThreadAsync(Guid threadId, CancellationToken ct);

    Task<Workspace?> GetWorkspaceAsync(CancellationToken ct);

    /// <summary>The user's display name; null means the workspace owner.</summary>
    Task<string?> GetUserNameAsync(Guid? userId, CancellationToken ct);

    Task<IReadOnlyList<KnowledgeBase>> GetKnowledgeBasesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>All documents of a knowledge base, oldest first (for reindexing).</summary>
    Task<IReadOnlyList<KnowledgeDocument>> ListKnowledgeDocumentsAsync(Guid knowledgeBaseId, CancellationToken ct);

    Task<KnowledgeDocument?> GetKnowledgeDocumentAsync(Guid documentId, CancellationToken ct);

    /// <summary>The enabled skills among <paramref name="ids"/>, by name (spec 12).</summary>
    Task<IReadOnlyList<Skill>> GetSkillsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    Task<OutputType?> GetOutputTypeAsync(Guid id, CancellationToken ct);

    /// <summary>MCP server definitions with their cached tools (spec 13 §6.1); secrets stay references.</summary>
    Task<IReadOnlyList<McpServer>> GetMcpServersAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    Task<InputRequest?> GetInputRequestAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The environment variable names the agent's sandbox template sets (<c>EnvVars</c> and <c>SecretEnvVars</c>), which a
    /// session secret must not shadow (spec 30 §6.1); empty without a sandbox.
    /// </summary>
    Task<IReadOnlyCollection<string>> GetSandboxEnvNamesAsync(Guid agentId, Otomo.Core.Agents.AgentConfig config, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<string>>([]);

    /// <summary>The agents with these slugs (lower case), archived and disabled ones included (spec 23 §6.4).</summary>
    Task<IReadOnlyList<Agent>> GetAgentsBySlugsAsync(IReadOnlyCollection<string> slugs, CancellationToken ct);

    /// <summary>The agents with these IDs, archived and disabled ones included.</summary>
    Task<IReadOnlyList<Agent>> GetAgentsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    /// <summary>
    /// The agents other than <paramref name="exceptAgentId"/> that can be mentioned (enabled, not archived, native), ordered
    /// by slug (ordinal), at most <paramref name="limit"/> (spec 23 §6.7).
    /// </summary>
    Task<IReadOnlyList<Agent>> GetColleaguesAsync(Guid exceptAgentId, int limit, CancellationToken ct);

    Task<Run?> GetRunAsync(Guid runId, CancellationToken ct);

    /// <summary>The guests of a host thread (spec 23 §4.2).</summary>
    Task<IReadOnlyList<ThreadGuest>> GetThreadGuestsAsync(Guid threadId, CancellationToken ct);
}

/// <summary>What the host offers agents (spec 06 §5.3: tools are filtered by environment).</summary>
public interface IRuntimeEnvironment
{
    /// <summary>A sandbox provider is configured and reachable (spec 09).</summary>
    bool SandboxAvailable { get; }
}

/// <summary>An environment without a sandbox provider (the default until spec 09).</summary>
public sealed class NoSandboxEnvironment : IRuntimeEnvironment
{
    public bool SandboxAvailable => false;
}
