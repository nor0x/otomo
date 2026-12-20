using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence.Files;
using Otomo.Runtime.Artifacts;
using Otomo.Server.Api;
using Otomo.Server.Artifacts;

namespace Otomo.Server.Endpoints;

public sealed record ArtifactVersionSummaryDto(Guid Id, int Number, string EntryPath, int FileCount, long SizeBytes, bool HasPreview, bool AutoPublished, DateTimeOffset CreatedAt);

public sealed record ArtifactDto(
    Guid Id,
    Guid AgentId,
    Guid? ThreadId,
    Guid? RunId,
    Guid? OutputTypeId,
    OutputKind Kind,
    string Title,
    bool Pinned,
    bool Archived,
    ArtifactVersionSummaryDto? CurrentVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ArtifactDetailDto(
    Guid Id,
    Guid AgentId,
    Guid? ThreadId,
    Guid? RunId,
    Guid? OutputTypeId,
    OutputKind Kind,
    string Title,
    bool Pinned,
    bool Archived,
    ArtifactVersionSummaryDto? CurrentVersion,
    IReadOnlyList<ArtifactVersionSummaryDto> Versions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ArtifactFileDto(string Path, string MimeType, long SizeBytes);

public sealed record ArtifactVersionDto(
    Guid Id,
    Guid ArtifactId,
    int Number,
    string EntryPath,
    IReadOnlyList<ArtifactFileDto> Files,
    bool HasPreview,
    string? Description,
    bool AutoPublished,
    int SkippedEntries,
    Guid? CreatedByRunId,
    DateTimeOffset CreatedAt);

public sealed record UpdateArtifactRequest([property: StringLength(ArtifactPublisher.MaxTitleLength)] string? Title = null, bool? Pinned = null);

/// <summary>"Add to knowledge base": the version's main file, or the file at <c>path</c>.</summary>
public sealed record ArtifactToKnowledgeRequest(Guid KnowledgeBaseId, [property: StringLength(500)] string? Path = null);

/// <summary>
/// Artifacts and their versions (spec 14 §5.5). Artifact files are untrusted: HTML, SVG and other active content are
/// always served with <c>Content-Security-Policy: sandbox allow-scripts</c> (an opaque origin with no access to otomo's
/// cookies, storage or API) and <c>nosniff</c>; everything else with a CSP sandbox without scripts.
/// </summary>
internal static class ArtifactEndpoints
{
    /// <summary>For HTML/SVG artifacts: scripts run, but in an opaque origin (spec 14 §8).</summary>
    public const string ActiveContentCsp = "sandbox allow-scripts";

    /// <summary>For every other artifact file: no scripts, no plugins, nothing but images and media of otomo itself.</summary>
    public const string PassiveContentCsp = "sandbox; default-src 'none'; img-src 'self'; media-src 'self'; style-src 'unsafe-inline'";

    // Types a browser may show in place; everything else is a download unless it is active content for the sandboxed iframe.
    private static readonly string[] InlineTypes = ["image/", "application/pdf", "text/", "audio/", "video/", "application/json", "application/vnd.vegalite+json"];

    public static void MapArtifactEndpoints(this IEndpointRouteBuilder app)
    {
        var artifacts = app.MapGroup("/api/artifacts").WithTags("Artifacts");
        artifacts.MapGet("", ListAsync).WithName("Artifacts_List").ProducesProblem(StatusCodes.Status400BadRequest);
        artifacts.MapGet("/{id:guid}", GetAsync).WithName("Artifacts_Get").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapPatch("/{id:guid}", UpdateAsync).WithValidation().WithName("Artifacts_Update").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapPost("/{id:guid}/archive", ArchiveAsync).WithName("Artifacts_Archive").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapPost("/{id:guid}/unarchive", UnarchiveAsync).WithName("Artifacts_Unarchive").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapDelete("/{id:guid}", DeleteAsync).WithName("Artifacts_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        artifacts.MapGet("/{id:guid}/versions/{number:int}", VersionAsync).WithName("Artifacts_Version").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapGet("/{id:guid}/versions/{number:int}/files/{**path}", FileAsync).WithName("Artifacts_File")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapGet("/{id:guid}/versions/{number:int}/download", DownloadAsync).WithName("Artifacts_Download")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapGet("/{id:guid}/versions/{number:int}/preview", PreviewAsync).WithName("Artifacts_Preview")
            .Produces(StatusCodes.Status200OK, contentType: "application/pdf").ProducesProblem(StatusCodes.Status404NotFound);
        artifacts.MapPost("/{id:guid}/versions/{number:int}/to-knowledge", ToKnowledgeAsync).WithValidation().WithName("Artifacts_ToKnowledge")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<Ok<CursorPage<ArtifactDto>>> ListAsync(
        Guid? agentId, Guid? threadId, string? kind, bool? pinned, string? q, bool? archived, int? limit, string? cursor, ArtifactService service, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var (rows, current) = await service.ListAsync(new ArtifactQuery(agentId, threadId, kind, pinned, q, archived), page, ct);
        return TypedResults.Ok(page.ToPage(rows, a => Cursor.From(a.UpdatedAt, a.Id), a => ToDto(a, current.GetValueOrDefault(a.CurrentVersionId))));
    }

    private static async Task<Ok<ArtifactDetailDto>> GetAsync(Guid id, ArtifactService service, CancellationToken ct) =>
        TypedResults.Ok(await DetailAsync(id, service, ct));

    private static async Task<Ok<ArtifactDetailDto>> UpdateAsync(Guid id, UpdateArtifactRequest request, ArtifactService service, CancellationToken ct)
    {
        await service.UpdateAsync(id, request.Title, request.Pinned, ct);
        return TypedResults.Ok(await DetailAsync(id, service, ct));
    }

    private static async Task<NoContent> ArchiveAsync(Guid id, ArtifactService service, CancellationToken ct)
    {
        await service.SetArchivedAsync(id, true, ct);
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> UnarchiveAsync(Guid id, ArtifactService service, CancellationToken ct)
    {
        await service.SetArchivedAsync(id, false, ct);
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> DeleteAsync(Guid id, ArtifactService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<ArtifactVersionDto>> VersionAsync(Guid id, int number, ArtifactService service, CancellationToken ct)
    {
        var (_, version) = await service.VersionAsync(id, number, ct);
        var metadata = Metadata(version);
        return TypedResults.Ok(new ArtifactVersionDto(version.Id, version.ArtifactId, version.Number, version.EntryPath,
            [.. version.Files.Select(f => new ArtifactFileDto(f.Path, f.MimeType, f.SizeBytes))], version.PreviewFileId is not null,
            metadata?.Description, metadata?.AutoPublished ?? false, metadata?.SkippedEntries ?? 0, version.CreatedByRunId, version.CreatedAt));
    }

    /// <summary>One file of a version, by its path in the version. <c>?download=true</c> makes it an attachment.</summary>
    private static async Task<IResult> FileAsync(Guid id, int number, string path, bool? download, HttpContext http, ArtifactService service, CancellationToken ct)
    {
        var (_, version) = await service.VersionAsync(id, number, ct);
        var entry = ArtifactService.FileAt(version, path);
        var (file, content) = await service.OpenAsync(entry.FileId, ct);
        var active = IsActive(entry);
        var inline = download != true && (active || InlineTypes.Any(t => entry.MimeType.StartsWith(t, StringComparison.OrdinalIgnoreCase)));
        return Serve(http, content, entry.MimeType, file.BlobHash, FileName(entry.Path), inline, active);
    }

    /// <summary>The single file of a one-file version, or a zip of all files.</summary>
    private static async Task<IResult> DownloadAsync(Guid id, int number, HttpContext http, ArtifactService service, CancellationToken ct)
    {
        var (artifact, version) = await service.VersionAsync(id, number, ct);
        if (version.Files.Length == 1)
        {
            var only = version.Files[0];
            var (file, content) = await service.OpenAsync(only.FileId, ct);
            return Serve(http, content, only.MimeType, file.BlobHash, FileName(only.Path), inline: false, IsActive(only));
        }
        var name = FileService.SanitizeFileName($"{artifact.Title} v{version.Number}");
        SetDisposition(http, name + ".zip", inline: false);
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = PassiveContentCsp;
        var files = version.Files;
        return Results.Stream(async body =>
        {
            await using var zip = await ZipArchive.CreateAsync(body, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
            foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                var (_, content) = await service.OpenAsync(f.FileId, ct);
                await using (content)
                {
                    var zipEntry = zip.CreateEntry(f.Path, CompressionLevel.Fastest);
                    await using var target = await zipEntry.OpenAsync(ct);
                    await content.CopyToAsync(target, ct);
                }
            }
        }, "application/zip");
    }

    private static async Task<IResult> PreviewAsync(Guid id, int number, HttpContext http, ArtifactService service, CancellationToken ct)
    {
        var (_, version) = await service.VersionAsync(id, number, ct);
        if (version.PreviewFileId is not { } previewId)
        {
            throw OtomoException.NotFound("preview_not_found", "This version has no preview.");
        }
        var (file, content) = await service.OpenAsync(previewId, ct);
        return Serve(http, content, "application/pdf", file.BlobHash, file.FileName, inline: true, active: false);
    }

    private static async Task<Accepted<KnowledgeDocumentDto>> ToKnowledgeAsync(
        Guid id, int number, ArtifactToKnowledgeRequest request, ArtifactService service, CancellationToken ct)
    {
        var document = await service.AddToKnowledgeAsync(id, number, request.KnowledgeBaseId, request.Path, ct);
        return TypedResults.Accepted($"/api/knowledge-bases/{document.KnowledgeBaseId}/documents/{document.Id}", KnowledgeEndpoints.ToDto(document, null));
    }

    internal static async Task<ArtifactDetailDto> DetailAsync(Guid id, ArtifactService service, CancellationToken ct)
    {
        var artifact = await service.FindAsync(id, ct);
        var versions = await service.VersionsAsync(id, ct);
        var current = versions.FirstOrDefault(v => v.Id == artifact.CurrentVersionId);
        return new ArtifactDetailDto(artifact.Id, artifact.AgentId, artifact.ThreadId, artifact.RunId, artifact.OutputTypeId, artifact.Kind, artifact.Title,
            artifact.Pinned, artifact.ArchivedAt is not null, current is null ? null : Summary(current), [.. versions.Select(Summary)], artifact.CreatedAt, artifact.UpdatedAt);
    }

    internal static ArtifactDto ToDto(Artifact a, ArtifactVersion? current) => new(
        a.Id, a.AgentId, a.ThreadId, a.RunId, a.OutputTypeId, a.Kind, a.Title, a.Pinned, a.ArchivedAt is not null,
        current is null ? null : Summary(current), a.CreatedAt, a.UpdatedAt);

    private static ArtifactVersionSummaryDto Summary(ArtifactVersion v) => new(
        v.Id, v.Number, v.EntryPath, v.Files.Length, v.Files.Sum(f => f.SizeBytes), v.PreviewFileId is not null, Metadata(v)?.AutoPublished ?? false, v.CreatedAt);

    private static ArtifactVersionMetadata? Metadata(ArtifactVersion v)
    {
        if (v.Metadata is not { ValueKind: JsonValueKind.Object } json)
        {
            return null;
        }
        try
        {
            return json.Deserialize<ArtifactVersionMetadata>(OtomoJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsActive(ArtifactFile file) => ArtifactMimeTypes.IsActiveContent(file.MimeType) || ArtifactMimeTypes.IsActiveContent(ArtifactMimeTypes.For(file.Path));

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static FileStreamHttpResult Serve(HttpContext http, Stream content, string mimeType, string blobHash, string fileName, bool inline, bool active)
    {
        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = active ? ActiveContentCsp : PassiveContentCsp;
        headers.CacheControl = "private, no-cache";
        SetDisposition(http, fileName, inline);
        return TypedResults.Stream(content, mimeType, entityTag: new EntityTagHeaderValue($"\"{blobHash}\""), enableRangeProcessing: true);
    }

    private static void SetDisposition(HttpContext http, string fileName, bool inline)
    {
        var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        disposition.SetHttpFileName(fileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();
    }
}
