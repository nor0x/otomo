using System.IO.Compression;
using Otomo.Core;

namespace Otomo.Server.Home;

/// <summary>
/// Pack zips (spec 26 §6.9, §8.4): reading untrusted archives and writing exports. Reading refuses absolute paths,
/// <c>..</c>, backslashes and links, more than <see cref="HomePackPaths.MaxFiles"/> files, more than the pack size
/// unpacked, and entries that unpack to more than <see cref="MaxRatio"/> times their compressed size (zip bombs).
/// A pack whose <c>pack.json</c> is in one top folder (a GitHub archive) is read from that folder.
/// </summary>
public static class HomePackZip
{
    /// <summary>The largest unpacked-to-packed ratio of an entry.</summary>
    public const int MaxRatio = 100;

    /// <summary>Entries of at most this size are not checked for their ratio (small files compress well).</summary>
    private const long RatioFloor = 64 * 1024;

    /// <summary>The end-of-central-directory record: no zip is shorter.</summary>
    private const int EmptyZipLength = 22;

    /// <summary>Unix file type bits of a symbolic link in an entry's external attributes.</summary>
    private const int UnixLink = 0xA000;

    public static async Task<Dictionary<string, byte[]>> ReadAsync(byte[] zip, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(zip);
        if (zip.Length < EmptyZipLength)
        {
            throw Invalid("The file is not a zip archive.");
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using var stream = new MemoryStream(zip, writable: false);
            await using var archive = await ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: null, ct);
            var entries = archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
            if (entries.Count > HomePackPaths.MaxFiles + 1)
            {
                throw Invalid($"A pack has at most {HomePackPaths.MaxFiles} files.");
            }
            long total = 0;
            foreach (var entry in entries)
            {
                var name = entry.FullName;
                if (name.Contains('\\', StringComparison.Ordinal) || name.StartsWith('/') || name.Split('/').Any(p => p is "" or "." or ".."))
                {
                    throw Invalid($"The zip has an unsafe path: {name}");
                }
                if (((entry.ExternalAttributes >> 16) & 0xF000) == UnixLink)
                {
                    throw Invalid($"The zip has a link: {name}");
                }
                if (entry.Length > RatioFloor && entry.Length > entry.CompressedLength * MaxRatio)
                {
                    throw Invalid($"{name} unpacks to more than {MaxRatio} times its size.");
                }
                total += entry.Length;
                if (total > maxBytes)
                {
                    throw Invalid($"The pack is larger than {maxBytes / (1024 * 1024)} MB unpacked.");
                }
                files[name] = await ReadEntryAsync(entry, ct);
            }
        }
        catch (InvalidDataException)
        {
            throw Invalid("The file is not a zip archive.");
        }
        return Unwrap(files);
    }

    /// <summary>A zip of the files, sorted by path, with a fixed date so the same files give the same bytes.</summary>
    public static byte[] Write(IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(path, HomePackPaths.IsText(path) ? CompressionLevel.Optimal : CompressionLevel.Fastest);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    /// <summary>Files of one top folder holding <c>pack.json</c> move to the root.</summary>
    private static Dictionary<string, byte[]> Unwrap(Dictionary<string, byte[]> files)
    {
        if (files.ContainsKey(HomePackPaths.Manifest))
        {
            return files;
        }
        var tops = files.Keys.Select(p => p.Split('/')[0]).Distinct(StringComparer.Ordinal).ToList();
        if (tops.Count != 1 || !files.ContainsKey($"{tops[0]}/{HomePackPaths.Manifest}"))
        {
            throw Invalid("The zip has no pack.json at its root or in one top folder.");
        }
        var prefix = tops[0] + "/";
        return files.ToDictionary(f => f.Key[prefix.Length..], f => f.Value, StringComparer.Ordinal);
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var data = await entry.OpenAsync(ct);
        using var copy = new MemoryStream();
        // Never more than the header says, whatever the compressed stream holds.
        var buffer = new byte[81920];
        int read;
        while ((read = await data.ReadAsync(buffer, ct)) > 0)
        {
            if (copy.Length + read > entry.Length)
            {
                throw Invalid($"The zip entry {entry.FullName} is corrupt.");
            }
            copy.Write(buffer, 0, read);
        }
        if (copy.Length != entry.Length)
        {
            throw Invalid($"The zip entry {entry.FullName} is corrupt.");
        }
        return copy.ToArray();
    }

    private static OtomoException Invalid(string message) => OtomoException.Validation("invalid_pack_zip", message);
}
