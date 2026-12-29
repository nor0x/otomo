using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Agents;
using Otomo.Server.Api;

namespace Otomo.Server.Endpoints;

public sealed record AgentSummaryDto(
    Guid Id,
    string Name,
    string Slug,
    string Description,
    AgentAppearance Appearance,
    HarnessKind HarnessKind,
    bool Enabled,
    DateTimeOffset? ArchivedAt,
    AgentStatus Status,
    int ActiveRunCount,
    int PendingInputCount,
    SandboxStatus? SandboxStatus,
    DateTimeOffset? LastActivityAt,
    string? CurrentActivity = null,
    string? LastErrorCode = null,
    AgentUsesDto? Uses = null,
    bool Mentionable = false);

/// <summary>
/// What the agent's current configuration uses, for the Library's "used by" faces (spec 23 §6.8, §7.7). IDs only;
/// <c>sandboxTemplateId</c> is the template the agent's sandbox is built from, null without a sandbox.
/// Only <c>GET /api/agents</c> fills it.
/// </summary>
public sealed record AgentUsesDto(
    IReadOnlyList<Guid> SkillIds,
    IReadOnlyList<Guid> KnowledgeBaseIds,
    IReadOnlyList<Guid> McpServerIds,
    Guid? OutputTypeId,
    Guid? SandboxTemplateId);

public sealed record AgentVersionDto(Guid Id, int Number, AgentConfig Config, string? ChangeNote, DateTimeOffset CreatedAt);

/// <summary>An agent with its current configuration; <c>validation</c> holds the config's warnings (spec 05 §5.1).</summary>
public sealed record AgentDto(
    Guid Id,
    string Name,
    string Slug,
    string Description,
    AgentAppearance Appearance,
    HarnessKind HarnessKind,
    bool Enabled,
    DateTimeOffset? ArchivedAt,
    AgentStatus Status,
    int ActiveRunCount,
    int PendingInputCount,
    SandboxStatus? SandboxStatus,
    DateTimeOffset? LastActivityAt,
    string? SourceTemplateKey,
    DateTimeOffset CreatedAt,
    AgentVersionDto CurrentVersion,
    AgentRequirements Requirements,
    IReadOnlyList<AgentConfigIssue> Validation,
    string? CurrentActivity = null,
    string? LastErrorCode = null);

public sealed record AgentVersionSummaryDto(Guid Id, int Number, string? ChangeNote, DateTimeOffset CreatedAt, Guid? CreatedBy, bool IsCurrent);

public sealed record AgentVersionConfigDto(int Number, AgentConfig Config);

/// <summary>A new agent. With <c>templateKey</c> the config comes from that built-in template and <c>config</c> is ignored.</summary>
public sealed record CreateAgentRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Name,
    [property: StringLength(64)] string? Slug = null,
    [property: StringLength(500)] string? Description = null,
    AgentAppearance? Appearance = null,
    AgentConfig? Config = null,
    [property: StringLength(64)] string? TemplateKey = null);

public sealed record UpdateAgentRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Name,
    [property: Required, StringLength(64, MinimumLength = 2)] string Slug,
    [property: StringLength(500)] string? Description = null,
    AgentAppearance? Appearance = null);

public sealed record SaveAgentConfigRequest(AgentConfig Config, [property: StringLength(500)] string? ChangeNote = null);

public sealed record SetAgentEnabledRequest(bool Enabled);

public sealed record DuplicateAgentRequest([property: Required, StringLength(100, MinimumLength = 1)] string Name);

public sealed record ImportAgentResultDto(Guid AgentId, IReadOnlyList<string> Warnings);

/// <summary>Agents, their versions and lifecycle (spec 05 §5.1).</summary>
internal static class AgentEndpoints
{
    public static void MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        var agents = app.MapGroup("/api/agents").WithTags("Agents");
        agents.MapGet("", ListAsync).WithName("Agents_List").ProducesProblem(StatusCodes.Status400BadRequest);
        agents.MapPost("", CreateAsync).WithValidation().WithName("Agents_Create")
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        agents.MapGet("/{id:guid}", GetAsync).WithName("Agents_Get").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("Agents_Update")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        agents.MapPut("/{id:guid}/config", SaveConfigAsync).WithValidation().WithName("Agents_SaveConfig")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        agents.MapPost("/validate-config", ValidateConfigAsync).WithName("Agents_ValidateConfig");
        agents.MapPut("/{id:guid}/enabled", SetEnabledAsync).WithName("Agents_SetEnabled").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapGet("/{id:guid}/profile", ProfileAsync).WithName("Agents_Profile").ProducesProblem(StatusCodes.Status404NotFound)
            .WithDescription("The agent's profile (spec 23 §5.2): what it knows, can and makes, its routines, who it works with and its computer.");
        agents.MapGet("/{id:guid}/versions", ListVersionsAsync).WithName("Agents_ListVersions").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapGet("/{id:guid}/versions/{number:int}", GetVersionAsync).WithName("Agents_GetVersion").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapPost("/{id:guid}/versions/{number:int}/restore", RestoreVersionAsync).WithName("Agents_RestoreVersion")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        agents.MapPost("/{id:guid}/duplicate", DuplicateAsync).WithValidation().WithName("Agents_Duplicate")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        agents.MapPost("/{id:guid}/archive", ArchiveAsync).WithName("Agents_Archive").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapPost("/{id:guid}/unarchive", UnarchiveAsync).WithName("Agents_Unarchive").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapDelete("/{id:guid}", DeleteAsync).WithName("Agents_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        agents.MapGet("/{id:guid}/export", ExportAsync).WithName("Agents_Export")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip").ProducesProblem(StatusCodes.Status404NotFound);
        agents.MapPost("/import", ImportAsync).WithName("Agents_Import")
            .DisableAntiforgery() // CSRF is covered by the X-Otomo-Client check (spec 03 §5.5).
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithMetadata(new RequestSizeLimitAttribute(AgentPackage.MaxPackageBytes + (1024 * 1024)),
                new RequestFormLimitsAttribute { MultipartBodyLengthLimit = AgentPackage.MaxPackageBytes + (1024 * 1024) });

        app.MapGet("/api/agent-templates", () => TypedResults.Ok(AgentTemplates.List())).WithTags("Agents").WithName("AgentTemplates_List");
    }

    private static async Task<Ok<CursorPage<AgentSummaryDto>>> ListAsync(
        OtomoDbContext db, bool? archived, int? limit, string? cursor, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var query = db.Agents.AsNoTracking().Where(a => archived == true ? a.ArchivedAt != null : a.ArchivedAt == null);
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(a => a.CreatedAt > afterTime || (a.CreatedAt == afterTime && a.Id.CompareTo(after.Id) > 0));
        }
        var rows = await query.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Take(page.Limit + 1).ToListAsync(ct);
        var ids = rows.Select(a => a.Id).ToArray();
        var states = await db.AgentRuntimeStates.AsNoTracking().Where(s => ids.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, ct);
        var sandboxes = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId != null && ids.Contains(s.AgentId.Value)).ToDictionaryAsync(s => s.AgentId!.Value, s => s.Status, ct);
        var versionIds = rows.Select(a => a.CurrentVersionId).ToArray();
        var configs = await db.AgentVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.AgentId, v => v.Config, ct);
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.Workspace.WorkspaceId, ct);
        var defaultTemplate = workspace?.Settings.DefaultSandboxTemplateId ?? WellKnownIds.DefaultSandboxTemplate;
        return TypedResults.Ok(page.ToPage(rows, a => Cursor.From(a.CreatedAt, a.Id),
            a => ToSummary(a, states.GetValueOrDefault(a.Id), sandboxes.TryGetValue(a.Id, out var s) ? s : null)
                with
            { Uses = configs.TryGetValue(a.Id, out var config) ? UsesOf(config, defaultTemplate) : null }));
    }

    private static async Task<IResult> CreateAsync(
        CreateAgentRequest request, HttpResponse response, AgentService agents, AgentTemplates templates, OtomoDbContext db, CancellationToken ct)
    {
        Agent agent;
        if (request.TemplateKey is { } key)
        {
            agent = (await templates.InstantiateAsync(key, request.Name, request.Slug, request.Description, request.Appearance, ct)).Agent;
        }
        else
        {
            agent = await agents.CreateAsync(new AgentDraft(
                request.Name, request.Slug, request.Description ?? "", request.Appearance ?? new AgentAppearance(), request.Config ?? new AgentConfig()), ct);
        }
        ETags.Set(response, agent.ConcurrencyStamp);
        return TypedResults.Created($"/api/agents/{agent.Id}", await ToDtoAsync(db, agents, agent, ct));
    }

    private static async Task<Ok<AgentDto>> GetAsync(Guid id, HttpResponse response, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: false, ct);
        ETags.Set(response, agent.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, agents, agent, ct));
    }

    private static async Task<Ok<AgentProfileDto>> ProfileAsync(
        Guid id, HttpResponse response, OtomoDbContext db, AgentService agents, AgentProfileService profiles, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: false, ct);
        ETags.Set(response, agent.ConcurrencyStamp);
        return TypedResults.Ok(await profiles.BuildAsync(await ToDtoAsync(db, agents, agent, ct), ct));
    }

    private static async Task<Ok<AgentDto>> UpdateAsync(
        Guid id, UpdateAgentRequest request, HttpRequest http, HttpResponse response, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        ETags.RequireIfMatch(http, agent.ConcurrencyStamp);
        agent.Name = AgentService.RequireName(request.Name);
        agent.Slug = await agents.RequireFreeSlugAsync(request.Slug.Trim(), agent.Id, ct);
        agent.Description = (request.Description ?? "").Trim();
        // An older client sends no seed; the stored one stays (spec 23 §8).
        agent.Appearance = AgentService.ValidateAppearance(request.Appearance is { } appearance
            ? appearance.AvatarSeed is null ? appearance with { AvatarSeed = agent.Appearance.AvatarSeed } : appearance
            : agent.Appearance);
        db.Entry(agent).State = EntityState.Modified; // always a new ETag, even when nothing changed
        await db.SaveChangesAsync(ct);
        await agents.PublishUpdatedAsync(agent, ct);
        ETags.Set(response, agent.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, agents, agent, ct));
    }

    private static async Task<Ok<AgentDto>> SaveConfigAsync(
        Guid id, SaveAgentConfigRequest request, HttpRequest http, HttpResponse response, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        ETags.RequireIfMatch(http, agent.ConcurrencyStamp);
        await agents.SaveConfigAsync(agent, request.Config, request.ChangeNote, ct);
        ETags.Set(response, agent.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, agents, agent, ct));
    }

    /// <summary>Validates a config without saving it, so the editor can show errors and warnings while typing.</summary>
    private static async Task<Ok<AgentValidationResult>> ValidateConfigAsync(AgentConfig config, AgentService agents, CancellationToken ct) =>
        TypedResults.Ok(await agents.ValidateAsync(config.Normalize(), ct));

    private static async Task<NoContent> SetEnabledAsync(Guid id, SetAgentEnabledRequest request, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        if (agent.Enabled != request.Enabled)
        {
            agent.Enabled = request.Enabled;
            await db.SaveChangesAsync(ct);
            await agents.PublishUpdatedAsync(agent, ct);
        }
        return TypedResults.NoContent();
    }

    private static async Task<Ok<List<AgentVersionSummaryDto>>> ListVersionsAsync(Guid id, OtomoDbContext db, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: false, ct);
        var versions = await db.AgentVersions.AsNoTracking().Where(v => v.AgentId == id).OrderByDescending(v => v.Number)
            .Select(v => new AgentVersionSummaryDto(v.Id, v.Number, v.ChangeNote, v.CreatedAt, v.CreatedByUserId, v.Id == agent.CurrentVersionId))
            .ToListAsync(ct);
        return TypedResults.Ok(versions);
    }

    private static async Task<Ok<AgentVersionConfigDto>> GetVersionAsync(Guid id, int number, OtomoDbContext db, CancellationToken ct)
    {
        var version = await FindVersionAsync(db, id, number, ct);
        return TypedResults.Ok(new AgentVersionConfigDto(version.Number, version.Config));
    }

    /// <summary>Saves the old config as a new version; history is never rewritten (spec 05 §5.1).</summary>
    private static async Task<Ok<AgentDto>> RestoreVersionAsync(
        Guid id, int number, HttpResponse response, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        var version = await FindVersionAsync(db, id, number, ct);
        await agents.SaveConfigAsync(agent, version.Config, $"Restored version {number}", ct);
        ETags.Set(response, agent.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, agents, agent, ct));
    }

    /// <summary>A new agent with the same configuration; threads and the sandbox volume are not copied.</summary>
    private static async Task<Created<AgentDto>> DuplicateAsync(
        Guid id, DuplicateAgentRequest request, HttpResponse response, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var source = await FindAsync(db, id, tracking: false, ct);
        var config = await db.AgentVersions.AsNoTracking().Where(v => v.Id == source.CurrentVersionId).Select(v => v.Config).SingleAsync(ct);
        var copy = await agents.CreateAsync(new AgentDraft(
            request.Name, null, source.Description, source.Appearance.ForAgent(source.Id), config, source.SourceTemplateKey, $"Duplicated from {source.Name}"), ct);
        ETags.Set(response, copy.ConcurrencyStamp);
        return TypedResults.Created($"/api/agents/{copy.Id}", await ToDtoAsync(db, agents, copy, ct));
    }

    private static async Task<NoContent> ArchiveAsync(Guid id, OtomoDbContext db, AgentService agents, TimeProvider time, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        if (agent.ArchivedAt is null)
        {
            agent.ArchivedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct);
            await agents.PublishUpdatedAsync(agent, ct);
        }
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> UnarchiveAsync(Guid id, OtomoDbContext db, AgentService agents, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        if (agent.ArchivedAt is not null)
        {
            agent.ArchivedAt = null;
            await db.SaveChangesAsync(ct);
            await agents.PublishUpdatedAsync(agent, ct);
        }
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Deletes an archived agent with its versions, threads, runs, artifacts, jobs and sandbox row (database cascades).
    /// Removing the sandbox container and volume belongs to the sandbox manager (spec 09).
    /// </summary>
    private static async Task<NoContent> DeleteAsync(
        Guid id, OtomoDbContext db, IReferenceGuard guard, AgentService agents, ILoggerFactory loggers, CancellationToken ct)
    {
        var agent = await FindAsync(db, id, tracking: true, ct);
        if (agent.ArchivedAt is null)
        {
            throw OtomoException.Conflict("agent_not_archived", "Archive the agent before deleting it.");
        }
        await guard.EnsureUnreferencedAsync(ReferencedKind.Agent, id, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Artifacts.Where(a => a.AgentId == id).ExecuteDeleteAsync(ct);
        db.Agents.Remove(agent);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        agents.ForgetSecretEnv(id);
        loggers.CreateLogger(typeof(AgentEndpoints)).LogInformation("Deleted agent {AgentId}", id);
        await agents.PublishUpdatedAsync(agent, ct);
        return TypedResults.NoContent();
    }

    private static async Task<FileContentHttpResult> ExportAsync(
        Guid id, bool? includeSkills, bool? includeTemplate, AgentPackageService packages, CancellationToken ct)
    {
        var package = await packages.ExportAsync(id, includeSkills ?? true, includeTemplate ?? true, ct);
        return TypedResults.File(package.ToZip(), "application/zip", $"{package.Manifest.Slug}.zip");
    }

    /// <summary>Imports a package uploaded as the multipart field <c>package</c> (spec 05 §5.2).</summary>
    private static async Task<Created<ImportAgentResultDto>> ImportAsync(HttpRequest request, AgentPackageService packages, CancellationToken ct)
    {
        if (request.ContentLength > AgentPackage.MaxPackageBytes + (64 * 1024))
        {
            throw PackageTooLarge();
        }
        if (!request.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Upload the package as multipart/form-data.", 415);
        }
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("package") ?? throw OtomoException.Validation("package_missing", "The form needs a 'package' field.");
        if (file.Length > AgentPackage.MaxPackageBytes)
        {
            throw PackageTooLarge();
        }
        await using var stream = file.OpenReadStream();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        var package = await AgentPackage.ReadZipAsync(buffer, ct);
        var result = await packages.ImportAsync(package, new AgentImportOptions(), ct);
        return TypedResults.Created($"/api/agents/{result.Agent.Id}", new ImportAgentResultDto(result.Agent.Id, result.Warnings));

        static OtomoException PackageTooLarge() => new("payload_too_large", "Agent packages can be at most 50 MB.", 413);
    }

    // Helpers

    internal static async Task<Agent> FindAsync(OtomoDbContext db, Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.Agents : db.Agents.AsNoTracking();
        return await query.FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
    }

    private static async Task<AgentVersion> FindVersionAsync(OtomoDbContext db, Guid agentId, int number, CancellationToken ct)
    {
        await FindAsync(db, agentId, tracking: false, ct);
        return await db.AgentVersions.AsNoTracking().FirstOrDefaultAsync(v => v.AgentId == agentId && v.Number == number, ct)
            ?? throw OtomoException.NotFound("agent_version_not_found", $"Version {number} does not exist.");
    }

    internal static AgentSummaryDto ToSummary(Agent a, AgentRuntimeState? state, SandboxStatus? sandbox) => new(
        a.Id, a.Name, a.Slug, a.Description, a.Appearance.ForAgent(a.Id), a.HarnessKind, a.Enabled, a.ArchivedAt, StatusOf(a, state),
        state?.ActiveRunCount ?? 0, state?.PendingInputCount ?? 0, sandbox, state?.LastActivityAt, a.Enabled ? state?.CurrentActivity : null,
        state?.LastErrorCode, Mentionable: IsMentionable(a));

    /// <summary>Enabled, not archived and native: it can be mentioned, and listed as a colleague (spec 23 §5.1).</summary>
    internal static bool IsMentionable(Agent a) => a.Enabled && a.ArchivedAt is null && a.HarnessKind == HarnessKind.Native;

    private static AgentUsesDto UsesOf(AgentConfig config, Guid defaultTemplate) => new(
        [.. config.SkillIds.Distinct()],
        [.. config.Knowledge.KnowledgeBaseIds.Distinct()],
        [.. config.McpServers.Select(m => m.McpServerId).Distinct()],
        config.OutputTypeId,
        config.Sandbox.Enabled ? config.Sandbox.TemplateId ?? defaultTemplate : null);

    private static AgentStatus StatusOf(Agent agent, AgentRuntimeState? state) =>
        agent.Enabled ? state?.Status ?? AgentStatus.Idle : AgentStatus.Disabled;

    internal static async Task<AgentDto> ToDtoAsync(OtomoDbContext db, AgentService agents, Agent a, CancellationToken ct)
    {
        var version = await db.AgentVersions.AsNoTracking().SingleAsync(v => v.Id == a.CurrentVersionId, ct);
        var state = await db.AgentRuntimeStates.AsNoTracking().FirstOrDefaultAsync(s => s.AgentId == a.Id, ct);
        var sandbox = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId == a.Id).Select(s => (SandboxStatus?)s.Status).FirstOrDefaultAsync(ct);
        var validation = await agents.ValidateAsync(version.Config.Normalize(), ct);
        return new AgentDto(
            a.Id, a.Name, a.Slug, a.Description, a.Appearance.ForAgent(a.Id), a.HarnessKind, a.Enabled, a.ArchivedAt, StatusOf(a, state),
            state?.ActiveRunCount ?? 0, state?.PendingInputCount ?? 0, sandbox, state?.LastActivityAt, a.SourceTemplateKey, a.CreatedAt,
            new AgentVersionDto(version.Id, version.Number, version.Config, version.ChangeNote, version.CreatedAt),
            validation.Requirements,
            // A stored config can become invalid later (a referenced skill is deleted); show those as warnings too.
            [.. validation.Errors, .. validation.Warnings],
            a.Enabled ? state?.CurrentActivity : null,
            state?.LastErrorCode);
    }
}
