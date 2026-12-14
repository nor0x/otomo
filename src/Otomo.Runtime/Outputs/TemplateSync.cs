using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.Runtime.Skills;
using Otomo.Sandbox;

namespace Otomo.Runtime.Outputs;

/// <summary>Reads an output type's stored template (spec 14 §5.3); implemented by the server.</summary>
public interface IOutputTemplateContent
{
    /// <summary>The content hash of the type's template, or null when it has none.</summary>
    Task<string?> HashAsync(OutputType type, CancellationToken ct);

    /// <summary>The unpacked template files by relative path.</summary>
    Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(OutputType type, CancellationToken ct);
}

/// <summary>What one template sync changed.</summary>
public sealed record TemplateSyncResult(IReadOnlyList<string> Uploaded, IReadOnlyList<string> Removed);

/// <summary>
/// Keeps <c>~/.otomo/templates/</c> in a sandbox equal to the template of the agent's output type (spec 14 §5.3), the
/// same way <see cref="SkillSync"/> keeps skills: a manifest of slug → template hash in the sandbox, the folder replaced
/// as a whole when the hash changes, folders of other output types removed. The manifest is untrusted: slugs that are not
/// valid slugs are ignored, so it can never point a delete outside the templates folder.
/// </summary>
public static partial class TemplateSync
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex SlugPattern();

    /// <summary>Syncs the template of the output type in <paramref name="config"/>; does nothing when the host cannot read templates.</summary>
    public static async Task<TemplateSyncResult> SyncAsync(ISandboxSession session, IServiceProvider services, Core.Agents.AgentConfig? config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<IOutputTemplateContent>() is not { } content || services.GetService<IRuntimeStore>() is not { } store)
        {
            return new TemplateSyncResult([], []);
        }
        var type = config?.OutputTypeId is { } id ? await store.GetOutputTypeAsync(id, ct) : null;
        return await SyncAsync(session, content, type, ct);
    }

    public static async Task<TemplateSyncResult> SyncAsync(ISandboxSession session, IOutputTemplateContent content, OutputType? type, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        var hash = type?.TemplateFileId is null ? null : await content.HashAsync(type, ct);
        var slug = hash is null ? null : OutputTemplates.Slug(type!);
        var manifest = await ReadManifestAsync(session, ct);
        if (manifest is null && slug is null)
        {
            return new TemplateSyncResult([], []); // nothing synced before, nothing to sync now: no sandbox calls beyond the read
        }
        if (manifest is not null && (slug is null ? manifest.Count == 0 : manifest.Count == 1 && manifest.GetValueOrDefault(slug) == hash))
        {
            return new TemplateSyncResult([], []);
        }
        manifest ??= [];

        var removed = new List<string>();
        foreach (var name in manifest.Keys.Where(n => SlugPattern().IsMatch(n) && n != slug).Order(StringComparer.Ordinal))
        {
            await DeleteAsync(session, OutputTemplates.Folder(name), ct);
            removed.Add(name);
        }
        var uploaded = new List<string>();
        var next = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (slug is not null && hash is not null)
        {
            if (manifest.GetValueOrDefault(slug) != hash)
            {
                var files = await content.ReadFilesAsync(type!, ct);
                await DeleteAsync(session, OutputTemplates.Folder(slug), ct);
                await using var tar = await SkillSync.TarAsync(slug, files, ct);
                await session.UploadArchiveAsync(OutputTemplates.Root, tar, ct);
                uploaded.Add(slug);
            }
            next[slug] = hash;
        }
        await session.WriteFileAsync(OutputTemplates.Manifest, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(next)), null, ct);
        return new TemplateSyncResult(uploaded, removed);
    }

    private static async Task<Dictionary<string, string>?> ReadManifestAsync(ISandboxSession session, CancellationToken ct)
    {
        try
        {
            var file = await session.ReadFileAsync(OutputTemplates.Manifest, 0, 1024 * 1024, ct);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(file.Data) is { } parsed
                ? new Dictionary<string, string>(parsed.Where(p => p.Value is not null), StringComparer.Ordinal)
                : null;
        }
        catch (OtomoException ex) when (ex.ErrorCode is "file_not_found" or "is_directory")
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task DeleteAsync(ISandboxSession session, string path, CancellationToken ct)
    {
        try
        {
            await session.DeleteFileAsync(path, recursive: true, ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
        {
            // Already gone.
        }
    }
}
