using System.Security.Cryptography;
using System.Text.Json;

namespace Otomo.Core.Entities;

/// <summary>Table <c>sandboxes</c>: one per agent in v1. The sandboxd token lives in DataDir, never here.</summary>
public class Sandbox : WorkspaceEntity
{
    /// <summary>The agent; null for the sandbox of a CLI account (spec 28 §6.6).</summary>
    public Guid? AgentId { get; set; }

    public SandboxPurpose Purpose { get; set; } = SandboxPurpose.Agent;

    /// <summary>Only with <see cref="SandboxPurpose.CliAccount"/>.</summary>
    public Guid? CliAccountId { get; set; }

    /// <summary>Hash of the account mounts of the current container (spec 28 §6.5); null when it has none.</summary>
    public string? MountRevision { get; set; }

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

    /// <summary>
    /// SHA-256 (hex) of the canonical JSON of what goes into a sandbox: base image, Dockerfile fragment, scripts, env vars,
    /// secret env vars and repos. Name and description are left out, so renaming a template does not ask for a rebuild
    /// (spec 09 §9.1). Line endings are normalized; dictionaries are sorted.
    /// </summary>
    public string ComputeRevision()
    {
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var canonical = new
        {
            baseImage = BaseImage.Trim(),
            dockerfileFragment = Text(DockerfileFragment),
            setupScript = Text(SetupScript),
            startupScript = Text(StartupScript),
            envVars = EnvVars.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new[] { e.Key, e.Value }).ToArray(),
            secretEnvVars = SecretEnvVars.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new[] { e.Key, e.Value.ToString() }).ToArray(),
            repos = Repos.Select(r => new { url = r.Url, branch = r.Branch, path = r.Path, secretId = r.SecretId }).ToArray(),
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(canonical);
        return Convert.ToHexStringLower(SHA256.HashData(json));
    }
}
