using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Server.Updates;

namespace Otomo.Server.Home;

/// <summary>What a pack export asks for: the local pack needs a name, an author and a version (spec 26 §6.9).</summary>
/// <remarks><c>Items</c>: comma-separated design names of the local pack; empty: everything.</remarks>
public sealed record HomePackExportRequest(
    string? Name, string? Title, string? Author, string? Version, string? License, string? Description, string? Items);

public sealed record HomePackExport(byte[] Zip, string FileName);

/// <summary>An item of a pack to import, with its preview image as a data URL when it has a small one.</summary>
public sealed record HomeImportItemDto(string Kind, string Name, string Title, string? PreviewDataUrl);

/// <summary>A script block of a pack to import: what it can see and ask for (shown before installing).</summary>
public sealed record HomeImportBlockDto(string Name, string Title, IReadOnlyList<string> Data, IReadOnlyList<string> Intents, bool Storage);

/// <summary>A dependency of a pack to import and the installed version, if any.</summary>
public sealed record HomeImportDependencyDto(string Key, string Range, string? InstalledVersion);

/// <summary>
/// The dry run of an import (spec 26 §6.9): what would be installed, and what it replaces. <c>Replaces</c> is the
/// installed version of the same key; <c>Downgrade</c> says the import is older (installing needs <c>downgrade</c>).
/// </summary>
public sealed record HomePackImportPreviewDto(
    string Key,
    string Title,
    string Version,
    string? Description,
    string? AuthorName,
    string? License,
    string? Homepage,
    IReadOnlyList<HomeImportItemDto> Items,
    IReadOnlyList<HomeImportBlockDto> Blocks,
    IReadOnlyList<HomeImportDependencyDto> Dependencies,
    string? Replaces,
    bool Downgrade,
    HomePackValidationDto Validation,
    string Sha256,
    long SizeBytes,
    int FileCount);

/// <summary><c>POST /api/home/packs/import-url</c>: an https zip URL or a GitHub repository.</summary>
public sealed record ImportHomePackUrlRequest(string Url, string? Sha256, bool? DryRun, bool? Downgrade);

/// <summary>The result of "Check for updates": the installed version and the one at the pack's source.</summary>
public sealed record HomePackUpdateDto(string Current, string? Latest, bool UpdateAvailable);

public sealed partial class HomePackService
{
    /// <summary>Preview images up to this size travel in the import preview as data URLs.</summary>
    private const int MaxPreviewDataBytes = 512 * 1024;

    // ---- Export ----

    /// <summary>
    /// A pack as a zip (<c>&lt;author&gt;-&lt;name&gt;-&lt;version&gt;.otomo-pack.zip</c>). An installed or the built-in pack is
    /// its current version as it is. The local pack becomes a pack of its own: the chosen designs (or all) with the
    /// themes, script blocks, previews and assets they use, references to <c>local/local</c> rewritten to the new key,
    /// a manifest with the request's name, author and version, and the other packs it uses as dependencies.
    /// </summary>
    public async Task<HomePackExport> ExportAsync(Guid id, HomePackExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var snapshot = await SnapshotAsync(id, null, ct);
        if (snapshot.Kind != HomePackKind.Local)
        {
            var files = snapshot.IsBuiltIn ? new Dictionary<string, byte[]>(BuiltInHomePack.Files) : await ReadAllAsync(snapshot.Stored!, ct);
            var version = Text(snapshot.Manifest, "version");
            return new HomePackExport(HomePackZip.Write(files), $"{snapshot.Key.Replace('/', '-')}-{version}.otomo-pack.zip");
        }

        if (request.Name is not { } name || !HomeRef.IsName(name))
        {
            throw OtomoException.Validation("invalid_name", "Give the pack a name: 1 to 40 characters, lowercase letters, digits and '-'.");
        }
        if (request.Author is not { } author || !HomeRef.IsName(author))
        {
            throw OtomoException.Validation("invalid_author", "Give an author ID: 1 to 40 characters, lowercase letters, digits and '-'.");
        }
        if (SemanticVersion.TryParse(request.Version) is null)
        {
            throw OtomoException.Validation("invalid_version", "Give a version like 1.0.0 (SemVer).");
        }
        var key = $"{author}/{name}";
        if (key is HomeRef.LocalKey or HomeRef.BuiltInKey)
        {
            throw OtomoException.Validation("reserved_key", $"The pack key {key} is reserved.");
        }

        var local = await ReadAllAsync(snapshot.Stored!, ct);
        local.Remove(HomePackPaths.Manifest);
        var chosen = (request.Items ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var exported = chosen.Length == 0 ? new Dictionary<string, byte[]>(local, StringComparer.Ordinal) : DesignsWithWhatTheyUse(local, chosen);

        // References to the local pack name the new pack; references to other packs become dependencies.
        var dependencies = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in exported.Keys.Where(HomePackPaths.IsText).ToList())
        {
            var text = Encoding.UTF8.GetString(exported[path]).Replace($"{HomeRef.LocalKey}#", $"{key}#", StringComparison.Ordinal);
            exported[path] = Encoding.UTF8.GetBytes(text);
            foreach (Match match in ForeignKey().Matches(text))
            {
                dependencies.TryAdd(match.Groups[1].Value, "");
            }
        }
        dependencies.Remove(key);
        dependencies.Remove(HomeRef.BuiltInKey);
        dependencies.Remove(HomeRef.LocalKey);
        foreach (var dependency in dependencies.Keys.ToList())
        {
            var installed = await db.HomePacks.AsNoTracking().Where(p => p.Key == dependency).Select(p => p.Version).FirstOrDefaultAsync(ct);
            if (installed is null)
            {
                dependencies.Remove(dependency);
            }
            else
            {
                dependencies[dependency] = $"^{installed}";
            }
        }

        var manifest = JsonNode.Parse(HomePackValidator.LocalManifest(exported))!.AsObject();
        manifest["name"] = name;
        manifest["title"] = string.IsNullOrWhiteSpace(request.Title) ? name : request.Title.Trim();
        manifest["version"] = request.Version;
        manifest["author"] = new JsonObject { ["id"] = author };
        if (string.IsNullOrWhiteSpace(request.Description))
        {
            manifest.Remove("description");
        }
        else
        {
            manifest["description"] = request.Description.Trim();
        }
        if (!string.IsNullOrWhiteSpace(request.License))
        {
            manifest["license"] = request.License.Trim();
        }
        if (dependencies.Count > 0)
        {
            manifest["dependencies"] = new JsonObject(dependencies.Select(d => KeyValuePair.Create(d.Key, (JsonNode?)d.Value)));
        }
        exported[HomePackPaths.Manifest] = JsonSerializer.SerializeToUtf8Bytes(manifest, HomePackValidator.Indented);

        var validation = await ValidateFilesAsync(exported, ct);
        validation.ThrowIfInvalid();
        return new HomePackExport(HomePackZip.Write(exported), $"{author}-{name}-{request.Version}.otomo-pack.zip");
    }

    /// <summary>The files of the chosen designs of a pack (the local one by default) and of everything they use from it.</summary>
    internal static Dictionary<string, byte[]> DesignsWithWhatTheyUse(
        IReadOnlyDictionary<string, byte[]> local, IReadOnlyList<string> designs, string ownKey = HomeRef.LocalKey)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Add(string? path)
        {
            if (path is not null && local.TryGetValue(path, out var bytes))
            {
                result[path] = bytes;
            }
        }
        string? LocalName(string? value) =>
            value is not null && HomeRef.TryParse(value, ownKey, out var reference) && reference.PackKey == ownKey ? reference.Name : null;
        void Block(string? name)
        {
            if (name is null)
            {
                return;
            }
            foreach (var path in local.Keys.Where(p => p.StartsWith($"blocks/{name}/", StringComparison.Ordinal)))
            {
                Add(path);
            }
        }

        foreach (var design in designs)
        {
            var file = $"designs/{design}.json";
            if (!local.TryGetValue(file, out var bytes))
            {
                throw OtomoException.NotFound("item_not_found", $"{ownKey} has no design '{design}'.");
            }
            Add(file);
            foreach (var preview in local.Keys.Where(p => p.StartsWith($"previews/{design}.", StringComparison.Ordinal)))
            {
                Add(preview);
            }
            var node = JsonNode.Parse(bytes) as JsonObject;
            if (LocalName(node?["theme"]?.GetValue<string>()) is { } theme)
            {
                Add($"themes/{theme}.json");
                if (local.TryGetValue($"themes/{theme}.json", out var themeBytes) && JsonNode.Parse(themeBytes)?["css"]?.GetValue<string>() is { } css)
                {
                    Add(css);
                }
            }
            if (node?["layout"] is JsonObject layout)
            {
                Add(layout["template"]?.GetValue<string>());
                Add(layout["css"]?.GetValue<string>());
                if (layout["template"]?.GetValue<string>() is { } template && local.TryGetValue(template, out var templateBytes))
                {
                    foreach (Match match in ScriptRef().Matches(Encoding.UTF8.GetString(templateBytes)))
                    {
                        Block(LocalName(match.Value[7..]));
                    }
                }
                foreach (var block in (layout["blocks"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (block["type"]?.GetValue<string>() is { } type && type.StartsWith("script:", StringComparison.Ordinal))
                    {
                        Block(LocalName(type[7..]));
                    }
                }
            }
        }
        // Assets named by the files taken.
        foreach (var path in result.Where(f => HomePackPaths.IsText(f.Key)).SelectMany(f => AssetPath().Matches(Encoding.UTF8.GetString(f.Value)).Select(m => m.Value)).ToList())
        {
            Add(path);
        }
        return result;
    }

    /// <summary>A full reference's pack key.</summary>
    [GeneratedRegex(@"\b([a-z0-9][a-z0-9-]{0,39}/[a-z0-9][a-z0-9-]{0,39})#[a-z0-9][a-z0-9-]{0,39}\b")]
    private static partial Regex ForeignKey();

    // ---- Import ----

    /// <summary>The dry run of installing these files: never stores anything.</summary>
    public async Task<HomePackImportPreviewDto> PreviewImportAsync(IReadOnlyDictionary<string, byte[]> files, string sha256, long size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        var validation = await ValidateFilesAsync(files, ct);
        JsonElement manifest;
        try
        {
            manifest = JsonElement.Parse(files[HomePackPaths.Manifest]);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
        {
            throw OtomoException.Validation("invalid_pack", "The pack has no valid pack.json.");
        }
        var authorId = manifest.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object && author.TryGetProperty("id", out var idValue)
            ? idValue.GetString() : null;
        var key = $"{authorId}/{Text(manifest, "name")}";
        if (key is HomeRef.LocalKey or HomeRef.BuiltInKey)
        {
            throw OtomoException.Validation("reserved_key", $"The pack key {key} is reserved.");
        }
        var version = Text(manifest, "version");
        var installed = await db.HomePacks.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, ct);
        var downgrade = installed is not null && SemanticVersion.TryParse(version) is { } next
            && SemanticVersion.TryParse(installed.Version) is { } current && next < current;

        var items = new List<HomeImportItemDto>();
        var blocks = new List<HomeImportBlockDto>();
        foreach (var (property, kind) in new[] { ("themes", "theme"), ("designs", "design"), ("blocks", "block") })
        {
            if (!manifest.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var item in list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
            {
                var name = Text(item, "name");
                var title = item.TryGetProperty("title", out var t) && t.GetString() is { Length: > 0 } s ? s : name;
                var preview = item.TryGetProperty("preview", out var p) && p.GetString() is { } path && files.TryGetValue(path, out var image)
                    ? DataUrl(image) : null;
                items.Add(new HomeImportItemDto(kind, name, title, preview));
                if (kind == "block" && item.TryGetProperty("file", out var file) && file.GetString() is { } blockFile
                    && files.TryGetValue(blockFile, out var blockBytes))
                {
                    blocks.Add(BlockOf(name, title, blockBytes));
                }
            }
        }

        var dependencies = new List<HomeImportDependencyDto>();
        if (manifest.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
        {
            foreach (var dependency in deps.EnumerateObject())
            {
                var have = dependency.Name == HomeRef.BuiltInKey
                    ? "1.0.0"
                    : await db.HomePacks.AsNoTracking().Where(p => p.Key == dependency.Name).Select(p => p.Version).FirstOrDefaultAsync(ct);
                dependencies.Add(new HomeImportDependencyDto(dependency.Name, dependency.Value.GetString() ?? "", have));
            }
        }

        string? Optional(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new HomePackImportPreviewDto(
            key, Text(manifest, "title"), version, Optional(manifest, "description"), Optional(author, "name"),
            Optional(manifest, "license"), Optional(manifest, "homepage"), items, blocks, dependencies, installed?.Version, downgrade,
            new HomePackValidationDto(validation.IsValid, validation.Errors, validation.Warnings, validation.Removed),
            sha256, size, files.Count);
    }

    /// <summary>
    /// Installs a pack from a zip: as a new installed pack, or as a new version of the installed pack with its key.
    /// An older version than the installed one needs <paramref name="downgrade"/>.
    /// </summary>
    public async Task<HomePackDto> ImportAsync(
        IReadOnlyDictionary<string, byte[]> files, HomePackSource source, bool downgrade, HomeActor actor, CancellationToken ct)
    {
        var preview = await PreviewImportAsync(files, source.Sha256, 0, ct);
        if (preview.Downgrade && !downgrade)
        {
            throw OtomoException.Conflict("downgrade_required",
                $"Version {preview.Version} is older than the installed {preview.Replaces}. Install it with \"Downgrade\" to go back.");
        }
        var pack = await InstallAsync(files, source, actor, ct);
        return (await GetAsync(pack.Id, ct)).Pack;
    }

    /// <summary>
    /// Reads an uploaded or downloaded pack zip. Files are the zip's; the hash is the zip's SHA-256, which must match
    /// <paramref name="expectedSha256"/> when one is given.
    /// </summary>
    public async Task<(Dictionary<string, byte[]> Files, string Sha256)> ReadZipAsync(byte[] zip, string? expectedSha256, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(zip);
        var sha = Convert.ToHexStringLower(SHA256.HashData(zip));
        if (!string.IsNullOrWhiteSpace(expectedSha256) && !string.Equals(sha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw OtomoException.Validation("checksum_mismatch", $"The pack's SHA-256 is {sha}, not the expected {expectedSha256.Trim()}.");
        }
        return (await HomePackZip.ReadAsync(zip, MaxPackBytes, ct), sha);
    }

    private static HomeImportBlockDto BlockOf(string name, string title, byte[] manifest)
    {
        static IReadOnlyList<string> Strings(JsonElement element, string property) =>
            element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
                ? [.. list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)]
                : [];
        try
        {
            var block = JsonElement.Parse(manifest);
            return new HomeImportBlockDto(name, title, Strings(block, "data"), Strings(block, "intents"),
                block.TryGetProperty("storage", out var storage) && storage.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return new HomeImportBlockDto(name, title, [], [], false);
        }
    }

    /// <summary>A small PNG, JPEG or WebP (by content) as a data URL.</summary>
    private static string? DataUrl(byte[] image)
    {
        if (image.Length > MaxPreviewDataBytes)
        {
            return null;
        }
        ReadOnlySpan<byte> bytes = image;
        var type = bytes.StartsWith((byte[])[0x89, 0x50, 0x4E, 0x47]) ? "image/png"
            : bytes.StartsWith((byte[])[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
            : bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
            : null;
        return type is null ? null : $"data:{type};base64,{Convert.ToBase64String(image)}";
    }

    // ---- Updates ----

    /// <summary>The installed pack's source, for "Check for updates" (only packs imported from a URL have one).</summary>
    public async Task<HomePack> InstalledFromUrlAsync(Guid id, CancellationToken ct)
    {
        var pack = await RowAsync(id, tracking: false, ct);
        if (pack.Kind != HomePackKind.Installed || pack.Source is not { Url: { Length: > 0 } })
        {
            throw OtomoException.Validation("no_source", "Only packs installed from a URL or a gallery can be checked for updates.");
        }
        return pack;
    }

    /// <summary>The installed packs' keys and versions, for the gallery's "Installed" and "Update".</summary>
    public async Task<IReadOnlyDictionary<string, string>> InstalledVersionsAsync(CancellationToken ct) =>
        await db.HomePacks.AsNoTracking().Where(p => p.Kind == HomePackKind.Installed)
            .ToDictionaryAsync(p => p.Key, p => p.Version, StringComparer.Ordinal, ct);

    /// <summary>Remembers the version found at a pack's source, so the pack reports <c>updateAvailable</c>.</summary>
    public HomePackUpdateDto RecordLatest(HomePack pack, string? latest)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var available = SemanticVersion.TryParse(latest) is { } found && SemanticVersion.TryParse(pack.Version) is { } current && found > current;
        LatestVersions[(db.CurrentWorkspaceId, pack.Id)] = latest;
        return new HomePackUpdateDto(pack.Version, latest, available);
    }

    /// <summary>Versions found by the last update check per pack, while the server runs.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Workspace, Guid Pack), string?> LatestVersions = new();

    private bool UpdateAvailable(HomePack? row) =>
        row is not null && LatestVersions.TryGetValue((db.CurrentWorkspaceId, row.Id), out var latest)
        && SemanticVersion.TryParse(latest) is { } found && SemanticVersion.TryParse(row.Version) is { } current && found > current;

    // ---- Workspace packages (spec 20 §6.5) ----

    /// <summary>The local pack and the installed packs with their files, for a workspace package.</summary>
    public async Task<IReadOnlyList<(HomePack Pack, Dictionary<string, byte[]> Files)>> PacksForPackageAsync(CancellationToken ct)
    {
        var result = new List<(HomePack, Dictionary<string, byte[]>)>();
        foreach (var pack in await db.HomePacks.AsNoTracking().OrderBy(p => p.Key).ToListAsync(ct))
        {
            var files = await ReadAllAsync((await CurrentVersionAsync(pack, ct)).Files, ct);
            if (pack.Kind == HomePackKind.Local && files.Keys.All(p => p == HomePackPaths.Manifest))
            {
                continue;
            }
            result.Add((pack, files));
        }
        return result;
    }

    /// <summary>
    /// Brings the local pack of a workspace package into this workspace: into an empty local pack, or with
    /// <paramref name="overwrite"/> replacing it; otherwise only files whose paths are free are added. Returns the
    /// number of files added or replaced and of files kept.
    /// </summary>
    public async Task<(int Written, int Kept)> MergeLocalAsync(IReadOnlyDictionary<string, byte[]> files, bool overwrite, bool dryRun, HomeActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        var pack = await EnsureLocalAsync(ct);
        var current = await CurrentVersionAsync(pack, ct);
        var local = await ReadAllAsync(current.Files, ct);
        local.Remove(HomePackPaths.Manifest);
        var incoming = files.Where(f => f.Key != HomePackPaths.Manifest).ToList();
        var next = overwrite ? new Dictionary<string, byte[]>(StringComparer.Ordinal) : new Dictionary<string, byte[]>(local, StringComparer.Ordinal);
        int written = 0, kept = 0;
        foreach (var (path, bytes) in incoming)
        {
            if (!overwrite && local.TryGetValue(path, out var existing))
            {
                if (!existing.AsSpan().SequenceEqual(bytes))
                {
                    kept++;
                }
                continue;
            }
            next[path] = bytes;
            written++;
        }
        if (!dryRun && written > 0)
        {
            next[HomePackPaths.Manifest] = HomePackValidator.LocalManifest(next);
            await CommitAsync(pack, next, current.Files, "Imported from a workspace package", actor, ct);
        }
        return (written, kept);
    }
}
