using System.ComponentModel.DataAnnotations;
using Otomo.Core;

namespace Otomo.Server.Endpoints;

public sealed record MetaDto(
    string ServerVersion,
    int ApiVersion,
    int MinClientApiVersion,
    string Mode,
    bool NeedsSetup,
    bool SetupTokenRequired,
    FeaturesDto Features,
    string? PublicBaseUrl);

/// <summary>Each value is <c>available</c>, <c>disabled</c> or <c>unavailable</c> (see <c>ServerFeatures</c>).</summary>
public sealed record FeaturesDto(
    string Sandbox,
    string Browser,
    string Knowledge,
    string Skills,
    string Mcp,
    string OutputTypes,
    string ExternalCli,
    string Approvals,
    string Delegation,
    string? Mentions = null);

public sealed record SetupRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string DisplayName,
    [property: Required, EmailAddress, StringLength(256)] string Email,
    [property: Required, StringLength(200, MinimumLength = 8)] string Password);

public sealed record LoginRequest(
    [property: Required] string Email,
    [property: Required] string Password,
    bool RememberMe);

/// <summary>Fresh authentication (D35): the signed-in user's password.</summary>
public sealed record ConfirmRequest([property: Required, StringLength(256, MinimumLength = 1)] string Password);

/// <summary>Until when sensitive actions (backup download) are allowed without asking again.</summary>
public sealed record AuthConfirmedDto(DateTimeOffset FreshUntil);

public sealed record TokenRequest(
    [property: Required] string Email,
    [property: Required] string Password,
    [property: Required, StringLength(100, MinimumLength = 1)] string DeviceName,
    DevicePlatform Platform);

public sealed record DeviceTokenDto(Guid DeviceId, string Token);

public sealed record MeDto(Guid UserId, string DisplayName, string? Email, Guid WorkspaceId, string AuthKind, bool HasPassword);

public sealed record ChangePasswordRequest(
    string? CurrentPassword,
    [property: Required, StringLength(200, MinimumLength = 8)] string NewPassword);

/// <summary>A passkey of the signed-in user (spec 03 API-11): its credential ID as base64url, never key material.</summary>
public sealed record PasskeyDto(string Id, string Name, DateTimeOffset CreatedAt, bool IsBackedUp);

/// <summary>The result of <c>navigator.credentials.create()</c> as JSON, and a name for the list.</summary>
public sealed record PasskeyRegisterRequest(
    System.Text.Json.JsonElement Credential,
    [property: StringLength(100)] string? Name);

/// <summary>The result of <c>navigator.credentials.get()</c> as JSON.</summary>
public sealed record PasskeyLoginRequest(System.Text.Json.JsonElement Credential, bool RememberMe);

public sealed record PasskeyRenameRequest([property: Required, StringLength(100, MinimumLength = 1)] string Name);

public sealed record PairingDto(string Code, DateTimeOffset ExpiresAt, string QrPayload);

public sealed record PairRequest(
    [property: Required] string Code,
    [property: Required, StringLength(100, MinimumLength = 1)] string DeviceName,
    DevicePlatform Platform);

public sealed record DeviceDto(
    Guid Id,
    string Name,
    DevicePlatform Platform,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? RevokedAt,
    bool IsCurrent);

public sealed record FileDto(Guid Id, string FileName, string MimeType, long SizeBytes, FileOrigin Origin, DateTimeOffset CreatedAt);

/// <summary>A durable task as shown on the diagnostics page (spec 07 §7). Task state is not exposed.</summary>
public sealed record DurableTaskDto(
    Guid Id,
    string Kind,
    int KindVersion,
    Otomo.Durable.DurableTaskStatus Status,
    string Phase,
    Guid? ConversationId,
    Guid? ParentTaskId,
    int RestartCount,
    DateTimeOffset? WakeAt,
    bool CancelRequested,
    int Priority,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CancelTaskRequest([property: StringLength(500)] string? Reason);
