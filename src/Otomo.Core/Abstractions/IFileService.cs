using Otomo.Core.Entities;

namespace Otomo.Core.Abstractions;

/// <summary>User-visible files on top of <see cref="IBlobStore"/>.</summary>
public interface IFileService
{
    Task<FileObject> CreateAsync(Stream content, string fileName, string mimeType, FileOrigin origin, CancellationToken ct);

    /// <summary>Throws <see cref="OtomoException"/> <c>file_not_found</c> when the file does not exist in this workspace.</summary>
    Task<FileObject> GetAsync(Guid fileId, CancellationToken ct);

    Task<(FileObject File, Stream Content)> OpenAsync(Guid fileId, CancellationToken ct);
}
