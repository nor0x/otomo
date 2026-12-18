using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Otomo.Server.Home;

/// <summary>
/// Where files may live in a pack (spec 26 §4.1), what they are served as, and the size limits of §4.4 and §8.3.
/// </summary>
public static partial class HomePackPaths
{
    public const string Manifest = "pack.json";
    public const int MaxPathLength = 200;
    public const int MaxFiles = 2000;

    /// <summary>Templates, CSS, JSON and block sources.</summary>
    public const int MaxTextBytes = 256 * 1024;

    /// <summary>Images and fonts.</summary>
    public const int MaxAssetBytes = 5 * 1024 * 1024;

    private static readonly FrozenDictionary<string, string> MediaTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [".json"] = "application/json",
        [".liquid"] = "text/plain",
        [".css"] = "text/css",
        [".md"] = "text/markdown",
        [".html"] = "text/html",
        [".js"] = "text/javascript",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".avif"] = "image/avif",
        [".svg"] = "image/svg+xml",
        [".woff2"] = "font/woff2",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> TextExtensions = FrozenSet.Create(StringComparer.Ordinal, ".json", ".liquid", ".css", ".md", ".html", ".js", ".svg");
    private static readonly FrozenSet<string> AssetExtensions = FrozenSet.Create(StringComparer.Ordinal, ".png", ".jpg", ".jpeg", ".webp", ".gif", ".avif", ".svg", ".woff2");
    private static readonly FrozenSet<string> PreviewExtensions = FrozenSet.Create(StringComparer.Ordinal, ".png", ".jpg", ".jpeg", ".webp");
    private static readonly FrozenSet<string> BlockExtensions = FrozenSet.Create(StringComparer.Ordinal, ".json", ".html", ".js", ".css", ".md");

    /// <summary>The media type a file is served and stored as.</summary>
    public static string MediaType(string path) => MediaTypes.GetValueOrDefault(Extension(path), "application/octet-stream");

    /// <summary>Whether the file is UTF-8 text (checked on write, limited to <see cref="MaxTextBytes"/>).</summary>
    public static bool IsText(string path) => TextExtensions.Contains(Extension(path));

    /// <summary>The size limit of one file at <paramref name="path"/>.</summary>
    public static int MaxBytes(string path) => IsText(path) && !path.StartsWith("assets/", StringComparison.Ordinal) ? MaxTextBytes : MaxAssetBytes;

    /// <summary>
    /// Why <paramref name="path"/> is not a valid pack path, or null when it is: relative, normalized, made of
    /// <c>[A-Za-z0-9._-]</c> segments, and in one of the places of spec 26 §4.1.
    /// </summary>
    public static string? Problem(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
        {
            return $"A path has 1 to {MaxPathLength} characters.";
        }
        if (!PathPattern().IsMatch(path) || path.Split('/').Any(s => s is "." or ".."))
        {
            return "A path is relative, uses '/' between folders, and has only letters, digits, '.', '_' and '-' in each part.";
        }
        var ext = Extension(path);
        var parts = path.Split('/');
        var ok = parts switch
        {
            ["pack.json"] or ["README.md"] => true,
            ["themes", var f] => IsItemFile(f) && ext is ".json" or ".css",
            ["designs", var f] => IsItemFile(f) && ext is ".json" or ".liquid" or ".css",
            ["blocks", var name, .., _] => HomeRef.IsName(name) && parts.Length >= 3 && BlockExtensions.Contains(ext),
            ["previews", var f] => IsItemFile(f) && PreviewExtensions.Contains(ext),
            ["assets", .., _] => parts.Length >= 2 && AssetExtensions.Contains(ext),
            _ => false,
        };
        return ok
            ? null
            : "This file has no place in a pack: use pack.json, README.md, themes/<name>.json|css, designs/<name>.json|liquid|css, "
                + "blocks/<name>/… (html, js, css, json, md), assets/… (png, jpg, webp, gif, avif, svg, woff2) or previews/<name>.webp|png|jpg.";
    }

    /// <summary>The item name of <c>themes/x.json</c>, <c>designs/x.json</c> or <c>blocks/x/block.json</c>, else null.</summary>
    public static string? ItemName(string path, string folder)
    {
        var parts = path.Split('/');
        if (folder == "blocks")
        {
            return parts is ["blocks", var name, "block.json"] && HomeRef.IsName(name) ? name : null;
        }
        return parts.Length == 2 && parts[0] == folder && path.EndsWith(".json", StringComparison.Ordinal)
            && HomeRef.IsName(parts[1][..^5]) ? parts[1][..^5] : null;
    }

    private static bool IsItemFile(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        return dot > 0 && HomeRef.IsName(fileName[..dot]);
    }

    private static string Extension(string path)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        return dot > slash ? path[dot..].ToLowerInvariant() : "";
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)*$")]
    private static partial Regex PathPattern();
}
