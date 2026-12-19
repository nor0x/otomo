using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>
/// A design ready for the home surface (spec 26 §6.1): the design document, its theme's tokens per color scheme with
/// <c>asset:</c> fonts turned into font families, the background, and the theme's and design's CSS as the server
/// sanitized and scoped them (§8.1). The client applies only this CSS, never a pack's CSS file. <c>assets</c> maps the
/// design pack's <c>assets/</c> files to their URLs, for the <c>image</c> block and template <c>asset:</c> sources; <c>options</c> are the values the user set for a template's options;
/// <c>scriptBlocks</c> are the script blocks the design uses, by the type it writes (§5.6).
/// </summary>
public sealed record HomeResolvedDesignDto(
    string Ref,
    Guid PackId,
    string PackKey,
    HomePackKind PackKind,
    int Version,
    string Title,
    string? Description,
    JsonElement Layout,
    string? Template,
    JsonElement? Options,
    HomeResolvedThemeDto? Theme,
    string Css,
    IReadOnlyDictionary<string, string> Assets,
    IReadOnlyDictionary<string, HomeResolvedScriptBlockDto> ScriptBlocks,
    IReadOnlyList<HomePackIssue> Removed);

/// <summary>
/// A theme as the surface applies it. <c>scheme</c> is <c>light</c>, <c>dark</c> or <c>both</c>; <c>light</c> and
/// <c>dark</c> hold the tokens for each (a single-scheme theme fills the one it has). Font tokens are a built-in font
/// name or the family of an entry of <c>fonts</c>.
/// </summary>
public sealed record HomeResolvedThemeDto(
    string Ref,
    string Title,
    string Scheme,
    IReadOnlyDictionary<string, string>? Light,
    IReadOnlyDictionary<string, string>? Dark,
    HomeResolvedBackgroundDto? Background,
    IReadOnlyList<HomeResolvedFontDto> Fonts,
    bool AppWide);

/// <summary>The theme's background; <c>image</c> is an asset URL.</summary>
public sealed record HomeResolvedBackgroundDto(string? Image, string? Size, string? Position, bool Repeat, string? Overlay);

/// <summary>A font of the pack: the family name the tokens use and the URL of its <c>woff2</c> file.</summary>
public sealed record HomeResolvedFontDto(string Family, string Url);

public sealed partial class HomePackService
{
    /// <summary>The URL of an asset by hash (§5.1).</summary>
    public static string AssetUrl(string sha256) => $"/api/home/assets/{sha256}";

    /// <summary>
    /// Resolves a design reference for the home surface. <paramref name="version"/> picks a version of the design's
    /// pack (default: current); themes of other packs are read at their current version.
    /// </summary>
    public async Task<HomeResolvedDesignDto> ResolveDesignAsync(string reference, int? version, CancellationToken ct)
    {
        var designRef = HomeRef.Parse(reference);
        var pack = await SnapshotByKeyAsync(designRef.PackKey, ct);
        if (version is { } number && number != pack.Number)
        {
            pack = await SnapshotAsync(pack.Id, number, ct);
        }
        return await ResolveAsync(pack, designRef, ct);
    }

    /// <summary>
    /// Resolves a design of the local pack as if <paramref name="request"/>'s files were saved (the editor's live
    /// preview, §6.4): nothing is stored. Themes and blocks of other packs are read as they are.
    /// </summary>
    public async Task<HomeResolvedDesignDto> PreviewDesignAsync(Guid packId, string name, WriteHomeFilesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!HomeRef.IsName(name))
        {
            throw OtomoException.Validation("invalid_ref", $"'{name}' is not a design name.");
        }
        var changes = Decode(request.Files, allowEmpty: true);
        var pack = await SnapshotAsync(packId, null, ct);
        if (pack.Kind != HomePackKind.Local)
        {
            throw OtomoException.Validation("pack_read_only", "Only designs of the local pack have unsaved changes to preview.");
        }
        var files = await ReadAllAsync(pack.Stored!, ct);
        foreach (var (path, bytes) in changes)
        {
            if (bytes is null)
            {
                files.Remove(path);
            }
            else
            {
                files[path] = bytes;
            }
        }
        files.Remove(HomePackPaths.Manifest);
        using var manifest = JsonDocument.Parse(HomePackValidator.LocalManifest(files));
        var draft = pack with { Manifest = manifest.RootElement.Clone(), Draft = changes };
        return await ResolveAsync(draft, new HomeRef(pack.Key, name), ct);
    }

    private async Task<HomeResolvedDesignDto> ResolveAsync(Snapshot pack, HomeRef designRef, CancellationToken ct)
    {
        var designFile = ItemFile(pack, "designs", designRef.Name) ?? throw ItemNotFound(designRef);
        var design = await ReadJsonAsync(pack, designFile, ct);
        var removed = new List<HomePackIssue>();
        var css = new StringBuilder();

        HomeResolvedThemeDto? theme = null;
        if (design.TryGetProperty("theme", out var themeValue) && themeValue.ValueKind == JsonValueKind.String
            && HomeRef.TryParse(themeValue.GetString(), pack.Key, out var themeRef))
        {
            var themePack = themeRef.PackKey == pack.Key ? pack : await SnapshotByKeyAsync(themeRef.PackKey, ct);
            var themeFile = ItemFile(themePack, "themes", themeRef.Name) ?? throw ItemNotFound(themeRef);
            var document = await ReadJsonAsync(themePack, themeFile, ct);
            theme = Theme(themeRef, themePack, document);
            if (document.TryGetProperty("css", out var themeCss) && themeCss.GetString() is { } cssPath && HasFile(themePack, cssPath))
            {
                Append(css, removed, HomeCss.Sanitize(await ReadTextAsync(themePack, cssPath, ct), cssPath, path => AssetOf(themePack, path)));
            }
        }

        var layout = design.GetProperty("layout");
        string? template = null;
        if (layout.TryGetProperty("kind", out var kind) && kind.GetString() == "template")
        {
            template = layout.TryGetProperty("template", out var templatePath) && templatePath.GetString() is { } t && HasFile(pack, t)
                ? await ReadTextAsync(pack, t, ct)
                : throw ItemNotFound(designRef);
            if (layout.TryGetProperty("css", out var designCss) && designCss.GetString() is { } cssPath && HasFile(pack, cssPath))
            {
                Append(css, removed, HomeCss.Sanitize(await ReadTextAsync(pack, cssPath, ct), cssPath, path => AssetOf(pack, path)));
            }
        }

        return new HomeResolvedDesignDto(
            designRef.ToString(), pack.Id, pack.Key, pack.Kind, pack.Number,
            design.TryGetProperty("title", out var title) ? title.GetString() ?? designRef.Name : designRef.Name,
            design.TryGetProperty("description", out var description) ? description.GetString() : null,
            layout.Clone(), template,
            design.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Object ? options.Clone() : null,
            theme, css.ToString(), AssetsOf(pack), await ScriptBlocksAsync(pack, layout, template, ct), removed);
    }

    /// <summary>
    /// An asset by hash, if a pack of this workspace (or the built-in pack) has a file with it: its bytes and media type.
    /// </summary>
    public async Task<(Stream Content, string MediaType)> OpenAssetAsync(string sha256, CancellationToken ct)
    {
        var builtIn = BuiltInHomePack.FileList.FirstOrDefault(f => f.Sha256 == sha256);
        if (builtIn.Path is not null)
        {
            return (new MemoryStream(BuiltInHomePack.Files[builtIn.Path], writable: false), builtIn.MediaType);
        }
        var file = await db.Files.AsNoTracking()
            .Where(f => f.Origin == FileOrigin.HomePack && f.BlobHash == sha256)
            .Select(f => new { f.MimeType })
            .FirstOrDefaultAsync(ct)
            ?? throw OtomoException.NotFound("asset_not_found", "No home pack of this workspace has this asset.");
        return (await blobs.OpenReadAsync(sha256, ct), file.MimeType);
    }

    private static HomeResolvedThemeDto Theme(HomeRef reference, Snapshot pack, JsonElement document)
    {
        var fonts = new Dictionary<string, HomeResolvedFontDto>(StringComparer.Ordinal);
        string? Value(string name, JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || !HomeCatalog.Tokens.ContainsKey(name))
            {
                return null;
            }
            if (text.StartsWith("asset:", StringComparison.Ordinal))
            {
                // Only font tokens take assets (the validator checks it); the family is named after the file's hash.
                if (HomeCatalog.Tokens[name] != "font" || AssetOf(pack, text["asset:".Length..]) is not { } url)
                {
                    return null;
                }
                var family = "home-font-" + url[(url.LastIndexOf('/') + 1)..][..12];
                fonts.TryAdd(family, new HomeResolvedFontDto(family, url));
                return family;
            }
            return SafeTokenValue(text) ? text : null;
        }
        Dictionary<string, string> Map(JsonElement tokens)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in tokens.EnumerateObject())
            {
                if (Value(property.Name, property.Value) is { } value)
                {
                    map[property.Name] = value;
                }
            }
            return map;
        }

        var scheme = document.TryGetProperty("scheme", out var s) ? s.GetString() ?? "both" : "both";
        Dictionary<string, string>? light = null, dark = null;
        if (document.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
        {
            if (scheme == "both")
            {
                var shared = Map(tokens);
                light = tokens.TryGetProperty("light", out var l) && l.ValueKind == JsonValueKind.Object ? new(shared.Concat(Map(l)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value)) : shared;
                dark = tokens.TryGetProperty("dark", out var d) && d.ValueKind == JsonValueKind.Object ? new(shared.Concat(Map(d)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value)) : shared;
            }
            else if (scheme == "dark")
            {
                dark = Map(tokens);
            }
            else
            {
                light = Map(tokens);
            }
        }

        HomeResolvedBackgroundDto? background = null;
        if (document.TryGetProperty("background", out var b) && b.ValueKind == JsonValueKind.Object)
        {
            string? Text(string property) => b.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var image = Text("image") is { } path && path.StartsWith("asset:", StringComparison.Ordinal) ? AssetOf(pack, path["asset:".Length..]) : null;
            var position = Text("position") is { } p && BackgroundPosition(p) ? p : null;
            var overlay = Text("overlay") is { } o && SafeTokenValue(o) ? o : null;
            background = new HomeResolvedBackgroundDto(image, Text("size"), position, b.TryGetProperty("repeat", out var r) && r.ValueKind == JsonValueKind.True, overlay);
        }

        return new HomeResolvedThemeDto(
            reference.ToString(),
            document.TryGetProperty("title", out var title) ? title.GetString() ?? reference.Name : reference.Name,
            scheme, light, dark, background, [.. fonts.Values],
            document.TryGetProperty("appWide", out var appWide) && appWide.ValueKind == JsonValueKind.True);
    }

    /// <summary>A token value goes into one CSS custom property: one value, no way out of the declaration, no URLs.</summary>
    internal static bool SafeTokenValue(string value) =>
        value.Length is > 0 and <= 200
        && value.IndexOfAny([';', '{', '}', '<', '>', '\\', '"', '\'', '\n', '\r']) < 0
        && !value.Contains("url(", StringComparison.OrdinalIgnoreCase)
        && !value.Contains("expression(", StringComparison.OrdinalIgnoreCase);

    private static bool BackgroundPosition(string value) =>
        value.Length <= 40 && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is ' ' or '%' or '.' or '-');

    private static void Append(StringBuilder css, List<HomePackIssue> removed, HomeCssResult result)
    {
        if (result.Css.Length > 0)
        {
            css.Append(result.Css).Append('\n');
        }
        removed.AddRange(result.Removed);
    }

    private static string? ItemFile(Snapshot pack, string property, string name) =>
        pack.Manifest.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(i => i.TryGetProperty("name", out var n) && n.GetString() == name)
                .Select(i => i.TryGetProperty("file", out var f) ? f.GetString() : null).FirstOrDefault()
            : null;

    private static Dictionary<string, string> AssetsOf(Snapshot pack) =>
        pack.Stored is { } stored
            ? stored.Where(f => f.Path.StartsWith("assets/", StringComparison.Ordinal)).ToDictionary(f => f.Path, f => AssetUrl(f.Sha256), StringComparer.Ordinal)
            : BuiltInHomePack.FileList.Where(f => f.Path.StartsWith("assets/", StringComparison.Ordinal)).ToDictionary(f => f.Path, f => AssetUrl(f.Sha256), StringComparer.Ordinal);

    private static bool HasFile(Snapshot pack, string path) =>
        pack.Draft is { } draft && draft.TryGetValue(path, out var changed)
            ? changed is not null
            : pack.Stored is { } stored ? stored.Any(f => f.Path == path) : BuiltInHomePack.Files.ContainsKey(path);

    /// <summary>The asset URL of a pack file, or null when the pack has no such file.</summary>
    private static string? AssetOf(Snapshot pack, string path)
    {
        if (pack.Stored is { } stored)
        {
            return stored.FirstOrDefault(f => f.Path == path) is { } file ? AssetUrl(file.Sha256) : null;
        }
        var builtIn = BuiltInHomePack.FileList.FirstOrDefault(f => f.Path == path);
        return builtIn.Path is null ? null : AssetUrl(builtIn.Sha256);
    }

    private async Task<byte[]> ReadBytesAsync(Snapshot pack, string path, CancellationToken ct)
    {
        if (pack.Draft is { } draft && draft.TryGetValue(path, out var changed))
        {
            return changed ?? throw FileNotFound(path);
        }
        if (pack.Stored is not { } stored)
        {
            return BuiltInHomePack.Files.TryGetValue(path, out var bytes) ? bytes : throw FileNotFound(path);
        }
        var file = stored.FirstOrDefault(f => f.Path == path) ?? throw FileNotFound(path);
        await using var stream = await blobs.OpenReadAsync(file.Sha256, ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private async Task<string> ReadTextAsync(Snapshot pack, string path, CancellationToken ct) =>
        Encoding.UTF8.GetString(await ReadBytesAsync(pack, path, ct));

    private async Task<JsonElement> ReadJsonAsync(Snapshot pack, string path, CancellationToken ct)
    {
        try
        {
            using var document = JsonDocument.Parse(await ReadBytesAsync(pack, path, ct), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw OtomoException.Validation("invalid_pack", $"{path} is not valid JSON.");
        }
    }

    private static OtomoException ItemNotFound(HomeRef reference) =>
        OtomoException.NotFound("item_not_found", $"There is no {reference}.");
}
