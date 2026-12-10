using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Otomo.Server;

/// <summary>Composes the otomo server: registers all services and maps all endpoints.</summary>
public static class OtomoServer
{
    public static WebApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddOpenApi();
        return builder;
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var app = builder.Build();
        app.MapOpenApi();
        app.MapGet("/api/meta", () => TypedResults.Ok(new MetaDto(ServerInfo.Version)))
            .WithName("Meta_Get")
            .WithTags("Meta");
        return app;
    }
}

public sealed record MetaDto(string ServerVersion);

public static class ServerInfo
{
    public static string Version { get; } =
        typeof(ServerInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
