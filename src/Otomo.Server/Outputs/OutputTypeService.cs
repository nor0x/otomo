using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Core.Outputs;
using Otomo.Persistence;

namespace Otomo.Server.Outputs;

/// <summary>What an output type is created or updated with (spec 14 §4, §7 "Settings → Output types").</summary>
public sealed record OutputTypeSettings(
    string Name,
    OutputKind Kind,
    string? Description,
    string? Contract,
    string? JsonSchema,
    Guid? SkillId,
    OutputValidation? Validation);

/// <summary>Who uses an output type: agents (current version) and jobs that override the agent's output type.</summary>
public sealed record OutputTypeUsage(IReadOnlyList<string> Agents, IReadOnlyList<string> Jobs);

/// <summary>
/// Output types (spec 14, OT-01): create, edit, copy and delete custom types, and upload their templates. Built-in types
/// are read-only (<c>409 output_type_read_only</c>); copy one to customize it.
/// </summary>
public sealed partial class OutputTypeService(OtomoDbContext db, IFileService files, IReferenceGuard references)
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxContractLength = 20_000;
    public const int MaxJsonSchemaLength = 200_000;
    public const int MaxRetriesLimit = 5;
    public const int MaxMimeTypes = 20;

    // Unpacked templates by blob hash; a template's files never change for a given hash.
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, TemplateFile>> Cache = new(StringComparer.Ordinal);
    private const int CacheLimit = 32;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.+-]*/([a-z0-9][a-z0-9.+-]*|\*)$")]
    private static partial Regex MimePattern();

    public async Task<IReadOnlyList<OutputType>> ListAsync(CancellationToken ct) =>
        await db.OutputTypes.AsNoTracking().OrderByDescending(o => o.IsBuiltIn).ThenBy(o => o.Name).ToListAsync(ct);

    public async Task<OutputType> FindAsync(Guid id, CancellationToken ct) =>
        await db.OutputTypes.FirstOrDefaultAsync(o => o.Id == id, ct)
        ?? throw OtomoException.NotFound("output_type_not_found", "The output type does not exist.");

    public async Task<OutputType> CreateAsync(OutputTypeSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var type = new OutputType();
        await ApplyAsync(type, settings, ct);
        db.OutputTypes.Add(type);
        await db.SaveChangesAsync(ct);
        return type;
    }

    public async Task<OutputType> UpdateAsync(Guid id, OutputTypeSettings settings, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var type = await LoadWritableAsync(id, ifMatch, ct);
        await ApplyAsync(type, settings, ct);
        return await SaveAsync(type, ct);
    }

    /// <summary>A custom copy named "&lt;name&gt; (copy)" (or the given name), with the template and skill kept.</summary>
    public async Task<OutputType> CopyAsync(Guid id, string? name, CancellationToken ct)
    {
        var source = await FindAsync(id, ct);
        var taken = await db.OutputTypes.AsNoTracking().Select(o => o.Name).ToListAsync(ct);
        var copyName = string.IsNullOrWhiteSpace(name) ? UniqueCopyName(source.Name, taken) : name.Trim();
        var copy = new OutputType
        {
            Name = copyName,
            Kind = source.Kind,
            Description = source.Description,
            Contract = source.Contract,
            JsonSchema = source.JsonSchema,
            TemplateFileId = source.TemplateFileId,
            SkillId = source.SkillId,
            Validation = source.Validation,
            IsBuiltIn = false,
        };
        CheckName(copy.Name, taken);
        db.OutputTypes.Add(copy);
        await db.SaveChangesAsync(ct);
        return copy;
    }

    /// <summary>Deletes a custom type no agent's current version and no job uses (<c>409 in_use</c> otherwise).</summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var type = await FindAsync(id, ct);
        RequireWritable(type);
        await references.EnsureUnreferencedAsync(ReferencedKind.OutputType, id, ct);
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.OutputTypeId == id && j.ArchivedAt == null).Select(j => j.Name).OrderBy(n => n).ToListAsync(ct);
        if (jobs.Count > 0)
        {
            var error = OtomoException.Conflict("in_use", $"This output type is used by the jobs: {string.Join(", ", jobs)}.");
            error.Details["jobs"] = jobs;
            throw error;
        }
        db.OutputTypes.Remove(type);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Validates and stores a template zip (spec 14 §5.3) and points the type at it.</summary>
    public async Task<OutputType> SetTemplateAsync(Guid id, Stream zip, string? fileName, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(zip);
        var type = await LoadWritableAsync(id, ifMatch, ct);
        var templateFiles = await TemplateArchive.ReadZipAsync(zip, ct);
        var normalized = TemplateArchive.ToZip(templateFiles);
        var name = string.IsNullOrWhiteSpace(fileName) ? $"{OutputTemplates.Slug(type)}.zip" : fileName;
        var file = await files.CreateAsync(new MemoryStream(normalized), name, "application/zip", FileOrigin.OutputTemplate, ct);
        Cache[file.BlobHash] = templateFiles;
        type.TemplateFileId = file.Id;
        return await SaveAsync(type, ct);
    }

    public async Task<OutputType> RemoveTemplateAsync(Guid id, int ifMatch, CancellationToken ct)
    {
        var type = await LoadWritableAsync(id, ifMatch, ct);
        type.TemplateFileId = null;
        return await SaveAsync(type, ct);
    }

    public async Task<FileObject?> GetTemplateFileAsync(OutputType type, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.TemplateFileId is { } fileId ? await db.Files.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct) : null;
    }

    /// <summary>The unpacked files of a stored template.</summary>
    public async Task<IReadOnlyDictionary<string, TemplateFile>> ReadTemplateAsync(Guid templateFileId, CancellationToken ct)
    {
        var (file, content) = await files.OpenAsync(templateFileId, ct);
        await using (content)
        {
            if (Cache.TryGetValue(file.BlobHash, out var cached))
            {
                return cached;
            }
            var parsed = await TemplateArchive.ReadZipAsync(content, ct);
            if (Cache.Count >= CacheLimit)
            {
                Cache.Clear();
            }
            Cache[file.BlobHash] = parsed;
            return parsed;
        }
    }

    /// <summary>Output type ID → its users: agents whose current version uses it, and jobs (not archived) that override it.</summary>
    public async Task<Dictionary<Guid, OutputTypeUsage>> UsageAsync(CancellationToken ct)
    {
        var agents = await (
            from agent in db.Agents.AsNoTracking()
            join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
            select new { agent.Name, version.Config }).ToListAsync(ct);
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.OutputTypeId != null && j.ArchivedAt == null)
            .Select(j => new { j.Name, j.OutputTypeId }).ToListAsync(ct);
        var ids = agents.Where(a => a.Config.OutputTypeId is not null).Select(a => a.Config.OutputTypeId!.Value)
            .Concat(jobs.Select(j => j.OutputTypeId!.Value)).Distinct();
        return ids.ToDictionary(id => id, id => new OutputTypeUsage(
            [.. agents.Where(a => a.Config.OutputTypeId == id).Select(a => a.Name).Order(StringComparer.OrdinalIgnoreCase)],
            [.. jobs.Where(j => j.OutputTypeId == id).Select(j => j.Name).Order(StringComparer.OrdinalIgnoreCase)]));
    }

    // Helpers

    private async Task<OutputType> LoadWritableAsync(Guid id, int ifMatch, CancellationToken ct)
    {
        var type = await FindAsync(id, ct);
        RequireWritable(type);
        if (type.ConcurrencyStamp != ifMatch)
        {
            throw ConcurrencyConflict();
        }
        db.Entry(type).Property(o => o.ConcurrencyStamp).OriginalValue = ifMatch;
        return type;
    }

    private async Task<OutputType> SaveAsync(OutputType type, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw ConcurrencyConflict();
        }
        return type;
    }

    private async Task ApplyAsync(OutputType type, OutputTypeSettings settings, CancellationToken ct)
    {
        if (!Enum.IsDefined(settings.Kind))
        {
            throw Invalid("invalid_kind", "kind", "Choose one of the output kinds.");
        }
        var name = (settings.Name ?? "").Trim();
        var taken = await db.OutputTypes.AsNoTracking().Where(o => o.Id != type.Id).Select(o => o.Name).ToListAsync(ct);
        CheckName(name, taken);
        var description = (settings.Description ?? "").Trim();
        if (description.Length > MaxDescriptionLength)
        {
            throw Invalid("invalid_description", "description", $"The description can be at most {MaxDescriptionLength} characters.");
        }
        var contract = (settings.Contract ?? "").Trim();
        if (contract.Length > MaxContractLength)
        {
            throw Invalid("invalid_contract", "contract", $"The contract can be at most {MaxContractLength} characters.");
        }
        var schema = string.IsNullOrWhiteSpace(settings.JsonSchema) ? null : settings.JsonSchema.Trim();
        if (schema is not null)
        {
            CheckJsonSchema(schema);
        }
        var validation = settings.Validation ?? new OutputValidation
        {
            Delivery = OutputKinds.NeedsArtifactDelivery(settings.Kind) ? OutputDelivery.Artifact : OutputDelivery.Message,
        };
        validation = CheckValidation(settings.Kind, validation, schema);
        if (settings.SkillId is { } skillId && !await db.Skills.AsNoTracking().AnyAsync(s => s.Id == skillId, ct))
        {
            throw Invalid("skill_not_found", "skillId", "The skill does not exist.");
        }

        type.Name = name;
        type.Kind = settings.Kind;
        type.Description = description;
        type.Contract = contract;
        type.JsonSchema = schema;
        type.SkillId = settings.SkillId;
        type.Validation = validation;
        type.IsBuiltIn = false;
    }

    private static OutputValidation CheckValidation(OutputKind kind, OutputValidation validation, string? schema)
    {
        if (!Enum.IsDefined(validation.Delivery))
        {
            throw Invalid("invalid_delivery", "validation.delivery", "Choose Message or Artifact delivery.");
        }
        if (validation.Delivery == OutputDelivery.Message && OutputKinds.NeedsArtifactDelivery(kind))
        {
            throw Invalid("invalid_delivery", "validation.delivery", $"{kind} output is files, so it needs Artifact delivery.");
        }
        if (validation.MaxRetries is < 0 or > MaxRetriesLimit)
        {
            throw Invalid("invalid_max_retries", "validation.maxRetries", $"Retries must be between 0 and {MaxRetriesLimit}.");
        }
        if (validation.ValidateJsonSchema && kind is not (OutputKind.Json or OutputKind.Chart or OutputKind.Custom))
        {
            throw Invalid("invalid_validation", "validation.validateJsonSchema", "Schema validation applies to Json, Chart and Custom output.");
        }
        if (validation.ValidateJsonSchema && kind is (OutputKind.Json or OutputKind.Custom) && schema is null)
        {
            throw Invalid("json_schema_required", "jsonSchema", "Add a JSON schema to validate against, or turn schema validation off.");
        }
        var mimeTypes = (validation.AllowedMimeTypes ?? []).Select(m => (m ?? "").Trim().ToLowerInvariant()).Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (mimeTypes.Length > MaxMimeTypes || mimeTypes.Any(m => m.Length > 100 || !MimePattern().IsMatch(m)))
        {
            throw Invalid("invalid_mime_types", "validation.allowedMimeTypes", $"Use up to {MaxMimeTypes} media types like 'application/pdf' or 'image/*'.");
        }
        return validation with { AllowedMimeTypes = mimeTypes };
    }

    private static void CheckJsonSchema(string schema)
    {
        if (schema.Length > MaxJsonSchemaLength)
        {
            throw Invalid("invalid_json_schema", "jsonSchema", $"The JSON schema can be at most {MaxJsonSchemaLength / 1000} KB.");
        }
        try
        {
            using var parsed = JsonDocument.Parse(schema);
            if (parsed.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
            {
                throw Invalid("invalid_json_schema", "jsonSchema", "A JSON schema is an object.");
            }
            _ = Json.Schema.JsonSchema.FromText(schema);
        }
        catch (JsonException ex)
        {
            throw Invalid("invalid_json_schema", "jsonSchema", "The JSON schema is not valid JSON: " + ex.Message);
        }
        catch (Exception ex) when (ex is not OtomoException and not OperationCanceledException)
        {
            throw Invalid("invalid_json_schema", "jsonSchema", "The JSON schema is not valid: " + ex.Message);
        }
    }

    private static void CheckName(string name, IReadOnlyList<string> taken)
    {
        if (name.Length == 0 || name.Length > MaxNameLength || name.Any(char.IsControl))
        {
            throw Invalid("invalid_name", "name", $"The name needs 1 to {MaxNameLength} characters.");
        }
        if (taken.Any(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw OtomoException.Conflict("already_exists", $"An output type named '{name}' already exists.");
        }
    }

    internal static string UniqueCopyName(string name, IReadOnlyCollection<string> taken)
    {
        var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        var stem = name.Length > MaxNameLength - 12 ? name[..(MaxNameLength - 12)].TrimEnd() : name;
        var candidate = $"{stem} (copy)";
        for (var i = 2; set.Contains(candidate); i++)
        {
            candidate = $"{stem} (copy {i})";
        }
        return candidate;
    }

    private static void RequireWritable(OutputType type)
    {
        if (type.IsBuiltIn)
        {
            throw OtomoException.Conflict("output_type_read_only", "Built-in output types cannot be changed. Copy the output type to edit a copy.");
        }
    }

    private static OtomoException ConcurrencyConflict() =>
        new("concurrency_conflict", "The resource was changed by someone else. Reload it and try again.", 412);

    private static OtomoException Invalid(string code, string field, string message)
    {
        var error = OtomoException.Validation(code, message);
        error.Details["field"] = field;
        return error;
    }
}
