namespace Otomo.Core.Entities;

/// <summary>Table <c>sandboxes</c>: one per agent in v1. The sandboxd token lives in DataDir, never here.</summary>
public class Sandbox : WorkspaceEntity
{
    public Guid AgentId { get; set; }
    public Guid TemplateId { get; set; }

    /// <summary>Hash of the template content it was built from.</summary>
    public string TemplateRevision { get; set; } = "";
    public SandboxProviderKind ProviderKind { get; set; } = SandboxProviderKind.Docker;

    /// <summary>Container ID; an optimization, never trusted without reconciling.</summary>
    public string? ProviderRef { get; set; }
    public string? ImageTag { get; set; }
    public string VolumeName { get; set; } = "";
    public SandboxStatus Status { get; set; } = SandboxStatus.None;
    public int? HostPort { get; set; }
    public SandboxResources Resources { get; set; } = new();
    public DateTimeOffset? LastActiveAt { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastErrorMessage { get; set; }
}

/// <summary>Table <c>sandbox_templates</c>. Built-ins are read-only (copy to edit).</summary>
public class SandboxTemplate : WorkspaceEntity, IConcurrencyStamped
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string BaseImage { get; set; } = "";
    public string? DockerfileFragment { get; set; }
    public string? SetupScript { get; set; }
    public string? StartupScript { get; set; }
    public Dictionary<string, string> EnvVars { get; set; } = [];

    /// <summary>Environment variable name → secret ID.</summary>
    public Dictionary<string, Guid> SecretEnvVars { get; set; } = [];
    public TemplateRepo[] Repos { get; set; } = [];

    /// <summary>SHA-256 of the canonical JSON of the fields above; recomputed on save.</summary>
    public string Revision { get; set; } = "";
    public bool IsBuiltIn { get; set; }
    public int ConcurrencyStamp { get; set; }
}
