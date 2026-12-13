using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Otomo.Sandbox;
using Otomo.Server.Api;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Endpoints;

public sealed record TemplateBuildStarted(Guid TemplateId, string Revision, bool AlreadyRunning);

/// <summary>Sandbox templates (spec 09 §5.6, SB-09).</summary>
internal static class SandboxTemplateEndpoints
{
    public static void MapSandboxTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var templates = app.MapGroup("/api/sandbox-templates").WithTags("Sandbox templates");
        templates.MapGet("", ListAsync).WithName("SandboxTemplates_List");
        templates.MapGet("/{id:guid}", GetAsync).WithName("SandboxTemplates_Get").ProducesProblem(StatusCodes.Status404NotFound);
        templates.MapPost("", CreateAsync).WithValidation().WithName("SandboxTemplates_Create")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);
        templates.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("SandboxTemplates_Update")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        templates.MapDelete("/{id:guid}", DeleteAsync).WithName("SandboxTemplates_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        templates.MapPost("/{id:guid}/copy", CopyAsync).WithName("SandboxTemplates_Copy").ProducesProblem(StatusCodes.Status404NotFound);
        templates.MapPost("/{id:guid}/build", BuildAsync).WithName("SandboxTemplates_Build")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<Ok<IReadOnlyList<SandboxTemplateDto>>> ListAsync(SandboxTemplateService service, CancellationToken ct) =>
        TypedResults.Ok(await service.ListAsync(ct));

    private static async Task<Ok<SandboxTemplateDto>> GetAsync(Guid id, HttpResponse response, SandboxTemplateService service, CancellationToken ct)
    {
        var template = await service.FindAsync(id, tracking: false, ct);
        ETags.Set(response, template.ConcurrencyStamp);
        return TypedResults.Ok(await service.ToDtoAsync(template, ct));
    }

    private static async Task<Created<SandboxTemplateDto>> CreateAsync(
        SandboxTemplateRequest request, HttpResponse response, SandboxTemplateService service, IOptions<SandboxOptions> options, CancellationToken ct)
    {
        var template = await service.CreateAsync(request, options.Value.BaseImage, ct);
        ETags.Set(response, template.ConcurrencyStamp);
        return TypedResults.Created($"/api/sandbox-templates/{template.Id}", await service.ToDtoAsync(template, ct));
    }

    private static async Task<Ok<SandboxTemplateDto>> UpdateAsync(
        Guid id, SandboxTemplateRequest request, HttpRequest http, HttpResponse response, SandboxTemplateService service, CancellationToken ct)
    {
        var template = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, template.ConcurrencyStamp);
        await service.UpdateAsync(template, request, ct);
        ETags.Set(response, template.ConcurrencyStamp);
        return TypedResults.Ok(await service.ToDtoAsync(template, ct));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, HttpRequest http, SandboxTemplateService service, CancellationToken ct)
    {
        var template = await service.FindAsync(id, tracking: true, ct);
        ETags.RequireIfMatch(http, template.ConcurrencyStamp);
        await service.DeleteAsync(template, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Created<SandboxTemplateDto>> CopyAsync(Guid id, HttpResponse response, SandboxTemplateService service, CancellationToken ct)
    {
        var copy = await service.CopyAsync(await service.FindAsync(id, tracking: false, ct), ct);
        ETags.Set(response, copy.ConcurrencyStamp);
        return TypedResults.Created($"/api/sandbox-templates/{copy.Id}", await service.ToDtoAsync(copy, ct));
    }

    /// <summary>Prebuilds the image of the template's current revision; progress as <c>sandboxTemplate.buildLog</c>/<c>buildFinished</c> events.</summary>
    private static async Task<Accepted<TemplateBuildStarted>> BuildAsync(
        Guid id, SandboxTemplateService service, SandboxEngine engine, TemplateBuilds builds, CancellationToken ct)
    {
        var template = await service.FindAsync(id, tracking: false, ct);
        await engine.RequireAvailableAsync(ct);
        var started = builds.Start(template);
        return TypedResults.Accepted((string?)null, new TemplateBuildStarted(template.Id, template.Revision, !started));
    }
}
