namespace Otomo.Core.Abstractions;

/// <summary>Content-addressed blob storage (spec 02 §5.3).</summary>
public interface IBlobStore
{
    /// <summary>Stores the content, hashing it while writing; identical content is stored once.</summary>
    Task<BlobRef> PutAsync(Stream content, CancellationToken ct);

    /// <summary>Throws <see cref="OtomoException"/> <c>blob_not_found</c> when missing.</summary>
    Task<Stream> OpenReadAsync(string sha256, CancellationToken ct);

    Task<bool> ExistsAsync(string sha256, CancellationToken ct);

    Task DeleteAsync(string sha256, CancellationToken ct);

    /// <summary>Lists all stored blobs with their last write time (used by garbage collection).</summary>
    IAsyncEnumerable<BlobInfo> ListAsync(CancellationToken ct);
}

public sealed record BlobRef(string Sha256, long SizeBytes);

public sealed record BlobInfo(string Sha256, long SizeBytes, DateTimeOffset LastWriteTime);
