using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.References;

namespace Otomo.Server.Sandboxes;

/// <summary>A secret env var of a template: an existing secret (<c>SecretId</c>) or a new value stored as a secret (<c>Value</c>).</summary>
public sealed record TemplateSecretInput(Guid? SecretId = null, [property: StringLength(10_000)] string? Value = null);

/// <summary>A repo to clone on first setup; <c>Token</c> stores a new credential, <c>SecretId</c> keeps or picks one.</summary>
public sealed record TemplateRepoInput(
    [property: Required, StringLength(500, MinimumLength = 1)] string Url,
    [property: StringLength(200)] string? Branch = null,
    [property: StringLength(300)] string? Path = null,
    Guid? SecretId = null,
    [property: StringLength(10_000)] string? Token = null);

public sealed record SandboxTemplateRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Name,
    [property: StringLength(500)] string? Description = null,
    [property: StringLength(200)] string? BaseImage = null,
    [property: StringLength(20_000)] string? DockerfileFragment = null,
    [property: StringLength(100_000)] string? SetupScript = null,
    [property: StringLength(100_000)] string? StartupScript = null,
    Dictionary<string, string>? EnvVars = null,
    Dictionary<string, TemplateSecretInput>? SecretEnvVars = null,
    TemplateRepoInput[]? Repos = null);

public sealed record TemplateSecretDto(string Name, Guid SecretId, string? SecretName, string? Hint);

public sealed record TemplateRepoDto(string Url, string? Branch, string Path, Guid? SecretId, bool HasCredential);

public sealed record SandboxTemplateDto(
    Guid Id,
    string Name,
    string Description,
    string BaseImage,
    string? DockerfileFragment,
    string? SetupScript,
    string? StartupScript,
    IReadOnlyDictionary<string, string> EnvVars,
    IReadOnlyList<TemplateSecretDto> SecretEnvVars,
    IReadOnlyList<TemplateRepoDto> Repos,
    string Revision,
    string ImageTag,
    bool IsBuiltIn,
    int SandboxCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Sandbox templates (spec 09 SB-09): CRUD with revision hashing; built-ins are read-only.</summary>
public sealed partial class SandboxTemplateService(OtomoDbContext db, ISecretStore secrets, ReferenceGuard references)
{
    public const int MaxRepos = 20;
    public const int MaxEnvVars = 100;

    public async Task<IReadOnlyList<SandboxTemplateDto>> ListAsync(CancellationToken ct)
    {
        var templates = await db.SandboxTemplates.AsNoTracking().OrderByDescending(t => t.IsBuiltIn).ThenBy(t => t.Name).ToListAsync(ct);
        var result = new List<SandboxTemplateDto>();
        foreach (var template in templates)
        {
            result.Add(await ToDtoAsync(template, ct));
        }
        return result;
    }

    public async Task<SandboxTemplate> FindAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.SandboxTemplates : db.SandboxTemplates.AsNoTracking();
        return await query.FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw OtomoException.NotFound("template_not_found", "The sandbox template does not exist.");
    }

    public async Task<SandboxTemplate> CreateAsync(SandboxTemplateRequest request, string defaultBaseImage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var template = new SandboxTemplate();
        await ApplyAsync(template, request, defaultBaseImage, ct);
        db.SandboxTemplates.Add(template);
        await db.SaveChangesAsync(ct);
        return template;
    }

    public async Task<SandboxTemplate> UpdateAsync(SandboxTemplate template, SandboxTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(request);
        RequireEditable(template);
        var before = OwnedSecretIds(template);
        await ApplyAsync(template, request, template.BaseImage, ct);
        await db.SaveChangesAsync(ct);
        await DeleteUnusedOwnedSecretsAsync(template, before, ct);
        return template;
    }

    public async Task DeleteAsync(SandboxTemplate template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        RequireEditable(template);
        var usages = (await references.FindAgentsReferencingAsync(ReferencedKind.SandboxTemplate, template.Id, ct)).Select(n => $"agent {n}").ToList();
        var sandboxCount = await db.Sandboxes.CountAsync(s => s.TemplateId == template.Id, ct);
        if (sandboxCount > 0)
        {
            usages.Add($"{sandboxCount} sandbox{(sandboxCount == 1 ? "" : "es")}");
        }
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.CurrentWorkspaceId, ct);
        if (workspace?.Settings.DefaultSandboxTemplateId == template.Id)
        {
            usages.Add("the workspace default template");
        }
        if (usages.Count > 0)
        {
            var error = OtomoException.Conflict("in_use", $"This template is used by: {string.Join(", ", usages)}.");
            error.Details["usedBy"] = usages;
            throw error;
        }
        var owned = OwnedSecretIds(template);
        db.SandboxTemplates.Remove(template);
        await db.SaveChangesAsync(ct);
        await DeleteUnusedOwnedSecretsAsync(template, owned, ct);
    }

    /// <summary>An editable copy; secrets are shared by reference.</summary>
    public async Task<SandboxTemplate> CopyAsync(SandboxTemplate source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        var name = $"{source.Name} (copy)";
        for (var i = 2; await db.SandboxTemplates.AnyAsync(t => t.Name == name, ct); i++)
        {
            name = $"{source.Name} (copy {i})";
        }
        var copy = new SandboxTemplate
        {
            Name = name.Length > 100 ? name[..100] : name,
            Description = source.Description,
            BaseImage = source.BaseImage,
            DockerfileFragment = source.DockerfileFragment,
            SetupScript = source.SetupScript,
            StartupScript = source.StartupScript,
            EnvVars = new Dictionary<string, string>(source.EnvVars),
            SecretEnvVars = new Dictionary<string, Guid>(source.SecretEnvVars),
            Repos = [.. source.Repos],
        };
        copy.Revision = copy.ComputeRevision();
        db.SandboxTemplates.Add(copy);
        await db.SaveChangesAsync(ct);
        return copy;
    }

    public async Task<SandboxTemplateDto> ToDtoAsync(SandboxTemplate template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        var secretIds = template.SecretEnvVars.Values.Concat(template.Repos.Where(r => r.SecretId is not null).Select(r => r.SecretId!.Value)).Distinct().ToArray();
        var known = await db.Secrets.AsNoTracking().Where(s => secretIds.Contains(s.Id)).Select(s => new { s.Id, s.Name, s.Hint }).ToDictionaryAsync(s => s.Id, ct);
        var sandboxes = await db.Sandboxes.CountAsync(s => s.TemplateId == template.Id, ct);
        return new SandboxTemplateDto(
            template.Id,
            template.Name,
            template.Description,
            template.BaseImage,
            template.DockerfileFragment,
            template.SetupScript,
            template.StartupScript,
            template.EnvVars,
            [.. template.SecretEnvVars.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => new TemplateSecretDto(e.Key, e.Value, known.GetValueOrDefault(e.Value)?.Name, known.GetValueOrDefault(e.Value)?.Hint))],
            [.. template.Repos.Select(r => new TemplateRepoDto(r.Url, r.Branch, r.Path, r.SecretId, r.SecretId is not null))],
            template.Revision,
            string.IsNullOrWhiteSpace(template.DockerfileFragment) ? template.BaseImage : Sandbox.SandboxNames.TemplateImage(template.Id, template.Revision),
            template.IsBuiltIn,
            sandboxes,
            template.CreatedAt,
            template.UpdatedAt);
    }

    private static void RequireEditable(SandboxTemplate template)
    {
        if (template.IsBuiltIn)
        {
            throw OtomoException.Conflict("template_read_only", "Built-in templates cannot be changed. Copy it to make your own.");
        }
    }

    private async Task ApplyAsync(SandboxTemplate template, SandboxTemplateRequest request, string defaultBaseImage, CancellationToken ct)
    {
        var name = request.Name.Trim();
        if (name.Length is 0 or > 100)
        {
            throw OtomoException.Validation("invalid_name", "The name must have 1 to 100 characters.");
        }
        if (await db.SandboxTemplates.AnyAsync(t => t.Name == name && t.Id != template.Id, ct))
        {
            throw OtomoException.Conflict("name_taken", $"A template named {name} already exists.");
        }
        var baseImage = string.IsNullOrWhiteSpace(request.BaseImage) ? defaultBaseImage : request.BaseImage.Trim();
        if (!ImagePattern().IsMatch(baseImage))
        {
            throw OtomoException.Validation("invalid_base_image", "The base image must be an image reference such as debian:trixie or ghcr.io/owner/image:tag.");
        }

        var env = request.EnvVars ?? [];
        var secretEnv = request.SecretEnvVars ?? [];
        if (env.Count + secretEnv.Count > MaxEnvVars)
        {
            throw OtomoException.Validation("too_many_env_vars", $"A template can have at most {MaxEnvVars} environment variables.");
        }
        foreach (var key in env.Keys.Concat(secretEnv.Keys))
        {
            RequireEnvName(key);
        }
        if (env.Keys.Intersect(secretEnv.Keys, StringComparer.Ordinal).FirstOrDefault() is { } both)
        {
            throw OtomoException.Validation("duplicate_env_var", $"{both} is both a variable and a secret.");
        }
        if (env.Values.Any(v => v.Length > 10_000))
        {
            throw OtomoException.Validation("invalid_env_var", "Environment variable values can have at most 10,000 characters.");
        }
        var repos = request.Repos ?? [];
        if (repos.Length > MaxRepos)
        {
            throw OtomoException.Validation("too_many_repos", $"A template can clone at most {MaxRepos} repos.");
        }

        template.Name = name;
        template.Description = (request.Description ?? "").Trim();
        template.BaseImage = baseImage;
        template.DockerfileFragment = Blank(request.DockerfileFragment);
        template.SetupScript = Blank(request.SetupScript);
        template.StartupScript = Blank(request.StartupScript);
        template.EnvVars = new Dictionary<string, string>(env, StringComparer.Ordinal);

        var secretEnvVars = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (key, input) in secretEnv)
        {
            Guid? current = input.SecretId ?? (template.SecretEnvVars.TryGetValue(key, out var kept) ? kept : null);
            secretEnvVars[key] = await ResolveSecretAsync(template, key, current, input.Value, input.SecretId is not null, ct);
        }
        template.SecretEnvVars = secretEnvVars;

        var resolvedRepos = new List<TemplateRepo>();
        foreach (var repo in repos)
        {
            var url = repo.Url.Trim();
            if (!RepoUrlPattern().IsMatch(url))
            {
                throw OtomoException.Validation("invalid_repo_url", $"{url} is not a git URL (https://, ssh:// or git@host:path).");
            }
            var path = string.IsNullOrWhiteSpace(repo.Path) ? DefaultRepoPath(url) : repo.Path.Trim().TrimEnd('/');
            if (path.StartsWith('/') || path.StartsWith('~') || path.Split('/').Any(p => p is ".." or "." or ""))
            {
                throw OtomoException.Validation("invalid_repo_path", "Repo paths are relative to the workspace and cannot contain '..'.");
            }
            Guid? secretId = repo.SecretId;
            if (!string.IsNullOrEmpty(repo.Token))
            {
                secretId = await ResolveSecretAsync(template, "REPO_" + path, repo.SecretId, repo.Token, repo.SecretId is not null, ct);
            }
            else if (secretId is { } id && !await db.Secrets.AnyAsync(s => s.Id == id, ct))
            {
                throw OtomoException.Validation("secret_not_found", "A repo refers to a secret that does not exist.");
            }
            resolvedRepos.Add(new TemplateRepo(url, string.IsNullOrWhiteSpace(repo.Branch) ? null : repo.Branch.Trim(), path, secretId));
        }
        if (resolvedRepos.GroupBy(r => r.Path, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } clash)
        {
            throw OtomoException.Validation("duplicate_repo_path", $"Two repos clone into {clash.Key}.");
        }
        template.Repos = [.. resolvedRepos];
        template.Revision = template.ComputeRevision();
    }

    /// <summary>A new value updates the template's own secret (or creates one); otherwise the referenced secret must exist.</summary>
    private async Task<Guid> ResolveSecretAsync(SandboxTemplate template, string key, Guid? secretId, string? value, bool explicitlyPicked, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(value))
        {
            if (secretId is { } id && !explicitlyPicked && await IsOwnedAsync(template, id, ct))
            {
                await secrets.UpdateValueAsync(id, value, ct);
                return id;
            }
            var created = await secrets.CreateAsync(await SecretNameAsync(template.Name, key, ct), value, SecretKind.Generic, OwnerDescription(template, key), ct);
            return created.Id;
        }
        if (secretId is not { } existing)
        {
            throw OtomoException.Validation("secret_required", $"{key} needs a secret: pick one or enter a value.");
        }
        if (!await db.Secrets.AnyAsync(s => s.Id == existing, ct))
        {
            throw OtomoException.Validation("secret_not_found", $"The secret of {key} does not exist.");
        }
        return existing;
    }

    private static string OwnerDescription(SandboxTemplate template, string key) => $"Sandbox template {template.Id}: {key}";

    private async Task<bool> IsOwnedAsync(SandboxTemplate template, Guid secretId, CancellationToken ct)
    {
        var prefix = $"Sandbox template {template.Id}:";
        return await db.Secrets.AnyAsync(s => s.Id == secretId && s.Description != null && s.Description.StartsWith(prefix), ct);
    }

    private static HashSet<Guid> OwnedSecretIds(SandboxTemplate template) =>
        [.. template.SecretEnvVars.Values, .. template.Repos.Where(r => r.SecretId is not null).Select(r => r.SecretId!.Value)];

    /// <summary>Secrets this template created and no longer uses are deleted (others keep theirs).</summary>
    private async Task DeleteUnusedOwnedSecretsAsync(SandboxTemplate template, HashSet<Guid> before, CancellationToken ct)
    {
        var still = db.Entry(template).State == EntityState.Detached ? [] : OwnedSecretIds(template);
        foreach (var id in before.Except(still))
        {
            if (await IsOwnedAsync(template, id, ct))
            {
                try
                {
                    await secrets.DeleteAsync(id, ct);
                }
                catch (OtomoException ex) when (ex.ErrorCode == "secret_in_use")
                {
                    // A copy of the template still uses it.
                }
            }
        }
    }

    private async Task<string> SecretNameAsync(string templateName, string key, CancellationToken ct)
    {
        var slug = new StringBuilder();
        foreach (var c in (templateName + "_" + key).ToUpperInvariant())
        {
            slug.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }
        var core = string.Join('_', slug.ToString().Split('_', StringSplitOptions.RemoveEmptyEntries));
        core = core[..Math.Min(core.Length, 80)];
        var name = $"SANDBOX_{core}";
        for (var i = 2; await db.Secrets.AnyAsync(s => s.Name == name, ct); i++)
        {
            name = $"SANDBOX_{core}_{i}";
        }
        return name;
    }

    private static void RequireEnvName(string key)
    {
        if (!EnvNamePattern().IsMatch(key))
        {
            throw OtomoException.Validation("invalid_env_name", $"{key} is not a valid environment variable name.");
        }
        if (key.StartsWith("OTOMO_", StringComparison.OrdinalIgnoreCase))
        {
            throw OtomoException.Validation("reserved_env_name", "Names starting with OTOMO_ are reserved for otomo.");
        }
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string DefaultRepoPath(string url)
    {
        var name = url.TrimEnd('/').Split('/', ':')[^1];
        return name.EndsWith(".git", StringComparison.Ordinal) ? name[..^4] : name;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,99}$")]
    private static partial Regex EnvNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/:@-]{0,199}$")]
    private static partial Regex ImagePattern();

    [GeneratedRegex(@"^(https?://|ssh://|git@[A-Za-z0-9.-]+:)[^\s'""`$\\]+$")]
    private static partial Regex RepoUrlPattern();
}
