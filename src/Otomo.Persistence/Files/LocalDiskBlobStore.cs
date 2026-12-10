using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Otomo.Core;
using Otomo.Core.Abstractions;

namespace Otomo.Persistence.Files;

/// <summary>
/// Content-addressed blobs under <c>DataDir/blobs/&lt;first two hex chars&gt;/&lt;sha256&gt;</c> (spec 02 §5.3).
/// Writes go to <c>blobs/.tmp</c> first and are moved into place atomically.
/// </summary>
public sealed class LocalDiskBlobStore : IBlobStore
{
    private readonly string _root;
    private readonly string _temp;

    public LocalDiskBlobStore(string root)
    {
        _root = Path.GetFullPath(root);
        _temp = Path.Combine(_root, ".tmp");
        OtomoDataPaths.CreatePrivate(_root);
        OtomoDataPaths.CreatePrivate(_temp);
    }

    public async Task<BlobRef> PutAsync(Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var tempPath = Path.Combine(_temp, Guid.NewGuid().ToString("N"));
        string hash;
        long size;
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                await file.FlushAsync(ct).ConfigureAwait(false);
                size = file.Length;
            }
            hash = Convert.ToHexStringLower(hasher.GetHashAndReset());

            var finalPath = PathFor(hash);
            if (File.Exists(finalPath))
            {
                File.Delete(tempPath);
                return new BlobRef(hash, size);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                // A concurrent put stored the same content first.
                File.Delete(tempPath);
            }
            return new BlobRef(hash, size);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public Task<Stream> OpenReadAsync(string sha256, CancellationToken ct)
    {
        var path = PathFor(sha256);
        if (!File.Exists(path))
        {
            throw OtomoException.NotFound("blob_not_found", $"Blob {sha256} does not exist.");
        }
        Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task<bool> ExistsAsync(string sha256, CancellationToken ct) => Task.FromResult(File.Exists(PathFor(sha256)));

    public Task DeleteAsync(string sha256, CancellationToken ct)
    {
        TryDelete(PathFor(sha256));
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<BlobInfo> ListAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            if (Path.GetFileName(dir) == ".tmp")
            {
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                if (IsHash(info.Name))
                {
                    yield return new BlobInfo(info.Name, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
                }
            }
            await Task.Yield();
        }
    }

    private string PathFor(string sha256)
    {
        if (!IsHash(sha256))
        {
            throw OtomoException.Validation("invalid_blob_hash", "A blob hash is 64 lowercase hex characters.");
        }
        return Path.Combine(_root, sha256[..2], sha256);
    }

    private static bool IsHash(string value) =>
        value.Length == 64 && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort: garbage collection retries later.
        }
    }
}
