using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Inputs;
using Otomo.Persistence;
using Otomo.Runtime.Tools;
using Otomo.Server.Api;
using Otomo.Server.Orchestration;
using Otomo.Server.Preferences;

namespace Otomo.Server.Home;

/// <summary>
/// The home tools (spec 26 §6.10) among the workspace-control tools. Approval follows D71: reading, validating and
/// writing drafts in the local pack need none; a write that changes a file the user's active designs show,
/// <c>set_home_design</c> and <c>install_home_pack</c> ask, with a <c>homeDesign</c> preview (the design before and after,
/// or the import preview). Agents write only the local pack; they cannot delete packs, set the app-wide theme or start
/// kiosk mode. A user on <c>/mcp</c> works on their own home without approval.
/// </summary>
public static class HomeControl
{
    /// <summary>The kind of the approval preview of the home tools (D34).</summary>
    public const string PreviewKind = "homeDesign";

    private const string DraftReason = "Home drafts in the local pack need no approval (D71).";
    private const string ReadReason = "Reading home designs needs no approval (D71).";

    /// <summary>At most this much file text is returned by one <c>read_home_files</c> call.</summary>
    public const int MaxReadChars = 400_000;

    private static readonly string[] Intents = ["navigate", "compose", "openUrl", "copy", "notify"];

    private static JsonElement Schema(string json) => JsonElement.Parse(json);

    private const string FilesSchema = """
        "files": {
          "type": "object",
          "description": "Path → new content: text for text files, { \"base64\": \"…\" } for binary files, null to delete.",
          "additionalProperties": { "anyOf": [{ "type": "string" }, { "type": "null" }, { "type": "object", "properties": { "base64": { "type": "string" } }, "required": ["base64"] }] }
        }
        """;

    private const string ChangeNoteSchema = """ "changeNote": { "type": "string", "maxLength": 200, "description": "What changed, shown in the pack's history." } """;

    private const string WriteRule =
        " Writes go to your designs (the local pack, local/local) as a new version. No approval is needed unless a changed file belongs to a design the user has on their home page (or its theme, blocks or assets); then the user sees the design before and after and approves.";

    public static IReadOnlyList<WorkspaceTool> Tools { get; } =
    [
        new("get_home",
            "Returns the user's home page setup: the active designs (all devices and phones), the designs, themes and script blocks of every pack, a summary of the block catalog, data scopes and intents, and the limits. Load the skill `home-design` for the file formats before writing.",
            Schema("""{ "type": "object", "properties": {}, "additionalProperties": false }"""), ToolRisk.ReadOnly, false,
            GetHomeAsync, (_, _) => Task.FromResult("Read the setup of the home page."), Exempt: (_, _) => Task.FromResult<string?>(ReadReason)),
        new("read_home_files",
            "Reads files of a home pack (default: the local pack). Give `paths`, or `design` for a design with everything it uses from its pack. Always returns the pack's file list with sizes. To change a design of another pack, read its files and write them into the local pack under a new name.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "pack": { "type": "string", "description": "A pack key such as otomo/otomo or nor0x/synthwave; default local/local." },
                "paths": { "type": "array", "items": { "type": "string" }, "maxItems": 100 },
                "design": { "type": "string", "description": "A design name of the pack: returns its files and those of its theme, script blocks and assets." }
              },
              "additionalProperties": false
            }
            """), ToolRisk.ReadOnly, false,
            ReadFilesAsync, (c, _) => Task.FromResult($"Read home files of {c.String("pack") ?? HomeRef.LocalKey}."),
            Exempt: (_, _) => Task.FromResult<string?>(ReadReason)),
        new("validate_home_files",
            "Checks the local pack as if these changes were written, and saves nothing: { valid, errors, warnings, removed } with paths, lines and columns.",
            Schema($$"""{ "type": "object", "properties": { {{FilesSchema}} }, "required": ["files"], "additionalProperties": false }"""),
            ToolRisk.ReadOnly, false,
            ValidateAsync, (_, _) => Task.FromResult("Check changes to home files."), Exempt: (_, _) => Task.FromResult<string?>(ReadReason)),
        Writer("write_home_files",
            "Writes files of the local pack (designs/, themes/, blocks/, assets/, previews/); null deletes a file. The whole pack is validated: errors are returned with their paths and nothing is saved." + WriteRule,
            Schema($$"""{ "type": "object", "properties": { {{FilesSchema}}, {{ChangeNoteSchema}} }, "required": ["files", "changeNote"], "additionalProperties": false }"""),
            WriteChanges),
        Writer("edit_home_file",
            "Replaces text in one text file of the local pack: each `oldText` must occur exactly once." + WriteRule,
            Schema($$"""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "edits": {
                  "type": "array", "minItems": 1, "maxItems": 50,
                  "items": { "type": "object", "properties": { "oldText": { "type": "string", "minLength": 1 }, "newText": { "type": "string" } }, "required": ["oldText", "newText"], "additionalProperties": false }
                },
                {{ChangeNoteSchema}}
              },
              "required": ["path", "edits", "changeNote"],
              "additionalProperties": false
            }
            """),
            EditChangesAsync),
        Writer("upload_home_asset",
            "Copies a file (an attachment, a tool output or an artifact file, by its file ID) into the local pack under assets/: images (png, jpg, webp, gif, svg) and woff2 fonts, at most 5 MB. SVG can also be written as text with write_home_files." + WriteRule,
            Schema($$"""
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "Under assets/, e.g. assets/hero.webp." },
                "fileId": { "type": "string", "format": "uuid" },
                {{ChangeNoteSchema}}
              },
              "required": ["path", "fileId"],
              "additionalProperties": false
            }
            """),
            UploadChangesAsync),
        new("set_home_design",
            "Shows a design on the user's home page, on all devices or on phones only. The user approves every call; ask them to look at the preview link (/?preview=<ref>) first.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "design": { "type": "string", "description": "A design reference, e.g. local/local#my-wall or otomo/otomo#room." },
                "device": { "type": "string", "enum": ["all", "phone"], "description": "Default all." }
              },
              "required": ["design"],
              "additionalProperties": false
            }
            """), ToolRisk.Write, true,
            SetDesignAsync, SummarizeSetDesignAsync, PreviewSetDesignAsync),
        new("install_home_pack",
            "Installs a home pack from an https URL of a .otomo-pack.zip or a GitHub repository (https://github.com/<owner>/<repo>). The user approves every call after seeing what the pack holds and what its script blocks can see and do. `sha256` pins the zip.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "url": { "type": "string" },
                "sha256": { "type": "string", "pattern": "^[0-9a-fA-F]{64}$" }
              },
              "required": ["url"],
              "additionalProperties": false
            }
            """), ToolRisk.External, true,
            InstallAsync, (c, _) => Task.FromResult($"Install the home pack from {c.String("url")}."), PreviewInstallAsync),
    ];

    // ---- Who and what is active ----

    private static async Task<Guid> TargetAsync(WorkspaceCall call, CancellationToken ct) =>
        call.Caller.UserId ?? await call.Service<PreferenceService>().OwnerIdAsync(ct);

    private static HomeActor Actor(WorkspaceCall call) => new(call.Caller.UserId, call.Caller.AgentId);

    /// <summary>The user's home preference and the designs it shows on all devices and on phones.</summary>
    private static async Task<(StoredPreference Preference, HomeRef Home, HomeRef Phone)> ActiveAsync(WorkspaceCall call, CancellationToken ct)
    {
        var preference = await call.Service<PreferenceService>().GetAsync(await TargetAsync(call, ct), PreferenceSchemas.Home, ct);
        var home = RefOf(preference.Value, "designId") ?? HomeRef.DefaultDesign;
        return (preference, home, RefOf(preference.Value, "phoneDesignId") ?? home);
    }

    private static HomeRef? RefOf(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
        && HomeRef.TryParse(v.GetString(), null, out var reference) ? reference : null;

    private static string PreviewLink(HomeRef reference) => $"/?preview={Uri.EscapeDataString(reference.ToString())}";

    // ---- Reading ----

    private static async Task<object> GetHomeAsync(WorkspaceCall call, CancellationToken ct)
    {
        var (_, home, phone) = await ActiveAsync(call, ct);
        var service = call.Service<HomePackService>();
        var packs = new List<object>();
        foreach (var summary in (await service.ListAsync(PageRequest.From(200, null), ct)).Items)
        {
            var (pack, _) = await service.GetAsync(summary.Id, ct);
            object Items(string kind) => pack.Items.Where(i => i.Kind == kind).Select(i => new { @ref = i.Ref, title = i.Title }).ToList();
            packs.Add(new
            {
                key = pack.Key,
                kind = pack.Kind.ToString(),
                title = pack.Title,
                version = pack.Version,
                writable = pack.Kind == HomePackKind.Local,
                designs = Items("design"),
                themes = Items("theme"),
                blocks = Items("block"),
            });
        }
        return new
        {
            active = new { home = home.ToString(), phone = phone.ToString() },
            packs,
            catalog = new
            {
                blocks = HomeCatalog.Blocks.Values.OrderBy(b => b.Name, StringComparer.Ordinal)
                    .Select(b => new { type = b.Name, title = b.Title, description = FirstSentence(b.Description), data = b.Data }),
                scopes = HomeCatalog.Scopes,
                intents = Intents,
                tokens = HomeCatalog.Tokens.Keys.Order(StringComparer.Ordinal),
            },
            limits = new
            {
                maxFiles = HomePackPaths.MaxFiles,
                maxTextBytes = HomePackPaths.MaxTextBytes,
                maxAssetBytes = HomePackPaths.MaxAssetBytes,
            },
            note = "Load the skill `home-design` (load_skill) for the file formats, the block options and the workflow. " +
                "Only the local pack (local/local) can be written. Show the user a draft with its preview link /?preview=<ref>; " +
                "set_home_design only after they agree.",
        };
    }

    private static string FirstSentence(string text)
    {
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }

    private static async Task<object> ReadFilesAsync(WorkspaceCall call, CancellationToken ct)
    {
        var key = call.String("pack") is { Length: > 0 } k ? k.Trim() : HomeRef.LocalKey;
        var (_, kind, files) = await call.Service<HomePackService>().FilesByKeyAsync(key, ct);
        var wanted = new List<string>();
        if (call.Element("paths") is { ValueKind: JsonValueKind.Array } paths)
        {
            wanted.AddRange(paths.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!));
        }
        if (call.String("design") is { Length: > 0 } design)
        {
            wanted.AddRange(HomePackService.DesignsWithWhatTheyUse(files, [design.Trim()], key).Keys.Order(StringComparer.Ordinal));
        }
        var contents = new Dictionary<string, string?>(StringComparer.Ordinal);
        var missing = new List<string>();
        var budget = MaxReadChars;
        foreach (var path in wanted.Distinct(StringComparer.Ordinal))
        {
            if (!files.TryGetValue(path, out var bytes))
            {
                missing.Add(path);
                continue;
            }
            if (!HomePackPaths.IsText(path))
            {
                contents[path] = $"(binary, {bytes.Length} bytes)";
                continue;
            }
            var text = Encoding.UTF8.GetString(bytes);
            if (text.Length > budget)
            {
                contents[path] = null; // over this call's budget: read it in another call
                continue;
            }
            budget -= text.Length;
            contents[path] = text;
        }
        return new
        {
            pack = key,
            kind = kind.ToString(),
            writable = kind == HomePackKind.Local,
            files = files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new { path = f.Key, size = f.Value.Length }),
            contents,
            missing,
            note = contents.ContainsValue(null) ? $"Files shown as null were left out: one call returns at most {MaxReadChars} characters." : null,
        };
    }

    private static async Task<object> ValidateAsync(WorkspaceCall call, CancellationToken ct)
    {
        var service = call.Service<HomePackService>();
        var (localId, _, _) = await service.LocalFilesAsync(ct);
        return await service.ValidateAsync(localId, new WriteHomeFilesRequest(WriteChanges(call), null), ct);
    }

    // ---- Writing the local pack ----

    private delegate Task<Dictionary<string, JsonElement>> Changes(WorkspaceCall call, IReadOnlyDictionary<string, byte[]> local, CancellationToken ct);

    /// <summary>A tool that writes the local pack: D71's exemption, the before/after preview and detailed validation errors.</summary>
    private static WorkspaceTool Writer(string name, string description, JsonElement schema, Changes changes) => new(
        name, description, schema, ToolRisk.Write, true,
        async (call, ct) =>
        {
            var service = call.Service<HomePackService>();
            var (localId, local, stamp) = await service.LocalFilesAsync(ct);
            var files = await changes(call, local, ct);
            HomePackWriteResultDto result;
            try
            {
                (result, _) = await service.WriteAsync(localId, new WriteHomeFilesRequest(files, call.String("changeNote")), stamp, Actor(call), ct);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "invalid_pack")
            {
                throw Detailed(ex);
            }
            var designs = files.Keys.Where(p => p.StartsWith("designs/", StringComparison.Ordinal) && p.EndsWith(".json", StringComparison.Ordinal))
                .Select(p => new HomeRef(HomeRef.LocalKey, p["designs/".Length..^".json".Length]))
                .Where(r => files[$"designs/{r.Name}.json"].ValueKind != JsonValueKind.Null);
            return new
            {
                version = result.Version,
                warnings = result.Warnings,
                removed = result.Removed,
                previews = designs.ToDictionary(r => r.ToString(), PreviewLink),
            };
        },
        async (call, ct) =>
        {
            var note = call.String("changeNote");
            var service = call.Service<HomePackService>();
            var (_, local, _) = await service.LocalFilesAsync(ct);
            var paths = (await changes(call, local, ct)).Keys.ToList();
            var shown = await ShownAsync(call, local, ct);
            var what = shown.Reference is { } r && paths.Any(shown.Paths.Contains)
                ? $"Change the design {r} on your home page ({paths.Count} files)"
                : $"Change {paths.Count} files of your home designs";
            return string.IsNullOrWhiteSpace(note) ? what + "." : $"{what}: {note}";
        },
        (call, ct) => PreviewWriteAsync(call, changes, ct),
        async (call, ct) =>
        {
            var service = call.Service<HomePackService>();
            var (_, local, _) = await service.LocalFilesAsync(ct);
            Dictionary<string, JsonElement> files;
            try
            {
                files = await changes(call, local, ct);
            }
            catch (OtomoException)
            {
                return DraftReason; // the call fails without writing anything
            }
            var shown = await ShownAsync(call, local, ct);
            return files.Keys.Any(shown.Paths.Contains) ? null : DraftReason;
        });

    /// <summary>The paths of the local pack the user's active designs show, and the first active local design.</summary>
    private static async Task<(IReadOnlySet<string> Paths, HomeRef? Reference)> ShownAsync(
        WorkspaceCall call, IReadOnlyDictionary<string, byte[]> local, CancellationToken ct)
    {
        var (_, home, phone) = await ActiveAsync(call, ct);
        var active = new[] { home, phone }.Where(r => r.PackKey == HomeRef.LocalKey).Distinct().ToList();
        return (HomePackService.PathsShownBy(local, active.Select(r => r.Name)), active.FirstOrDefault());
    }

    private static Dictionary<string, JsonElement> WriteChanges(WorkspaceCall call) =>
        call.Element("files") is { ValueKind: JsonValueKind.Object } files
            ? files.EnumerateObject().ToDictionary(f => f.Name, f => f.Value.Clone(), StringComparer.Ordinal)
            : throw OtomoException.Validation("invalid_arguments", "'files' is required: an object of path → content.");

    private static Task<Dictionary<string, JsonElement>> WriteChanges(WorkspaceCall call, IReadOnlyDictionary<string, byte[]> local, CancellationToken ct) =>
        Task.FromResult(WriteChanges(call));

    private static Task<Dictionary<string, JsonElement>> EditChangesAsync(WorkspaceCall call, IReadOnlyDictionary<string, byte[]> local, CancellationToken ct)
    {
        var path = call.RequiredString("path");
        if (!local.TryGetValue(path, out var bytes))
        {
            throw OtomoException.NotFound("file_not_found", $"The local pack has no file {path}. Create it with write_home_files.");
        }
        if (!HomePackPaths.IsText(path))
        {
            throw OtomoException.Validation("not_text", $"{path} is not a text file.");
        }
        var text = Encoding.UTF8.GetString(bytes);
        var edits = call.Element("edits") is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToList() : [];
        if (edits.Count == 0)
        {
            throw OtomoException.Validation("invalid_arguments", "'edits' needs at least one { oldText, newText }.");
        }
        for (var i = 0; i < edits.Count; i++)
        {
            var oldText = edits[i].TryGetProperty("oldText", out var o) ? o.GetString() ?? "" : "";
            var newText = edits[i].TryGetProperty("newText", out var n) ? n.GetString() ?? "" : "";
            var at = oldText.Length == 0 ? -1 : text.IndexOf(oldText, StringComparison.Ordinal);
            if (at < 0)
            {
                throw OtomoException.Validation("edit_not_found", $"Edit {i + 1}: oldText does not occur in {path}.");
            }
            if (text.IndexOf(oldText, at + 1, StringComparison.Ordinal) >= 0)
            {
                throw OtomoException.Validation("edit_not_unique", $"Edit {i + 1}: oldText occurs more than once in {path}; include more of the text around it.");
            }
            text = string.Concat(text.AsSpan(0, at), newText, text.AsSpan(at + oldText.Length));
        }
        return Task.FromResult(new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [path] = JsonSerializer.SerializeToElement(text) });
    }

    private static readonly FileOrigin[] UploadOrigins = [FileOrigin.ChatUpload, FileOrigin.ToolOutput, FileOrigin.Artifact];

    private static async Task<Dictionary<string, JsonElement>> UploadChangesAsync(WorkspaceCall call, IReadOnlyDictionary<string, byte[]> local, CancellationToken ct)
    {
        var path = call.RequiredString("path");
        if (!path.StartsWith("assets/", StringComparison.Ordinal))
        {
            throw OtomoException.Validation("invalid_path", "Assets go under assets/.");
        }
        if (!Guid.TryParse(call.String("fileId"), out var fileId))
        {
            throw OtomoException.Validation("invalid_arguments", "'fileId' must be a file ID.");
        }
        var file = await call.Service<OtomoDbContext>().Files.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null || !UploadOrigins.Contains(file.Origin))
        {
            throw OtomoException.NotFound("file_not_found", $"There is no attachment, tool output or artifact file {fileId}.");
        }
        if (file.SizeBytes > HomePackPaths.MaxAssetBytes)
        {
            throw OtomoException.Validation("asset_too_large", $"An asset can be at most {HomePackPaths.MaxAssetBytes / (1024 * 1024)} MB.");
        }
        var (_, content) = await call.Service<IFileService>().OpenAsync(fileId, ct);
        await using (content)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [path] = JsonSerializer.SerializeToElement(new { base64 = Convert.ToBase64String(copy.ToArray()) }),
            };
        }
    }

    /// <summary>The validation errors with their paths, lines and columns, so the agent can fix them.</summary>
    private static OtomoException Detailed(OtomoException ex)
    {
        if (ex.Details.TryGetValue("issues", out var value) && value is IEnumerable<HomePackIssue> issues)
        {
            var lines = issues.Select(i => $"- {i.Path}{(i.Line is { } l ? $":{l}" : "")}{(i.Column is { } c ? $":{c}" : "")} {i.Code}: {i.Message}");
            return new OtomoException("invalid_pack", "The files are not valid; nothing was saved.\n" + string.Join('\n', lines), 422);
        }
        return ex;
    }

    /// <summary>
    /// The approval card of a write that changes an active design: the design before and after (resolved as the home
    /// surface shows them; after is null when the design is deleted or invalid) and the changed files.
    /// </summary>
    private static async Task<ApprovalPreview?> PreviewWriteAsync(WorkspaceCall call, Changes changes, CancellationToken ct)
    {
        var service = call.Service<HomePackService>();
        var (localId, local, _) = await service.LocalFilesAsync(ct);
        Dictionary<string, JsonElement> files;
        try
        {
            files = await changes(call, local, ct);
        }
        catch (OtomoException)
        {
            return null;
        }
        var shown = await ShownAsync(call, local, ct);
        var reference = shown.Reference ?? files.Keys.Where(p => p.StartsWith("designs/", StringComparison.Ordinal) && p.EndsWith(".json", StringComparison.Ordinal))
            .Select(p => new HomeRef(HomeRef.LocalKey, p["designs/".Length..^".json".Length])).FirstOrDefault();
        object? before = null, after = null;
        if (reference is not null)
        {
            before = await TryAsync(() => service.ResolveDesignAsync(reference.ToString(), null, ct));
            after = await TryAsync(() => service.PreviewDesignAsync(localId, reference.Name, new WriteHomeFilesRequest(files, null), ct));
        }
        var oldFiles = files.Keys.ToDictionary(p => p, p => local.TryGetValue(p, out var b) ? Shown(p, b) : null, StringComparer.Ordinal);
        var newFiles = files.ToDictionary(f => f.Key, f => f.Value.ValueKind switch
        {
            JsonValueKind.String => f.Value.GetString(),
            JsonValueKind.Null => null,
            _ => "(binary)",
        }, StringComparer.Ordinal);
        return new ApprovalPreview(PreviewKind,
            JsonSerializer.SerializeToElement(new { @ref = reference?.ToString(), design = before, files = oldFiles }, OtomoJson.Options),
            JsonSerializer.SerializeToElement(new { @ref = reference?.ToString(), design = after, files = newFiles }, OtomoJson.Options));
    }

    private static string Shown(string path, byte[] bytes) =>
        HomePackPaths.IsText(path) ? Encoding.UTF8.GetString(bytes) : $"(binary, {bytes.Length} bytes)";

    private static async Task<T?> TryAsync<T>(Func<Task<T>> read) where T : class
    {
        try
        {
            return await read();
        }
        catch (OtomoException)
        {
            return null;
        }
    }

    // ---- Choosing the design ----

    private static (HomeRef Reference, string Device) DesignArgs(WorkspaceCall call)
    {
        if (!HomeRef.TryParse(call.RequiredString("design"), HomeRef.LocalKey, out var reference))
        {
            throw OtomoException.Validation("invalid_ref", "'design' is a design reference such as local/local#my-wall.");
        }
        var device = call.String("device") ?? "all";
        return device is "all" or "phone"
            ? (reference, device)
            : throw OtomoException.Validation("invalid_arguments", "'device' is all or phone.");
    }

    private static async Task<object> SetDesignAsync(WorkspaceCall call, CancellationToken ct)
    {
        var (reference, device) = DesignArgs(call);
        await call.Service<HomePackService>().ResolveDesignAsync(reference.ToString(), null, ct); // it must exist
        var preferences = call.Service<PreferenceService>();
        var userId = await TargetAsync(call, ct);
        var current = await preferences.GetAsync(userId, PreferenceSchemas.Home, ct);
        var value = JsonNode.Parse(current.Value.GetRawText()) as JsonObject ?? [];
        value[device == "phone" ? "phoneDesignId" : "designId"] = reference.ToString();
        // The stamp read above: a change by the user in between is a conflict, never overwritten.
        var saved = await preferences.SaveAsync(userId, PreferenceSchemas.Home, JsonSerializer.SerializeToElement(value), current.Stamp, ct);
        return new { home = saved.Value };
    }

    private static Task<string> SummarizeSetDesignAsync(WorkspaceCall call, CancellationToken ct)
    {
        var design = call.String("design");
        return Task.FromResult(call.String("device") == "phone" ? $"Show the design {design} on your home page on phones." : $"Show the design {design} on your home page.");
    }

    private static async Task<ApprovalPreview?> PreviewSetDesignAsync(WorkspaceCall call, CancellationToken ct)
    {
        (HomeRef Reference, string Device) args;
        try
        {
            args = DesignArgs(call);
        }
        catch (OtomoException)
        {
            return null;
        }
        var (_, home, phone) = await ActiveAsync(call, ct);
        var current = args.Device == "phone" ? phone : home;
        var service = call.Service<HomePackService>();
        var before = await TryAsync(() => service.ResolveDesignAsync(current.ToString(), null, ct));
        var after = await TryAsync(() => service.ResolveDesignAsync(args.Reference.ToString(), null, ct));
        return new ApprovalPreview(PreviewKind,
            JsonSerializer.SerializeToElement(new { @ref = current.ToString(), design = before }, OtomoJson.Options),
            JsonSerializer.SerializeToElement(new { @ref = args.Reference.ToString(), design = after }, OtomoJson.Options));
    }

    // ---- Installing ----

    private static async Task<object> InstallAsync(WorkspaceCall call, CancellationToken ct)
    {
        var url = call.RequiredString("url");
        // The zip the user saw on the approval card, unless the call pins one itself.
        var sha = call.String("sha256") ?? await ApprovedShaAsync(call, ct);
        var service = call.Service<HomePackService>();
        var download = await call.Service<HomePackDownloader>().DownloadAsync(url, ct);
        var (files, actual) = await service.ReadZipAsync(download.Zip, sha, ct);
        var pack = await service.ImportAsync(files, new HomePackSource("url", download.Url, null, actual), downgrade: false, Actor(call), ct);
        return new
        {
            key = pack.Key,
            version = pack.Version,
            designs = pack.Items.Where(i => i.Kind == "design").Select(i => i.Ref),
            themes = pack.Items.Where(i => i.Kind == "theme").Select(i => i.Ref),
            note = "Ask the user before showing one of its designs with set_home_design; its preview link is /?preview=<ref>.",
        };
    }

    /// <summary>The SHA-256 of the import preview on this call's approval card, if it has one.</summary>
    private static async Task<string?> ApprovedShaAsync(WorkspaceCall call, CancellationToken ct)
    {
        if (call.Caller.ApprovedPreview is { } approved)
        {
            return ImportSha(approved.After);
        }
        if (call.Caller.ToolCallId is not { } toolCallId)
        {
            return null;
        }
        var payloads = await call.Service<OtomoDbContext>().InputRequests.AsNoTracking()
            .Where(r => r.ToolCallId == toolCallId && r.Kind == InputRequestKind.Approval)
            .Select(r => r.Payload)
            .ToListAsync(ct);
        foreach (var payload in payloads)
        {
            if (payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("preview", out var preview) && preview.ValueKind == JsonValueKind.Object
                && preview.TryGetProperty("after", out var after) && ImportSha(after) is { } sha)
            {
                return sha;
            }
        }
        return null;
    }

    /// <summary>The <c>import.sha256</c> of an import preview's <c>after</c>, if it has one.</summary>
    private static string? ImportSha(JsonElement after) =>
        after.ValueKind == JsonValueKind.Object
        && after.TryGetProperty("import", out var import) && import.ValueKind == JsonValueKind.Object
        && import.TryGetProperty("sha256", out var sha) && sha.ValueKind == JsonValueKind.String
            ? sha.GetString()
            : null;

    private static async Task<ApprovalPreview?> PreviewInstallAsync(WorkspaceCall call, CancellationToken ct)
    {
        try
        {
            var service = call.Service<HomePackService>();
            var download = await call.Service<HomePackDownloader>().DownloadAsync(call.RequiredString("url"), ct);
            var (files, sha) = await service.ReadZipAsync(download.Zip, call.String("sha256"), ct);
            var preview = await service.PreviewImportAsync(files, sha, download.Zip.Length, ct);
            return new ApprovalPreview(PreviewKind,
                JsonSerializer.SerializeToElement(new { installed = preview.Replaces }, OtomoJson.Options),
                JsonSerializer.SerializeToElement(new { import = preview }, OtomoJson.Options));
        }
        catch (OtomoException ex)
        {
            // The card says why; approving runs the same download and fails with the same error.
            return new ApprovalPreview(PreviewKind,
                JsonSerializer.SerializeToElement(new { }, OtomoJson.Options),
                JsonSerializer.SerializeToElement(new { error = ex.Message }, OtomoJson.Options));
        }
    }
}
