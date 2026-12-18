using System.Text.Json;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>A pack in the list (spec 26 §5.1).</summary>
public sealed record HomePackSummaryDto(
    Guid Id,
    string Key,
    HomePackKind Kind,
    string Title,
    string Author,
    string Version,
    int CurrentVersion,
    int Themes,
    int Designs,
    int Blocks,
    IReadOnlyList<string> Tags,
    DateTimeOffset? UpdatedAt);

/// <summary>A theme, design or script block of a pack, with its reference and preview URL.</summary>
public sealed record HomePackItemDto(string Kind, string Name, string Ref, string Title, string File, string? PreviewUrl);

/// <summary>A file of a pack version.</summary>
public sealed record HomePackFileDto(string Path, string MediaType, long SizeBytes, string Sha256);

/// <summary>A pack with its manifest, items and files; the ETag is its concurrency stamp.</summary>
public sealed record HomePackDto(
    Guid Id,
    string Key,
    HomePackKind Kind,
    string Title,
    string Author,
    string Version,
    int CurrentVersion,
    JsonElement Manifest,
    IReadOnlyList<HomePackItemDto> Items,
    IReadOnlyList<HomePackFileDto> Files,
    bool UpdateAvailable,
    HomePackSource? Source,
    DateTimeOffset? UpdatedAt);

/// <summary>A saved version of a pack.</summary>
public sealed record HomePackVersionDto(
    int Number,
    string? ChangeNote,
    Guid? CreatedByUserId,
    Guid? CreatedByAgentId,
    DateTimeOffset CreatedAt,
    int FileCount,
    long SizeBytes);

/// <summary>
/// Changes to the local pack: path → text (a JSON string), <c>{ "base64": "…" }</c> for binary files, or
/// <c>null</c> to delete. <c>pack.json</c> is kept by the server.
/// </summary>
public sealed record WriteHomeFilesRequest(Dictionary<string, JsonElement> Files, string? ChangeNote);

/// <summary>The version a write saved, the warnings found and what the sanitizers remove from templates and CSS.</summary>
public sealed record HomePackWriteResultDto(int Version, IReadOnlyList<HomePackIssue> Warnings, IReadOnlyList<HomePackIssue> Removed);

/// <summary>What checking a pack with changes found (spec 26 §6.3); nothing is saved.</summary>
public sealed record HomePackValidationDto(bool Valid, IReadOnlyList<HomePackIssue> Errors, IReadOnlyList<HomePackIssue> Warnings, IReadOnlyList<HomePackIssue> Removed);

/// <summary>Copies a design into the local pack; <c>newName</c> defaults to the design's name.</summary>
public sealed record CloneHomeDesignRequest(string Ref, string? NewName);

/// <summary>The copied design's reference and the local pack version that holds it.</summary>
public sealed record CloneHomeDesignResultDto(string Ref, int Version);

/// <summary>Who saved a version: the signed-in user or an agent (spec 26 §6.10).</summary>
public readonly record struct HomeActor(Guid? UserId, Guid? AgentId);
