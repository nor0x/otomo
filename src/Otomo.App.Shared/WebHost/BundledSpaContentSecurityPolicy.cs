using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Otomo.App.Shared.WebHost;

/// <summary>
/// The Content-Security-Policy of the bundled SPA (D38): the SPA's policy of spec 22 §9.1, where <c>'self'</c> is the
/// bundled origin and <c>connect-src</c> adds the active server's origin. The server builds the same policy in
/// <c>SpaContentSecurityPolicy</c> (Otomo.Server); a change to one belongs in the other.
/// </summary>
public static partial class BundledSpaContentSecurityPolicy
{
    /// <summary>The policy for <paramref name="indexHtml"/>, the document the host serves.</summary>
    /// <param name="indexHtml">The served <c>index.html</c>; each inline <c>&lt;script&gt;</c> in it is allowed by its SHA-256.</param>
    /// <param name="activeServerOrigin">The active connection's origin (<c>http(s)://host[:port]</c>), or null without one.</param>
    public static string Build(string indexHtml, string? activeServerOrigin)
    {
        ArgumentNullException.ThrowIfNull(indexHtml);
        var connect = new StringBuilder("'self'");
        if (activeServerOrigin is not null && Uri.TryCreate(activeServerOrigin, UriKind.Absolute, out var server)
            && WebOrigin.Of(server) is { } origin)
        {
            // ws(s): is listed too: not every web view lets an http(s) source match WebSockets.
            var socket = server.Scheme == "https" ? "wss" : "ws";
            connect.Append(' ').Append(origin).Append(' ').Append(socket).Append("://").Append(server.Authority);
        }
        return string.Join("; ",
            "default-src 'self'",
            $"script-src 'self'{InlineScriptHashes(indexHtml)}",
            "style-src 'self' 'unsafe-inline'",
            "img-src 'self' data: blob:",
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

    /// <summary><c> 'sha256-…'</c> for each inline script, in document order; empty without any.</summary>
    public static string InlineScriptHashes(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var sb = new StringBuilder();
        foreach (Match m in InlineScript().Matches(html))
        {
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups["body"].Value));
            sb.Append(" 'sha256-").Append(Convert.ToBase64String(digest)).Append('\'');
        }
        return sb.ToString();
    }

    // The same pattern as the server's SecurityHeaders.InlineScript.
    [GeneratedRegex(@"<script\b(?![^>]*\bsrc\s*=)[^>]*>(?<body>[\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();
}
