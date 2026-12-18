namespace Otomo.App.Shared.WebHost;

/// <summary>A file of the bundled SPA to answer a request with.</summary>
/// <param name="FilePath">Full path of the file, inside the bundle folder.</param>
/// <param name="ContentType">The <c>Content-Type</c> to send.</param>
/// <param name="IsIndex">The file is the SPA's <c>index.html</c>.</param>
public sealed record BundledSpaFile(string FilePath, string ContentType, bool IsIndex)
{
    /// <summary>An HTML document: the host sends it with the bundled SPA's Content-Security-Policy (D38, D39).</summary>
    public bool IsDocument => ContentType.StartsWith("text/html", StringComparison.Ordinal);
}

/// <summary>
/// Maps requests on the bundled origin to files of the bundled SPA (the <c>wwwroot</c> folder <c>BuildSpa</c> fills),
/// for hosts that serve the bundle themselves (a custom URI scheme). Requests for other origins and paths outside the
/// folder are refused; a path without an extension that is not a file gets <c>index.html</c> (the SPA's routes).
/// </summary>
public sealed class BundledSpaFiles
{
    public const string IndexFile = "index.html";

    private readonly string _root;
    private readonly string _index;

    /// <param name="root">The folder with the bundled SPA.</param>
    /// <param name="bundledOrigin">The origin the bundle is served from, such as <c>app://0.0.0.1</c>.</param>
    public BundledSpaFiles(string root, string bundledOrigin)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentException.ThrowIfNullOrEmpty(bundledOrigin);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        _index = Path.Combine(_root, IndexFile);
        BundledOrigin = bundledOrigin;
    }

    public string BundledOrigin { get; }

    /// <summary>The bundled <c>index.html</c>.</summary>
    public string IndexPath => _index;

    /// <summary>The file for <paramref name="requestUrl"/>, or null when nothing is served for it.</summary>
    public BundledSpaFile? Resolve(string requestUrl)
    {
        ArgumentNullException.ThrowIfNull(requestUrl);
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri)
            || !string.Equals(WebOrigin.OfNavigation(requestUrl), BundledOrigin, StringComparison.OrdinalIgnoreCase)
            || requestUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string path;
        try
        {
            path = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        }
        catch (UriFormatException)
        {
            return null;
        }
        if (path.Contains('\0', StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal))
        {
            return null;
        }
        if (path.Length == 0)
        {
            return File(_index);
        }
        var full = Path.GetFullPath(Path.Combine(_root, path));
        if (!full.StartsWith(_root, StringComparison.Ordinal))
        {
            return null;
        }
        if (System.IO.File.Exists(full))
        {
            return File(full);
        }
        return Path.HasExtension(path) ? null : File(_index);
    }

    private BundledSpaFile File(string fullPath) =>
        new(fullPath, ContentTypeOf(fullPath), string.Equals(fullPath, _index, StringComparison.Ordinal));

    public static string ContentTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json",
        ".webmanifest" => "application/manifest+json",
        ".map" => "application/json",
        ".txt" => "text/plain; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".wasm" => "application/wasm",
        _ => "application/octet-stream",
    };
}
