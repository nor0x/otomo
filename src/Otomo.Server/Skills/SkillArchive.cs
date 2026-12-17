using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Otomo.Core;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Otomo.Server.Skills;

// The Agent Skills folder format (spec 12 §3, D11): SKILL.md with YAML frontmatter plus optional scripts, references and
// assets. Archives are untrusted input (spec 12 §6, §8): sizes, file counts, paths and entry types are checked here.

/// <summary>The frontmatter of <c>SKILL.md</c>. Other keys (<c>license</c>, <c>metadata</c>, ...) are allowed and kept in the file.</summary>
public sealed record SkillFrontmatter(string Name, string Description, IReadOnlyList<string> AllowedTools);

/// <summary>A file of a skill; <see cref="Executable"/> is kept from the archive's unix mode.</summary>
public sealed record SkillArchiveFile(byte[] Content, bool Executable = false);

/// <summary>A validated skill folder: its files by relative path, the parsed frontmatter and the content hash.</summary>
public sealed partial class SkillArchive
{
    public const string SkillMdPath = "SKILL.md";
    public const long MaxArchiveBytes = 50L * 1024 * 1024;
    public const long MaxUnpackedBytes = 100L * 1024 * 1024;
    public const int MaxFiles = 500;
    public const int MaxDescriptionLength = 1024;
    public const int MaxPathLength = 512;

    private SkillArchive(SortedDictionary<string, SkillArchiveFile> files, SkillFrontmatter frontmatter, string skillMd, string body)
    {
        Files = files;
        Frontmatter = frontmatter;
        SkillMd = skillMd;
        Body = body;
        Manifest = [.. files.Select(f => new SkillFile(f.Key, f.Value.Content.LongLength, Sha256(f.Value.Content)))];
        var canonical = new StringBuilder();
        foreach (var (path, file) in files)
        {
            canonical.Append(path).Append('\n').Append(file.Executable ? 'x' : '-').Append('\n').Append(Sha256(file.Content)).Append('\n');
        }
        ContentHash = Sha256(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    /// <summary>Relative paths (<c>/</c>-separated, ordinal order) → content.</summary>
    public IReadOnlyDictionary<string, SkillArchiveFile> Files { get; }

    public SkillFrontmatter Frontmatter { get; }

    public string Name => Frontmatter.Name;

    /// <summary>The whole <c>SKILL.md</c>, frontmatter included.</summary>
    public string SkillMd { get; }

    /// <summary><c>SKILL.md</c> without its frontmatter.</summary>
    public string Body { get; }

    public SkillFile[] Manifest { get; }

    /// <summary>SHA-256 over paths, executable bits and file hashes: changes whenever any file changes.</summary>
    public string ContentHash { get; }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    public static partial Regex NamePattern();

    /// <summary>
    /// Reads a skill zip (or a <c>.skill</c> file, which is a zip). <c>SKILL.md</c> sits at the root or inside one
    /// top-level folder, whose name must then equal the skill's name.
    /// </summary>
    public static async Task<SkillArchive> ReadZipAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxArchiveBytes)
            {
                throw Invalid($"The archive is larger than {MaxArchiveBytes / 1024 / 1024} MB.", "archive");
            }
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;

        var files = new Dictionary<string, SkillArchiveFile>(StringComparer.Ordinal);
        try
        {
            await using var zip = await ZipArchive.CreateAsync(buffer, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/');
                if (path.EndsWith('/'))
                {
                    continue; // folder entry
                }
                CheckPath(path, entry.FullName);
                var mode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                if ((mode & 0xF000) == 0xA000)
                {
                    throw Invalid($"The archive contains a symbolic link: {entry.FullName}", "archive");
                }
                if (IsJunk(path))
                {
                    continue;
                }
                if (files.Count >= MaxFiles)
                {
                    throw Invalid($"A skill can have at most {MaxFiles} files.", "archive");
                }
                total += entry.Length;
                if (total > MaxUnpackedBytes)
                {
                    throw Invalid("The skill is too large when unpacked.", "archive");
                }
                await using var content = await entry.OpenAsync(ct);
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy, ct);
                if (copy.Length != entry.Length)
                {
                    throw Invalid($"The archive entry {entry.FullName} is corrupt.", "archive");
                }
                files[path] = new SkillArchiveFile(copy.ToArray(), (mode & 0x49) != 0);
            }
        }
        catch (InvalidDataException ex)
        {
            throw Invalid("The file is not a valid zip archive: " + ex.Message, "archive");
        }
        return FromFiles(files);
    }

    /// <summary>Validates a set of files: <c>SKILL.md</c> at the root or in one top-level folder named like the skill.</summary>
    public static SkillArchive FromFiles(IReadOnlyDictionary<string, SkillArchiveFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        string? folder = null;
        if (!files.ContainsKey(SkillMdPath))
        {
            var roots = files.Keys.Select(p => p.Contains('/', StringComparison.Ordinal) ? p[..p.IndexOf('/', StringComparison.Ordinal)] : "").Distinct().ToList();
            if (roots.Count != 1 || roots[0].Length == 0 || !files.ContainsKey($"{roots[0]}/{SkillMdPath}"))
            {
                throw Invalid("The skill has no SKILL.md at its root (or inside a single top-level folder).", "SKILL.md");
            }
            folder = roots[0];
        }
        var relative = new SortedDictionary<string, SkillArchiveFile>(StringComparer.Ordinal);
        foreach (var (path, file) in files)
        {
            var rel = folder is null ? path : path[(folder.Length + 1)..];
            CheckPath(rel, path);
            relative[rel] = file;
        }
        if (relative.Count > MaxFiles)
        {
            throw Invalid($"A skill can have at most {MaxFiles} files.", "archive");
        }
        var skillMd = Decode(relative[SkillMdPath].Content);
        var frontmatter = ParseFrontmatter(skillMd, out var body);
        if (folder is not null && folder != frontmatter.Name)
        {
            throw Invalid($"The skill's name '{frontmatter.Name}' does not match its folder '{folder}'.", "name");
        }
        return new SkillArchive(relative, frontmatter, skillMd, body);
    }

    /// <summary>A new skill authored in the UI: just <c>SKILL.md</c>.</summary>
    public static SkillArchive Create(string name, string description, string body) =>
        FromFiles(new Dictionary<string, SkillArchiveFile>(StringComparer.Ordinal)
        {
            [SkillMdPath] = new(Encoding.UTF8.GetBytes(RenderSkillMd(name, description, body))),
        });

    /// <summary>
    /// A copy with one file added or replaced. A new <c>SKILL.md</c> must keep the name (renaming is a new skill).
    /// Executable bits of replaced files are kept; new files under <c>scripts/</c> are executable.
    /// </summary>
    public SkillArchive WithFile(string path, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        CheckPath(path, path);
        var files = new Dictionary<string, SkillArchiveFile>(Files, StringComparer.Ordinal)
        {
            [path] = new(content, Files.TryGetValue(path, out var old) ? old.Executable : path.StartsWith("scripts/", StringComparison.Ordinal)),
        };
        return Revalidated(files);
    }

    /// <summary>A copy without one file; <c>SKILL.md</c> cannot be removed.</summary>
    public SkillArchive WithoutFile(string path)
    {
        if (path == SkillMdPath)
        {
            throw Invalid("SKILL.md cannot be deleted.", "SKILL.md");
        }
        if (!Files.ContainsKey(path))
        {
            throw OtomoException.NotFound("skill_file_not_found", $"The skill has no file '{path}'.");
        }
        var files = new Dictionary<string, SkillArchiveFile>(Files, StringComparer.Ordinal);
        files.Remove(path);
        return Revalidated(files);
    }

    private SkillArchive Revalidated(Dictionary<string, SkillArchiveFile> files)
    {
        var next = FromFiles(files);
        if (next.Name != Name)
        {
            throw Invalid($"The name cannot change from '{Name}' to '{next.Name}'; duplicate the skill instead.", "name");
        }
        return next;
    }

    /// <summary>The skill as a zip with one top-level folder named like the skill; unix modes are kept.</summary>
    public byte[] ToZip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, file) in Files)
            {
                var entry = zip.CreateEntry($"{Name}/{path}", CompressionLevel.Optimal);
                entry.ExternalAttributes = (file.Executable ? 0x81ED : 0x81A4) << 16; // regular file, 0755 / 0644
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(file.Content);
            }
        }
        return buffer.ToArray();
    }

    /// <summary>Parses the YAML frontmatter at the top of <c>SKILL.md</c> and checks name and description.</summary>
    public static SkillFrontmatter ParseFrontmatter(string skillMd, out string body)
    {
        var (yaml, rest) = Split(skillMd);
        body = rest;
        var map = ReadYaml(yaml);
        var name = (map.GetValueOrDefault("name") as string)?.Trim() ?? "";
        if (!NamePattern().IsMatch(name))
        {
            throw Invalid("The name must be 1–64 lower-case letters, digits and hyphens, starting with a letter or digit.", "name");
        }
        var description = (map.GetValueOrDefault("description") as string)?.Trim() ?? "";
        if (description.Length is 0 or > MaxDescriptionLength)
        {
            throw Invalid($"The description needs 1 to {MaxDescriptionLength} characters.", "description");
        }
        var tools = map.GetValueOrDefault("allowed-tools") switch
        {
            string s => s.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            IEnumerable<object?> list => [.. list.OfType<string>().Select(t => t.Trim()).Where(t => t.Length > 0)],
            _ => [],
        };
        return new SkillFrontmatter(name, description, tools);
    }

    /// <summary>A <c>SKILL.md</c> with the given name and description.</summary>
    public static string RenderSkillMd(string name, string description, string body)
    {
        var serializer = new SerializerBuilder().WithNewLine("\n").Build();
        var yaml = serializer.Serialize(new Dictionary<string, string> { ["name"] = name?.Trim() ?? "", ["description"] = description?.Trim() ?? "" });
        return $"---\n{yaml}---\n{(body ?? "").TrimStart('\n')}";
    }

    /// <summary>A copy with a new description in the frontmatter of <c>SKILL.md</c> (see <see cref="SetFrontmatterValue"/>).</summary>
    public SkillArchive WithDescription(string description) =>
        WithFile(SkillMdPath, Encoding.UTF8.GetBytes(SetFrontmatterValue(SkillMd, "description", description?.Trim() ?? "")));

    /// <summary>
    /// <paramref name="skillMd"/> with one top-level frontmatter key set. Only that entry is rewritten (with its
    /// continuation lines); every other line, quotes and comments included, stays as written.
    /// </summary>
    public static string SetFrontmatterValue(string skillMd, string key, string value)
    {
        var (yaml, body) = Split(skillMd);
        var entry = new SerializerBuilder().WithNewLine("\n").Build().Serialize(new Dictionary<string, string> { [key] = value });
        var lines = yaml.TrimEnd('\n').Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith(key + ":", StringComparison.Ordinal));
        string updated;
        if (start < 0)
        {
            updated = yaml + entry;
        }
        else
        {
            // A block or multi-line scalar continues on indented lines (blank lines count when more indented ones follow).
            static bool Indented(string line) => line.StartsWith(' ') || line.StartsWith('\t');
            var end = start + 1;
            while (end < lines.Length)
            {
                if (Indented(lines[end]))
                {
                    end++;
                    continue;
                }
                var next = end;
                while (next < lines.Length && lines[next].Length == 0)
                {
                    next++;
                }
                if (next > end && next < lines.Length && Indented(lines[next]))
                {
                    end = next;
                    continue;
                }
                break;
            }
            updated = string.Join('\n', lines[..start]) + (start > 0 ? "\n" : "") + entry + string.Join('\n', lines[end..]) + (end < lines.Length ? "\n" : "");
        }
        return $"---\n{updated}---\n{body}";
    }

    private static (string Yaml, string Body) Split(string skillMd)
    {
        ArgumentNullException.ThrowIfNull(skillMd);
        var text = skillMd.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF');
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            throw Invalid("SKILL.md must start with YAML frontmatter between '---' lines.", "SKILL.md");
        }
        // The closing line is exactly "---".
        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        while (end >= 0 && end + 4 < text.Length && text[end + 4] != '\n')
        {
            end = text.IndexOf("\n---", end + 4, StringComparison.Ordinal);
        }
        if (end < 0)
        {
            throw Invalid("The frontmatter of SKILL.md is not closed with '---'.", "SKILL.md");
        }
        return (text[4..(end + 1)], end + 4 >= text.Length ? "" : text[(end + 5)..]);
    }

    private static Dictionary<string, object?> ReadYaml(string yaml)
    {
        try
        {
            return new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(yaml) ?? [];
        }
        catch (YamlException ex)
        {
            throw Invalid($"The frontmatter of SKILL.md is not valid YAML: {ex.Message}", "SKILL.md");
        }
    }

    /// <summary>True when the content looks like UTF-8 text (no NUL bytes, valid UTF-8).</summary>
    public static bool IsText(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (Array.IndexOf(content, (byte)0) >= 0)
        {
            return false;
        }
        try
        {
            _ = new UTF8Encoding(false, true).GetString(content);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static string Decode(byte[] content)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            throw Invalid("SKILL.md is not UTF-8 text.", "SKILL.md");
        }
    }

    /// <summary>Rejects absolute paths, <c>..</c> and <c>.</c> segments, empty segments, drive letters and control characters.</summary>
    public static void CheckPath(string path, string original)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0 || path.Length > MaxPathLength || path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains(':', StringComparison.Ordinal) || path.Any(char.IsControl)
            || path.Split('/').Any(s => s is "" or "." or ".."))
        {
            throw Invalid($"The skill contains an unsafe path: {original}", "archive");
        }
    }

    private static bool IsJunk(string path) =>
        path.StartsWith("__MACOSX/", StringComparison.Ordinal) || path == ".DS_Store" || path.EndsWith("/.DS_Store", StringComparison.Ordinal);

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static OtomoException Invalid(string message, string field)
    {
        var error = OtomoException.Validation("invalid_skill", message);
        error.Details["field"] = field;
        return error;
    }
}
