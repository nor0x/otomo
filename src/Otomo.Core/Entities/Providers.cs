namespace Otomo.Core.Entities;

/// <summary>Table <c>provider_connections</c>.</summary>
public class ProviderConnection : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public ProviderKind Kind { get; set; }
    public string? BaseUrl { get; set; }
    public Guid? ApiKeySecretId { get; set; }
    public Dictionary<string, string> ExtraHeaders { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastTestedAt { get; set; }
    public string? LastTestError { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>model_infos</c>, primary key (ConnectionId, ModelId).</summary>
public class ModelInfo
{
    public Guid ConnectionId { get; set; }
    public string ModelId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int? ContextWindow { get; set; }
    public int? MaxOutputTokens { get; set; }
    public bool SupportsTools { get; set; }
    public bool SupportsVision { get; set; }
    public bool SupportsReasoning { get; set; }
    public bool IsEmbedding { get; set; }
    public int? EmbeddingDimensions { get; set; }
    public long? InputPricePerMTokMicroUsd { get; set; }
    public long? OutputPricePerMTokMicroUsd { get; set; }
    public long? CachedInputPricePerMTokMicroUsd { get; set; }
    public ModelInfoSource Source { get; set; }
    public bool Hidden { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}

/// <summary>Table <c>secrets</c>. The value is encrypted with Data Protection and never returned by the API.</summary>
public class Secret : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public SecretKind Kind { get; set; }
    public byte[] CipherText { get; set; } = [];

    /// <summary>Last 4 characters, for display.</summary>
    public string Hint { get; set; } = "";
    public DateTimeOffset? LastUsedAt { get; set; }
    public int ConcurrencyStamp { get; set; }
}
