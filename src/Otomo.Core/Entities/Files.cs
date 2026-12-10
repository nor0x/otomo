using System.Text.Json;

namespace Otomo.Core.Entities;

/// <summary>Table <c>files</c>: a user-visible file backed by a blob.</summary>
public class FileObject : WorkspaceEntity
{
    /// <summary>SHA-256 hex of the content.</summary>
    public string BlobHash { get; set; } = "";
    public string FileName { get; set; } = "";
    public string MimeType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public FileOrigin Origin { get; set; }
}

/// <summary>Table <c>artifacts</c>.</summary>
public class Artifact : WorkspaceEntity, IArchivable
{
    public Guid AgentId { get; set; }
    public Guid? ThreadId { get; set; }
    public Guid? RunId { get; set; }
    public Guid? OutputTypeId { get; set; }
    public OutputKind Kind { get; set; }
    public string Title { get; set; } = "";
    public Guid CurrentVersionId { get; set; }
    public bool Pinned { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>Table <c>artifact_versions</c>.</summary>
public class ArtifactVersion : ICreatedAt
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ArtifactId { get; set; }
    public int Number { get; set; }
    public ArtifactFile[] Files { get; set; } = [];

    /// <summary>Path of the main file within <see cref="Files"/>.</summary>
    public string EntryPath { get; set; } = "";
    public Guid? PreviewFileId { get; set; }
    public JsonElement? Metadata { get; set; }
    public Guid? CreatedByRunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
