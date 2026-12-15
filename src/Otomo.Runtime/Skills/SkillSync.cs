using System.Formats.Tar;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox;

namespace Otomo.Runtime.Skills;

/// <summary>What one sync changed.</summary>
public sealed record SkillSyncResult(IReadOnlyList<string> Uploaded, IReadOnlyList<string> Removed);

/// <summary>
/// Keeps <c>~/.otomo/skills/</c> in a sandbox equal to the agent's enabled skills (spec 12 §6): compares each skill's
/// <see cref="Skill.ContentHash"/> with the manifest in the sandbox, uploads changed skills as tar archives, and removes
/// skills no longer attached. Only skill files go in. The manifest lives in the sandbox and is untrusted: names that are
/// not valid skill names are ignored, so it can never point a delete outside the skills folder; a broken manifest only
/// makes the next sync upload everything again.
/// </summary>
public static partial class SkillSync
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex NamePattern();

    /// <summary>Syncs the enabled skills among <paramref name="skillIds"/>; does nothing when the host cannot read skills.</summary>
    public static Task<SkillSyncResult> SyncAsync(ISandboxSession session, IServiceProvider services, IReadOnlyCollection<Guid> skillIds, CancellationToken ct) =>
        SyncAsync(session, services, skillIds, SkillPaths.Root, SkillPaths.Manifest, ct);

    /// <summary>
    /// Syncs into another folder, such as an external CLI's skills folder (spec 08 §5) with its own manifest there. Folders
    /// otomo did not put there (not in the manifest) are left alone.
    /// </summary>
    public static async Task<SkillSyncResult> SyncAsync(
        ISandboxSession session, IServiceProvider services, IReadOnlyCollection<Guid> skillIds, string root, string manifestPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<ISkillContent>() is not { } content || services.GetService<IRuntimeStore>() is not { } store)
        {
            return new SkillSyncResult([], []);
        }
        var skills = skillIds.Count == 0 ? [] : await store.GetSkillsAsync(skillIds, ct);
        return await SyncAsync(session, content, skills, root, manifestPath, ct);
    }

    public static Task<SkillSyncResult> SyncAsync(ISandboxSession session, ISkillContent content, IReadOnlyList<Skill> skills, CancellationToken ct) =>
        SyncAsync(session, content, skills, SkillPaths.Root, SkillPaths.Manifest, ct);

    public static async Task<SkillSyncResult> SyncAsync(
        ISandboxSession session, ISkillContent content, IReadOnlyList<Skill> skills, string root, string manifestPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(skills);
        var manifest = await ReadManifestAsync(session, manifestPath, ct);
        var wanted = skills.Where(s => NamePattern().IsMatch(s.Name)).GroupBy(s => s.Name, StringComparer.Ordinal).Select(g => g.First()).ToList();
        if (manifest is not null
            && manifest.Count == wanted.Count
            && wanted.All(s => manifest.TryGetValue(s.Name, out var hash) && hash == s.ContentHash))
        {
            return new SkillSyncResult([], []);
        }
        manifest ??= [];

        var removed = new List<string>();
        foreach (var name in manifest.Keys.Where(n => NamePattern().IsMatch(n) && wanted.All(s => s.Name != n)).Order(StringComparer.Ordinal))
        {
            await DeleteAsync(session, $"{root}/{name}", ct);
            removed.Add(name);
        }

        var uploaded = new List<string>();
        var next = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var skill in wanted.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            if (!manifest.TryGetValue(skill.Name, out var hash) || hash != skill.ContentHash)
            {
                var files = await content.ReadFilesAsync(skill, ct);
                // Replace the folder as a whole so files deleted from the skill disappear too.
                await DeleteAsync(session, $"{root}/{skill.Name}", ct);
                await using var tar = await TarAsync(skill.Name, files, ct);
                await session.UploadArchiveAsync(root, tar, ct);
                uploaded.Add(skill.Name);
            }
            next[skill.Name] = skill.ContentHash;
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(next);
        await session.WriteFileAsync(manifestPath, new MemoryStream(json), null, ct);
        return new SkillSyncResult(uploaded, removed);
    }

    private static async Task<Dictionary<string, string>?> ReadManifestAsync(ISandboxSession session, string manifestPath, CancellationToken ct)
    {
        try
        {
            var file = await session.ReadFileAsync(manifestPath, 0, 1024 * 1024, ct);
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

    /// <summary>A tar with the skill's folder at its root: <c>&lt;name&gt;/SKILL.md</c>, <c>&lt;name&gt;/scripts/…</c>.</summary>
    internal static async Task<MemoryStream> TarAsync(string name, IReadOnlyDictionary<string, SkillFileContent> files, CancellationToken ct)
    {
        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        var buffer = new MemoryStream();
        await using (var tar = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            var folders = new SortedSet<string>(StringComparer.Ordinal) { name };
            foreach (var path in files.Keys)
            {
                for (var i = path.IndexOf('/', StringComparison.Ordinal); i > 0; i = path.IndexOf('/', i + 1))
                {
                    folders.Add($"{name}/{path[..i]}");
                }
            }
            foreach (var folder in folders)
            {
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, folder + "/") { Mode = dirMode }, ct);
            }
            foreach (var (path, file) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                if (file.Executable)
                {
                    mode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                }
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, $"{name}/{path}") { Mode = mode, DataStream = new MemoryStream(file.Content) }, ct);
            }
        }
        buffer.Position = 0;
        return buffer;
    }
}
