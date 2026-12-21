namespace Otomo.Core.Abstractions;

/// <summary>Kinds of items that agent configurations reference by ID.</summary>
public enum ReferencedKind { Skill, McpServer, KnowledgeBase, OutputType, ProviderConnection, SandboxTemplate, Secret, Agent, CliAccount }

/// <summary>
/// Blocks deleting items that an agent's current version still references (spec 02 §4.12).
/// </summary>
public interface IReferenceGuard
{
    /// <summary>Throws <see cref="OtomoException"/> <c>in_use</c> (409) listing the agents that use the item.</summary>
    Task EnsureUnreferencedAsync(ReferencedKind kind, Guid id, CancellationToken ct);
}
