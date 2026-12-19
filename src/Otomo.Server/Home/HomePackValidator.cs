using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>
/// The result of checking a pack: errors block a save, warnings do not, and <c>removed</c> lists what the sanitizers take
/// out of templates and CSS (spec 26 §6.3).
/// </summary>
public sealed record HomePackValidation(IReadOnlyList<HomePackIssue> Errors, IReadOnlyList<HomePackIssue> Warnings, IReadOnlyList<HomePackIssue> Removed)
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
            throw Exception(Errors, Warnings, Removed);
        }
    }

    public static OtomoException Exception(IReadOnlyList<HomePackIssue> errors, IReadOnlyList<HomePackIssue> warnings, IReadOnlyList<HomePackIssue>? removed = null)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var error = new OtomoException("invalid_pack",
            $"The pack is not valid: {string.Join("; ", errors.Take(5).Select(e => $"{e.Path}: {e.Message}"))}");
        error.Details["errors"] = errors.GroupBy(e => e.Path.Length == 0 ? "/" : e.Path)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray(), StringComparer.Ordinal);
        error.Details["issues"] = errors;
        error.Details["warnings"] = warnings;
        error.Details["removed"] = removed ?? [];
        return error;
    }
}

/// <summary>The items of another pack, for references to it.</summary>
public sealed record HomePackItems(IReadOnlySet<string> Themes, IReadOnlySet<string> Designs, IReadOnlySet<string> Blocks)
{
    /// <summary>The items a manifest lists.</summary>
    public static HomePackItems Of(JsonElement manifest)
    {
        HashSet<string> Names(string property) => manifest.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(i => i.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")]
            : [];
        return new HomePackItems(Names("themes"), Names("designs"), Names("blocks"));
    }
}

/// <summary>Finds an installed pack by key (<c>author/name</c>), or null when it is not installed.</summary>
public delegate Task<HomePackItems?> HomePackResolver(string packKey, CancellationToken ct);

/// <summary>
/// Checks a pack's files (spec 26 §6.3): paths and sizes, the manifest and every item against their schemas, the files
/// items name, references (this pack, the built-in pack, installed packs), the grid (inside 12 columns, no overlaps,
/// unique IDs, block options against their schemas), templates (<see cref="HomeTemplate"/>), CSS (<see cref="HomeCss"/>),
/// token values and contrast (<see cref="HomeContrast"/>).
/// </summary>
public static partial class HomePackValidator
{
    /// <summary>The <c>homeApi</c> this server implements.</summary>
    public const int HomeApi = 1;

    /// <param name="files">The complete file set.</param>
    /// <param name="maxPackBytes">The pack size limit.</param>
    /// <param name="resolver">Finds installed packs; without one, references to other packs are warnings.</param>
    /// <param name="homeData">Home data that templates render against; the sample data when null.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<HomePackValidation> ValidateAsync(
        IReadOnlyDictionary<string, byte[]> files, long maxPackBytes, HomePackResolver? resolver, JsonElement? homeData, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        var errors = new List<HomePackIssue>();
        var warnings = new List<HomePackIssue>();
        var removed = new List<HomePackIssue>();
        CheckFiles(files, maxPackBytes, errors);

        if (!files.TryGetValue(HomePackPaths.Manifest, out var manifestBytes))
        {
            errors.Add(new HomePackIssue(HomePackPaths.Manifest, "missing_file", "A pack needs a pack.json manifest."));
            return new HomePackValidation(errors, warnings, removed);
        }
        if (Parse(HomePackPaths.Manifest, manifestBytes, errors) is not { } manifest)
        {
            return new HomePackValidation(errors, warnings, removed);
        }
        var before = errors.Count;
        HomeSchemas.Validate(HomeSchemas.Pack, manifest, HomePackPaths.Manifest, errors);
        if (errors.Count > before)
        {
            return new HomePackValidation(errors, warnings, removed);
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
        var context = new Context(key, files, themes, blocks, dependencies, errors, warnings, removed);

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
                CheckScriptBlock(name, file, block, context);
            }
        }
        foreach (var (name, file) in designs)
        {
            if (Parse(file, files[file], errors) is { } design && SchemaValid(HomeSchemas.Design, design, file, errors))
            {
                await CheckDesignAsync(file, design, context, homeData ?? HomeCatalog.SampleData, ct);
            }
        }
        // Surface CSS of themes and designs; a script block's CSS stays inside its frame.
        foreach (var (path, bytes) in files.Where(f => f.Key.EndsWith(".css", StringComparison.Ordinal) && !f.Key.StartsWith("blocks/", StringComparison.Ordinal)))
        {
            if (Utf8(bytes) is { } css)
            {
                removed.AddRange(HomeCss.Sanitize(css, path).Removed);
            }
        }
        await ResolveForeignAsync(context, resolver, ct);
        return new HomePackValidation(errors, warnings, removed);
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
        List<HomePackIssue> Warnings,
        List<HomePackIssue> Removed)
    {
        /// <summary>References to items of other packs, checked once all are known.</summary>
        public List<ForeignReference> Foreign { get; } = [];

        /// <summary>The parsed block.json of this pack's script blocks, by name.</summary>
        public Dictionary<string, JsonElement> ScriptBlocks { get; } = new(StringComparer.Ordinal);
    }

    private sealed record ForeignReference(HomePackIssue At, string PackKey, string Name, string What);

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
        theme.TryGetProperty("background", out var background);
        if (background.ValueKind == JsonValueKind.Object && background.TryGetProperty("image", out var image))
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
                    var name = pointer[(pointer.LastIndexOf('/') + 1)..];
                    if (HomeCatalog.Tokens.GetValueOrDefault(name) != "font" || !value.EndsWith(".woff2", StringComparison.Ordinal))
                    {
                        context.Errors.Add(new HomePackIssue($"{file}#{pointer}", "invalid_token", "Only font tokens take an asset, a woff2 file."));
                    }
                }
                else if (CheckTokenValue(context, $"{file}#{pointer}", value))
                {
                    CheckTokenKind(context, $"{file}#{pointer}", pointer[(pointer.LastIndexOf('/') + 1)..], value);
                }
            }
        }
        if (background.ValueKind == JsonValueKind.Object && background.TryGetProperty("overlay", out var overlay))
        {
            CheckTokenValue(context, $"{file}#/background/overlay", overlay.GetString()!);
        }
        HomeContrast.Check(file, theme, context.Errors, context.Warnings);
    }

    /// <summary>
    /// A token becomes a CSS variable on the surface and, for app-wide themes, on the whole app: it must be one value that
    /// the CSS sanitizer keeps as it is.
    /// </summary>
    private static bool CheckTokenValue(Context context, string at, string value)
    {
        if (value.AsSpan().IndexOfAny(";{}<>") >= 0)
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_token", "A token value cannot contain ';', '{', '}', '<' or '>'."));
            return false;
        }
        var sanitized = HomeCss.SanitizeDeclarations($"--token: {value}", at);
        if (sanitized.Removed.Count > 0)
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_token", $"The token value is not allowed: {sanitized.Removed[0].Message}"));
            return false;
        }
        return true;
    }

    /// <summary>
    /// Token names come from the catalog (an unknown one is a warning, it would set nothing); lengths are <c>px</c>,
    /// <c>rem</c> or <c>em</c>, and fonts are <c>asset:</c> paths of <c>woff2</c> files or a built-in name.
    /// </summary>
    private static void CheckTokenKind(Context context, string at, string name, string value)
    {
        if (!HomeCatalog.Tokens.TryGetValue(name, out var kind))
        {
            context.Warnings.Add(new HomePackIssue(at, "unknown_token", $"'{name}' is not a theme token; it has no effect."));
            return;
        }
        var trimmed = value.Trim();
        if (kind == "length" && !Length().IsMatch(trimmed))
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_token", $"{name} is a length in px, rem or em."));
        }
        else if (kind == "font" && !HomeCatalog.Fonts.Contains(trimmed))
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_token", $"{name} is an asset: path of a woff2 file or one of {string.Join(", ", HomeCatalog.Fonts)}."));
        }
    }

    private static void CheckScriptBlock(string name, string file, JsonElement block, Context context)
    {
        var entry = $"blocks/{name}/{block.GetProperty("entry").GetString()}";
        if (!context.Files.ContainsKey(entry))
        {
            context.Errors.Add(new HomePackIssue($"{file}#/entry", "missing_file", $"The block's entry {entry} is not in the pack."));
        }
        if (block.TryGetProperty("options", out var options))
        {
            try
            {
                OptionSchema(options);
            }
            catch (Exception ex) when (ex is JsonSchemaException or JsonException or InvalidOperationException or ArgumentException or RefResolutionException)
            {
                context.Errors.Add(new HomePackIssue($"{file}#/options", "invalid_schema", $"The options are not a usable JSON Schema: {ex.Message}"));
                return;
            }
        }
        context.ScriptBlocks[name] = block;
    }

    /// <summary>A script block's option schema, built in its own registry so that its <c>$id</c> cannot clash with others.</summary>
    private static JsonSchema OptionSchema(JsonElement options) =>
        JsonSchema.FromText(options.GetRawText(), new BuildOptions { SchemaRegistry = new SchemaRegistry() });

    /// <summary>Adds an issue per error of <paramref name="options"/> against <paramref name="schema"/>.</summary>
    private static void CheckOptions(Context context, string at, JsonSchema schema, JsonElement options, string what)
    {
        EvaluationResults result;
        try
        {
            result = schema.Evaluate(options, new EvaluationOptions { OutputFormat = OutputFormat.List });
        }
        catch (Exception ex) when (ex is JsonSchemaException or RefResolutionException or InvalidOperationException)
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_options", $"The options of {what} cannot be checked: {ex.Message}"));
            return;
        }
        if (result.IsValid)
        {
            return;
        }
        var messages = (result.Details ?? []).Prepend(result)
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => (Pointer: d.InstanceLocation.ToString().TrimStart('#'), e.Value)))
            .Distinct()
            .ToList();
        // A parent location repeats what its children say; keep the most specific.
        messages = [.. messages.Where(m => !messages.Any(o => o.Pointer.Length > m.Pointer.Length && o.Pointer.StartsWith(m.Pointer + "/", StringComparison.Ordinal)))];
        if (messages.Count == 0)
        {
            context.Errors.Add(new HomePackIssue(at, "invalid_options", $"The options do not match the option schema of {what}."));
        }
        foreach (var (pointer, message) in messages)
        {
            context.Errors.Add(new HomePackIssue($"{at}{(pointer is "" or "/" ? "" : pointer)}", "invalid_options", $"{message} ({what})"));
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

    private static async Task CheckDesignAsync(string file, JsonElement design, Context context, JsonElement homeData, CancellationToken ct)
    {
        if (design.TryGetProperty("theme", out var theme))
        {
            CheckReference(context, new HomePackIssue($"{file}#/theme", "", ""), theme.GetString()!, "theme", context.Themes, BuiltInHomePack.Themes);
        }
        var layout = design.GetProperty("layout");
        if (layout.GetProperty("kind").GetString() == "template")
        {
            var template = layout.GetProperty("template").GetString()!;
            RequireFile(context, $"{file}#/layout/template", template, ".liquid");
            if (layout.TryGetProperty("css", out var css))
            {
                RequireFile(context, $"{file}#/layout/css", css.GetString()!, ".css");
            }
            if (context.Files.TryGetValue(template, out var bytes) && Utf8(bytes) is { } source)
            {
                var options = design.TryGetProperty("options", out var o) ? o : (JsonElement?)null;
                var result = await HomeTemplate.CheckAsync(template, source, homeData, options, context.Files.Keys.ToHashSet(StringComparer.Ordinal), ct);
                context.Errors.AddRange(result.Errors);
                context.Warnings.AddRange(result.Warnings);
                context.Removed.AddRange(result.Removed);
                foreach (var use in result.ScriptBlocks)
                {
                    CheckReference(context, new HomePackIssue(template, "", "", use.Line, use.Column), use.Type["script:".Length..], "script block", context.Blocks, BuiltInHomePack.Blocks);
                }
            }
            return;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var placed = new List<(string Id, int X, int Y, int W, int H)>();
        var index = 0;
        foreach (var block in layout.GetProperty("blocks").EnumerateArray())
        {
            var at = $"{file}#/layout/blocks/{index++}";
            var id = block.GetProperty("id").GetString()!;
            if (!ids.Add(id))
            {
                context.Errors.Add(new HomePackIssue($"{at}/id", "duplicate_id", $"Another block already has the id '{id}'."));
            }
            var (x, y, w) = (block.GetProperty("x").GetInt32(), block.GetProperty("y").GetInt32(), block.GetProperty("w").GetInt32());
            // A block of height "auto" takes at least one row.
            var h = block.GetProperty("h").ValueKind == JsonValueKind.Number ? block.GetProperty("h").GetInt32() : 1;
            if (x + w > 12)
            {
                context.Errors.Add(new HomePackIssue($"{at}/w", "outside_grid", "x + w must be at most 12 (the grid has 12 columns)."));
            }
            foreach (var other in placed)
            {
                if (x < other.X + other.W && other.X < x + w && y < other.Y + other.H && other.Y < y + h)
                {
                    context.Errors.Add(new HomePackIssue(at, "overlap", $"The block '{id}' overlaps the block '{other.Id}'."));
                }
            }
            placed.Add((id, x, y, w, h));

            var type = block.GetProperty("type").GetString()!;
            var options = block.TryGetProperty("options", out var o) ? o : JsonElement.Parse("{}");
            if (type.StartsWith("script:", StringComparison.Ordinal))
            {
                var name = type["script:".Length..];
                CheckReference(context, new HomePackIssue($"{at}/type", "", ""), name, "script block", context.Blocks, BuiltInHomePack.Blocks);
                if (HomeRef.TryParse(name, context.PackKey, out var reference) && reference.PackKey == context.PackKey
                    && context.ScriptBlocks.TryGetValue(reference.Name, out var manifest))
                {
                    if (manifest.TryGetProperty("options", out var schema))
                    {
                        CheckOptions(context, $"{at}/options", OptionSchema(schema), options, $"the script block '{reference.Name}'");
                    }
                    if (manifest.TryGetProperty("minSize", out var min)
                        && (min.TryGetProperty("w", out var minW) && w < minW.GetInt32()
                            || min.TryGetProperty("h", out var minH) && block.GetProperty("h").ValueKind == JsonValueKind.Number && h < minH.GetInt32()))
                    {
                        context.Errors.Add(new HomePackIssue(at, "too_small", $"The script block '{reference.Name}' needs at least {min.GetRawText()}."));
                    }
                }
            }
            else if (!HomeCatalog.Blocks.TryGetValue(type, out var info))
            {
                context.Errors.Add(new HomePackIssue($"{at}/type", "unknown_block", $"There is no built-in block '{type}'. Known: {string.Join(", ", HomeCatalog.Blocks.Keys)}."));
            }
            else
            {
                CheckOptions(context, $"{at}/options", info.Schema, options, $"the block '{type}'");
            }
        }
    }

    /// <summary>
    /// A reference must name an item of this pack or of the built-in pack; one to another pack is checked against the
    /// installed packs once all references are known (<see cref="ResolveForeignAsync"/>).
    /// </summary>
    private static void CheckReference(
        Context context, HomePackIssue at, string value, string what, IReadOnlyDictionary<string, string> own, IReadOnlySet<string> builtIn)
    {
        if (!HomeRef.TryParse(value, context.PackKey, out var reference))
        {
            context.Errors.Add(at with { Code = "invalid_ref", Message = $"'{value}' is not a {what} name or <author>/<pack>#<name>." });
        }
        else if (reference.PackKey == context.PackKey)
        {
            if (!own.ContainsKey(reference.Name))
            {
                context.Errors.Add(at with { Code = "item_not_found", Message = $"This pack has no {what} '{reference.Name}'." });
            }
        }
        else if (reference.PackKey == HomeRef.BuiltInKey)
        {
            if (!builtIn.Contains(reference.Name))
            {
                context.Errors.Add(at with { Code = "item_not_found", Message = $"The built-in pack has no {what} '{reference.Name}'." });
            }
        }
        else
        {
            context.Foreign.Add(new ForeignReference(at, reference.PackKey, reference.Name, what));
        }
    }

    /// <summary>
    /// References to other packs: an installed pack must have the item (else an error); a pack that is not installed is
    /// a <c>dependency_missing</c> warning, and so is an installed one that a shared pack does not list in its dependencies.
    /// </summary>
    private static async Task ResolveForeignAsync(Context context, HomePackResolver? resolver, CancellationToken ct)
    {
        var found = new Dictionary<string, HomePackItems?>(StringComparer.Ordinal);
        foreach (var reference in context.Foreign)
        {
            if (!found.TryGetValue(reference.PackKey, out var items))
            {
                items = resolver is null ? null : await resolver(reference.PackKey, ct);
                found[reference.PackKey] = items;
            }
            if (items is null)
            {
                context.Warnings.Add(reference.At with
                {
                    Code = "dependency_missing",
                    Message = $"The pack {reference.PackKey} is not installed, so its {reference.What} '{reference.Name}' cannot be checked or shown.",
                });
                continue;
            }
            var names = reference.What == "theme" ? items.Themes : items.Blocks;
            if (!names.Contains(reference.Name))
            {
                context.Errors.Add(reference.At with { Code = "item_not_found", Message = $"The pack {reference.PackKey} has no {reference.What} '{reference.Name}'." });
            }
            else if (context.PackKey != HomeRef.LocalKey && !context.Dependencies.Contains(reference.PackKey))
            {
                context.Warnings.Add(reference.At with
                {
                    Code = "dependency_missing",
                    Message = $"{reference.PackKey} is not listed in the manifest's dependencies, so people who install this pack may not have it.",
                });
            }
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

    private static string? Utf8(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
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

    [GeneratedRegex(@"^(0|-?(\d+(\.\d+)?|\.\d+)(px|rem|em))$")]
    private static partial Regex Length();
}
