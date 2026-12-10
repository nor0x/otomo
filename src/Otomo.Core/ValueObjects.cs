using System.Text.Json;

namespace Otomo.Core;

// Value records stored as JSON columns or embedded in other JSON (spec 02 §4).

/// <summary>A model on a provider connection.</summary>
public sealed record ModelRef(Guid ConnectionId, string ModelId);

/// <summary>Reference to a <c>FileObject</c>.</summary>
public sealed record FileRef(Guid FileId, string FileName, string MimeType, long SizeBytes);

public sealed record WorkspaceSettings
{
    public ModelRef? DefaultModel { get; init; }
    public ModelRef? DefaultEmbeddingModel { get; init; }
    public Guid? DefaultSandboxTemplateId { get; init; }

    /// <summary>IANA time zone; null means the server's time zone.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Retention of logs in days.</summary>
    public int RetentionDays { get; init; } = 30;
}

public sealed record AgentAppearance
{
    public string Emoji { get; init; } = "🤖";

    /// <summary>Hex color, e.g. <c>#6366f1</c>.</summary>
    public string Color { get; init; } = "#6366f1";

    public string? AvatarBlobHash { get; init; }
}

public sealed record SandboxResources
{
    public double CpuLimit { get; init; } = 2;
    public int MemoryMb { get; init; } = 4096;
    public int? DiskGb { get; init; }
    public int PidsLimit { get; init; } = 1024;
}

public sealed record TemplateRepo(string Url, string? Branch, string Path, Guid? SecretId);

public sealed record ArtifactFile(string Path, Guid FileId, string MimeType, long SizeBytes);

public sealed record SkillFile(string Path, long SizeBytes, string Sha256);

/// <summary>A tool discovered on an MCP server.</summary>
public sealed record McpToolInfo(string Name, string? Description, JsonElement InputSchema, JsonElement? Annotations);

/// <summary>Spec 11 §4.</summary>
public sealed record ChunkingSettings(int TargetTokens = 800, int OverlapTokens = 100, bool SplitOnHeadings = true);

/// <summary>Spec 11 §4.</summary>
public sealed record GraphExtractionSettings
{
    public bool Enabled { get; init; }
    public ModelRef? Model { get; init; }
    public string[] EntityTypes { get; init; } = ["Person", "Organization", "Location", "Product", "Concept", "Event", "Technology"];
}

/// <summary>Spec 14 §4.</summary>
public sealed record OutputValidation
{
    public OutputDelivery Delivery { get; init; } = OutputDelivery.Artifact;
    public bool AutoPublishMessage { get; init; } = true;
    public bool ValidateJsonSchema { get; init; }
    public string[] AllowedMimeTypes { get; init; } = [];
    public int MaxRetries { get; init; } = 2;
}
