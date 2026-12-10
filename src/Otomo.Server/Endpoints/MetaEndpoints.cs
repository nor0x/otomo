using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Otomo.Persistence;
using Otomo.Server.Auth;
using Otomo.Server.Hosting;

namespace Otomo.Server.Endpoints;

internal static class MetaEndpoints
{
    /// <summary>Bumped on breaking API changes; clients compare it with their own version.</summary>
    public const int ApiVersion = 1;
    public const int MinClientApiVersion = 1;

    public static void MapMetaEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/meta", async (OtomoDbContext db, SetupState setup, IOptions<OtomoServerOptions> options, CancellationToken ct) =>
            {
                var o = options.Value;
                // Sandbox, browser and knowledge report "available" once specs 09-11 implement them.
                var sandbox = string.Equals(o.Sandbox.Provider, "None", StringComparison.OrdinalIgnoreCase) ? "disabled" : "unavailable";
                return TypedResults.Ok(new MetaDto(
                    ServerInfo.Version,
                    ApiVersion,
                    MinClientApiVersion,
                    o.Mode == OtomoHostMode.Embedded ? "embedded" : "server",
                    await setup.NeedsSetupAsync(db, ct),
                    o.Auth.SetupToken is not null || setup.GeneratedSetupToken is not null,
                    new FeaturesDto(sandbox, sandbox, "unavailable"),
                    string.IsNullOrWhiteSpace(o.PublicBaseUrl) ? null : o.PublicBaseUrl));
            })
            .AllowAnonymous()
            .WithName("Meta_Get")
            .WithTags("Meta");
    }
}

public static class ServerInfo
{
    public static string Version { get; } = typeof(ServerInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
