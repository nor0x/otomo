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

    /// <summary>The key's credit as the provider reports it (OpenRouter, spec 28 §6.10).</summary>
    public ProviderBalance? Balance { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>A provider's report of an API key's credit (spec 28 §6.10). Amounts in USD.</summary>
public sealed record ProviderBalance
{
    public DateTimeOffset CheckedAt { get; init; }
    public decimal? LimitUsd { get; init; }
    public decimal? UsedUsd { get; init; }
    public decimal? RemainingUsd { get; init; }
    public bool? IsFreeTier { get; init; }
}

/// <summary>
/// Table <c>cli_accounts</c>: one sign-in of a vendor CLI for the workspace (spec 28 §4.1). The credential lives on the
/// account volume and is never read by the server (D80).
/// </summary>
public class CliAccount : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public ExternalCliKind Cli { get; set; }
    public CliAccountAuth Auth { get; set; }
    public Guid? ApiKeySecretId { get; set; }
    public bool IsDefault { get; set; }
    public bool ShareWithAllSandboxes { get; set; }
    public int WarnAtPercent { get; set; } = 90;
    public string VolumeName { get; set; } = "";
    public Guid? SandboxId { get; set; }
    public CliAccountStatus Status { get; set; } = CliAccountStatus.NotSignedIn;
    public string? CliVersion { get; set; }

    /// <summary>The version a rollback returns to: the one active before the last update or rollback (spec 28 §6.12).</summary>
    public string? PreviousCliVersion { get; set; }

    /// <summary>When the account's CLI version last changed through an update or a rollback.</summary>
    public DateTimeOffset? CliUpdatedAt { get; set; }

    /// <summary>How the CLI is kept current (spec 28 §6.13).</summary>
    public CliUpdatePolicy UpdatePolicy { get; set; } = CliUpdatePolicy.AutomaticTested;

    /// <summary>The version <see cref="CliUpdatePolicy.Pinned"/> holds the CLI at.</summary>
    public string? PinnedCliVersion { get; set; }

    /// <summary>The <c>otomo.cli.update</c> task in charge of the account; an older task that sees another ID ends.</summary>
    public Guid? UpdateTaskId { get; set; }

    /// <summary>When the update task last decided whether to update.</summary>
    public DateTimeOffset? LastUpdateCheckAt { get; set; }

    /// <summary>Why the last automatic update failed; null after a success.</summary>
    public string? LastUpdateError { get; set; }

    /// <summary>The version the last automatic update failed with; it is not tried again until a newer one is the target.</summary>
    public string? FailedCliVersion { get; set; }
    public string? Plan { get; set; }
    public DateTimeOffset? SignedInAt { get; set; }
    public DateTimeOffset? CredentialExpiresAt { get; set; }
    public DateTimeOffset? TermsAcknowledgedAt { get; set; }
    public CliLimitSnapshot? Limits { get; set; }

    /// <summary>Windows already warned about, as <c>key@resetsAt</c> (spec 28 §6.8), so each period warns once.</summary>
    public List<string> WarnedWindows { get; set; } = [];
    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? LastCheckError { get; set; }
    public int ConcurrencyStamp { get; set; }
}

/// <summary>A CLI account's last known plan limits (spec 28 §4.2), merged window by window (D81).</summary>
public sealed record CliLimitSnapshot
{
    public DateTimeOffset ObservedAt { get; init; }
    public LimitSource Source { get; init; }
    public LimitState State { get; init; }
    public IReadOnlyList<LimitWindow> Windows { get; init; } = [];
    public string? Note { get; init; }
}

/// <summary>One rolling usage limit of a subscription (spec 28 §4.2).</summary>
public sealed record LimitWindow
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public int DurationMinutes { get; init; }

    /// <summary>0–100; null when the source only reports a state.</summary>
    public double? UsedPercent { get; init; }
    public DateTimeOffset? ResetsAt { get; init; }
    public LimitState State { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
    public LimitSource Source { get; init; }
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
