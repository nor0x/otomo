using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.OpenUi;
using Otomo.Runtime.Context;
using Otomo.Server.Api;
using Otomo.Server.Artifacts;

namespace Otomo.Server.Endpoints;

/// <summary>
/// otomo's OpenUI library (spec 27 §5.7): the LibrarySpec, its versions, and <c>promptTokens</c>, the size of the
/// "Interactive UI" section (o200k_base), which the agent editor shows next to its switch.
/// </summary>
public sealed record OpenUiLibraryDto(JsonElement Library, string LangVersion, int LibraryVersion, int PromptTokens);

/// <summary>Where a program will run: <c>Message</c>, <c>Question</c> or <c>Artifact</c> (only artifacts may read data files).</summary>
public sealed record OpenUiValidateRequest(
    [property: Required, StringLength(1024 * 1024)] string Program,
    OpenUiContext Context = OpenUiContext.Message);

/// <summary>One finding: errors keep a program from being saved or answered; warnings do not.</summary>
public sealed record OpenUiErrorDto(string Code, string Severity, string Message, string? Component, string? Path, string? StatementId)
{
    public static OpenUiErrorDto[] From(IEnumerable<OpenUiError> errors) =>
        [.. errors.Select(e => new OpenUiErrorDto(e.Code, e.Severity, e.Message, e.Component, e.Path, e.StatementId))];
}

public sealed record OpenUiValidationDto(bool Valid, IReadOnlyList<OpenUiErrorDto> Errors);

/// <summary>"Save as artifact": the title defaults to the thread's.</summary>
public sealed record SaveUiBlockRequest([property: StringLength(200)] string? Title = null);

internal static class OpenUiEndpoints
{
    private static readonly Lazy<OpenUiLibraryDto> s_library = new(() =>
    {
        using var document = JsonDocument.Parse(OpenUiLibrarySpec.OtomoJson);
        var spec = OpenUiLibrarySpec.Otomo;
        return new OpenUiLibraryDto(document.RootElement.Clone(), spec.LangVersion ?? "1.0", spec.Version, TokenEstimator.Count(PromptTexts.OpenUi));
    });

    public static void MapOpenUiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/openui/library", () => TypedResults.Ok(s_library.Value)).WithTags("OpenUI").WithName("OpenUi_Library");
        app.MapPost("/api/openui/validate", Validate).WithValidation().WithTags("OpenUI").WithName("OpenUi_Validate");
        app.MapPost("/api/threads/{id:guid}/entries/{seq:long}/ui-blocks/{index:int}/artifact", SaveBlockAsync)
            .WithValidation().WithTags("OpenUI").WithName("OpenUi_SaveBlock")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static Ok<OpenUiValidationDto> Validate(OpenUiValidateRequest request)
    {
        var result = new OpenUiValidator().Validate(request.Program, request.Context);
        return TypedResults.Ok(new OpenUiValidationDto(result.IsValid, OpenUiErrorDto.From(result.Errors)));
    }

    private static async Task<Created<ArtifactDetailDto>> SaveBlockAsync(
        Guid id, long seq, int index, SaveUiBlockRequest? request, OpenUiArtifactService openUi, ArtifactService artifacts, CancellationToken ct)
    {
        var artifactId = await openUi.SaveBlockAsync(id, seq, index, request?.Title, ct);
        return TypedResults.Created($"/api/artifacts/{artifactId}", await ArtifactEndpoints.DetailAsync(artifactId, artifacts, ct));
    }
}
