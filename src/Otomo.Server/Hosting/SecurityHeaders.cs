using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Otomo.Server.Hosting;

/// <summary>
/// Security headers on every response (spec 22 DP-09, <c>docs/security.md</c> §5): <c>X-Content-Type-Options</c>,
/// <c>Referrer-Policy</c>, <c>Permissions-Policy</c>, and a Content-Security-Policy where the endpoint set none: the
/// SPA's policy on HTML documents, a deny-all policy on JSON. Endpoints that serve untrusted content (artifact files,
/// uploads, skill files, sandbox files, port previews) set their own <c>sandbox</c> policy, which is never replaced or
/// loosened (D16).
/// </summary>
internal static partial class SecurityHeaders
{
    public const string ReferrerPolicy = "same-origin";

    /// <summary>
    /// Features otomo does not use are off for the SPA and every frame in it; passkeys and fullscreen stay usable, and the
    /// microphone is the SPA's own for voice input (spec 28 §8, D79): frames, which are other or opaque origins, get none.
    /// </summary>
    public const string PermissionsPolicy =
        "accelerometer=(), autoplay=(), bluetooth=(), camera=(), display-capture=(), encrypted-media=(), " +
        "fullscreen=(self), geolocation=(), gyroscope=(), hid=(), idle-detection=(), magnetometer=(), microphone=(self), " +
        "midi=(), payment=(), picture-in-picture=(), publickey-credentials-create=(self), publickey-credentials-get=(self), " +
        "screen-wake-lock=(), serial=(), usb=(), xr-spatial-tracking=()";

    /// <summary>JSON is data: nothing in it may load, run or be framed if a browser opens it as a document.</summary>
    public const string JsonPolicy = "default-src 'none'; frame-ancestors 'none'";

    /// <summary>The API reference (Scalar, Development or <c>Otomo:Api:ExposeDocs</c>) brings its own scripts.</summary>
    private static readonly PathString DocsPath = new("/api/docs");

    public static IApplicationBuilder UseOtomoSecurityHeaders(this IApplicationBuilder app)
    {
        var policy = app.ApplicationServices.GetRequiredService<SpaContentSecurityPolicy>();
        return app.Use((context, next) =>
        {
            context.Response.OnStarting(() => ApplyAsync(context, policy));
            return next(context);
        });
    }

    internal static async Task ApplyAsync(HttpContext context, SpaContentSecurityPolicy policy)
    {
        var headers = context.Response.Headers;
        if (string.IsNullOrEmpty(headers.XContentTypeOptions))
        {
            headers.XContentTypeOptions = "nosniff";
        }
        if (!headers.ContainsKey("Referrer-Policy"))
        {
            headers["Referrer-Policy"] = ReferrerPolicy;
        }
        if (!headers.ContainsKey("Permissions-Policy"))
        {
            headers["Permissions-Policy"] = PermissionsPolicy;
        }
        if (!string.IsNullOrEmpty(headers.ContentSecurityPolicy) || context.Request.Path.StartsWithSegments(DocsPath))
        {
            return;
        }
        var contentType = context.Response.ContentType ?? "";
        if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            headers.ContentSecurityPolicy = await policy.ForAsync(context.Request, context.RequestAborted);
        }
        else if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase))
        {
            headers.ContentSecurityPolicy = JsonPolicy;
        }
    }

    [GeneratedRegex(@"<script\b(?![^>]*\bsrc\s*=)[^>]*>(?<body>[\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    internal static partial Regex InlineScript();
}

/// <summary>
/// The SPA's Content-Security-Policy (spec 22 §6.3 T6, DP-09). Inline scripts are allowed only by the SHA-256 of the
/// ones in the served <c>index.html</c> (SvelteKit's bootstrap), read again when the file changes. Every source and why
/// it is there: spec 22 §9.1.
/// </summary>
internal sealed class SpaContentSecurityPolicy(IOptions<OtomoServerOptions> options)
{
    private sealed record Cached(string Path, DateTime Written, long Length, string Hashes);

    // Replaced as a whole; two requests racing after a change both read the file, which is harmless.
    private volatile Cached? _cache;

    public async Task<string> ForAsync(HttpRequest request, CancellationToken ct)
    {
        var o = options.Value;
        var host = request.Host.HasValue ? request.Host.Value : null;
        var connect = new StringBuilder("'self'");
        if (host is not null)
        {
            // CSP 3 lets 'self' match ws(s): on the same host, but not every browser does yet.
            connect.Append(" ws://").Append(host).Append(" wss://").Append(host);
        }
        foreach (var origin in o.Cors.AllowedOrigins)
        {
            if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                connect.Append(' ').Append(uri.GetLeftPart(UriPartial.Authority));
            }
        }
        return string.Join("; ",
            "default-src 'self'",
            $"script-src 'self'{await InlineScriptHashesAsync(o.SpaRoot, ct)}",
            // Svelte transitions, xterm.js, vega-embed and bits-ui write <style> elements and style attributes.
            "style-src 'self' 'unsafe-inline'",
            "img-src 'self' data: blob:",
            // Vite inlines small fonts (KaTeX) as data: URLs.
            "font-src 'self' data:",
            $"connect-src {connect}",
            "media-src 'self' blob:",
            "worker-src 'self'",
            "frame-src 'self'",
            "object-src 'none'",
            "base-uri 'self'",
            "form-action 'self'",
            "frame-ancestors 'none'",
            "manifest-src 'self'");
    }

    private async Task<string> InlineScriptHashesAsync(string? spaRoot, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spaRoot))
        {
            return "";
        }
        var file = new FileInfo(Path.Combine(Path.GetFullPath(spaRoot), "index.html"));
        if (!file.Exists)
        {
            return "";
        }
        if (_cache is { } cached && cached.Path == file.FullName && cached.Written == file.LastWriteTimeUtc && cached.Length == file.Length)
        {
            return cached.Hashes;
        }
        var hashes = Hash(await File.ReadAllTextAsync(file.FullName, ct));
        _cache = new Cached(file.FullName, file.LastWriteTimeUtc, file.Length, hashes);
        return hashes;
    }

    internal static string Hash(string html)
    {
        var sb = new StringBuilder();
        foreach (Match m in SecurityHeaders.InlineScript().Matches(html))
        {
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups["body"].Value));
            sb.Append(" 'sha256-").Append(Convert.ToBase64String(digest)).Append('\'');
        }
        return sb.ToString();
    }
}
