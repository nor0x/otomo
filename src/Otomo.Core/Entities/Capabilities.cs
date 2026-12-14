namespace Otomo.Core.Entities;

/// <summary>Table <c>skills</c>.</summary>
public class Skill : WorkspaceEntity
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public SkillSource Source { get; set; }
    public Guid PackageFileId { get; set; }
    public SkillFile[] Manifest { get; set; } = [];
    public string SkillMd { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; } = true;
}

/// <summary>Table <c>mcp_servers</c>.</summary>
public class McpServer : WorkspaceEntity, IConcurrencyStamped
{
    /// <summary>Unique; used in tool names <c>mcp__&lt;name&gt;__&lt;tool&gt;</c>.</summary>
    public string Name { get; set; } = "";
    public McpTransport Transport { get; set; }
    public string? Command { get; set; }
    public string[] Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = [];
    public Dictionary<string, Guid> SecretEnv { get; set; } = [];
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = [];
    public Dictionary<string, Guid> SecretHeaders { get; set; } = [];
    public McpAuth Auth { get; set; }
    public Guid? OAuthTokenSecretId { get; set; }
    public ToolApprovalOverride DefaultApproval { get; set; }
    public McpToolInfo[] ToolCache { get; set; } = [];
    public DateTimeOffset? ToolCacheUpdatedAt { get; set; }
    public bool Enabled { get; set; } = true;
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>knowledge_bases</c>.</summary>
public class KnowledgeBase : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>LiteGraph graph GUID.</summary>
    public Guid GraphId { get; set; }
    public ModelRef EmbeddingModel { get; set; } = new(Guid.Empty, "");

    /// <summary>Fixed at creation; changing the model requires a reindex.</summary>
    public int EmbeddingDimensions { get; set; }
    public ChunkingSettings Chunking { get; set; } = new();
    public GraphExtractionSettings GraphExtraction { get; set; } = new();
    public KnowledgeBaseStatus Status { get; set; } = KnowledgeBaseStatus.Ready;

    /// <summary>The embedding model chosen after creation; the graph keeps <see cref="EmbeddingModel"/> until a reindex swaps it in (spec 11 §6.4).</summary>
    public ModelRef? PendingEmbeddingModel { get; set; }
    public int? PendingEmbeddingDimensions { get; set; }

    /// <summary>The graph a running reindex fills; it replaces <see cref="GraphId"/> when the reindex finishes.</summary>
    public Guid? PendingGraphId { get; set; }

    /// <summary>The running reindex task.</summary>
    public Guid? ReindexTaskId { get; set; }
    public int DocumentCount { get; set; }
    public int ChunkCount { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>Table <c>knowledge_documents</c>; unique (KnowledgeBaseId, ContentHash).</summary>
public class KnowledgeDocument : WorkspaceEntity
{
    public Guid KnowledgeBaseId { get; set; }
    public string Title { get; set; } = "";
    public KnowledgeSourceKind SourceKind { get; set; }
    public string? SourceUri { get; set; }
    public Guid FileId { get; set; }
    public string ContentHash { get; set; } = "";
    public KnowledgeDocumentStatus Status { get; set; } = KnowledgeDocumentStatus.Pending;
    public string? ErrorMessage { get; set; }
    public int ChunkCount { get; set; }
    public Guid? GraphNodeId { get; set; }
    public Guid? IngestTaskId { get; set; }
    public DateTimeOffset? IndexedAt { get; set; }
}

/// <summary>Table <c>output_types</c>.</summary>
public class OutputType : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public OutputKind Kind { get; set; }
    public string Description { get; set; } = "";

    /// <summary>Instructions injected into the system prompt.</summary>
    public string Contract { get; set; } = "";
    public string? JsonSchema { get; set; }
    public Guid? TemplateFileId { get; set; }
    public Guid? SkillId { get; set; }
    public OutputValidation Validation { get; set; } = new();
    public bool IsBuiltIn { get; set; }
    public int ConcurrencyStamp { get; set; }
}
