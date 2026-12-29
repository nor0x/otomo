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

    /// <summary>The model for small background tasks such as thread titles; null falls back to the default model.</summary>
    public ModelRef? SmallTaskModel { get; init; }
    public Guid? DefaultSandboxTemplateId { get; init; }

    /// <summary>IANA time zone; null means the server's time zone.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Retention of logs in days.</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary>Scheduled backups (spec 20 §6.4); changed only through <c>PUT /api/backup/schedule</c>.</summary>
    public BackupSchedule Backup { get; init; } = new();

    /// <summary>Voice input (spec 29 §4.1); changed only through <c>PUT /api/speech/settings</c>.</summary>
    public SpeechSettings Speech { get; init; } = new();

    /// <summary>When CLI accounts update their CLIs automatically (spec 28 §6.13).</summary>
    public CliUpdateWindow CliUpdates { get; init; } = new();
}

/// <summary>
/// The daily window for automatic CLI updates (spec 28 §6.13): from <see cref="Start"/> (HH:mm in the workspace's time
/// zone) for <see cref="Hours"/> hours; 24 hours means at any time.
/// </summary>
public sealed record CliUpdateWindow
{
    public string Start { get; init; } = "03:00";
    public int Hours { get; init; } = 4;
}

/// <summary>The workspace's speech-to-text engine (spec 29 §4.1, D83).</summary>
public sealed record SpeechSettings
{
    public const string DefaultLocalModel = "base";

    public SpeechMode Mode { get; init; } = SpeechMode.Off;

    /// <summary>The local model's catalog ID (spec 29 §4.2).</summary>
    public string LocalModel { get; init; } = DefaultLocalModel;

    /// <summary>The transcription model for <see cref="SpeechMode.Hosted"/>.</summary>
    public ModelRef? HostedModel { get; init; }

    /// <summary>ISO 639-1 code given to the model as a hint; null means detect.</summary>
    public string? Language { get; init; }
}

/// <summary>A daily backup at <see cref="Time"/> (HH:mm in the workspace's time zone), keeping the last <see cref="Keep"/>.</summary>
public sealed record BackupSchedule
{
    public bool Enabled { get; init; }
    public string Time { get; init; } = "03:00";
    public int Keep { get; init; } = 7;

    /// <summary>A secret with the passphrase: scheduled backups are then encrypted and include the key ring.</summary>
    public Guid? PassphraseSecretId { get; init; }

    /// <summary>When the schedule was last changed; a day's backup is due only if the schedule existed before its time.</summary>
    public DateTimeOffset? ChangedAt { get; init; }
}

public sealed record AgentAppearance
{
    /// <summary>No longer shown or edited (spec 23 §4.1, D65); kept so older packages import without loss.</summary>
    public string Emoji { get; init; } = "🤖";

    /// <summary>
    /// Hex color, e.g. <c>#6366f1</c>. The SPA saves the avatar's base color with every seed; used where an avatar
    /// cannot be drawn.
    /// </summary>
    public string Color { get; init; } = "#6366f1";

    /// <summary>
    /// The string avatomo derives the agent's face from, <c>^[A-Za-z0-9._-]{1,64}$</c> (spec 23 §4.1, D65). Null means
    /// the agent's ID in <c>N</c> format, which every DTO fills in.
    /// </summary>
    public string? AvatarSeed { get; init; }

    public string? AvatarBlobHash { get; init; }

    /// <summary>This appearance as clients see it: with the seed filled in from the agent's ID when none is stored.</summary>
    public AgentAppearance ForAgent(Guid agentId) =>
        AvatarSeed is null ? this with { AvatarSeed = DefaultSeed(agentId) } : this;

    /// <summary>The seed of an agent that has none: its ID as 32 hex digits.</summary>
    public static string DefaultSeed(Guid agentId) => agentId.ToString("N");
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

/// <summary>One file of a home pack version (spec 26 §4.2); the bytes are the <see cref="FileId"/>'s blob.</summary>
public sealed record HomePackFile(string Path, Guid FileId, string MediaType, long SizeBytes, string Sha256);

/// <summary>Where an installed home pack was imported from, kept for updates (spec 26 §6.9).</summary>
public sealed record HomePackSource(string Kind, string? Url, string? IndexUrl, string Sha256);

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
