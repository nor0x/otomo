using Microsoft.EntityFrameworkCore;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Artifacts;

namespace Otomo.Server.Artifacts;

/// <summary>The runtime's artifact reads on top of <see cref="OtomoDbContext"/> (workspace-filtered, no tracking).</summary>
internal sealed class EfArtifactStore(OtomoDbContext db) : IArtifactStore
{
    public async Task<ArtifactInfo?> GetAsync(Guid artifactId, CancellationToken ct)
    {
        var artifact = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == artifactId, ct);
        return artifact is null ? null : await InfoAsync(artifact, ct);
    }

    public async Task<IReadOnlyList<RunArtifactVersion>> GetPublishedByRunAsync(Guid runId, CancellationToken ct)
    {
        var rows = await (
            from version in db.ArtifactVersions.AsNoTracking()
            join artifact in db.Artifacts.AsNoTracking() on version.ArtifactId equals artifact.Id
            where version.CreatedByRunId == runId
            select new { version, artifact.Kind, artifact.Title }).ToListAsync(ct);
        return [.. rows.OrderBy(r => r.version.CreatedAt).ThenBy(r => r.version.Id)
            .Select(r => new RunArtifactVersion(r.version.ArtifactId, r.version.Id, r.version.Number, r.Kind, r.Title, r.version.Files))];
    }

    public async Task<ArtifactInfo?> FindLatestInThreadAsync(Guid threadId, Guid outputTypeId, CancellationToken ct)
    {
        var artifacts = await db.Artifacts.AsNoTracking()
            .Where(a => a.ThreadId == threadId && a.OutputTypeId == outputTypeId && a.ArchivedAt == null)
            .ToListAsync(ct);
        var latest = artifacts.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).FirstOrDefault();
        return latest is null ? null : await InfoAsync(latest, ct);
    }

    private async Task<ArtifactInfo> InfoAsync(Artifact artifact, CancellationToken ct)
    {
        var number = await db.ArtifactVersions.AsNoTracking().Where(v => v.ArtifactId == artifact.Id).MaxAsync(v => (int?)v.Number, ct) ?? 0;
        return new ArtifactInfo(artifact.Id, artifact.AgentId, artifact.ThreadId, artifact.OutputTypeId, artifact.Kind, artifact.Title, number, artifact.ArchivedAt is not null);
    }
}
