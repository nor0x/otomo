using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Otomo.OpenUi;
using Otomo.Runtime.Context;

namespace Otomo.Server.Endpoints;

/// <summary>
/// otomo's OpenUI library (spec 27 §5.7): the LibrarySpec, its versions, and <c>promptTokens</c>, the size of the
/// "Interactive UI" section (o200k_base), which the agent editor shows next to its switch.
/// </summary>
public sealed record OpenUiLibraryDto(JsonElement Library, string LangVersion, int LibraryVersion, int PromptTokens);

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
        app.MapGet("/api/openui/library", () => TypedResults.Ok(s_library.Value))
            .WithTags("OpenUI").WithName("OpenUi_Library");
    }
}
