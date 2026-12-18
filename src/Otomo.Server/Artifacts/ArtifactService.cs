using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Artifacts;
using Otomo.Server.Api;
using Otomo.Server.Knowledge;

namespace Otomo.Server.Artifacts;

/// <summary>Filters of <c>GET /api/artifacts</c> (spec 14 §5.5).</summary>
public sealed record ArtifactQuery(Guid? AgentId, Guid? ThreadId, string? Kind, bool? Pinned, string? Q, bool? Archived);

/// <summary>
/// Artifacts for the API (spec 14 §5.5). Reads go through the workspace-filtered <see cref="OtomoDbContext"/>; versions
/// are only reached through their artifact, which carries the filter. Changes are durable commits with projections, like
/// publishing, so they never race with a publish and always emit their event.
/// </summary>
internal sealed class ArtifactService(OtomoDbContext db, DurableHarness harness, IFileService files, KnowledgeService knowledge, TimeProvider time)
{
    public const int MaxQueryLength = 200;

    public async Task<(List<Artifact> Rows, Dictionary<Guid, ArtifactVersion> Current)> ListAsync(ArtifactQuery filter, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = db.Artifacts.AsNoTracking().Where(a => filter.Archived == true ? a.ArchivedAt != null : a.ArchivedAt == null);
        if (filter.AgentId is { } agentId)
        {
            query = query.Where(a => a.AgentId == agentId);
        }
        if (filter.ThreadId is { } threadId)
        {
            query = query.Where(a => a.ThreadId == threadId);
        }
        if (filter.Kind is { Length: > 0 } kindName)
        {
            if (!OutputKinds.TryParse(kindName, out var kind))
            {
                throw OtomoException.Validation("invalid_kind", "kind is not a known output kind.");
            }
            query = query.Where(a => a.Kind == kind);
        }
        if (filter.Pinned is { } pinned)
        {
            query = query.Where(a => a.Pinned == pinned);
        }
        if (!string.IsNullOrWhiteSpace(filter.Q))
        {
            var q = filter.Q.Trim();
            if (q.Length > MaxQueryLength)
            {
                throw OtomoException.Validation("invalid_query", $"q can be at most {MaxQueryLength} characters.");
            }
            var lower = q.ToLowerInvariant();
            // Translated to SQL lower(...) by both providers; the culture overloads the analyzers suggest do not translate.
#pragma warning disable CA1304, CA1311, CA1862
            query = query.Where(a => a.Title.ToLower().Contains(lower));
#pragma warning restore CA1304, CA1311, CA1862
        }
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(a => a.UpdatedAt < afterTime || (a.UpdatedAt == afterTime && a.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Take(page.Limit + 1).ToListAsync(ct);
        var versionIds = rows.Select(a => a.CurrentVersionId).ToList();
        var current = await db.ArtifactVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);
        return (rows, current);
    }

    public async Task<Artifact> FindAsync(Guid id, CancellationToken ct) =>
        await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct)
        ?? throw OtomoException.NotFound("artifact_not_found", "The artifact does not exist.");

    public async Task<List<ArtifactVersion>> VersionsAsync(Guid artifactId, CancellationToken ct)
    {
        await FindAsync(artifactId, ct);
        return await db.ArtifactVersions.AsNoTracking().Where(v => v.ArtifactId == artifactId).OrderByDescending(v => v.Number).ToListAsync(ct);
    }

    public async Task<(Artifact Artifact, ArtifactVersion Version)> VersionAsync(Guid artifactId, int number, CancellationToken ct)
    {
        var artifact = await FindAsync(artifactId, ct);
        var version = await db.ArtifactVersions.AsNoTracking().FirstOrDefaultAsync(v => v.ArtifactId == artifactId && v.Number == number, ct)
            ?? throw OtomoException.NotFound("version_not_found", "The artifact has no such version.");
        return (artifact, version);
    }

    public async Task<Artifact> UpdateAsync(Guid id, string? title, bool? pinned, CancellationToken ct)
    {
        var artifact = await FindAsync(id, ct);
        string? cleaned = null;
        if (title is not null)
        {
            cleaned = title.Trim();
            if (cleaned.Length is 0 or > ArtifactPublisher.MaxTitleLength)
            {
                throw OtomoException.Validation("invalid_title", $"The title needs 1 to {ArtifactPublisher.MaxTitleLength} characters.");
            }
        }
        await CommitChangeAsync(artifact, new ArtifactChanged(id, cleaned, pinned, null, time.GetUtcNow()), ct);
        return await FindAsync(id, ct);
    }

    public async Task SetArchivedAsync(Guid id, bool archived, CancellationToken ct)
    {
        var artifact = await FindAsync(id, ct);
        await CommitChangeAsync(artifact, new ArtifactChanged(id, null, null, archived, time.GetUtcNow()), ct);
    }

    /// <summary>Deletes an archived artifact with its versions and files (spec 02 §3: hard delete only for archived rows).</summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var artifact = await FindAsync(id, ct);
        if (artifact.ArchivedAt is null)
        {
            throw OtomoException.Conflict("artifact_not_archived", "Archive the artifact before deleting it.");
        }
        var data = new { artifactId = artifact.Id, agentId = artifact.AgentId, threadId = artifact.ThreadId };
        await harness.CommitAsync(tx =>
        {
            tx.Project(new ArtifactDeleted(id));
            tx.Emit(RuntimeTopics.Workspace, ArtifactEvents.Deleted, data);
            if (artifact.ThreadId is { } threadId)
            {
                tx.Emit(RuntimeTopics.Thread(threadId), ArtifactEvents.Deleted, data);
            }
        }, ct);
    }

    private async Task CommitChangeAsync(Artifact artifact, ArtifactChanged change, CancellationToken ct)
    {
        var number = await db.ArtifactVersions.AsNoTracking().Where(v => v.Id == artifact.CurrentVersionId).Select(v => v.Number).FirstOrDefaultAsync(ct);
        var data = new ArtifactEventData(artifact.Id, artifact.CurrentVersionId, number, change.Title ?? artifact.Title, artifact.Kind, artifact.AgentId, artifact.ThreadId);
        await harness.CommitAsync(tx =>
        {
            tx.Project(change);
            tx.Emit(RuntimeTopics.Workspace, ArtifactEvents.Updated, data);
            if (artifact.ThreadId is { } threadId)
            {
                tx.Emit(RuntimeTopics.Thread(threadId), ArtifactEvents.Updated, data);
            }
        }, ct);
    }

    /// <summary>A file of a version by its path in the version (exact match).</summary>
    public static ArtifactFile FileAt(ArtifactVersion version, string path)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal))
            ?? throw OtomoException.NotFound("file_not_found", "The version has no such file.");
    }

    public Task<(FileObject File, Stream Content)> OpenAsync(Guid fileId, CancellationToken ct) => files.OpenAsync(fileId, ct);

    /// <summary>
    /// Adds a file of the version (its main file unless <paramref name="path"/> names another) to a knowledge base as a
    /// document with <c>SourceKind = Artifact</c>. The document gets its own copy of the file, so deleting the artifact
    /// does not take the document's source with it (the blob is shared).
    /// </summary>
    public async Task<KnowledgeDocument> AddToKnowledgeAsync(Guid artifactId, int number, Guid knowledgeBaseId, string? path, CancellationToken ct)
    {
        var (artifact, version) = await VersionAsync(artifactId, number, ct);
        var source = FileAt(version, string.IsNullOrEmpty(path) ? version.EntryPath : path);
        await knowledge.GetBaseAsync(knowledgeBaseId, ct); // before the copy, so a wrong ID leaves no file behind
        var (file, content) = await files.OpenAsync(source.FileId, ct);
        FileObject copy;
        await using (content)
        {
            copy = await files.CreateAsync(content, file.FileName, file.MimeType, FileOrigin.Knowledge, ct);
        }
        var title = version.Files.Length == 1 || source.Path == version.EntryPath ? artifact.Title : null;
        return await knowledge.AddFileAsync(knowledgeBaseId, copy.Id, title, KnowledgeSourceKind.Artifact, ArtifactPublisher.Url(artifact.Id, version.Number), ct);
    }
}
