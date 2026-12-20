using System.Formats.Tar;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Outputs;
using Otomo.Runtime.Knowledge;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.Runtime.Artifacts;

/// <summary>Paths of files to publish, inside the agent's sandbox workspace (spec 14 §5.1, spec 09).</summary>
public static class ArtifactPaths
{
    public const string WorkspacePath = "/home/agent/workspace";
    public const int MaxPathLength = 1024;

    /// <summary>Folder names left out of published folders (spec 14 §5.1).</summary>
    public static readonly IReadOnlySet<string> Excluded = new HashSet<string>(StringComparer.Ordinal) { ".git", "node_modules", ".venv", "__pycache__" };

    /// <summary>
    /// The absolute path of a sandbox file or folder to publish: relative to the workspace (<c>report.docx</c>,
    /// <c>workspace/report.docx</c>, <c>~/workspace/report.docx</c>) or absolute below it, without <c>..</c>, empty
    /// segments or control characters. The workspace itself cannot be published. Anything else is refused before the
    /// sandbox is asked.
    /// </summary>
    public static string Resolve(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var invalid = new OtomoException("invalid_path",
            $"Each path must be a file or folder inside {WorkspacePath} (absolute, or relative to it), without '..'.");
        var p = path.Trim();
        if (p.Length == 0 || p.Length > MaxPathLength || p.Any(char.IsControl) || p.Contains('\\', StringComparison.Ordinal))
        {
            throw invalid;
        }
        p = p.TrimEnd('/');
        string relative;
        if (p.StartsWith('/'))
        {
            relative = p.StartsWith(WorkspacePath + "/", StringComparison.Ordinal) ? p[(WorkspacePath.Length + 1)..] : throw invalid;
        }
        else
        {
            relative = p;
            foreach (var prefix in new[] { "~/workspace/", "workspace/", "./" })
            {
                if (relative.StartsWith(prefix, StringComparison.Ordinal))
                {
                    relative = relative[prefix.Length..];
                    break;
                }
            }
        }
        var segments = relative.Split('/');
        if (relative.Length == 0 || segments.Any(s => s.Length == 0 || s is "." or ".." || s.StartsWith('~')))
        {
            throw invalid;
        }
        return WorkspacePath + "/" + string.Join('/', segments);
    }

    /// <summary>
    /// Refuses a path when it or any folder between it and the workspace is a symbolic link, so publishing never reads
    /// outside the workspace. Returns the stat of the path itself.
    /// </summary>
    public static async Task<FileStat> CheckNoLinksAsync(ISandboxSession session, string absolute, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(absolute);
        var relative = absolute[(WorkspacePath.Length + 1)..].Split('/');
        FileStat? stat = null;
        for (var i = 1; i <= relative.Length; i++)
        {
            var current = WorkspacePath + "/" + string.Join('/', relative[..i]);
            try
            {
                stat = await session.StatAsync(current, ct);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
            {
                throw new OtomoException("file_not_found", $"{Display(absolute)} does not exist.");
            }
            if (stat.Type == FileTypes.Symlink)
            {
                throw new OtomoException("symlink_not_allowed", $"{Display(current)} is a symbolic link; publish the files themselves.");
            }
        }
        return stat!;
    }

    /// <summary>The path relative to the workspace, as the model wrote it.</summary>
    public static string Display(string absolute) =>
        absolute.StartsWith(WorkspacePath + "/", StringComparison.Ordinal) ? absolute[(WorkspacePath.Length + 1)..] : absolute;

    /// <summary>A path inside an artifact (tar entry names, entry paths): relative, <c>/</c>-separated, no <c>..</c>.</summary>
    public static bool IsSafeRelative(string path) =>
        path.Length is > 0 and <= MaxPathLength
        && !path.StartsWith('/')
        && !path.Contains('\\', StringComparison.Ordinal)
        && !path.Contains(':', StringComparison.Ordinal)
        && !path.Any(char.IsControl)
        && path.Split('/').All(s => s.Length > 0 && s is not "." and not "..");

    public static bool IsExcluded(string relative) => relative.Split('/').Any(Excluded.Contains);
}

/// <summary>Media types of artifact files, by extension.</summary>
public static class ArtifactMimeTypes
{
    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".svg"] = "image/svg+xml",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".css"] = "text/css",
        [".js"] = "text/javascript",
        [".mjs"] = "text/javascript",
        [".xml"] = "application/xml",
        [".yaml"] = "application/yaml",
        [".yml"] = "application/yaml",
        [".zip"] = "application/zip",
        [".wasm"] = "application/wasm",
        [".mp3"] = "audio/mpeg",
        [".mp4"] = "video/mp4",
        [".woff2"] = "font/woff2",
        [".oui"] = OutputKinds.OpenUiMimeType,
    };

    public static string For(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name.EndsWith(".vl.json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".vega-lite.json", StringComparison.OrdinalIgnoreCase))
        {
            return OutputKinds.VegaLiteMimeType;
        }
        return ByExtension.GetValueOrDefault(Path.GetExtension(name)) ?? MimeTypes.Resolve(null, name);
    }

    /// <summary>Types a browser runs as a page (HTML, SVG, XML): served only with the CSP sandbox (spec 14 §8).</summary>
    public static bool IsActiveContent(string mimeType) =>
        mimeType.Split(';')[0].Trim().ToLowerInvariant() is "text/html" or "image/svg+xml" or "application/xhtml+xml" or "text/xml" or "application/xml";
}

/// <summary>
/// Collects the files of one version into the blob store, enforcing the limits (spec 14 §5.1): at most
/// <see cref="ArtifactOptions.MaxFiles"/> files and <see cref="ArtifactOptions.MaxVersionBytes"/> bytes, excluded folders
/// left out. Tar archives from the sandbox are untrusted: entry names are checked (an unsafe name rejects the whole
/// archive), only regular files are kept (links, devices and fifos are skipped), and the raw archive is capped in size and
/// entry count so excluded or skipped entries cannot be used as a bomb either.
/// </summary>
public sealed class ArtifactFileCollector(IBlobStore blobs, long maxBytes, int maxFiles = ArtifactOptions.MaxFiles, long? maxRawBytes = null,
    int maxEntries = ArtifactFileCollector.MaxArchiveEntries)
{
    /// <summary>Entries read from one archive, kept or not.</summary>
    public const int MaxArchiveEntries = 100_000;

    private readonly Dictionary<string, StoredArtifactFile> _files = new(StringComparer.Ordinal);
    private long _bytes;

    public IReadOnlyCollection<StoredArtifactFile> Files => _files.Values;

    public long TotalBytes => _bytes;

    /// <summary>Links, special files and excluded files that were left out.</summary>
    public int Skipped { get; private set; }

    /// <summary>Raw archive bytes allowed: excluded folders may be big, but not unbounded.</summary>
    public long MaxRawBytes => maxRawBytes ?? (maxBytes * 10) + (64L * 1024 * 1024);

    public async Task AddArchiveAsync(Stream tar, string prefix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tar);
        ArgumentNullException.ThrowIfNull(prefix);
        await using var limited = new LimitedReadStream(tar, MaxRawBytes);
        await using var reader = new TarReader(limited, leaveOpen: true);
        var entries = 0;
        try
        {
            while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
            {
                if (++entries > maxEntries)
                {
                    throw new OtomoException("archive_too_large", $"The folder has more than {maxEntries} entries.");
                }
                var name = Normalize(entry.Name);
                if (name.Length == 0)
                {
                    continue; // the archive's root folder
                }
                if (!ArtifactPaths.IsSafeRelative(name))
                {
                    throw new OtomoException("unsafe_archive", "The sandbox returned an archive with an unsafe entry name; nothing was published.");
                }
                if (entry.EntryType is TarEntryType.Directory)
                {
                    continue;
                }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile))
                {
                    Skipped++; // symbolic and hard links, devices, fifos, ...
                    continue;
                }
                if (ArtifactPaths.IsExcluded(name))
                {
                    Skipped++;
                    continue;
                }
                await AddAsync(prefix + name, entry.Length, entry.DataStream ?? Stream.Null, ct);
            }
        }
        catch (InvalidDataException)
        {
            throw new OtomoException("unsafe_archive", "The sandbox returned a broken archive; nothing was published.");
        }
        catch (FormatException)
        {
            throw new OtomoException("unsafe_archive", "The sandbox returned a broken archive; nothing was published.");
        }
    }

    public Task AddContentAsync(string path, byte[] content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        return AddAsync(path, content.LongLength, new MemoryStream(content, writable: false), ct);
    }

    private async Task AddAsync(string path, long length, Stream data, CancellationToken ct)
    {
        if (!ArtifactPaths.IsSafeRelative(path))
        {
            throw new OtomoException("invalid_path", $"'{path}' is not a valid file name inside an artifact.");
        }
        if (_files.ContainsKey(path))
        {
            throw new OtomoException("duplicate_path", $"Two of the published files would both be '{path}'; publish them from different folders.");
        }
        if (_files.Count >= maxFiles)
        {
            throw new OtomoException("too_many_files", $"An artifact version can have at most {maxFiles} files.");
        }
        if (length < 0 || _bytes + length > maxBytes)
        {
            throw new OtomoException("artifact_too_large", $"An artifact version can be at most {maxBytes / 1024 / 1024} MB.");
        }
        await using var exact = new LimitedReadStream(data, length, leaveOpen: true);
        var blob = await blobs.PutAsync(exact, ct);
        if (blob.SizeBytes != length)
        {
            throw new OtomoException("unsafe_archive", "The sandbox returned a broken archive; nothing was published.");
        }
        _bytes += length;
        _files[path] = new StoredArtifactFile(path, Guid.CreateVersion7(), blob.Sha256, ArtifactMimeTypes.For(path), length);
    }

    private static string Normalize(string name)
    {
        var n = name;
        while (n.StartsWith("./", StringComparison.Ordinal))
        {
            n = n[2..];
        }
        return n == "." ? "" : n.TrimEnd('/');
    }
}

/// <summary>Reads at most a number of bytes; reading past it throws <c>archive_too_large</c>.</summary>
internal sealed class LimitedReadStream(Stream inner, long limit, bool leaveOpen = false) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        return Count(inner.Read(buffer[..Allowed(buffer.Length)]));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return Count(await inner.ReadAsync(buffer[..Allowed(buffer.Length)], cancellationToken));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Allowed(int requested) => (int)Math.Min(requested, Math.Max(1, limit - _read + 1));

    private int Count(int n)
    {
        _read += n;
        if (_read > limit)
        {
            throw new OtomoException("archive_too_large", "The archive is larger than allowed.");
        }
        return n;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
        {
            inner.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!leaveOpen)
        {
            await inner.DisposeAsync();
        }
        await base.DisposeAsync();
    }
}
