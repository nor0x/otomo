using System.Globalization;
using System.Text;
using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Core.Outputs;
using Otomo.Durable;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.Runtime.Artifacts;

/// <summary>The arguments of <c>publish_artifact</c> (spec 14 §5.1), checked.</summary>
public sealed record PublishRequest(
    string Title,
    OutputKind Kind,
    IReadOnlyList<string> Paths,
    string? Content,
    string? EntryPath,
    Guid? ArtifactId,
    string? Description);

/// <summary>Where a version comes from: the agent, and the thread and run when there are any.</summary>
public sealed record PublishContext(Guid AgentId, Guid? ThreadId, Guid? RunId, Guid? OutputTypeId);

/// <summary>A version whose files are stored as blobs, ready to commit. Memoized, so a rerun commits the same version.</summary>
public sealed record PreparedVersion(
    Guid ArtifactId,
    Guid VersionId,
    bool IsNew,
    string Title,
    OutputKind Kind,
    IReadOnlyList<StoredArtifactFile> Files,
    string EntryPath,
    ArtifactVersionMetadata Metadata);

/// <summary>
/// Publishing artifacts (spec 14 §5.1), shared by the <c>publish_artifact</c> tool, otomo's MCP server, the
/// <c>otomo publish</c> bridge and auto-publish of message output. Files come from the sandbox only, as a tar through the
/// sandbox session; inline content is stored as one file. <see cref="Commit"/> adds the version to a commit, so the
/// version appears exactly when the commit (e.g. of the tool result) does.
/// </summary>
public static class ArtifactPublisher
{
    public const int MaxTitleLength = 200;
    public const int MaxDescriptionLength = 2000;
    public const int MaxPaths = 50;

    /// <summary>Inline content (markdown, JSON, a Vega-Lite spec, HTML): at most 5 MB.</summary>
    public const int MaxContentBytes = 5 * 1024 * 1024;

    public const string Schema = """
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "description": "A short title for the deliverable." },
            "kind": { "type": "string", "enum": ["markdown", "code", "chart", "html", "pdf", "docx", "xlsx", "pptx", "json", "custom", "openui"] },
            "paths": { "type": "array", "items": { "type": "string" }, "description": "Sandbox files or folders in your workspace (a code project: its folder). .git, node_modules, .venv and __pycache__ are left out." },
            "content": { "type": "string", "description": "Instead of paths: the content itself as text (markdown, JSON, a Vega-Lite spec, HTML, or an OpenUI program for kind openui)." },
            "entryPath": { "type": "string", "description": "The main file inside the artifact; default: index.html or the first file. An openui artifact's is always index.oui, with data files under data/." },
            "artifactId": { "type": "string", "description": "Set to publish a new version of an artifact you published before." },
            "description": { "type": "string", "description": "Optional notes about this version." }
          },
          "required": ["title", "kind"],
          "additionalProperties": false
        }
        """;

    /// <summary>Checks the arguments; throws <see cref="OtomoException"/> <c>invalid_arguments</c> with a message for the model.</summary>
    public static PublishRequest Parse(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The arguments must be an object.");
        }
        var title = Str(args, "title")?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > MaxTitleLength || title.Any(char.IsControl))
        {
            throw Invalid($"Give a title of 1 to {MaxTitleLength} characters.");
        }
        if (!OutputKinds.TryParse(Str(args, "kind"), out var kind))
        {
            throw Invalid("kind must be one of markdown, code, chart, html, pdf, docx, xlsx, pptx, json, custom, openui.");
        }
        var paths = new List<string>();
        if (args.TryGetProperty("paths", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
            {
                throw Invalid("paths must be an array of sandbox paths.");
            }
            paths.AddRange(list.EnumerateArray().Select(p => p.GetString()!));
        }
        var content = Str(args, "content");
        if ((paths.Count == 0) == (content is null))
        {
            throw Invalid("Give either paths (files or folders in your sandbox workspace) or content (the text itself).");
        }
        if (paths.Count > MaxPaths)
        {
            throw Invalid($"Publish at most {MaxPaths} paths; put the files in a folder and publish the folder.");
        }
        if (content is not null)
        {
            if (kind is OutputKind.Pdf or OutputKind.Docx or OutputKind.Xlsx or OutputKind.Pptx or OutputKind.Code)
            {
                throw Invalid($"A {OutputKinds.Name(kind)} artifact is files: write them in the sandbox and publish them with paths.");
            }
            if (Encoding.UTF8.GetByteCount(content) > MaxContentBytes)
            {
                throw Invalid($"content can be at most {MaxContentBytes / 1024 / 1024} MB; write it to a file and publish the file.");
            }
            if (kind is (OutputKind.Json or OutputKind.Chart) && !IsJson(content))
            {
                throw Invalid($"content of a {OutputKinds.Name(kind)} artifact must be valid JSON.");
            }
        }
        var entryPath = Str(args, "entryPath")?.Trim().TrimStart('/');
        if (entryPath is { Length: 0 })
        {
            entryPath = null;
        }
        Guid? artifactId = null;
        if (Str(args, "artifactId") is { Length: > 0 } rawId)
        {
            artifactId = Guid.TryParse(rawId, out var id) ? id : throw Invalid("artifactId must be the ID publish_artifact returned.");
        }
        if (kind == OutputKind.OpenUi)
        {
            // Spec 27 §5.4: the entry is always index.oui.
            entryPath = null;
        }
        var description = Str(args, "description")?.Trim();
        if (description is { Length: > MaxDescriptionLength })
        {
            throw Invalid($"description can be at most {MaxDescriptionLength} characters.");
        }
        return new PublishRequest(title, kind, paths, content, entryPath, artifactId, string.IsNullOrEmpty(description) ? null : description);
    }

    /// <summary>The artifact a new version goes to: it must exist, belong to the agent and have the same kind.</summary>
    public static async Task<ArtifactInfo?> FindTargetAsync(IArtifactStore store, PublishRequest request, Guid agentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ArtifactId is not { } id)
        {
            return null;
        }
        var existing = await store.GetAsync(id, ct);
        if (existing is null || existing.AgentId != agentId)
        {
            throw new OtomoException("artifact_not_found", "There is no artifact with that artifactId; publish without artifactId to create one.");
        }
        if (existing.Kind != request.Kind)
        {
            throw new OtomoException("kind_mismatch", $"That artifact is {OutputKinds.Name(existing.Kind)}; a new version must have the same kind.");
        }
        return existing;
    }

    /// <summary>Reads the files (through the sandbox session for paths) and stores them as blobs.</summary>
    public static async Task<PreparedVersion> PrepareAsync(
        PublishRequest request, ArtifactInfo? existing, Func<CancellationToken, Task<ISandboxSession>> sandbox, IBlobStore blobs, ArtifactOptions options,
        CancellationToken ct, bool autoPublished = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        var collector = new ArtifactFileCollector(blobs, options.MaxVersionBytes);
        if (request.Content is { } content)
        {
            var name = request.EntryPath ?? OutputKinds.DefaultFileName(request.Kind);
            await collector.AddContentAsync(name, Encoding.UTF8.GetBytes(content), ct);
        }
        else
        {
            var resolved = request.Paths.Select(ArtifactPaths.Resolve).Distinct(StringComparer.Ordinal).ToList();
            var session = await sandbox(ct);
            foreach (var path in resolved)
            {
                var stat = await ArtifactPaths.CheckNoLinksAsync(session, path, ct);
                var isDir = stat.Type == FileTypes.Dir;
                if (!isDir && ArtifactPaths.IsExcluded(ArtifactPaths.Display(path)))
                {
                    throw new OtomoException("invalid_path", $"{ArtifactPaths.Display(path)} is in a folder that is never published (.git, node_modules, .venv, __pycache__).");
                }
                // A single folder becomes the artifact's root; with several paths, each folder keeps its name.
                var prefix = isDir && resolved.Count > 1 ? path[(path.LastIndexOf('/') + 1)..] + "/" : "";
                await using var tar = await session.DownloadArchiveAsync(path, ct);
                await collector.AddArchiveAsync(tar, prefix, ct);
            }
            if (collector.Files.Count == 0)
            {
                throw new OtomoException("empty_artifact", "There are no files to publish at those paths.");
            }
        }
        var files = collector.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        OpenUiVersionInfo? openUi = null;
        if (request.Kind == OutputKind.OpenUi)
        {
            openUi = await OpenUiArtifacts.CheckAsync(files, blobs, ct);
        }
        var entry = request.EntryPath is { } wanted
            ? files.FirstOrDefault(f => f.Path == wanted)?.Path
                ?? throw new OtomoException("entry_not_found", $"entryPath '{wanted}' is not one of the published files: {Preview(files)}.")
            : DefaultEntry(request.Kind, files);
        return new PreparedVersion(
            existing?.Id ?? Guid.CreateVersion7(),
            Guid.CreateVersion7(),
            existing is null,
            request.Title,
            request.Kind,
            files,
            entry,
            new ArtifactVersionMetadata(request.Description, autoPublished, collector.Skipped) { OpenUi = openUi });
    }

    /// <summary>
    /// Adds the version to the commit: the projection (files, artifact, version), the <c>artifact.published</c> entry in the
    /// thread, the <c>artifact.published</c> event, and for office kinds the preview task (when <paramref name="preview"/> is
    /// registered). <paramref name="versionNumber"/> is the number the version will get (the projection assigns it again
    /// from the database).
    /// </summary>
    public static PublishArtifactResult Commit(
        CommitBuilder tx, PreparedVersion version, PublishContext context, int versionNumber, DateTimeOffset at, ArtifactPreviewTaskDefinition? preview = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(context);
        tx.Project(new ArtifactVersionPublished(
            version.ArtifactId, version.VersionId, context.AgentId, context.ThreadId, context.RunId, context.OutputTypeId, version.Kind, version.Title,
            version.Files, version.EntryPath, version.Metadata.ToJson(), at));
        if (context.ThreadId is { } threadId)
        {
            ThreadEvents.AppendEntry(tx, threadId, EntryTypes.ArtifactPublished,
                new ArtifactPublishedPayload(version.ArtifactId, version.VersionId, version.Title, version.Kind), context.RunId, at);
        }
        var data = new ArtifactEventData(version.ArtifactId, version.VersionId, versionNumber, version.Title, version.Kind, context.AgentId, context.ThreadId);
        tx.Emit(RuntimeTopics.Workspace, ArtifactEvents.Published, data);
        if (context.ThreadId is { } thread)
        {
            tx.Emit(RuntimeTopics.Thread(thread), ArtifactEvents.Published, data);
        }
        if (preview is not null && ArtifactPreviewTaskDefinition.StateFor(version, context, versionNumber) is { } previewState)
        {
            tx.StartTask(preview, previewState, new StartTaskOptions(Priority: 300));
        }
        return new PublishArtifactResult(version.ArtifactId, versionNumber, Url(version.ArtifactId, versionNumber));
    }

    public static string Url(Guid artifactId, int versionNumber) => $"/artifacts/{artifactId}?version={versionNumber}";

    /// <summary>The model-facing summary of a published version.</summary>
    public static string Describe(PreparedVersion version, PublishArtifactResult result)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(result);
        var bytes = version.Files.Sum(f => f.SizeBytes);
        var sb = new StringBuilder();
        sb.Append(version.IsNew ? "Published" : "Published a new version of").Append(" \"").Append(version.Title).Append("\" (")
            .Append(OutputKinds.Name(version.Kind)).Append("): version ").Append(result.VersionNumber).Append(", ")
            .Append(version.Files.Count).Append(version.Files.Count == 1 ? " file" : " files").Append(", ").Append(FormatSize(bytes))
            .Append(", main file ").Append(version.EntryPath).Append('.');
        if (version.Metadata.SkippedEntries > 0)
        {
            sb.Append(' ').Append(version.Metadata.SkippedEntries).Append(" links, special files or files in excluded folders were left out.");
        }
        return sb.ToString();
    }

    private static string DefaultEntry(OutputKind kind, List<StoredArtifactFile> files)
    {
        if (kind == OutputKind.OpenUi)
        {
            return OutputKinds.OpenUiEntry;
        }
        if (kind is (OutputKind.Html or OutputKind.Code) && files.FirstOrDefault(f => f.Path == "index.html") is { } index)
        {
            return index.Path;
        }
        if (kind == OutputKind.Code && files.FirstOrDefault(f => f.Path.Equals("README.md", StringComparison.OrdinalIgnoreCase)) is { } readme)
        {
            return readme.Path;
        }
        if (OutputKinds.MimeTypeOf(kind) is { } mime && files.FirstOrDefault(f => f.MimeType == mime) is { } typed)
        {
            return typed.Path;
        }
        return files[0].Path;
    }

    private static string Preview(List<StoredArtifactFile> files) =>
        string.Join(", ", files.Take(10).Select(f => f.Path)) + (files.Count > 10 ? ", ..." : "");

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:0.#} MB"),
    };

    private static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Str(JsonElement args, string name) =>
        args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static OtomoException Invalid(string message) => new("invalid_arguments", message);
}
