using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Outputs;
using Otomo.Server.Skills;

namespace Otomo.Server.Agents;

/// <summary>Overrides for an import, used by templates and by "create from template" with a user-chosen name.</summary>
public sealed record AgentImportOptions(
    string? Name = null,
    string? Slug = null,
    string? Description = null,
    AgentAppearance? Appearance = null,
    string? SourceTemplateKey = null,
    IReadOnlyDictionary<string, Guid>? SecretEnv = null);

public sealed record AgentImportResult(Agent Agent, IReadOnlyList<string> Warnings);

/// <summary>
/// Exports agents as packages and imports packages by resolving names (spec 05 §5.2). Skills are matched by name; an
/// embedded skill that does not exist here is imported (spec 12), and so is an embedded output type (spec 14). Sandbox
/// templates are matched by name to existing items; creating them from the package belongs to spec 09 and is skipped
/// with a warning until then.
/// </summary>
public sealed class AgentPackageService(OtomoDbContext db, AgentService agents, SkillService skillService, OutputTypeService outputTypes)
{
    // Export

    public async Task<AgentPackage> ExportAsync(Guid agentId, bool includeSkills, bool includeTemplate, CancellationToken ct)
    {
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var config = (await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).SingleAsync(ct)).Normalize();

        var refs = config.Model.Fallbacks.Append(config.Model.Primary).Append(config.Approval.AutoApproverModel).OfType<ModelRef>().ToList();
        var connectionIds = refs.Select(r => r.ConnectionId).Distinct().ToArray();
        var kinds = await db.ProviderConnections.AsNoTracking().Where(c => connectionIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Kind, ct);
        ModelRefYaml? Model(ModelRef? r) => r is not null && kinds.TryGetValue(r.ConnectionId, out var kind) ? new ModelRefYaml { ProviderKind = kind, ModelId = r.ModelId } : null;

        var skills = await db.Skills.AsNoTracking().Where(s => config.SkillIds.Contains(s.Id)).ToListAsync(ct);
        var mcpIds = config.McpServers.Select(m => m.McpServerId).ToArray();
        var mcpNames = await db.McpServers.AsNoTracking().Where(m => mcpIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, ct);
        var outputType = config.OutputTypeId is { } outputId ? await db.OutputTypes.AsNoTracking().FirstOrDefaultAsync(o => o.Id == outputId, ct) : null;
        var template = config.Sandbox.TemplateId is { } templateId ? await db.SandboxTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == templateId, ct) : null;
        var delegateSlugs = await db.Agents.AsNoTracking().Where(a => config.Delegation.AllowedAgentIds.Contains(a.Id)).Select(a => a.Slug).ToListAsync(ct);

        var cli = config.Harness.ExternalCli;
        var manifest = new AgentManifest
        {
            Name = agent.Name,
            Slug = agent.Slug,
            Description = agent.Description,
            Appearance = new AppearanceYaml { AvatarSeed = agent.Appearance.ForAgent(agent.Id).AvatarSeed, Color = agent.Appearance.Color },
            Model = new ModelYaml
            {
                Primary = Model(config.Model.Primary),
                Fallbacks = [.. config.Model.Fallbacks.Select(Model).OfType<ModelRefYaml>()],
                Temperature = config.Model.Temperature,
                MaxOutputTokens = config.Model.MaxOutputTokens,
                ReasoningEffort = config.Model.ReasoningEffort,
            },
            Harness = new HarnessYaml
            {
                Kind = config.Harness.Kind,
                ExternalCli = cli is null ? null : new ExternalCliYaml
                {
                    Cli = cli.Cli,
                    Model = cli.Model,
                    CliVersion = cli.CliVersion,
                    Auth = cli.Auth,
                    PermissionMode = cli.PermissionMode,
                    ExtraArgs = [.. cli.ExtraArgs],
                },
            },
            Tools = new ToolsYaml { EnabledBuiltins = [.. config.Tools.EnabledBuiltins], Overrides = new(config.Tools.Overrides) },
            Skills = [.. skills.Select(s => s.Name).Order(StringComparer.Ordinal)],
            McpServers = [.. config.McpServers.Where(m => mcpNames.ContainsKey(m.McpServerId))
                .Select(m => new McpYaml { Name = mcpNames[m.McpServerId], AllowedTools = m.AllowedTools?.ToList() })],
            Knowledge = new KnowledgeYaml
            {
                AutoRetrieve = config.Knowledge.AutoRetrieve,
                AutoRetrieveTopK = config.Knowledge.AutoRetrieveTopK,
                AllowWrite = config.Knowledge.AllowWrite,
            },
            OutputType = outputType?.Name,
            Sandbox = new SandboxYaml
            {
                Enabled = config.Sandbox.Enabled,
                Template = template?.Name,
                Resources = new ResourcesYaml
                {
                    CpuLimit = config.Sandbox.Resources.CpuLimit,
                    MemoryMb = config.Sandbox.Resources.MemoryMb,
                    DiskGb = config.Sandbox.Resources.DiskGb,
                    PidsLimit = config.Sandbox.Resources.PidsLimit,
                },
                IdleSuspendMinutes = config.Sandbox.IdleSuspendMinutes,
                SecretEnv = config.Sandbox.SecretEnv.Count > 0 ? [.. config.Sandbox.SecretEnv.Keys.Order(StringComparer.Ordinal)] : null,
            },
            Browser = new BrowserYaml { Mode = config.Browser.Mode },
            Approval = new ApprovalYaml
            {
                Mode = config.Approval.Mode,
                Allow = [.. config.Approval.Allow],
                Block = [.. config.Approval.Block],
                AutoApproverModel = Model(config.Approval.AutoApproverModel),
                TimeoutMinutes = config.Approval.TimeoutMinutes,
            },
            Context = new ContextYaml
            {
                CompactAtPercent = config.Context.CompactAtPercent,
                KeepRecentTurns = config.Context.KeepRecentTurns,
                MaxToolResultChars = config.Context.MaxToolResultChars,
            },
            Limits = new LimitsYaml { MaxSteps = config.Limits.MaxSteps, MaxDurationMinutes = config.Limits.MaxDurationMinutes, MaxCostUsd = config.Limits.MaxCostUsd },
            Delegation = new DelegationYaml { Enabled = config.Delegation.Enabled, AllowedAgents = [.. delegateSlugs.Order(StringComparer.Ordinal)], MaxDepth = config.Delegation.MaxDepth },
            WorkspaceControl = new WorkspaceControlYaml { Enabled = config.WorkspaceControl.Enabled },
            Variables = new(config.Variables),
        };

        var embeddedSkills = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        if (includeSkills)
        {
            // Built-in skills exist on every server; the others travel with all their files.
            foreach (var skill in skills.Where(s => s.Source != SkillSource.BuiltIn))
            {
                var archive = await skillService.ReadArchiveAsync(skill, ct);
                embeddedSkills[skill.Name] = archive.Files.ToDictionary(f => f.Key, f => f.Value.Content, StringComparer.Ordinal);
            }
        }
        return new AgentPackage
        {
            Manifest = manifest,
            Instructions = config.Instructions,
            Skills = embeddedSkills,
            OutputType = outputType is { IsBuiltIn: false }
                ? new OutputTypeYaml { Name = outputType.Name, Kind = outputType.Kind, Description = outputType.Description, Contract = outputType.Contract, JsonSchema = outputType.JsonSchema }
                : null,
            SandboxTemplate = includeTemplate && template is { IsBuiltIn: false }
                ? new SandboxTemplateYaml
                {
                    Name = template.Name,
                    Description = template.Description,
                    BaseImage = template.BaseImage,
                    DockerfileFragment = template.DockerfileFragment,
                    SetupScript = template.SetupScript,
                    StartupScript = template.StartupScript,
                    EnvVars = new(template.EnvVars),
                    Repos = [.. template.Repos.Select(r => new RepoYaml { Url = r.Url, Branch = r.Branch, Path = r.Path })],
                }
                : null,
        };
    }

    // Import

    public async Task<AgentImportResult> ImportAsync(AgentPackage package, AgentImportOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(options);
        var m = package.Manifest;
        var (config, warnings) = await BuildConfigAsync(package, options.SecretEnv, ct);

        var name = options.Name ?? m.Name;
        // A name chosen at import time (templates, renamed imports) names the slug too; otherwise the package's slug is kept.
        var slugBase = options.Name is null && m.Slug is { } s && AgentService.IsValidSlug(s) ? s : AgentService.Slugify(name);
        var slug = options.Slug is not null
            ? await agents.RequireFreeSlugAsync(options.Slug, null, ct)
            : await agents.UniqueSlugAsync(slugBase, null, ct);
        var appearance = PackageAppearance(m, warnings);
        if (options.Appearance is { } chosen)
        {
            // A look chosen at import time (the new-agent flow) wins; without a seed of its own it keeps the package's.
            appearance = chosen.AvatarSeed is null ? chosen with { AvatarSeed = appearance.AvatarSeed } : chosen;
        }
        var agent = await agents.CreateAsync(new AgentDraft(
            name, slug, options.Description ?? m.Description ?? "", appearance, config, options.SourceTemplateKey,
            options.SourceTemplateKey is null ? "Imported from a package" : $"Created from template {options.SourceTemplateKey}"), ct);
        return new AgentImportResult(agent, warnings);
    }

    /// <summary>
    /// The appearance a package describes (spec 23 §4.1): its seed and color, and the emoji of older packages. An invalid
    /// seed is dropped with a warning, so the agent gets the face of its own ID.
    /// </summary>
    internal static AgentAppearance PackageAppearance(AgentManifest m, List<string>? warnings = null)
    {
        var seed = m.Appearance?.AvatarSeed;
        if (seed is not null && !AgentService.IsValidAvatarSeed(seed))
        {
            warnings?.Add("The package's avatar seed is not valid; the agent gets a face of its own.");
            seed = null;
        }
        return new AgentAppearance
        {
            Emoji = m.Appearance?.Emoji ?? new AgentAppearance().Emoji,
            Color = m.Appearance?.Color ?? new AgentAppearance().Color,
            AvatarSeed = seed,
        };
    }

    /// <summary>
    /// Saves the package's configuration as a new version of an existing agent (spec 20 §6.5, workspace import with
    /// <c>overwrite=true</c>); names are resolved as for a new agent. Name, slug and appearance stay.
    /// </summary>
    public async Task<IReadOnlyList<string>> UpdateFromPackageAsync(
        Agent agent, AgentPackage package, string changeNote, IReadOnlyDictionary<string, Guid>? secretEnv, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(package);
        var (config, warnings) = await BuildConfigAsync(package, secretEnv, ct);
        agent.Description = package.Manifest.Description ?? agent.Description;
        await agents.SaveConfigAsync(agent, config, changeNote, ct);
        return warnings;
    }

    /// <summary>
    /// The package's configuration with its names resolved here, validated (<c>422</c> on errors), and the warnings.
    /// <paramref name="secretEnv"/> are the agent's secret variables resolved by a workspace import (spec 32 §6.6); without
    /// it, the package's variable names are dropped with a warning.
    /// </summary>
    private async Task<(AgentConfig Config, List<string> Warnings)> BuildConfigAsync(
        AgentPackage package, IReadOnlyDictionary<string, Guid>? secretEnv, CancellationToken ct)
    {
        var m = package.Manifest;
        var warnings = new List<string>();
        if (secretEnv is null && m.Sandbox?.SecretEnv is { Count: > 0 } secretNames)
        {
            warnings.Add($"The agent's secret variables ({string.Join(", ", secretNames)}) are not part of the package; set them again under Sandbox & browser.");
        }
        var defaults = new AgentConfig();

        var primary = await ResolveModelAsync(m.Model?.Primary, "primary model", warnings, ct);
        var fallbacks = new List<ModelRef>();
        foreach (var fallback in m.Model?.Fallbacks ?? [])
        {
            if (await ResolveModelAsync(fallback, "fallback model", warnings, ct) is { } resolved)
            {
                fallbacks.Add(resolved);
            }
        }
        var approver = await ResolveModelAsync(m.Approval?.AutoApproverModel, "auto-approver model", warnings, ct);

        var skillIds = new List<Guid>();
        foreach (var skillName in (m.Skills ?? []).Distinct(StringComparer.Ordinal))
        {
            var existing = await db.Skills.AsNoTracking().Where(s => s.Name == skillName).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            if (existing is { } id)
            {
                skillIds.Add(id);
                if (package.Skills.ContainsKey(skillName))
                {
                    warnings.Add($"Skill '{skillName}' already exists here; the existing skill is used instead of the embedded one.");
                }
            }
            else if (package.Skills.TryGetValue(skillName, out var embedded))
            {
                if (await ImportSkillAsync(skillName, embedded, warnings, ct) is { } imported)
                {
                    skillIds.Add(imported);
                }
            }
            else
            {
                warnings.Add($"Skill '{skillName}' does not exist here; it was left out.");
            }
        }

        var bindings = new List<McpBinding>();
        foreach (var mcp in m.McpServers ?? [])
        {
            var id = await db.McpServers.AsNoTracking().Where(s => s.Name == mcp.Name).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            if (id is null)
            {
                warnings.Add($"MCP server '{mcp.Name}' does not exist here; add it and attach it in the agent's settings.");
            }
            else
            {
                bindings.Add(new McpBinding(id.Value, mcp.AllowedTools?.ToArray()));
            }
        }

        Guid? outputTypeId = null;
        if (!string.IsNullOrWhiteSpace(m.OutputType))
        {
            outputTypeId = await db.OutputTypes.AsNoTracking().Where(o => o.Name == m.OutputType).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
            if (outputTypeId is null && package.OutputType is { } embedded && embedded.Name == m.OutputType)
            {
                outputTypeId = await ImportOutputTypeAsync(embedded, warnings, ct);
            }
            else if (outputTypeId is null)
            {
                warnings.Add($"Output type '{m.OutputType}' does not exist here; none is set.");
            }
            else if (package.OutputType?.Name == m.OutputType)
            {
                warnings.Add($"Output type '{m.OutputType}' already exists here; the existing one is used.");
            }
        }

        Guid? templateId = null;
        if (!string.IsNullOrWhiteSpace(m.Sandbox?.Template))
        {
            var templateName = m.Sandbox.Template;
            templateId = await db.SandboxTemplates.AsNoTracking().Where(t => t.Name == templateName).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
            if (templateId is null)
            {
                warnings.Add($"Sandbox template '{templateName}' does not exist here; the workspace default template is used.");
            }
        }

        var delegates = new List<Guid>();
        foreach (var delegateSlug in m.Delegation?.AllowedAgents ?? [])
        {
            var id = await db.Agents.AsNoTracking().Where(a => a.Slug == delegateSlug).Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct);
            if (id is null)
            {
                warnings.Add($"Delegation target '{delegateSlug}' does not exist here; it was removed from the allow list.");
            }
            else
            {
                delegates.Add(id.Value);
            }
        }

        ExternalCliConfig? cli = null;
        if (m.Harness?.ExternalCli is { } c)
        {
            var auth = c.Auth;
            if (auth == ExternalCliAuth.ApiKey)
            {
                // Secrets are never exported; the user picks the key again.
                warnings.Add("The external CLI used an API key, which is not part of the package; it now uses the CLI's default account. Set the API key in the agent's settings to switch back.");
                auth = ExternalCliAuth.Account;
            }
            cli = new ExternalCliConfig
            {
                Cli = c.Cli,
                Model = c.Model,
                CliVersion = c.CliVersion,
                Auth = auth,
                PermissionMode = c.PermissionMode,
                ExtraArgs = [.. c.ExtraArgs ?? []],
            };
        }

        var resources = m.Sandbox?.Resources;
        var config = new AgentConfig
        {
            Instructions = package.Instructions,
            Variables = m.Variables ?? [],
            Model = new ModelSelection
            {
                Primary = primary,
                Fallbacks = [.. fallbacks],
                Temperature = m.Model?.Temperature,
                MaxOutputTokens = m.Model?.MaxOutputTokens,
                ReasoningEffort = m.Model?.ReasoningEffort ?? defaults.Model.ReasoningEffort,
            },
            Harness = new HarnessConfig { Kind = m.Harness?.Kind ?? HarnessKind.Native, ExternalCli = cli },
            Tools = new ToolSettings
            {
                EnabledBuiltins = m.Tools?.EnabledBuiltins?.ToArray() ?? defaults.Tools.EnabledBuiltins,
                Overrides = m.Tools?.Overrides ?? [],
            },
            SkillIds = [.. skillIds],
            McpServers = [.. bindings],
            Knowledge = new KnowledgeSettings
            {
                AutoRetrieve = m.Knowledge?.AutoRetrieve ?? defaults.Knowledge.AutoRetrieve,
                AutoRetrieveTopK = m.Knowledge?.AutoRetrieveTopK ?? defaults.Knowledge.AutoRetrieveTopK,
                AllowWrite = m.Knowledge?.AllowWrite ?? defaults.Knowledge.AllowWrite,
            },
            OutputTypeId = outputTypeId,
            Sandbox = new SandboxSettings
            {
                Enabled = m.Sandbox?.Enabled ?? defaults.Sandbox.Enabled,
                TemplateId = templateId,
                Resources = new SandboxResources
                {
                    CpuLimit = resources?.CpuLimit ?? defaults.Sandbox.Resources.CpuLimit,
                    MemoryMb = resources?.MemoryMb ?? defaults.Sandbox.Resources.MemoryMb,
                    DiskGb = resources?.DiskGb,
                    PidsLimit = resources?.PidsLimit ?? defaults.Sandbox.Resources.PidsLimit,
                },
                IdleSuspendMinutes = m.Sandbox?.IdleSuspendMinutes ?? defaults.Sandbox.IdleSuspendMinutes,
                SecretEnv = secretEnv is null ? [] : new Dictionary<string, Guid>(secretEnv, StringComparer.Ordinal),
            },
            Browser = new BrowserSettings { Mode = m.Browser?.Mode ?? defaults.Browser.Mode },
            Approval = new ApprovalPolicy
            {
                Mode = m.Approval?.Mode ?? defaults.Approval.Mode,
                Allow = m.Approval?.Allow?.ToArray() ?? [],
                Block = m.Approval?.Block?.ToArray() ?? [],
                AutoApproverModel = approver,
                TimeoutMinutes = m.Approval?.TimeoutMinutes ?? defaults.Approval.TimeoutMinutes,
            },
            Context = new ContextSettings
            {
                CompactAtPercent = m.Context?.CompactAtPercent ?? defaults.Context.CompactAtPercent,
                KeepRecentTurns = m.Context?.KeepRecentTurns ?? defaults.Context.KeepRecentTurns,
                MaxToolResultChars = m.Context?.MaxToolResultChars ?? defaults.Context.MaxToolResultChars,
            },
            Limits = new RunLimits
            {
                MaxSteps = m.Limits?.MaxSteps ?? defaults.Limits.MaxSteps,
                MaxDurationMinutes = m.Limits?.MaxDurationMinutes ?? defaults.Limits.MaxDurationMinutes,
                MaxCostUsd = m.Limits?.MaxCostUsd,
            },
            Delegation = new DelegationSettings
            {
                Enabled = m.Delegation?.Enabled ?? defaults.Delegation.Enabled,
                AllowedAgentIds = [.. delegates],
                MaxDepth = m.Delegation?.MaxDepth ?? defaults.Delegation.MaxDepth,
            },
            WorkspaceControl = new WorkspaceControlSettings { Enabled = m.WorkspaceControl?.Enabled ?? false },
        };

        var validation = await agents.ValidateAsync(config, ct);
        validation.ThrowIfInvalid();
        warnings.AddRange(validation.Warnings.Select(w => w.Message));
        return (config, warnings);
    }

    /// <summary>The first enabled connection of the kind that lists the model; null (workspace default) with a warning otherwise.</summary>
    /// <summary>Imports a skill embedded in a package (untrusted: validated like any upload); scripts become executable.</summary>
    private async Task<Guid?> ImportSkillAsync(string name, Dictionary<string, byte[]> files, List<string> warnings, CancellationToken ct)
    {
        try
        {
            var archive = SkillArchive.FromFiles(files.ToDictionary(
                f => f.Key, f => new SkillArchiveFile(f.Value, f.Key.StartsWith("scripts/", StringComparison.Ordinal)), StringComparer.Ordinal));
            if (archive.Name != name)
            {
                warnings.Add($"Skill '{name}' in the package is named '{archive.Name}' in its SKILL.md; it was left out.");
                return null;
            }
            var skill = await skillService.StoreAsync(archive, SkillSource.Uploaded, replace: false, ct);
            warnings.Add($"Skill '{name}' was imported from the package.");
            return skill.Id;
        }
        catch (OtomoException ex) when (ex.ErrorCode == "invalid_skill")
        {
            warnings.Add($"Skill '{name}' in the package is not valid ({ex.Message}); it was left out.");
            return null;
        }
    }

    private async Task<ModelRef?> ResolveModelAsync(ModelRefYaml? model, string what, List<string> warnings, CancellationToken ct)
    {
        if (model is null || string.IsNullOrWhiteSpace(model.ModelId))
        {
            return null;
        }
        var connectionId = await db.ModelInfos.AsNoTracking()
            .Where(i => i.ModelId == model.ModelId && !i.Hidden)
            .Join(db.ProviderConnections.Where(c => c.Enabled && c.Kind == model.ProviderKind), i => i.ConnectionId, c => c.Id, (i, c) => c)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct);
        if (connectionId is { } id)
        {
            return new ModelRef(id, model.ModelId);
        }
        warnings.Add(what == "primary model"
            ? $"No {model.ProviderKind} connection here offers {model.ModelId}; the agent uses the workspace default model."
            : $"No {model.ProviderKind} connection here offers the {what} {model.ModelId}; it was left out.");
        return null;
    }

    /// <summary>Creates an embedded custom output type (with the default validation for its kind); a broken one is skipped with a warning.</summary>
    private async Task<Guid?> ImportOutputTypeAsync(OutputTypeYaml embedded, List<string> warnings, CancellationToken ct)
    {
        try
        {
            var validation = new OutputValidation
            {
                Delivery = Core.Outputs.OutputKinds.NeedsArtifactDelivery(embedded.Kind) || embedded.Kind == OutputKind.Custom ? OutputDelivery.Artifact : OutputDelivery.Message,
                ValidateJsonSchema = embedded.Kind == OutputKind.Json && !string.IsNullOrWhiteSpace(embedded.JsonSchema),
            };
            var created = await outputTypes.CreateAsync(
                new OutputTypeSettings(embedded.Name, embedded.Kind, embedded.Description, embedded.Contract, embedded.JsonSchema, null, validation), ct);
            warnings.Add($"Output type '{embedded.Name}' was imported from the package.");
            return created.Id;
        }
        catch (OtomoException ex)
        {
            warnings.Add($"Output type '{embedded.Name}' could not be imported ({ex.Message}); none is set.");
            return null;
        }
    }
}
