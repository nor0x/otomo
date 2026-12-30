using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Hosting;
using Otomo.Server.Realtime;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Agents;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary>Fields of a new agent; <see cref="Slug"/> null generates one from the name.</summary>
public sealed record AgentDraft(
    string Name,
    string? Slug,
    string Description,
    AgentAppearance Appearance,
    AgentConfig Config,
    string? SourceTemplateKey = null,
    string? ChangeNote = null);

/// <summary>
/// Creates agents and saves their configuration as new versions (spec 05 §6.2, §6.3, §6.5). Every write validates the
/// config first and emits <c>agent.updated</c> after the commit.
/// </summary>
public sealed partial class AgentService(OtomoDbContext db, IOptions<OtomoServerOptions> options, IEventPublisher events, TimeProvider time, SandboxEngine engine,
    Otomo.Runtime.SessionSecrets.IAgentSecretRedaction? secretRedaction = null)
{
    public const int MaxSlugLength = 64;

    /// <summary>Loads what the config references, for validation and requirements.</summary>
    public async Task<AgentReferenceFacts> LoadFactsAsync(AgentConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        var skillIds = config.SkillIds;
        var skills = await db.Skills.AsNoTracking().Where(s => skillIds.Contains(s.Id)).Select(s => new { s.Id, s.Name, s.Manifest }).ToListAsync(ct);
        var mcpIds = config.McpServers.Select(m => m.McpServerId).ToArray();
        var mcps = await db.McpServers.AsNoTracking().Where(m => mcpIds.Contains(m.Id)).Select(m => new { m.Id, m.Name, m.Transport }).ToListAsync(ct);
        var kbIds = config.Knowledge.KnowledgeBaseIds;
        var kbs = await db.KnowledgeBases.AsNoTracking().Where(k => kbIds.Contains(k.Id)).Select(k => k.Id).ToListAsync(ct);
        var outputIds = config.OutputTypeId is { } o ? new[] { o } : [];
        var outputs = await db.OutputTypes.AsNoTracking().Where(t => outputIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Name, t.Kind, HasTemplate = t.TemplateFileId != null }).ToListAsync(ct);
        var templateIds = config.Sandbox.TemplateId is { } t ? new[] { t } : [];
        var templates = await db.SandboxTemplates.AsNoTracking().Where(x => templateIds.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        var agentIds = config.Delegation.AllowedAgentIds;
        var agents = await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).Select(a => a.Id).ToListAsync(ct);
        var secretIds = (config.Harness.ExternalCli?.ApiKeySecretId is { } s ? new[] { s } : []).Concat(config.Sandbox.SecretEnv.Values).Distinct().ToArray();
        var secrets = await db.Secrets.AsNoTracking().Where(x => secretIds.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        var envSecretIds = config.Sandbox.SecretEnv.Values.ToArray();
        var modelKeySecrets = await db.ProviderConnections.AsNoTracking()
            .Where(c => c.ApiKeySecretId != null && envSecretIds.Contains(c.ApiKeySecretId.Value)).Select(c => c.ApiKeySecretId!.Value).ToListAsync(ct);
        var accountIds = config.Harness.ExternalCli?.AccountId is { } acc ? new[] { acc } : [];
        var accounts = await db.CliAccounts.AsNoTracking().Where(x => accountIds.Contains(x.Id)).Select(x => new { x.Id, x.Cli }).ToListAsync(ct);

        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.Workspace.WorkspaceId, ct);
        var defaultModel = workspace?.Settings.DefaultModel;
        var modelRefs = new[] { config.Model.Primary, config.Approval.AutoApproverModel, defaultModel }
            .Concat(config.Model.Fallbacks).OfType<ModelRef>().ToList();
        var connectionIds = modelRefs.Select(m => m.ConnectionId).Distinct().ToArray();
        var connections = await db.ProviderConnections.AsNoTracking().Where(c => connectionIds.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
        var modelIds = modelRefs.Select(m => m.ModelId).Distinct().ToArray();
        var models = await db.ModelInfos.AsNoTracking().Where(m => connectionIds.Contains(m.ConnectionId) && modelIds.Contains(m.ModelId))
            .Select(m => new { m.ConnectionId, m.ModelId, m.SupportsTools, m.SupportsVision, m.Hidden }).ToListAsync(ct);

        return new AgentReferenceFacts
        {
            Skills = skills.ToDictionary(x => x.Id, x => new SkillFacts(x.Name, SkillFacts.ShipsScripts(x.Manifest))),
            McpServers = mcps.ToDictionary(x => x.Id, x => new McpServerFacts(x.Name, x.Transport)),
            KnowledgeBases = kbs.ToHashSet(),
            OutputTypes = outputs.ToDictionary(x => x.Id, x => new OutputTypeFacts(x.Name, x.Kind, x.HasTemplate)),
            SandboxTemplates = templates.ToHashSet(),
            Agents = agents.ToHashSet(),
            Secrets = secrets.ToHashSet(),
            ModelKeySecrets = modelKeySecrets.ToHashSet(),
            CliAccounts = accounts.ToDictionary(x => x.Id, x => x.Cli),
            Connections = connections.ToHashSet(),
            Models = models.ToDictionary(m => new ModelRef(m.ConnectionId, m.ModelId), m => new ModelFacts(m.SupportsTools, m.SupportsVision, m.Hidden)),
            WorkspaceDefaultModel = defaultModel,
            SandboxAvailable = ServerFeatures.SandboxAvailable(options.Value, engine.Current),
        };
    }

    public async Task<AgentValidationResult> ValidateAsync(AgentConfig config, CancellationToken ct) =>
        AgentConfigValidator.Validate(config, await LoadFactsAsync(config, ct));

    /// <summary>Creates the agent with version 1. Throws <c>invalid_config</c> (422) or <c>slug_taken</c> (409).</summary>
    public async Task<Agent> CreateAsync(AgentDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var config = draft.Config.Normalize();
        (await ValidateAsync(config, ct)).ThrowIfInvalid();
        var name = RequireName(draft.Name);
        var slug = draft.Slug is { } requested
            ? await RequireFreeSlugAsync(requested, null, ct)
            : await UniqueSlugAsync(Slugify(name), null, ct);

        var agent = new Agent
        {
            Name = name,
            Slug = slug,
            Description = (draft.Description ?? "").Trim(),
            Appearance = ValidateAppearance(draft.Appearance),
            HarnessKind = config.Harness.Kind,
            SourceTemplateKey = draft.SourceTemplateKey,
        };
        var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = config, ChangeNote = Trim(draft.ChangeNote), CreatedByUserId = db.Workspace.UserId };
        agent.CurrentVersionId = version.Id;
        db.Agents.Add(agent);
        db.AgentVersions.Add(version);
        db.AgentRuntimeStates.Add(new AgentRuntimeState { AgentId = agent.Id, UpdatedAt = time.GetUtcNow() });
        EnsureSandbox(agent, config, null);
        await db.SaveChangesAsync(ct);
        await PublishUpdatedAsync(agent, ct);
        return agent;
    }

    /// <summary>
    /// Saves a new version and moves the agent to it in one transaction. <paramref name="agent"/> must be tracked;
    /// the caller has checked If-Match, so a concurrent save fails with 412.
    /// </summary>
    public async Task<AgentVersion> SaveConfigAsync(Agent agent, AgentConfig config, string? changeNote, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        config = config.Normalize();
        (await ValidateAsync(config, ct)).ThrowIfInvalid();
        var last = await db.AgentVersions.Where(v => v.AgentId == agent.Id).MaxAsync(v => (int?)v.Number, ct) ?? 0;
        var previous = await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct);
        var version = new AgentVersion { AgentId = agent.Id, Number = last + 1, Config = config, ChangeNote = Trim(changeNote), CreatedByUserId = db.Workspace.UserId };
        db.AgentVersions.Add(version);
        agent.CurrentVersionId = version.Id;
        agent.HarnessKind = config.Harness.Kind;
        var sandbox = agent.SandboxId is { } sandboxId ? await db.Sandboxes.FirstOrDefaultAsync(x => x.Id == sandboxId, ct) : null;
        EnsureSandbox(agent, config, sandbox);
        await db.SaveChangesAsync(ct);
        if (previous is null || !SameSecretEnv(previous.Normalize().Sandbox.SecretEnv, config.Sandbox.SecretEnv))
        {
            ForgetSecretEnv(agent.Id);
        }
        await PublishUpdatedAsync(agent, ct);
        return version;
    }

    /// <summary>Ends the redaction registrations of the agent's secret variables (spec 32 §6.5): saved or deleted.</summary>
    public void ForgetSecretEnv(Guid agentId) => secretRedaction?.ForgetAgent(agentId);

    private static bool SameSecretEnv(Dictionary<string, Guid> a, Dictionary<string, Guid> b) =>
        a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var id) && id == e.Value);

    public async Task PublishUpdatedAsync(Agent agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        await events.PublishAsync(Topics.Workspace, "agent.updated", new { agentId = agent.Id, currentVersionId = agent.CurrentVersionId }, ct);
    }

    /// <summary>
    /// Creates the sandbox row when the sandbox gets enabled (spec 05 §6.3); provisioning is lazy (spec 09).
    /// A sandbox that was never provisioned follows the config's template and resources. Disabling keeps the row and
    /// its volume.
    /// </summary>
    private void EnsureSandbox(Agent agent, AgentConfig config, Sandbox? existing)
    {
        if (!config.Sandbox.Enabled)
        {
            return;
        }
        var templateId = config.Sandbox.TemplateId ?? WellKnownIds.DefaultSandboxTemplate;
        if (existing is null)
        {
            var sandbox = new Sandbox { AgentId = agent.Id, TemplateId = templateId, Resources = config.Sandbox.Resources };
            sandbox.VolumeName = $"otomo-sbx-{sandbox.Id:N}";
            db.Sandboxes.Add(sandbox);
            agent.SandboxId = sandbox.Id;
        }
        else if (existing.Status == SandboxStatus.None)
        {
            existing.TemplateId = templateId;
            existing.Resources = config.Sandbox.Resources;
        }
    }

    // Names, slugs, appearance

    public static string RequireName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length is 0 or > 100)
        {
            throw OtomoException.Validation("invalid_name", "The name must have 1 to 100 characters.");
        }
        return trimmed;
    }

    public static bool IsValidSlug(string slug) => SlugPattern().IsMatch(slug);

    /// <summary>Lowercase ASCII letters, digits and dashes from <paramref name="name"/>; <c>agent</c> when nothing is left.</summary>
    public static string Slugify(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = name.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder();
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            var lower = char.ToLowerInvariant(c);
            builder.Append(lower is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? lower : '-');
        }
        var slug = DashRuns().Replace(builder.ToString(), "-").Trim('-');
        if (slug.Length > MaxSlugLength - 4)
        {
            slug = slug[..(MaxSlugLength - 4)].TrimEnd('-');
        }
        return slug.Length < 2 ? "agent" : slug;
    }

    /// <summary><paramref name="baseSlug"/>, or with <c>-2</c>, <c>-3</c>, ... when taken.</summary>
    public async Task<string> UniqueSlugAsync(string baseSlug, Guid? exceptAgentId, CancellationToken ct)
    {
        var taken = (await db.Agents.AsNoTracking()
                .Where(a => (a.Slug == baseSlug || a.Slug.StartsWith(baseSlug + "-")) && a.Id != exceptAgentId)
                .Select(a => a.Slug).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        if (!taken.Contains(baseSlug))
        {
            return baseSlug;
        }
        for (var n = 2; ; n++)
        {
            var candidate = $"{baseSlug}-{n}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    public async Task<string> RequireFreeSlugAsync(string slug, Guid? exceptAgentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slug);
        if (!IsValidSlug(slug))
        {
            throw OtomoException.Validation("invalid_slug", "The slug must have 2 to 64 lowercase letters, digits or dashes.");
        }
        if (await db.Agents.AnyAsync(a => a.Slug == slug && a.Id != exceptAgentId, ct))
        {
            throw OtomoException.Conflict("slug_taken", $"Another agent already uses the slug '{slug}'.");
        }
        return slug;
    }

    public static AgentAppearance ValidateAppearance(AgentAppearance? appearance)
    {
        appearance ??= new AgentAppearance();
        var emoji = string.IsNullOrWhiteSpace(appearance.Emoji) ? new AgentAppearance().Emoji : appearance.Emoji.Trim();
        if (emoji.Length > 16)
        {
            throw OtomoException.Validation("invalid_appearance", "The emoji must be one emoji.");
        }
        var color = string.IsNullOrWhiteSpace(appearance.Color) ? new AgentAppearance().Color : appearance.Color.Trim();
        if (!HexColor().IsMatch(color))
        {
            throw OtomoException.Validation("invalid_appearance", "The color must be a hex color such as #6366f1.");
        }
        if (appearance.AvatarSeed is { } seed && !IsValidAvatarSeed(seed))
        {
            throw new OtomoException("invalid_avatar_seed",
                "The avatar seed must be 1 to 64 letters, digits, dots, underscores or dashes.");
        }
        return appearance with { Emoji = emoji, Color = color.ToLowerInvariant() };
    }

    /// <summary>An avatar seed the server accepts (spec 23 §4.1); the SPA checks the same pattern.</summary>
    public static bool IsValidAvatarSeed(string? seed) => seed is not null && AvatarSeedPattern().IsMatch(seed);

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[a-z0-9-]{2,64}$")]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex AvatarSeedPattern();

    [GeneratedRegex("-{2,}")]
    private static partial Regex DashRuns();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();
}
