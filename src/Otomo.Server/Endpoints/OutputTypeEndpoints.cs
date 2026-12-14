using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.Server.Api;
using Otomo.Server.Outputs;

namespace Otomo.Server.Endpoints;

/// <summary>An output type's template zip (spec 14 §5.3), synced to <see cref="OutputTemplateDto.Path"/> in the sandbox.</summary>
public sealed record OutputTemplateDto(Guid FileId, string FileName, long SizeBytes, string Path);

public sealed record OutputTypeDto(
    Guid Id,
    string Name,
    OutputKind Kind,
    string Description,
    string Contract,
    string? JsonSchema,
    Guid? SkillId,
    OutputValidation Validation,
    bool IsBuiltIn,
    string Slug,
    OutputTemplateDto? Template,
    IReadOnlyList<string> UsedBy,
    IReadOnlyList<string> UsedByJobs,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record OutputTypeRequest(
    [property: Required, StringLength(OutputTypeService.MaxNameLength)] string Name,
    OutputKind Kind,
    [property: StringLength(OutputTypeService.MaxDescriptionLength)] string? Description,
    [property: StringLength(OutputTypeService.MaxContractLength)] string? Contract,
    [property: StringLength(OutputTypeService.MaxJsonSchemaLength)] string? JsonSchema,
    Guid? SkillId,
    OutputValidation? Validation);

/// <summary>A draft output type to preview; with <c>OutputTypeId</c> the stored type's id and template count too.</summary>
public sealed record OutputContractPreviewRequest([property: Required] OutputTypeRequest Type, Guid? OutputTypeId);

/// <summary>The "Output contract" section of the system prompt for a draft (spec 14 §7: preview of the final prompt section).</summary>
public sealed record OutputContractPreviewDto(string Text);

public sealed record CopyOutputTypeRequest([property: StringLength(OutputTypeService.MaxNameLength)] string? Name);

/// <summary>Output types (spec 14 §5.5, OT-01). The ETag of an output type is its concurrency stamp.</summary>
internal static class OutputTypeEndpoints
{
    public static void MapOutputTypeEndpoints(this IEndpointRouteBuilder app)
    {
        var types = app.MapGroup("/api/output-types").WithTags("OutputTypes");
        types.MapGet("", ListAsync).WithName("OutputTypes_List");
        types.MapPost("", CreateAsync).WithValidation().WithName("OutputTypes_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        types.MapPost("/contract-preview", PreviewAsync).WithValidation().WithName("OutputTypes_ContractPreview")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        types.MapGet("/{id:guid}", GetAsync).WithName("OutputTypes_Get").ProducesProblem(StatusCodes.Status404NotFound);
        types.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("OutputTypes_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        types.MapDelete("/{id:guid}", DeleteAsync).WithName("OutputTypes_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        types.MapPost("/{id:guid}/copy", CopyAsync).WithValidation().WithName("OutputTypes_Copy")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        types.MapPost("/{id:guid}/template", UploadTemplateAsync).WithName("OutputTypes_UploadTemplate")
            .DisableAntiforgery() // CSRF is covered by the X-Otomo-Client check (spec 03 §5.5).
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status413PayloadTooLarge).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        types.MapDelete("/{id:guid}/template", RemoveTemplateAsync).WithName("OutputTypes_RemoveTemplate")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
    }

    private static async Task<Ok<List<OutputTypeDto>>> ListAsync(OutputTypeService service, CancellationToken ct)
    {
        var types = await service.ListAsync(ct);
        var usage = await service.UsageAsync(ct);
        var result = new List<OutputTypeDto>(types.Count);
        foreach (var type in types)
        {
            result.Add(await ToDtoAsync(type, service, usage, ct));
        }
        return TypedResults.Ok(result);
    }

    private static async Task<Created<OutputTypeDto>> CreateAsync(OutputTypeRequest request, HttpResponse response, OutputTypeService service, CancellationToken ct)
    {
        var type = await service.CreateAsync(Settings(request), ct);
        ETags.Set(response, type.ConcurrencyStamp);
        return TypedResults.Created($"/api/output-types/{type.Id}", await ToDtoAsync(type, service, null, ct));
    }

    private static async Task<Ok<OutputTypeDto>> GetAsync(Guid id, HttpResponse response, OutputTypeService service, CancellationToken ct)
    {
        var type = await service.FindAsync(id, ct);
        ETags.Set(response, type.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(type, service, await service.UsageAsync(ct), ct));
    }

    private static async Task<Ok<OutputTypeDto>> UpdateAsync(
        Guid id, OutputTypeRequest request, HttpRequest http, HttpResponse response, OutputTypeService service, CancellationToken ct)
    {
        var current = await service.FindAsync(id, ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var type = await service.UpdateAsync(id, Settings(request), stamp, ct);
        ETags.Set(response, type.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(type, service, await service.UsageAsync(ct), ct));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, OutputTypeService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Created<OutputTypeDto>> CopyAsync(
        Guid id, CopyOutputTypeRequest? request, HttpResponse response, OutputTypeService service, CancellationToken ct)
    {
        var type = await service.CopyAsync(id, request?.Name, ct);
        ETags.Set(response, type.ConcurrencyStamp);
        return TypedResults.Created($"/api/output-types/{type.Id}", await ToDtoAsync(type, service, null, ct));
    }

    /// <summary>Stores the multipart field <c>file</c> (a zip) as the template; needs <c>If-Match</c>.</summary>
    private static async Task<Ok<OutputTypeDto>> UploadTemplateAsync(
        Guid id, HttpRequest http, HttpResponse response, OutputTypeService service, CancellationToken ct)
    {
        var current = await service.FindAsync(id, ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        if (http.ContentLength > TemplateArchive.MaxArchiveBytes + (64 * 1024))
        {
            throw TooLarge();
        }
        if (!http.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Upload the template as multipart/form-data.", 415);
        }
        var form = await http.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? throw OtomoException.Validation("file_missing", "The form needs a 'file' field.");
        if (file.Length > TemplateArchive.MaxArchiveBytes)
        {
            throw TooLarge();
        }
        await using var upload = file.OpenReadStream();
        var type = await service.SetTemplateAsync(id, upload, file.FileName, stamp, ct);
        ETags.Set(response, type.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(type, service, await service.UsageAsync(ct), ct));

        static OtomoException TooLarge() => new("payload_too_large", "Templates can be at most 50 MB.", 413);
    }

    private static async Task<Ok<OutputTypeDto>> RemoveTemplateAsync(
        Guid id, HttpRequest http, HttpResponse response, OutputTypeService service, CancellationToken ct)
    {
        var current = await service.FindAsync(id, ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var type = await service.RemoveTemplateAsync(id, stamp, ct);
        ETags.Set(response, type.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(type, service, await service.UsageAsync(ct), ct));
    }

    /// <summary>Renders the contract section of an unsaved draft with the context builder's renderer; stores nothing.</summary>
    private static async Task<Ok<OutputContractPreviewDto>> PreviewAsync(OutputContractPreviewRequest request, OutputTypeService service, CancellationToken ct)
    {
        var draft = request.Type;
        var stored = request.OutputTypeId is { } id ? await service.FindAsync(id, ct) : null;
        var type = new OutputType
        {
            Id = stored?.Id ?? Guid.Empty,
            Name = (draft.Name ?? "").Trim(),
            Kind = Enum.IsDefined(draft.Kind) ? draft.Kind : OutputKind.Markdown,
            Contract = draft.Contract ?? "",
            JsonSchema = draft.JsonSchema,
            TemplateFileId = stored?.TemplateFileId,
            Validation = draft.Validation ?? new OutputValidation
            {
                Delivery = OutputKinds.NeedsArtifactDelivery(draft.Kind) ? OutputDelivery.Artifact : OutputDelivery.Message,
            },
        };
        return TypedResults.Ok(new OutputContractPreviewDto(Otomo.Runtime.Outputs.OutputContract.Render(type)));
    }

    private static OutputTypeSettings Settings(OutputTypeRequest r) =>
        new(r.Name, r.Kind, r.Description, r.Contract, r.JsonSchema, r.SkillId, r.Validation);

    private static async Task<OutputTypeDto> ToDtoAsync(
        OutputType type, OutputTypeService service, Dictionary<Guid, OutputTypeUsage>? usage, CancellationToken ct)
    {
        var slug = OutputTemplates.Slug(type);
        var template = await service.GetTemplateFileAsync(type, ct) is { } file
            ? new OutputTemplateDto(file.Id, file.FileName, file.SizeBytes, OutputTemplates.Folder(slug))
            : null;
        var used = usage?.GetValueOrDefault(type.Id);
        return new OutputTypeDto(
            type.Id, type.Name, type.Kind, type.Description, type.Contract, type.JsonSchema, type.SkillId, type.Validation, type.IsBuiltIn, slug,
            template, used?.Agents ?? [], used?.Jobs ?? [], type.CreatedAt, type.UpdatedAt);
    }
}
