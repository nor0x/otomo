using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;

namespace Otomo.Server.Hosting;

/// <summary>Serves the built SPA with an <c>index.html</c> fallback for client routes (spec 03 §6, item 7).</summary>
internal static class SpaHosting
{
    private static readonly string[] ServerPrefixes = ["/api", "/hubs", "/ws", "/mcp", "/openapi", "/health"];

    public static void UseOtomoSpa(this WebApplication app, string spaRoot)
    {
        var files = new PhysicalFileProvider(Path.GetFullPath(spaRoot));
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            OnPrepareResponse = context =>
            {
                var headers = context.Context.Response.Headers;
                headers.CacheControl = context.Context.Request.Path.StartsWithSegments("/_app/immutable")
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            },
        });

        var fallback = app.MapFallback(async context =>
        {
            var path = context.Request.Path;
            if (!HttpMethods.IsGet(context.Request.Method) || ServerPrefixes.Any(p => path.StartsWithSegments(p)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var index = files.GetFileInfo("index.html");
            if (!index.Exists)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.SendFileAsync(index, context.RequestAborted);
        });
        fallback.AllowAnonymous();
    }
}
