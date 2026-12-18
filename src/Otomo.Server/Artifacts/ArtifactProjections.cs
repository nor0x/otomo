using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Artifacts;

namespace Otomo.Server.Artifacts;

/// <summary>
/// Applies artifact projection changes (spec 14 §5.1, §5.4) inside the durable commit's transaction. Never throws for
/// data reasons: the version number is the next free one, files that already exist are reused, and a preview for a
/// deleted version is dropped.
/// </summary>
internal static class ArtifactProjections
{
    public static async Task<bool> TryApplyAsync(object change, OtomoDbContext db, CancellationToken ct)
    {
        switch (change)
        {
            case ArtifactVersionPublished c:
                await PublishAsync(c, db, ct);
                return true;

            case ArtifactPreviewStored c:
                var version = await db.ArtifactVersions.FirstOrDefaultAsync(v => v.Id == c.VersionId, ct);
                var owner = version is null ? null : await db.Artifacts.FirstOrDefaultAsync(a => a.Id == version.ArtifactId, ct);
                if (version is not null && owner is not null)
                {
                    if (await db.Files.FindAsync([c.FileId], ct) is null)
                    {
                        db.Files.Add(new FileObject
                        {
                            Id = c.FileId,
                            BlobHash = c.BlobHash,
                            FileName = c.FileName,
                            MimeType = "application/pdf",
                            SizeBytes = c.SizeBytes,
                            Origin = FileOrigin.Artifact,
                        });
                    }
                    version.PreviewFileId = c.FileId;
                }
                return true;

            case ArtifactChanged c:
                if (await db.Artifacts.FirstOrDefaultAsync(a => a.Id == c.ArtifactId, ct) is { } changed)
                {
                    changed.Title = c.Title ?? changed.Title;
                    changed.Pinned = c.Pinned ?? changed.Pinned;
                    if (c.Archived is { } archived)
                    {
                        changed.ArchivedAt = archived ? changed.ArchivedAt ?? c.At : null;
                    }
                }
                return true;

            case ArtifactDeleted c:
                await DeleteAsync(c.ArtifactId, db, ct);
                return true;

            default:
                return false;
        }
    }

    private static async Task DeleteAsync(Guid artifactId, OtomoDbContext db, CancellationToken ct)
    {
        if (await db.Artifacts.FirstOrDefaultAsync(a => a.Id == artifactId, ct) is not { } artifact)
        {
            return;
        }
        var versions = await db.ArtifactVersions.Where(v => v.ArtifactId == artifactId).ToListAsync(ct);
        var fileIds = versions.SelectMany(v => v.Files.Select(f => f.FileId)).Concat(versions.Where(v => v.PreviewFileId is not null).Select(v => v.PreviewFileId!.Value))
            .Distinct().ToList();
        // Only the artifact's own files: a knowledge document made from it has a copy (spec 14 §5.5).
        db.Files.RemoveRange(await db.Files.Where(f => fileIds.Contains(f.Id) && f.Origin == FileOrigin.Artifact).ToListAsync(ct));
        db.ArtifactVersions.RemoveRange(versions);
        db.Artifacts.Remove(artifact);
    }

    private static async Task PublishAsync(ArtifactVersionPublished c, OtomoDbContext db, CancellationToken ct)
    {
        if (await db.ArtifactVersions.AnyAsync(v => v.Id == c.VersionId, ct))
        {
            return; // already applied
        }
        foreach (var file in c.Files)
        {
            if (await db.Files.FindAsync([file.FileId], ct) is null)
            {
                db.Files.Add(new FileObject
                {
                    Id = file.FileId,
                    BlobHash = file.BlobHash,
                    FileName = Otomo.Persistence.Files.FileService.SanitizeFileName(file.Path),
                    MimeType = file.MimeType,
                    SizeBytes = file.SizeBytes,
                    Origin = FileOrigin.Artifact,
                });
            }
        }
        var artifact = await db.Artifacts.FirstOrDefaultAsync(a => a.Id == c.ArtifactId, ct);
        if (artifact is null)
        {
            artifact = new Artifact
            {
                Id = c.ArtifactId,
                AgentId = c.AgentId,
                ThreadId = c.ThreadId,
                RunId = c.RunId,
                OutputTypeId = c.OutputTypeId,
                Kind = c.Kind,
                Title = c.Title,
            };
            db.Artifacts.Add(artifact);
        }
        var stored = await db.ArtifactVersions.Where(v => v.ArtifactId == c.ArtifactId).MaxAsync(v => (int?)v.Number, ct) ?? 0;
        var pending = db.ArtifactVersions.Local.Where(v => v.ArtifactId == c.ArtifactId).Select(v => v.Number).DefaultIfEmpty(0).Max();
        db.ArtifactVersions.Add(new ArtifactVersion
        {
            Id = c.VersionId,
            ArtifactId = c.ArtifactId,
            Number = Math.Max(stored, pending) + 1,
            Files = [.. c.Files.Select(f => new ArtifactFile(f.Path, f.FileId, f.MimeType, f.SizeBytes))],
            EntryPath = c.EntryPath,
            Metadata = c.Metadata,
            CreatedByRunId = c.RunId,
            CreatedAt = c.At,
        });
        artifact.CurrentVersionId = c.VersionId;
        artifact.Title = c.Title;
        artifact.RunId = c.RunId ?? artifact.RunId;
        artifact.ArchivedAt = null;
    }
}
