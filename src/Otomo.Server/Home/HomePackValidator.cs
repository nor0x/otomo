using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>The result of checking a pack: errors block a save, warnings do not.</summary>
public sealed record HomePackValidation(IReadOnlyList<HomePackIssue> Errors, IReadOnlyList<HomePackIssue> Warnings)
{
    public bool IsValid => Errors.Count == 0;

    /// <summary>
    /// Throws <c>422 invalid_pack</c> when there are errors: <c>errors</c> holds the messages by path like every
    /// validation problem, <c>issues</c> the errors with code, line and column, and <c>warnings</c> the warnings.
    /// </summary>
    public void ThrowIfInvalid()
    {
        if (!IsValid)
        {
            throw Exception(Errors, Warnings);
        }
    }

    public static OtomoException Exception(IReadOnlyList<HomePackIssue> errors, IReadOnlyList<HomePackIssue> warnings)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var error = new OtomoException("invalid_pack",
            $"The pack is not valid: {string.Join("; ", errors.Take(5).Select(e => $"{e.Path}: {e.Message}"))}");
        error.Details["errors"] = errors.GroupBy(e => e.Path.Length == 0 ? "/" : e.Path)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray(), StringComparer.Ordinal);
        error.Details["issues"] = errors;
        error.Details["warnings"] = warnings;
        return error;
    }
}

/// <summary>
/// Checks a pack's files (spec 26 §6.3): paths and sizes, the manifest and every item against their schemas, the files
/// items name, references inside the pack and to the built-in pack, grid placement and unique IDs. Spec 26 HD-03 adds
/// templates, CSS, contrast and references to other installed packs.
/// </summary>
public static class HomePackValidator
{
    /// <summary>The <c>homeApi</c> this server implements.</summary>
    public const int HomeApi = 1;

    public static HomePackValidation Validate(IReadOnlyDictionary<string, byte[]> files, long maxPackBytes)
    {
        ArgumentNullException.ThrowIfNull(files);
        var errors = new List<HomePackIssue>();
        var warnings = new List<HomePackIssue>();
        CheckFiles(files, maxPackBytes, errors);

        if (!files.TryGetValue(HomePackPaths.Manifest, out var manifestBytes))
        {
            errors.Add(new HomePackIssue(HomePackPaths.Manifest, "missing_file", "A pack needs a pack.json manifest."));
            return new HomePackValidation(errors, warnings);
        }
        if (Parse(HomePackPaths.Manifest, manifestBytes, errors) is not { } manifest)
        {
            return new HomePackValidation(errors, warnings);
        }
        var before = errors.Count;
        HomeSchemas.Validate(HomeSchemas.Pack, manifest, HomePackPaths.Manifest, errors);
        if (errors.Count > before)
        {
            return new HomePackValidation(errors, warnings);
        }
        if (manifest.GetProperty("homeApi").GetInt32() > HomeApi)
        {
            errors.Add(new HomePackIssue($"{HomePackPaths.Manifest}#/homeApi", "newer_home_api",
                $"The pack needs homeApi {manifest.GetProperty("homeApi").GetInt32()}; this otomo supports {HomeApi}. Update otomo to use it."));
        }

        var key = $"{manifest.GetProperty("author").GetProperty("id").GetString()}/{manifest.GetProperty("name").GetString()}";
        var dependencies = manifest.TryGetProperty("dependencies", out var deps)
            ? deps.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
            : [];
        var themes = Items(manifest, "themes", "themes", files, errors);
        var designs = Items(manifest, "designs", "designs", files, errors);
        var blocks = Items(manifest, "blocks", "blocks", files, errors);
        var context = new Context(key, files, themes, blocks, dependencies, errors, warnings);

        foreach (var (name, file) in themes)
        {
            if (Parse(file, files[file], errors) is { } theme && SchemaValid(HomeSchemas.Theme, theme, file, errors))
            {
                CheckTheme(file, theme, context);
            }
        }
        foreach (var (name, file) in blocks)
        {
            if (Parse(file, files[file], errors) is { } block && SchemaValid(HomeSchemas.Block, block, file, errors))
            {
                var entry = $"blocks/{name}/{block.GetProperty("entry").GetString()}";
                if (!files.ContainsKey(entry))
                {
                    errors.Add(new HomePackIssue($"{file}#/entry", "missing_file", $"The block's entry {entry} is not in the pack."));
                }
            }
        }
        foreach (var (name, file) in designs)
        {
            if (Parse(file, files[file], errors) is { } design && SchemaValid(HomeSchemas.Design, design, file, errors))
            {
                CheckDesign(file, design, context);
            }
        }
        return new HomePackValidation(errors, warnings);
    }

    /// <summary>
    /// The manifest of the local pack: its item lists follow the files (<c>themes/*.json</c>, <c>designs/*.json</c>,
    /// <c>blocks/*/block.json</c>), with titles from the items and previews found by design name.
    /// </summary>
    public static byte[] LocalManifest(IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        JsonArray List(string folder) => new([.. files.Keys
            .Select(p => (Path: p, Name: HomePackPaths.ItemName(p, folder)))
            .Where(p => p.Name is not null)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p =>
            {
                var item = new JsonObject { ["name"] = p.Name, ["title"] = TitleOf(files[p.Path]) ?? p.Name, ["file"] = p.Path };
                if (folder == "designs" && files.Keys.FirstOrDefault(f => f.StartsWith($"previews/{p.Name}.", StringComparison.Ordinal)) is { } preview)
                {
                    item["preview"] = preview;
                }
                return (JsonNode)item;
            })]);
        var manifest = new JsonObject
        {
            ["schema"] = "otomo.pack/v1",
            ["name"] = "local",
            ["title"] = "My designs",
            ["version"] = "0.0.0",
            ["description"] = "Designs, themes and blocks made in this workspace.",
            ["author"] = new JsonObject { ["id"] = "local" },
            ["homeApi"] = HomeApi,
            ["themes"] = List("themes"),
            ["designs"] = List("designs"),
            ["blocks"] = List("blocks"),
        };
        return JsonSerializer.SerializeToUtf8Bytes(manifest, Indented);
    }

    internal static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private sealed record Context(
        string PackKey,
        IReadOnlyDictionary<string, byte[]> Files,
        IReadOnlyDictionary<string, string> Themes,
        IReadOnlyDictionary<string, string> Blocks,
        IReadOnlySet<string> Dependencies,
        List<HomePackIssue> Errors,
        List<HomePackIssue> Warnings);

    private static void CheckFiles(IReadOnlyDictionary<string, byte[]> files, long maxPackBytes, List<HomePackIssue> errors)
    {
        if (files.Count > HomePackPaths.MaxFiles)
        {
            errors.Add(new HomePackIssue("", "too_many_files", $"A pack has at most {HomePackPaths.MaxFiles} files."));
        }
        var total = files.Values.Sum(b => (long)b.Length);
        if (total > maxPackBytes)
        {
            errors.Add(new HomePackIssue("", "pack_too_large", $"The pack has {total} bytes; at most {maxPackBytes} are allowed."));
        }
        var strict = new UTF8Encoding(false, true);
        foreach (var (path, bytes) in files)
        {
            if (HomePackPaths.Problem(path) is { } problem)
            {
                errors.Add(new HomePackIssue(path, "invalid_path", problem));
                continue;
            }
            if (bytes.Length > HomePackPaths.MaxBytes(path))
            {
                errors.Add(new HomePackIssue(path, "file_too_large", $"This file has {bytes.Length} bytes; at most {HomePackPaths.MaxBytes(path)} are allowed."));
            }
            if (HomePackPaths.IsText(path))
            {
                try
                {
                    strict.GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    errors.Add(new HomePackIssue(path, "not_utf8", "Text files must be UTF-8."));
                }
            }
        }
    }

    /// <summary>The manifest's items of one kind by name, with their files; checks names, folders and that files exist.</summary>
    private static Dictionary<string, string> Items(JsonElement manifest, string property, string folder, IReadOnlyDictionary<string, byte[]> files, List<HomePackIssue> errors)
    {
        var items = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!manifest.TryGetProperty(property, out var list))
        {
            return items;
        }
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            var at = $"{HomePackPaths.Manifest}#/{property}/{index++}";
            var name = item.GetProperty("name").GetString()!;
            var file = item.GetProperty("file").GetString()!;
            if (!items.TryAdd(name, file))
            {
                errors.Add(new HomePackIssue($"{at}/name", "duplicate_name", $"Another item in {property} is named '{name}'."));
                continue;
            }
            if (HomePackPaths.ItemName(file, folder) != name)
            {
                var expected = folder == "blocks" ? $"blocks/{name}/block.json" : $"{folder}/{name}.json";
                errors.Add(new HomePackIssue($"{at}/file", "invalid_path", $"The file of '{name}' must be {expected}."));
                items.Remove(name);
            }
            else if (!files.ContainsKey(file))
            {
                errors.Add(new HomePackIssue($"{at}/file", "missing_file", $"{file} is not in the pack."));
                items.Remove(name);
            }
            if (item.TryGetProperty("preview", out var preview) && !files.ContainsKey(preview.GetString()!))
            {
                errors.Add(new HomePackIssue($"{at}/preview", "missing_file", $"{preview.GetString()} is not in the pack."));
            }
        }
        return items;
    }

    private static void CheckTheme(string file, JsonElement theme, Context context)
    {
        if (theme.TryGetProperty("css", out var css))
        {
            RequireFile(context, $"{file}#/css", css.GetString()!, ".css");
        }
        if (theme.TryGetProperty("background", out var background) && background.TryGetProperty("image", out var image))
        {
            RequireAsset(context, $"{file}#/background/image", image.GetString()!);
        }
        if (theme.TryGetProperty("tokens", out var tokens))
        {
            foreach (var (pointer, value) in TokenValues(tokens, "/tokens"))
            {
                if (value.StartsWith("asset:", StringComparison.Ordinal))
                {
                    RequireAsset(context, $"{file}#{pointer}", value);
                }
            }
        }
    }

    private static IEnumerable<(string Pointer, string Value)> TokenValues(JsonElement tokens, string at)
    {
        foreach (var token in tokens.EnumerateObject())
        {
            if (token.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var nested in TokenValues(token.Value, $"{at}/{token.Name}"))
                {
                    yield return nested;
                }
            }
            else if (token.Value.ValueKind == JsonValueKind.String)
            {
                yield return ($"{at}/{token.Name}", token.Value.GetString()!);
            }
        }
    }

    private static void CheckDesign(string file, JsonElement design, Context context)
    {
        if (design.TryGetProperty("theme", out var theme))
        {
            CheckReference(context, $"{file}#/theme", theme.GetString()!, "theme", context.Themes, BuiltInHomePack.Themes);
        }
        var layout = design.GetProperty("layout");
        if (layout.GetProperty("kind").GetString() == "template")
        {
            RequireFile(context, $"{file}#/layout/template", layout.GetProperty("template").GetString()!, ".liquid");
            if (layout.TryGetProperty("css", out var css))
            {
                RequireFile(context, $"{file}#/layout/css", css.GetString()!, ".css");
            }
            return;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var block in layout.GetProperty("blocks").EnumerateArray())
        {
            var at = $"{file}#/layout/blocks/{index++}";
            var id = block.GetProperty("id").GetString()!;
            if (!ids.Add(id))
            {
                context.Errors.Add(new HomePackIssue($"{at}/id", "duplicate_id", $"Another block already has the id '{id}'."));
            }
            if (block.GetProperty("x").GetInt32() + block.GetProperty("w").GetInt32() > 12)
            {
                context.Errors.Add(new HomePackIssue($"{at}/w", "outside_grid", "x + w must be at most 12 (the grid has 12 columns)."));
            }
            var type = block.GetProperty("type").GetString()!;
            if (type.StartsWith("script:", StringComparison.Ordinal))
            {
                CheckReference(context, $"{at}/type", type["script:".Length..], "script block", context.Blocks, BuiltInHomePack.Blocks);
            }
        }
    }

    /// <summary>
    /// A reference must name an item of this pack or of the built-in pack; one to another pack must be among the
    /// manifest's dependencies (spec 26 HD-03 checks that it is installed).
    /// </summary>
    private static void CheckReference(
        Context context, string at, string value, string what, IReadOnlyDictionary<string, string> own, IReadOnlySet<string> builtIn)
    {
        if (!HomeRef.TryParse(value, context.PackKey, out var reference))
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_ref", $"'{value}' is not a {what} name or <author>/<pack>#<name>."));
        }
        else if (reference.PackKey == context.PackKey)
        {
            if (!own.ContainsKey(reference.Name))
            {
                context.Errors.Add(new HomePackIssue(at, "item_not_found", $"This pack has no {what} '{reference.Name}'."));
            }
        }
        else if (reference.PackKey == HomeRef.BuiltInKey)
        {
            if (!builtIn.Contains(reference.Name))
            {
                context.Errors.Add(new HomePackIssue(at, "item_not_found", $"The built-in pack has no {what} '{reference.Name}'."));
            }
        }
        else if (!context.Dependencies.Contains(reference.PackKey))
        {
            context.Warnings.Add(new HomePackIssue(at, "dependency_missing", $"{reference.PackKey} is not listed in the manifest's dependencies."));
        }
    }

    private static void RequireFile(Context context, string at, string path, string extension)
    {
        if (!path.EndsWith(extension, StringComparison.Ordinal) || !context.Files.ContainsKey(path))
        {
            context.Errors.Add(new HomePackIssue(at, "missing_file", $"{path} is not a {extension} file in the pack."));
        }
    }

    private static void RequireAsset(Context context, string at, string value)
    {
        var path = value.StartsWith("asset:", StringComparison.Ordinal) ? value["asset:".Length..] : value;
        if (!path.StartsWith("assets/", StringComparison.Ordinal) || !context.Files.ContainsKey(path))
        {
            context.Errors.Add(new HomePackIssue(at, "missing_file", $"'{value}' must name a file under assets/ in the pack."));
        }
    }

    private static bool SchemaValid(string kind, JsonElement value, string file, List<HomePackIssue> errors)
    {
        var before = errors.Count;
        HomeSchemas.Validate(kind, value, file, errors);
        return errors.Count == before;
    }

    private static JsonElement? Parse(string file, byte[] bytes, List<HomePackIssue> errors)
    {
        try
        {
            return JsonElement.Parse(bytes);
        }
        catch (JsonException ex)
        {
            errors.Add(new HomePackIssue(file, "invalid_json", ex.Message, (int?)ex.LineNumber + 1, (int?)ex.BytePositionInLine + 1));
            return null;
        }
    }

    private static string? TitleOf(byte[] bytes)
    {
        try
        {
            var json = JsonElement.Parse(bytes);
            return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
                && title.GetString() is { Length: > 0 and <= 100 } text ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
