using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Sandbox;
using Otomo.Server.Agents;
using Otomo.Server.Endpoints;
using Otomo.Server.Home;
using Otomo.Server.Jobs;
using Otomo.Server.Mcp;
using Otomo.Server.Outputs;
using Otomo.Server.Preferences;
using Otomo.Server.Sandboxes;
using Otomo.Server.Skills;
using Otomo.Server.SlashCommands;

namespace Otomo.Server.Workspaces;

/// <summary>What happens (or, in a dry run, would happen) to one item of a package.</summary>
public enum WorkspaceImportAction { Create, Update, Skip, Error }

/// <summary>An item of the package: <c>Kind</c> is agent, skill, outputType, sandboxTemplate, mcpServer, job, slashCommand or preference.</summary>
public sealed record WorkspaceImportItemDto(string Kind, string Name, WorkspaceImportAction Action, IReadOnlyList<string> Messages);

public sealed record WorkspaceItemRefDto(string Kind, string Name);

/// <summary>A secret the package refers to by name that does not exist here; create it and import again with overwrite.</summary>
public sealed record MissingSecretDto(string Name, IReadOnlyList<WorkspaceItemRefDto> UsedBy);

public sealed record WorkspaceImportResultDto(
    bool DryRun, bool Overwrite, IReadOnlyList<WorkspaceImportItemDto> Items, IReadOnlyList<MissingSecretDto> MissingSecrets);

/// <summary>
/// Workspace configuration export and import (spec 20 §6.5, ST-09). Every item goes through the service that owns it, so
/// it is validated exactly like an edit in the UI. Import is idempotent by name: an existing item is skipped, or updated
/// with <c>overwrite</c>. Secret values never leave the server; references travel as secret names and are resolved by
/// name on import. A dry run only looks up names and changes nothing.
/// </summary>
public sealed class WorkspacePackageService(
    OtomoDbContext db,
    TimeProvider time,
    AgentPackageService agentPackages,
    SkillService skills,
    OutputTypeService outputTypes,
    SandboxTemplateService templates,
    McpServerService mcpServers,
    JobManagementService jobs,
    SlashCommandService slashCommands,
    PreferenceService preferences,
    HomePackService homePacks,
    IOptions<SandboxOptions> sandboxOptions)
{
    // Export

    public async Task<WorkspacePackage> ExportAsync(Guid userId, CancellationToken ct)
    {
        var workspace = await db.Workspaces.AsNoTracking().FirstAsync(w => w.Id == db.CurrentWorkspaceId, ct);
        var package = new WorkspacePackage
        {
            Manifest = new WorkspaceManifest(WorkspaceManifest.SchemaV1, time.GetUtcNow(), ServerInfo.Version, workspace.Name),
        };
        var secretNames = await db.Secrets.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        SecretPlaceholder? Placeholder(Guid? id) => id is { } i && secretNames.TryGetValue(i, out var name) ? new SecretPlaceholder(name) : null;
        Dictionary<string, SecretPlaceholder> Placeholders(IEnumerable<KeyValuePair<string, Guid>> map) =>
            map.Select(e => (e.Key, Value: Placeholder(e.Value))).Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value!, StringComparer.Ordinal);

        var agents = await db.Agents.AsNoTracking().Where(a => a.ArchivedAt == null).OrderBy(a => a.Name).ToListAsync(ct);
        foreach (var agent in agents)
        {
            // Skills, output types and templates travel once at workspace level, not inside each agent.
            var exported = await agentPackages.ExportAsync(agent.Id, includeSkills: false, includeTemplate: false, ct);
            package.Agents[agent.Slug] = new AgentPackage { Manifest = exported.Manifest, Instructions = exported.Instructions }.ToZip();
            var secretEnv = await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).FirstOrDefaultAsync(ct) is { } exportedConfig ? exportedConfig.Sandbox.SecretEnv : null;
            if (secretEnv is { Count: > 0 })
            {
                package.AgentSecretEnv[agent.Slug] = Placeholders(secretEnv);
            }
        }

        var skillRows = await db.Skills.AsNoTracking().Where(s => s.Source != SkillSource.BuiltIn).OrderBy(s => s.Name).ToListAsync(ct);
        foreach (var skill in skillRows)
        {
            package.Skills[skill.Name] = (await skills.ExportAsync(skill.Id, ct)).Zip;
        }
        var skillNames = await db.Skills.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        foreach (var type in await db.OutputTypes.AsNoTracking().Where(o => !o.IsBuiltIn).OrderBy(o => o.Name).ToListAsync(ct))
        {
            package.OutputTypes.Add(new OutputTypePackage(
                type.Name, type.Kind, type.Description, type.Contract, type.JsonSchema,
                type.SkillId is { } skillId ? skillNames.GetValueOrDefault(skillId) : null, type.Validation));
        }

        foreach (var template in await db.SandboxTemplates.AsNoTracking().Where(t => !t.IsBuiltIn).OrderBy(t => t.Name).ToListAsync(ct))
        {
            package.SandboxTemplates.Add(new SandboxTemplatePackage(
                template.Name, template.Description, template.BaseImage, template.DockerfileFragment, template.SetupScript, template.StartupScript,
                new(template.EnvVars), Placeholders(template.SecretEnvVars),
                [.. template.Repos.Select(r => new TemplateRepoPackage(r.Url, r.Branch, r.Path, Placeholder(r.SecretId)))]));
        }

        foreach (var server in await db.McpServers.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct))
        {
            var bearer = server.Auth == McpAuth.Bearer && server.SecretHeaders.TryGetValue(McpServerService.BearerHeader, out var bearerId) ? Placeholder(bearerId) : null;
            package.McpServers.Add(new McpServerPackage(
                server.Name, server.Transport, server.Command, server.Args, new(server.Env), Placeholders(server.SecretEnv), server.Url, new(server.Headers),
                Placeholders(server.SecretHeaders.Where(h => !(server.Auth == McpAuth.Bearer && h.Key == McpServerService.BearerHeader))),
                // OAuth tokens belong to this server's authorization; the user signs in again after an import.
                server.Auth, bearer, server.DefaultApproval, server.Enabled));
        }

        var agentSlugs = await db.Agents.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.Slug, ct);
        var outputNames = await db.OutputTypes.AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Name, ct);
        var jobRows = await db.Jobs.AsNoTracking().Where(j => j.ArchivedAt == null).OrderBy(j => j.Name).ToListAsync(ct);
        foreach (var job in jobRows.Where(j => agentSlugs.ContainsKey(j.AgentId)))
        {
            var triggers = await jobs.TriggersAsync(job.Id, ct);
            package.Jobs.Add(new JobPackage(
                job.Name, agentSlugs[job.AgentId], job.Description, job.PromptTemplate, job.ThreadPolicy,
                job.OutputTypeId is { } outputId ? outputNames.GetValueOrDefault(outputId) : null,
                job.ConcurrencyPolicy, job.MaxAttempts, job.TimeoutMinutes, job.Enabled,
                // Webhook tokens are never exported: the import creates a new one.
                [.. triggers.OrderBy(t => t.CreatedAt).Select(t => new JobTriggerPackage(t.Kind, t.CronExpression, t.TimeZone, t.Enabled))]));
        }

        foreach (var command in await db.SlashCommands.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct))
        {
            package.SlashCommands.Add(new SlashCommandPackage(
                command.Name, command.Description, command.PromptTemplate,
                command.AgentId is { } agentId ? agentSlugs.GetValueOrDefault(agentId) : null, command.Enabled));
        }

        foreach (var (pack, files) in await homePacks.PacksForPackageAsync(ct))
        {
            package.HomePacks[pack.Key] = HomePackZip.Write(files);
            if (pack.Kind == HomePackKind.Installed && pack.Source is { } source)
            {
                package.HomePackSources[pack.Key] = source;
            }
        }

        var jobNames = jobRows.ToDictionary(j => j.Id.ToString(), j => j.Name, StringComparer.OrdinalIgnoreCase);
        var agentRefs = agentSlugs.ToDictionary(a => a.Key.ToString(), a => a.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var key in PreferenceSchemas.Keys)
        {
            var stored = await preferences.GetAsync(userId, key, ct);
            if (stored.IsDefault)
            {
                continue;
            }
            var strings = Strings(stored.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var usedAgents = agentRefs.Where(a => strings.Contains(a.Key)).ToDictionary();
            var usedJobs = jobNames.Where(j => strings.Contains(j.Key)).ToDictionary();
            package.Preferences.Add(new PreferencePackage(key, stored.Value, usedAgents.Count > 0 ? usedAgents : null, usedJobs.Count > 0 ? usedJobs : null));
        }
        return package;
    }

    // Import

    public async Task<WorkspaceImportResultDto> ImportAsync(WorkspacePackage package, Guid userId, bool dryRun, bool overwrite, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        var run = new ImportRun(db, dryRun, overwrite);
        await run.LoadSecretsAsync(ct);

        foreach (var (key, zip) in package.Skills.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            await run.ItemAsync("skill", key, ct => ImportSkillAsync(run, zip, ct), ct);
        }
        foreach (var item in package.OutputTypes)
        {
            await run.ItemAsync("outputType", item.Name, ct => ImportOutputTypeAsync(run, item, ct), ct);
        }
        foreach (var item in package.SandboxTemplates)
        {
            await run.ItemAsync("sandboxTemplate", item.Name, ct => ImportTemplateAsync(run, item, ct), ct);
        }
        foreach (var item in package.McpServers)
        {
            await run.ItemAsync("mcpServer", item.Name, ct => ImportMcpServerAsync(run, item, ct), ct);
        }

        var agentPackages = new List<(string Key, AgentPackage Package)>();
        foreach (var (key, zip) in package.Agents.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            try
            {
                using var stream = new MemoryStream(zip);
                agentPackages.Add((key, await AgentPackage.ReadZipAsync(stream, ct)));
            }
            catch (OtomoException ex)
            {
                run.Add("agent", key, WorkspaceImportAction.Error, ex.Message);
            }
        }
        foreach (var (key, agentPackage) in DelegatesFirst(agentPackages))
        {
            var secretEnv = package.AgentSecretEnv.GetValueOrDefault(key);
            await run.ItemAsync("agent", agentPackage.Manifest.Name, ct => ImportAgentAsync(run, key, agentPackage, secretEnv, ct), ct);
        }

        foreach (var item in package.Jobs)
        {
            await run.ItemAsync("job", item.Name, ct => ImportJobAsync(run, item, ct), ct);
        }
        foreach (var item in package.SlashCommands)
        {
            await run.ItemAsync("slashCommand", item.Name, ct => ImportSlashCommandAsync(run, item, userId, ct), ct);
        }
        // Installed packs first: the local pack's designs may use them; the home preference names both.
        foreach (var (key, zip) in package.HomePacks.OrderBy(p => p.Key == HomeRef.LocalKey).ThenBy(p => p.Key, StringComparer.Ordinal))
        {
            await run.ItemAsync("homePack", key, ct => ImportHomePackAsync(run, key, zip, package.HomePackSources.GetValueOrDefault(key), userId, ct), ct);
        }
        foreach (var item in package.Preferences)
        {
            await run.ItemAsync("preference", item.Key, ct => ImportPreferenceAsync(run, item, userId, ct), ct);
        }
        return run.Result();
    }

    private async Task<Outcome> ImportSkillAsync(ImportRun run, byte[] zip, CancellationToken ct)
    {
        using var stream = new MemoryStream(zip);
        var archive = await SkillArchive.ReadZipAsync(stream, ct);
        var existing = await db.Skills.AsNoTracking().FirstOrDefaultAsync(s => s.Name == archive.Name, ct);
        if (existing is { Source: SkillSource.BuiltIn })
        {
            return Outcome.Skip("A built-in skill has this name.");
        }
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        if (!run.DryRun)
        {
            await skills.StoreAsync(archive, SkillSource.Uploaded, replace: true, ct);
        }
        return existing is null ? Outcome.Create() : Outcome.Update();
    }

    private async Task<Outcome> ImportOutputTypeAsync(ImportRun run, OutputTypePackage item, CancellationToken ct)
    {
        var existing = await db.OutputTypes.AsNoTracking().FirstOrDefaultAsync(o => o.Name == item.Name, ct);
        if (existing is { IsBuiltIn: true })
        {
            return Outcome.Skip("A built-in output type has this name.");
        }
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        var messages = new List<string>();
        Guid? skillId = null;
        if (item.Skill is { } skillName)
        {
            skillId = await db.Skills.AsNoTracking().Where(s => s.Name == skillName).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            if (skillId is null && !run.Planned("skill", skillName))
            {
                messages.Add($"Skill '{skillName}' does not exist here; it was left out.");
            }
        }
        if (!run.DryRun)
        {
            Validate(new OutputTypeRequest(item.Name, item.Kind, item.Description, item.Contract, item.JsonSchema, skillId, item.Validation));
            var settings = new OutputTypeSettings(item.Name, item.Kind, item.Description, item.Contract, item.JsonSchema, skillId, item.Validation);
            if (existing is null)
            {
                await outputTypes.CreateAsync(settings, ct);
            }
            else
            {
                await outputTypes.UpdateAsync(existing.Id, settings, existing.ConcurrencyStamp, ct);
            }
        }
        return existing is null ? Outcome.Create(messages) : Outcome.Update(messages);
    }

    private async Task<Outcome> ImportTemplateAsync(ImportRun run, SandboxTemplatePackage item, CancellationToken ct)
    {
        var existing = await db.SandboxTemplates.FirstOrDefaultAsync(t => t.Name == item.Name, ct);
        if (existing is { IsBuiltIn: true })
        {
            return Outcome.Skip("A built-in template has this name.");
        }
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        var messages = new List<string>();
        var secretEnv = run.ResolveAll(item.SecretEnvVars, "sandboxTemplate", item.Name, messages, "secret environment variable");
        var repos = new List<TemplateRepoInput>();
        foreach (var repo in item.Repos ?? [])
        {
            var secretId = repo.Credential is { } credential ? run.Resolve(credential, "sandboxTemplate", item.Name) : null;
            if (repo.Credential is not null && secretId is null)
            {
                messages.Add($"The repo {repo.Url} is cloned without a credential until secret '{repo.Credential.Secret}' exists.");
            }
            repos.Add(new TemplateRepoInput(repo.Url, repo.Branch, repo.Path, secretId));
        }
        if (!run.DryRun)
        {
            var request = new SandboxTemplateRequest(
                item.Name, item.Description, item.BaseImage, item.DockerfileFragment, item.SetupScript, item.StartupScript, item.EnvVars,
                secretEnv.ToDictionary(e => e.Key, e => new TemplateSecretInput(e.Value), StringComparer.Ordinal), [.. repos]);
            Validate(request);
            if (existing is null)
            {
                await templates.CreateAsync(request, sandboxOptions.Value.BaseImage, ct);
            }
            else
            {
                await templates.UpdateAsync(existing, request, ct);
            }
        }
        return existing is null ? Outcome.Create(messages) : Outcome.Update(messages);
    }

    private async Task<Outcome> ImportMcpServerAsync(ImportRun run, McpServerPackage item, CancellationToken ct)
    {
        var existing = await db.McpServers.FirstOrDefaultAsync(s => s.Name == item.Name, ct);
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        var messages = new List<string>();
        var secretEnv = run.ResolveAll(item.SecretEnv, "mcpServer", item.Name, messages, "secret environment variable");
        var secretHeaders = run.ResolveAll(item.SecretHeaders, "mcpServer", item.Name, messages, "secret header");
        var auth = item.Auth;
        Guid? bearer = null;
        if (auth == McpAuth.Bearer)
        {
            bearer = item.BearerToken is { } token ? run.Resolve(token, "mcpServer", item.Name) : null;
            if (bearer is null)
            {
                messages.Add("The bearer token is missing; the server is imported without authentication and disabled.");
                auth = McpAuth.None;
            }
        }
        else if (auth == McpAuth.OAuth)
        {
            messages.Add("Sign in to the server again: OAuth tokens are not part of the package.");
        }
        var missing = secretEnv.Count < (item.SecretEnv?.Count ?? 0) || secretHeaders.Count < (item.SecretHeaders?.Count ?? 0) || (item.Auth == McpAuth.Bearer && bearer is null);
        if (missing && item.Enabled)
        {
            messages.Add("It is disabled until its secrets exist.");
        }
        if (!run.DryRun)
        {
            var request = new McpServerRequest(
                item.Name, item.Transport, item.Command, item.Args, item.Env,
                secretEnv.ToDictionary(e => e.Key, e => new McpSecretInput(e.Value), StringComparer.Ordinal),
                item.Url, item.Headers,
                secretHeaders.ToDictionary(e => e.Key, e => new McpSecretInput(e.Value), StringComparer.OrdinalIgnoreCase),
                auth, bearer is { } b ? new McpSecretInput(b) : null, item.DefaultApproval, item.Enabled && !missing);
            Validate(request);
            if (existing is null)
            {
                await mcpServers.CreateAsync(request, ct);
            }
            else
            {
                await mcpServers.UpdateAsync(existing, request, ct);
            }
        }
        return existing is null ? Outcome.Create(messages) : Outcome.Update(messages);
    }

    private async Task<Outcome> ImportAgentAsync(
        ImportRun run, string key, AgentPackage package, Dictionary<string, SecretPlaceholder>? secretPlaceholders, CancellationToken ct)
    {
        var name = package.Manifest.Name;
        // Spec 32 §6.6: the agent's secret variables by secret name; missing secrets are listed and the variable is left out.
        var messages = new List<string>();
        var secretEnv = run.ResolveAll(secretPlaceholders, "agent", name, messages, "secret variable");
        var existing = await db.Agents.FirstOrDefaultAsync(a => a.Name == name && a.ArchivedAt == null, ct);
        var slug = package.Manifest.Slug ?? key;
        if (existing is not null)
        {
            run.AgentSlugs[slug] = existing.Id;
            if (!run.Overwrite)
            {
                return Outcome.Skip();
            }
            var updateWarnings = run.DryRun ? [] : await agentPackages.UpdateFromPackageAsync(existing, package, "Updated by a workspace import", secretEnv, ct);
            return Outcome.Update([.. messages, .. updateWarnings]);
        }
        if (run.DryRun)
        {
            run.AgentSlugs[slug] = Guid.Empty;
            return Outcome.Create(messages);
        }
        var result = await agentPackages.ImportAsync(package, new AgentImportOptions(SecretEnv: secretEnv), ct);
        run.AgentSlugs[slug] = result.Agent.Id;
        return Outcome.Create([.. messages, .. result.Warnings]);
    }

    private async Task<Outcome> ImportJobAsync(ImportRun run, JobPackage item, CancellationToken ct)
    {
        if (await run.AgentIdAsync(item.Agent, ct) is not { } agentId)
        {
            return Outcome.Error($"Its agent '{item.Agent}' is not in the package and does not exist here.");
        }
        var existing = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Name == item.Name && j.ArchivedAt == null, ct);
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        var messages = new List<string>();
        Guid? outputTypeId = null;
        if (item.OutputType is { } outputName)
        {
            outputTypeId = await db.OutputTypes.AsNoTracking().Where(o => o.Name == outputName).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
            if (outputTypeId is null && !run.Planned("outputType", outputName))
            {
                messages.Add($"Output type '{outputName}' does not exist here; the agent's output type is used.");
            }
        }
        var threadPolicy = item.ThreadPolicy;
        if (threadPolicy == JobThreadPolicy.FixedThread)
        {
            messages.Add("Threads are not part of the package; each run starts a new thread until you pick one.");
            threadPolicy = JobThreadPolicy.NewThreadPerRun;
        }
        if (item.Triggers.Any(t => t.Kind == JobTriggerKind.Webhook))
        {
            messages.Add("A webhook trigger gets a new token here: rotate it in the job's triggers to see its URL.");
        }
        if (run.DryRun)
        {
            return existing is null ? Outcome.Create(messages) : Outcome.Update(messages);
        }
        var settings = new JobSettings(
            agentId, item.Name, item.Description, item.PromptTemplate, threadPolicy, null, outputTypeId,
            item.ConcurrencyPolicy, item.MaxAttempts, item.TimeoutMinutes, item.Enabled);
        Validate(new JobRequest(agentId, item.Name, item.Description, item.PromptTemplate, threadPolicy, null, outputTypeId,
            item.ConcurrencyPolicy, item.MaxAttempts, item.TimeoutMinutes, item.Enabled));
        Guid jobId;
        var keepWebhook = false;
        if (existing is null)
        {
            jobId = (await jobs.CreateAsync(settings, ct)).Id;
        }
        else
        {
            jobId = (await jobs.UpdateAsync(existing.Id, settings, existing.ConcurrencyStamp, ct)).Id;
            // Schedules are replaced; an existing webhook keeps its token so callers keep working.
            foreach (var trigger in await jobs.TriggersAsync(jobId, ct))
            {
                if (trigger.Kind == JobTriggerKind.Webhook)
                {
                    keepWebhook = true;
                    continue;
                }
                await jobs.DeleteTriggerAsync(jobId, trigger.Id, ct);
            }
        }
        foreach (var trigger in item.Triggers)
        {
            if (trigger.Kind == JobTriggerKind.Webhook && keepWebhook)
            {
                continue;
            }
            Validate(new JobTriggerRequest(trigger.Kind, trigger.CronExpression, trigger.TimeZone, trigger.Enabled));
            await jobs.AddTriggerAsync(jobId, new JobTriggerSettings(trigger.Kind, trigger.CronExpression, trigger.TimeZone, trigger.Enabled), ct);
        }
        return existing is null ? Outcome.Create(messages) : Outcome.Update(messages);
    }

    private async Task<Outcome> ImportSlashCommandAsync(ImportRun run, SlashCommandPackage item, Guid userId, CancellationToken ct)
    {
        Guid? agentId = null;
        if (item.Agent is { } agentSlug)
        {
            agentId = await run.AgentIdAsync(agentSlug, ct);
            if (agentId is null)
            {
                return Outcome.Error($"Its agent '{agentSlug}' is not in the package and does not exist here.");
            }
        }
        var name = item.Name.Trim().ToLowerInvariant();
        var existing = await db.SlashCommands.FirstOrDefaultAsync(c => c.Name == name, ct);
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        if (!run.DryRun)
        {
            var request = new SlashCommandRequest(item.Name, item.Description, item.PromptTemplate, agentId, item.Enabled);
            Validate(request);
            if (existing is null)
            {
                await slashCommands.CreateAsync(request, userId, ct);
            }
            else
            {
                await slashCommands.UpdateAsync(existing, request, ct);
            }
        }
        return existing is null ? Outcome.Create() : Outcome.Update();
    }

    private async Task<Outcome> ImportHomePackAsync(ImportRun run, string key, byte[] zip, HomePackSource? source, Guid userId, CancellationToken ct)
    {
        var (files, sha) = await homePacks.ReadZipAsync(zip, null, ct);
        var actor = new HomeActor(userId, null);
        if (key == HomeRef.LocalKey)
        {
            var (written, kept) = await homePacks.MergeLocalAsync(files, run.Overwrite, run.DryRun, actor, ct);
            var differ = kept > 0 ? $"{kept} files differ from this workspace's local pack and were kept; import with overwrite to replace them." : null;
            return written == 0 ? Outcome.Skip(differ) : Outcome.Update(differ is null ? null : [differ]);
        }
        var existing = await db.HomePacks.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, ct);
        if (existing is not null && !run.Overwrite)
        {
            return Outcome.Skip($"Version {existing.Version} is installed.");
        }
        var preview = await homePacks.PreviewImportAsync(files, sha, zip.Length, ct);
        if (preview.Key != key)
        {
            return Outcome.Error($"The zip holds the pack {preview.Key}.");
        }
        if (!preview.Validation.Valid)
        {
            return Outcome.Error(preview.Validation.Errors[0].Message);
        }
        if (!run.DryRun)
        {
            await homePacks.InstallAsync(files, source ?? new HomePackSource("file", null, null, sha), actor, ct);
        }
        return existing is null ? Outcome.Create() : Outcome.Update();
    }

    private async Task<Outcome> ImportPreferenceAsync(ImportRun run, PreferencePackage item, Guid userId, CancellationToken ct)
    {
        if (!PreferenceSchemas.IsKnown(item.Key))
        {
            return Outcome.Skip("This server does not know this preference.");
        }
        var current = await preferences.GetAsync(userId, item.Key, ct);
        if (!current.IsDefault && !run.Overwrite)
        {
            return Outcome.Skip();
        }
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var messages = new List<string>();
        foreach (var (oldId, slug) in item.Agents ?? [])
        {
            if (await run.AgentIdAsync(slug, ct) is { } id && id != Guid.Empty)
            {
                map[oldId] = id.ToString();
            }
        }
        foreach (var (oldId, jobName) in item.Jobs ?? [])
        {
            if (await db.Jobs.AsNoTracking().Where(j => j.Name == jobName && j.ArchivedAt == null).Select(j => (Guid?)j.Id).FirstOrDefaultAsync(ct) is { } id)
            {
                map[oldId] = id.ToString();
            }
        }
        if (!run.DryRun)
        {
            var value = map.Count > 0 ? WorkspacePackage.Remap(item.Value, map) : item.Value;
            // A package from before spec 23 holds a version 1 layout: it replaces the layout, so it is upgraded as a
            // whole (a v1 save would only merge its widgets).
            if (item.Key == PreferenceSchemas.Layout && LayoutUpgrader.IsV1(value))
            {
                value = LayoutUpgrader.Upgrade(value);
            }
            // References that did not resolve stay; the dashboard shows them as missing, like a deleted agent.
            await preferences.SaveAsync(userId, item.Key, value, current.Stamp, ct);
        }
        return current.IsDefault ? Outcome.Create(messages) : Outcome.Update(messages);
    }

    /// <summary>Agents in an order where delegation targets come before the agents that delegate to them (cycles keep package order).</summary>
    private static List<(string Key, AgentPackage Package)> DelegatesFirst(List<(string Key, AgentPackage Package)> packages)
    {
        var bySlug = packages.ToDictionary(p => p.Package.Manifest.Slug ?? p.Key, StringComparer.Ordinal);
        var ordered = new List<(string, AgentPackage)>();
        var state = new Dictionary<string, bool>(StringComparer.Ordinal); // false: visiting, true: done
        void Visit(string slug)
        {
            if (state.ContainsKey(slug) || !bySlug.TryGetValue(slug, out var entry))
            {
                return;
            }
            state[slug] = false;
            foreach (var target in entry.Package.Manifest.Delegation?.AllowedAgents ?? [])
            {
                Visit(target);
            }
            state[slug] = true;
            ordered.Add(entry);
        }
        foreach (var slug in bySlug.Keys)
        {
            Visit(slug);
        }
        return ordered;
    }

    /// <summary>The same data-annotation checks the endpoint runs (lengths, required fields) for an item read from a package.</summary>
    private static void Validate(object request)
    {
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        if (!System.ComponentModel.DataAnnotations.Validator.TryValidateObject(request, new(request), results, validateAllProperties: true))
        {
            throw OtomoException.Validation("validation_failed", string.Join(" ", results.Select(r => r.ErrorMessage)));
        }
    }

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => [],
    };

    private sealed record Outcome(WorkspaceImportAction Action, IReadOnlyList<string> Messages)
    {
        public static Outcome Create(IEnumerable<string>? messages = null) => new(WorkspaceImportAction.Create, [.. messages ?? []]);
        public static Outcome Update(IEnumerable<string>? messages = null) => new(WorkspaceImportAction.Update, [.. messages ?? []]);
        public static Outcome Skip(string? message = null) => new(WorkspaceImportAction.Skip, message is null ? [] : [message]);
        public static Outcome Error(string message) => new(WorkspaceImportAction.Error, [message]);
    }

    /// <summary>The state of one import: results, secrets by name, and the agents the package's slugs became.</summary>
    private sealed class ImportRun(OtomoDbContext db, bool dryRun, bool overwrite)
    {
        private readonly List<WorkspaceImportItemDto> _items = [];
        private readonly Dictionary<string, List<WorkspaceItemRefDto>> _missing = new(StringComparer.Ordinal);
        private Dictionary<string, Guid> _secrets = [];

        public bool DryRun { get; } = dryRun;
        public bool Overwrite { get; } = overwrite;
        public Dictionary<string, Guid> AgentSlugs { get; } = new(StringComparer.Ordinal);

        public async Task LoadSecretsAsync(CancellationToken ct) =>
            _secrets = await db.Secrets.AsNoTracking().ToDictionaryAsync(s => s.Name, s => s.Id, StringComparer.Ordinal, ct);

        public void Add(string kind, string name, WorkspaceImportAction action, params IReadOnlyList<string> messages) =>
            _items.Add(new WorkspaceImportItemDto(kind, name, action, messages));

        /// <summary>Runs one item; a validation error becomes an <c>error</c> item and the import goes on.</summary>
        public async Task ItemAsync(string kind, string name, Func<CancellationToken, Task<Outcome>> import, CancellationToken ct)
        {
            try
            {
                var outcome = await import(ct);
                Add(kind, name, outcome.Action, outcome.Messages);
            }
            catch (OtomoException ex)
            {
                // Nothing half-made of this item may ride along with the next save.
                db.ChangeTracker.Clear();
                Add(kind, name, WorkspaceImportAction.Error, ex.Message);
            }
        }

        /// <summary>True if an earlier item of this import creates or updates <paramref name="name"/> (a dry run creates nothing).</summary>
        public bool Planned(string kind, string name) =>
            _items.Any(i => i.Kind == kind && i.Name == name && i.Action is WorkspaceImportAction.Create or WorkspaceImportAction.Update);

        public Guid? Resolve(SecretPlaceholder placeholder, string kind, string name)
        {
            if (_secrets.TryGetValue(placeholder.Secret, out var id))
            {
                return id;
            }
            if (!_missing.TryGetValue(placeholder.Secret, out var users))
            {
                _missing[placeholder.Secret] = users = [];
            }
            var user = new WorkspaceItemRefDto(kind, name);
            if (!users.Contains(user))
            {
                users.Add(user);
            }
            return null;
        }

        public Dictionary<string, Guid> ResolveAll(Dictionary<string, SecretPlaceholder>? map, string kind, string name, List<string> messages, string what)
        {
            var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var (key, placeholder) in map ?? [])
            {
                if (Resolve(placeholder, kind, name) is { } id)
                {
                    result[key] = id;
                }
                else
                {
                    messages.Add($"The {what} {key} is left out until secret '{placeholder.Secret}' exists.");
                }
            }
            return result;
        }

        /// <summary>The agent a package slug became in this import, else an agent here with that slug.</summary>
        public async Task<Guid?> AgentIdAsync(string slug, CancellationToken ct)
        {
            if (AgentSlugs.TryGetValue(slug, out var id))
            {
                return id;
            }
            return await db.Agents.AsNoTracking().Where(a => a.Slug == slug && a.ArchivedAt == null).Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct);
        }

        public WorkspaceImportResultDto Result() => new(
            DryRun, Overwrite, _items,
            [.. _missing.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => new MissingSecretDto(m.Key, m.Value))]);
    }
}
