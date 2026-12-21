using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Skills;

namespace Otomo.Server.Endpoints;

/// <summary>A skill in the library; <c>HasScripts</c> skills need the agent's sandbox (spec 05 §4.1).</summary>
public sealed record SkillSummaryDto(
    Guid Id, string Name, string Description, SkillSource Source, int Version, bool Enabled, int FileCount, bool HasScripts, int UsedByAgents, DateTimeOffset UpdatedAt);

/// <summary>A file of a skill; <c>IsText</c> files can be edited in the UI.</summary>
public sealed record SkillFileDto(string Path, long SizeBytes, string Sha256, bool IsText, bool Executable);

public sealed record SkillDetailDto(
    Guid Id,
    string Name,
    string Description,
    SkillSource Source,
    int Version,
    bool Enabled,
    string ContentHash,
    string SkillMd,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<SkillFileDto> Files,
    IReadOnlyList<string> UsedBy,
    DateTimeOffset UpdatedAt);

/// <summary>What an archive would import as (spec 12 §8: the import dialog shows the full <c>SKILL.md</c> first).</summary>
public sealed record SkillPreviewDto(
    string Name, string Description, string SkillMd, IReadOnlyList<string> AllowedTools, IReadOnlyList<SkillFileDto> Files, Guid? ExistingSkillId, int? ExistingVersion);

public sealed record CreateSkillRequest(
    [property: Required, StringLength(64)] string Name,
    [property: Required, StringLength(1024)] string Description,
    [property: StringLength(200_000)] string? Body);

public sealed record UpdateSkillRequest([property: Required, StringLength(1024)] string Description);

public sealed record SetSkillEnabledRequest(bool Enabled);

public sealed record DuplicateSkillRequest([property: Required, StringLength(64)] string Name);

/// <summary>The skill library (spec 12 §5.3, SK-02). The ETag of a skill is its version.</summary>
internal static class SkillEndpoints
{
    public static void MapSkillEndpoints(this IEndpointRouteBuilder app)
    {
        var skills = app.MapGroup("/api/skills").WithTags("Skills");
        skills.MapGet("", ListAsync).WithName("Skills_List");
        skills.MapPost("", CreateAsync).WithValidation().WithName("Skills_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        skills.MapPost("/import", ImportAsync).WithName("Skills_Import")
            .DisableAntiforgery() // CSRF is covered by the X-Otomo-Client check (spec 03 §5.5).
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        skills.MapPost("/preview", PreviewAsync).WithName("Skills_Preview")
            .DisableAntiforgery()
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        skills.MapGet("/{id:guid}", GetAsync).WithName("Skills_Get").ProducesProblem(StatusCodes.Status404NotFound);
        skills.MapPatch("/{id:guid}", UpdateAsync).WithValidation().WithName("Skills_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        skills.MapGet("/{id:guid}/files/{**path}", GetFileAsync).WithName("Skills_GetFile").ProducesProblem(StatusCodes.Status404NotFound);
        skills.MapPut("/{id:guid}/files/{**path}", PutFileAsync).WithName("Skills_PutFile")
            .Accepts<string>("text/plain", "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        skills.MapDelete("/{id:guid}/files/{**path}", DeleteFileAsync).WithName("Skills_DeleteFile")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        skills.MapPut("/{id:guid}/enabled", SetEnabledAsync).WithName("Skills_SetEnabled").ProducesProblem(StatusCodes.Status404NotFound);
        skills.MapPost("/{id:guid}/duplicate", DuplicateAsync).WithValidation().WithName("Skills_Duplicate")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        skills.MapGet("/{id:guid}/export", ExportAsync).WithName("Skills_Export").ProducesProblem(StatusCodes.Status404NotFound);
        skills.MapDelete("/{id:guid}", DeleteAsync).WithName("Skills_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Ok<List<SkillSummaryDto>>> ListAsync(OtomoDbContext db, CancellationToken ct)
    {
        var skills = await db.Skills.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var usage = await UsageAsync(db, ct);
        return TypedResults.Ok(skills.Select(s => new SkillSummaryDto(
            s.Id, s.Name, s.Description, s.Source, s.Version, s.Enabled, s.Manifest.Length, SkillFacts.ShipsScripts(s.Manifest), usage.GetValueOrDefault(s.Id)?.Count ?? 0, s.UpdatedAt)).ToList());
    }

    private static async Task<Created<SkillDetailDto>> CreateAsync(
        CreateSkillRequest request, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var skill = await service.CreateAsync(request.Name, request.Description, request.Body ?? "", ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Created($"/api/skills/{skill.Id}", await ToDetailAsync(skill, service, db, ct));
    }

    /// <summary>Imports the multipart field <c>file</c> (a zip or <c>.skill</c>); <c>?replace=true</c> replaces a skill with the same name.</summary>
    private static async Task<Created<SkillDetailDto>> ImportAsync(
        HttpRequest request, bool? replace, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        await using var upload = await ReadUploadAsync(request, ct);
        var skill = await service.ImportAsync(upload, SkillSource.Uploaded, replace == true, ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Created($"/api/skills/{skill.Id}", await ToDetailAsync(skill, service, db, ct));
    }

    private static async Task<Ok<SkillPreviewDto>> PreviewAsync(HttpRequest request, SkillService service, CancellationToken ct)
    {
        await using var upload = await ReadUploadAsync(request, ct);
        var (archive, existing) = await service.ValidateAsync(upload, ct);
        return TypedResults.Ok(new SkillPreviewDto(
            archive.Name, archive.Frontmatter.Description, archive.SkillMd, archive.Frontmatter.AllowedTools, Files(archive), existing?.Id, existing?.Version));
    }

    private static async Task<Ok<SkillDetailDto>> GetAsync(Guid id, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var skill = await service.FindAsync(id, ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Ok(await ToDetailAsync(skill, service, db, ct));
    }

    private static async Task<Ok<SkillDetailDto>> UpdateAsync(
        Guid id, UpdateSkillRequest request, HttpRequest http, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var skill = await service.FindAsync(id, ct);
        ETags.RequireIfMatch(http, skill.Version);
        skill = await service.UpdateDescriptionAsync(id, request.Description, ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Ok(await ToDetailAsync(skill, service, db, ct));
    }

    private static async Task<IResult> GetFileAsync(Guid id, string path, HttpContext http, SkillService service, CancellationToken ct)
    {
        var skill = await service.FindAsync(id, ct);
        var archive = await service.ReadArchiveAsync(skill, ct);
        if (!archive.Files.TryGetValue(path, out var file))
        {
            throw OtomoException.NotFound("skill_file_not_found", $"The skill has no file '{path}'.");
        }
        // Skill files are untrusted: never let them run as a page of this origin.
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        return SkillArchive.IsText(file.Content)
            ? TypedResults.Bytes(file.Content, "text/plain; charset=utf-8")
            : TypedResults.Bytes(file.Content, "application/octet-stream", Path.GetFileName(path));
    }

    /// <summary>Writes a file from the raw request body; <c>SKILL.md</c> is validated again and must keep the name.</summary>
    private static async Task<Ok<SkillDetailDto>> PutFileAsync(
        Guid id, string path, HttpRequest http, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var skill = await service.FindAsync(id, ct);
        ETags.RequireIfMatch(http, skill.Version);
        if (http.ContentLength > SkillArchive.MaxArchiveBytes)
        {
            throw new OtomoException("payload_too_large", "A skill file can be at most 50 MB.", 413);
        }
        skill = await service.UpdateFileAsync(id, path, http.Body, ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Ok(await ToDetailAsync(skill, service, db, ct));
    }

    private static async Task<Ok<SkillDetailDto>> DeleteFileAsync(
        Guid id, string path, HttpRequest http, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var skill = await service.FindAsync(id, ct);
        ETags.RequireIfMatch(http, skill.Version);
        skill = await service.DeleteFileAsync(id, path, ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Ok(await ToDetailAsync(skill, service, db, ct));
    }

    private static async Task<NoContent> SetEnabledAsync(Guid id, SetSkillEnabledRequest request, SkillService service, CancellationToken ct)
    {
        await service.SetEnabledAsync(id, request.Enabled, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Created<SkillDetailDto>> DuplicateAsync(
        Guid id, DuplicateSkillRequest request, HttpResponse response, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var skill = await service.DuplicateAsync(id, request.Name.Trim(), ct);
        ETags.Set(response, skill.Version);
        return TypedResults.Created($"/api/skills/{skill.Id}", await ToDetailAsync(skill, service, db, ct));
    }

    private static async Task<FileContentHttpResult> ExportAsync(Guid id, SkillService service, CancellationToken ct)
    {
        var (fileName, zip) = await service.ExportAsync(id, ct);
        return TypedResults.File(zip, "application/zip", fileName);
    }

    private static async Task<NoContent> DeleteAsync(Guid id, SkillService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }

    // Helpers

    private static async Task<Stream> ReadUploadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > SkillArchive.MaxArchiveBytes + (64 * 1024))
        {
            throw TooLarge();
        }
        if (!request.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Upload the skill as multipart/form-data.", 415);
        }
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? throw OtomoException.Validation("file_missing", "The form needs a 'file' field.");
        if (file.Length > SkillArchive.MaxArchiveBytes)
        {
            throw TooLarge();
        }
        return file.OpenReadStream();

        static OtomoException TooLarge() => new("payload_too_large", "Skill archives can be at most 50 MB.", 413);
    }

    private static List<SkillFileDto> Files(SkillArchive archive) =>
        [.. archive.Files.Select(f => new SkillFileDto(
            f.Key, f.Value.Content.LongLength, archive.Manifest.First(m => m.Path == f.Key).Sha256, SkillArchive.IsText(f.Value.Content), f.Value.Executable))];

    private static async Task<SkillDetailDto> ToDetailAsync(Skill skill, SkillService service, OtomoDbContext db, CancellationToken ct)
    {
        var archive = await service.ReadArchiveAsync(skill, ct);
        var usage = await UsageAsync(db, ct);
        return new SkillDetailDto(
            skill.Id, skill.Name, skill.Description, skill.Source, skill.Version, skill.Enabled, skill.ContentHash, skill.SkillMd,
            archive.Frontmatter.AllowedTools, Files(archive), usage.GetValueOrDefault(skill.Id) ?? [], skill.UpdatedAt);
    }

    /// <summary>Skill ID → names of the agents whose current version uses it.</summary>
    private static async Task<Dictionary<Guid, List<string>>> UsageAsync(OtomoDbContext db, CancellationToken ct)
    {
        var current = await (
            from agent in db.Agents.AsNoTracking()
            join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
            select new { agent.Name, version.Config }).ToListAsync(ct);
        var usage = new Dictionary<Guid, List<string>>();
        foreach (var agent in current.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var id in agent.Config.SkillIds.Distinct())
            {
                if (!usage.TryGetValue(id, out var names))
                {
                    usage[id] = names = [];
                }
                names.Add(agent.Name);
            }
        }
        return usage;
    }
}
