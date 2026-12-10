using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;

namespace Otomo.Persistence.Files;

public sealed class FileService(OtomoDbContext db, IBlobStore blobs) : IFileService
{
    public async Task<FileObject> CreateAsync(Stream content, string fileName, string mimeType, FileOrigin origin, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var blob = await blobs.PutAsync(content, ct);
        var file = new FileObject
        {
            BlobHash = blob.Sha256,
            FileName = SanitizeFileName(fileName),
            MimeType = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType,
            SizeBytes = blob.SizeBytes,
            Origin = origin,
        };
        db.Files.Add(file);
        await db.SaveChangesAsync(ct);
        return file;
    }

    public async Task<FileObject> GetAsync(Guid fileId, CancellationToken ct) =>
        await db.Files.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct)
        ?? throw OtomoException.NotFound("file_not_found", $"File {fileId} does not exist.");

    public async Task<(FileObject File, Stream Content)> OpenAsync(Guid fileId, CancellationToken ct)
    {
        var file = await GetAsync(fileId, ct);
        return (file, await blobs.OpenReadAsync(file.BlobHash, ct));
    }

    /// <summary>Keeps only the last path segment and drops control characters.</summary>
    public static string SanitizeFileName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var name = fileName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > 255)
        {
            name = name[^255..];
        }
        return name.Length == 0 || name is "." or ".." ? "file" : name;
    }
}
