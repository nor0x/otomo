using System.IO.Compression;
using Otomo.Core;
using Otomo.Server.Skills;

namespace Otomo.Server.Outputs;

/// <summary>A file of an output template; <see cref="Executable"/> is kept from the zip's unix mode.</summary>
public sealed record TemplateFile(byte[] Content, bool Executable);

/// <summary>
/// An output type's template (spec 14 §5.3): a zip uploaded by a user, so untrusted input. It is checked like a skill
/// archive (spec 12 §8): archive size, unpacked size, file count, safe relative paths, no links. When every file sits in
/// one top-level folder (a zipped folder), that folder is stripped so the files land directly in the template folder.
/// </summary>
public static class TemplateArchive
{
    public const long MaxArchiveBytes = 50L * 1024 * 1024;
    public const long MaxUnpackedBytes = 100L * 1024 * 1024;
    public const int MaxFiles = 2000;

    public static async Task<IReadOnlyDictionary<string, TemplateFile>> ReadZipAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxArchiveBytes)
            {
                throw Invalid($"A template can be at most {MaxArchiveBytes / 1024 / 1024} MB.");
            }
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return await ReadZipAsync(buffer.ToArray(), ct);
    }

    public static async Task<IReadOnlyDictionary<string, TemplateFile>> ReadZipAsync(byte[] zipBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(zipBytes);
        if (zipBytes.LongLength > MaxArchiveBytes)
        {
            throw Invalid($"A template can be at most {MaxArchiveBytes / 1024 / 1024} MB.");
        }
        var files = new SortedDictionary<string, TemplateFile>(StringComparer.Ordinal);
        try
        {
            await using var zip = await ZipArchive.CreateAsync(new MemoryStream(zipBytes, writable: false), ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: null, ct);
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
                    throw Invalid($"The template contains a symbolic link: {entry.FullName}");
                }
                if (path.StartsWith("__MACOSX/", StringComparison.Ordinal) || path == ".DS_Store" || path.EndsWith("/.DS_Store", StringComparison.Ordinal))
                {
                    continue;
                }
                if (files.Count >= MaxFiles)
                {
                    throw Invalid($"A template can have at most {MaxFiles} files.");
                }
                total += entry.Length;
                if (total > MaxUnpackedBytes)
                {
                    throw Invalid("The template is too large when unpacked.");
                }
                await using var content = await entry.OpenAsync(ct);
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy, ct);
                if (copy.Length != entry.Length)
                {
                    throw Invalid($"The template entry {entry.FullName} is corrupt.");
                }
                if (!files.TryAdd(path, new TemplateFile(copy.ToArray(), (mode & 0x49) != 0)))
                {
                    throw Invalid($"The template contains {entry.FullName} twice.");
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw Invalid("The file is not a valid zip archive: " + ex.Message);
        }
        if (files.Count == 0)
        {
            throw Invalid("The template is empty.");
        }
        return StripCommonFolder(files);
    }

    /// <summary>A normalized zip of the files (stable order and timestamps), as stored for the output type.</summary>
    public static byte[] ToZip(IReadOnlyDictionary<string, TemplateFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, file) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                entry.ExternalAttributes = (file.Executable ? 0x81ED : 0x81A4) << 16; // regular file, 0755 / 0644
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(file.Content);
            }
        }
        return buffer.ToArray();
    }

    private static SortedDictionary<string, TemplateFile> StripCommonFolder(SortedDictionary<string, TemplateFile> files)
    {
        var first = files.Keys.First();
        var slash = first.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            return files;
        }
        var prefix = first[..(slash + 1)];
        if (!files.Keys.All(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return files;
        }
        var stripped = new SortedDictionary<string, TemplateFile>(StringComparer.Ordinal);
        foreach (var (path, file) in files)
        {
            stripped[path[prefix.Length..]] = file;
        }
        return stripped;
    }

    private static void CheckPath(string path, string original)
    {
        try
        {
            SkillArchive.CheckPath(path, original);
        }
        catch (OtomoException)
        {
            throw Invalid($"The template contains an unsafe path: {original}");
        }
    }

    private static OtomoException Invalid(string message)
    {
        var error = OtomoException.Validation("invalid_template", message);
        error.Details["field"] = "template";
        return error;
    }
}
