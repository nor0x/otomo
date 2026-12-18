using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Otomo.Server.About;

namespace Otomo.Server.Endpoints;

/// <summary>About otomo (spec 20 ST-10): versions, build information and third-party licenses.</summary>
internal static class AboutEndpoints
{
    public static void MapAboutEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/about", (AboutService about) => TypedResults.Ok(about.Get())).WithTags("About").WithName("About_Get");
        app.MapGet("/api/about/license", GetLicense).WithTags("About").WithName("About_GetLicense")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>One package's license text; the list in <c>/api/about</c> leaves the texts out to stay small.</summary>
    private static Ok<LicenseTextDto> GetLicense([Required] string ecosystem, [Required] string name, [Required] string version) =>
        TypedResults.Ok(AboutService.Find(ecosystem, name, version));
}
