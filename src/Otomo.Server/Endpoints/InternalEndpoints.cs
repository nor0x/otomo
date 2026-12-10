using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Otomo.Server.Auth;
using Otomo.Server.Hosting;

namespace Otomo.Server.Endpoints;

internal static class InternalEndpoints
{
    /// <summary>Embedded mode only: the desktop app stops the server gracefully (spec 21 §5.4).</summary>
    public static void MapInternalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/internal/shutdown", (HttpContext http, IOptions<OtomoServerOptions> options, IHostApplicationLifetime lifetime) =>
            {
                if (options.Value.Mode != OtomoHostMode.Embedded)
                {
                    return Results.NotFound();
                }
                if (http.User.GetAuthKind() != "embedded")
                {
                    return Results.Forbid();
                }
                lifetime.StopApplication();
                return Results.Accepted();
            })
            .ExcludeFromDescription();
    }
}
