using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Runtime.Artifacts;

/// <summary><c>Otomo:Artifacts</c> (spec 14 §8).</summary>
public sealed class ArtifactOptions
{
    public const string Section = "Otomo:Artifacts";

    /// <summary>Files per version (spec 14 §5.1); fixed.</summary>
    public const int MaxFiles = 2000;

    /// <summary>Size of one version, all files together.</summary>
    public int MaxVersionMb { get; set; } = 200;

    public long MaxVersionBytes => (long)Math.Max(1, MaxVersionMb) * 1024 * 1024;
}

/// <summary>An artifact as the runtime needs it to publish a new version.</summary>
public sealed record ArtifactInfo(Guid Id, Guid AgentId, Guid? ThreadId, Guid? OutputTypeId, OutputKind Kind, string Title, int LatestVersionNumber, bool Archived);

/// <summary>A version published by a run, for output validation (spec 14 §5.2).</summary>
public sealed record RunArtifactVersion(Guid ArtifactId, Guid VersionId, int Number, OutputKind Kind, string Title, IReadOnlyList<ArtifactFile> Files);

/// <summary>Artifact data the runtime reads; implemented by the host over its database (workspace-scoped).</summary>
public interface IArtifactStore
{
    Task<ArtifactInfo?> GetAsync(Guid artifactId, CancellationToken ct);

    /// <summary>The versions a run published, oldest first.</summary>
    Task<IReadOnlyList<RunArtifactVersion>> GetPublishedByRunAsync(Guid runId, CancellationToken ct);

    /// <summary>The newest artifact of the thread with this output type (the target of auto-publish, spec 14 §9.1).</summary>
    Task<ArtifactInfo?> FindLatestInThreadAsync(Guid threadId, Guid outputTypeId, CancellationToken ct);
}

/// <summary>A stored file of a version being published; the <see cref="FileId"/> is chosen before the commit creates it.</summary>
public sealed record StoredArtifactFile(string Path, Guid FileId, string BlobHash, string MimeType, long SizeBytes);

/// <summary>
/// Projection change: creates the <see cref="FileObject"/>s, the artifact when it is new, and the version with the next
/// number, and makes it the current version. Applied in the commit of the tool result (or of the run's finish).
/// </summary>
public sealed record ArtifactVersionPublished(
    Guid ArtifactId,
    Guid VersionId,
    Guid AgentId,
    Guid? ThreadId,
    Guid? RunId,
    Guid? OutputTypeId,
    OutputKind Kind,
    string Title,
    IReadOnlyList<StoredArtifactFile> Files,
    string EntryPath,
    JsonElement? Metadata,
    DateTimeOffset At);

/// <summary>Projection change: the PDF preview of a version (spec 14 §5.4).</summary>
public sealed record ArtifactPreviewStored(Guid ArtifactId, Guid VersionId, Guid FileId, string BlobHash, string FileName, long SizeBytes);

/// <summary>Projection change: the user renamed, pinned, archived or restored an artifact (spec 14 §5.5).</summary>
public sealed record ArtifactChanged(Guid ArtifactId, string? Title, bool? Pinned, bool? Archived, DateTimeOffset At);

/// <summary>Projection change: an archived artifact is deleted with its versions and their files (blobs go to the blob GC).</summary>
public sealed record ArtifactDeleted(Guid ArtifactId);

/// <summary>Realtime events about artifacts (spec 14 §7), on the workspace topic and the thread's topic.</summary>
public static class ArtifactEvents
{
    public const string Published = "artifact.published";

    /// <summary>A preview was stored, or the title, pin or archive state changed.</summary>
    public const string Updated = "artifact.updated";

    public const string Deleted = "artifact.deleted";
}

public sealed record ArtifactEventData(Guid ArtifactId, Guid VersionId, int VersionNumber, string Title, OutputKind Kind, Guid AgentId, Guid? ThreadId);

/// <summary>What <c>publish_artifact</c> returns (spec 14 §5.1).</summary>
public sealed record PublishArtifactResult(Guid ArtifactId, int VersionNumber, string Url);

/// <summary>Metadata of a version, stored in <see cref="ArtifactVersion.Metadata"/>.</summary>
public sealed record ArtifactVersionMetadata(string? Description, bool AutoPublished, int SkippedEntries)
{
    /// <summary>For <c>openui</c> versions: the library the program was checked against (spec 27 §4.1).</summary>
    public OpenUiVersionInfo? OpenUi { get; init; }

    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, OtomoJson.Options);
}

/// <summary><c>{ "library": "otomo", "libraryVersion": 1, "langVersion": "1.0" }</c> of an <c>openui</c> version.</summary>
public sealed record OpenUiVersionInfo(string Library, int LibraryVersion, string LangVersion);
