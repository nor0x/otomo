using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core.Abstractions;

namespace Otomo.Persistence.Files;

/// <summary>
/// Deletes blobs that no <c>FileObject</c> references and that are older than 24 hours (spec 02 §5.3).
/// Retention code: it reads files of every workspace.
/// </summary>
public sealed class BlobGarbageCollector(OtomoDbContext db, IBlobStore blobs, TimeProvider time, ILogger<BlobGarbageCollector> logger)
{
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);

    public async Task<int> CollectAsync(CancellationToken ct)
    {
        var referenced = (await db.Files.IgnoreQueryFilters().Select(f => f.BlobHash).Distinct().ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var cutoff = time.GetUtcNow() - MinimumAge;
        var deleted = 0;
        await foreach (var blob in blobs.ListAsync(ct))
        {
            if (!referenced.Contains(blob.Sha256) && blob.LastWriteTime < cutoff)
            {
                await blobs.DeleteAsync(blob.Sha256, ct);
                deleted++;
            }
        }
        if (deleted > 0)
        {
            logger.LogInformation("Blob garbage collection deleted {Count} unreferenced blobs", deleted);
        }
        return deleted;
    }
}
