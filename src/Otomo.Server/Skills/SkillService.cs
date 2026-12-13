using System.Collections.Concurrent;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Skills;

namespace Otomo.Server.Skills;

/// <summary>What an archive would import as, without storing it (the import dialog's preview, spec 12 §8).</summary>
public sealed record SkillValidation(SkillArchive Archive, Skill? Existing);

/// <summary>
/// The skill library (spec 12 §5): import, create, edit and export skills. Every change stores the folder as a new zip
/// (<see cref="Skill.PackageFileId"/>), bumps <see cref="Skill.Version"/> and recomputes <see cref="Skill.ContentHash"/>.
/// Built-in skills are read-only.
/// </summary>
public sealed class SkillService(OtomoDbContext db, IFileService files, IReferenceGuard references) : ISkillContent
{
    // Unpacked archives by content hash; a skill's files never change for a given hash.
    private static readonly ConcurrentDictionary<string, SkillArchive> Cache = new(StringComparer.Ordinal);
    private const int CacheLimit = 64;

    public async Task<SkillValidation> ValidateAsync(Stream archive, CancellationToken ct)
    {
        var parsed = await SkillArchive.ReadZipAsync(archive, ct);
        return new SkillValidation(parsed, await db.Skills.AsNoTracking().FirstOrDefaultAsync(s => s.Name == parsed.Name, ct));
    }

    /// <summary>Imports an archive. A skill with the same name is replaced (new version) only when <paramref name="replace"/> is set.</summary>
    public async Task<Skill> ImportAsync(Stream archive, SkillSource source, bool replace, CancellationToken ct)
    {
        var parsed = await SkillArchive.ReadZipAsync(archive, ct);
        return await StoreAsync(parsed, source, replace, ct);
    }

    /// <summary>Stores a validated archive as a new skill, or as a new version of the skill with its name.</summary>
    public async Task<Skill> StoreAsync(SkillArchive archive, SkillSource source, bool replace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var existing = await db.Skills.FirstOrDefaultAsync(s => s.Name == archive.Name, ct);
        if (existing is not null)
        {
            if (!replace)
            {
                var error = OtomoException.Conflict("already_exists", $"A skill named '{archive.Name}' already exists.");
                error.Details["skillId"] = existing.Id;
                throw error;
            }
            RequireWritable(existing);
            if (existing.ContentHash == archive.ContentHash)
            {
                return existing;
            }
            await ApplyAsync(existing, archive, ct);
            existing.Source = source;
            await db.SaveChangesAsync(ct);
            return existing;
        }
        var skill = new Skill { Source = source, Version = 0 };
        await ApplyAsync(skill, archive, ct);
        db.Skills.Add(skill);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw OtomoException.Conflict("already_exists", $"A skill named '{archive.Name}' already exists.");
        }
        return skill;
    }

    /// <summary>A skill authored in the UI: <c>SKILL.md</c> only.</summary>
    public Task<Skill> CreateAsync(string name, string description, string body, CancellationToken ct) =>
        StoreAsync(SkillArchive.Create(name, description, body), SkillSource.Authored, replace: false, ct);

    public async Task<Skill> UpdateFileAsync(Guid skillId, string path, Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var (skill, archive) = await LoadWritableAsync(skillId, ct);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        if (buffer.Length > SkillArchive.MaxArchiveBytes)
        {
            throw new OtomoException("payload_too_large", "A skill file can be at most 50 MB.", 413);
        }
        return await SaveAsync(skill, archive.WithFile(path, buffer.ToArray()), ct);
    }

    public async Task<Skill> DeleteFileAsync(Guid skillId, string path, CancellationToken ct)
    {
        var (skill, archive) = await LoadWritableAsync(skillId, ct);
        return await SaveAsync(skill, archive.WithoutFile(path), ct);
    }

    /// <summary>Changes the description in the frontmatter (the name is the skill's identity and stays).</summary>
    public async Task<Skill> UpdateDescriptionAsync(Guid skillId, string description, CancellationToken ct)
    {
        var (skill, archive) = await LoadWritableAsync(skillId, ct);
        return await SaveAsync(skill, archive.WithDescription(description), ct);
    }

    public async Task<Skill> SetEnabledAsync(Guid skillId, bool enabled, CancellationToken ct)
    {
        var skill = await FindAsync(skillId, ct);
        skill.Enabled = enabled;
        await db.SaveChangesAsync(ct);
        return skill;
    }

    /// <summary>A copy under a new name, e.g. to edit a built-in skill ("Duplicate to edit", spec 12 §6).</summary>
    public async Task<Skill> DuplicateAsync(Guid skillId, string name, CancellationToken ct)
    {
        var skill = await FindAsync(skillId, ct);
        var archive = await ReadArchiveAsync(skill, ct);
        var renamed = Encoding.UTF8.GetBytes(SkillArchive.SetFrontmatterValue(archive.SkillMd, "name", name));
        var copy = SkillArchive.FromFiles(new Dictionary<string, SkillArchiveFile>(archive.Files, StringComparer.Ordinal)
        {
            [SkillArchive.SkillMdPath] = new(renamed),
        });
        return await StoreAsync(copy, SkillSource.Authored, replace: false, ct);
    }

    public async Task<(string FileName, byte[] Zip)> ExportAsync(Guid skillId, CancellationToken ct)
    {
        var skill = await FindAsync(skillId, ct);
        return ($"{skill.Name}.zip", (await ReadArchiveAsync(skill, ct)).ToZip());
    }

    /// <summary>Deletes a skill no current agent version uses (<c>409 in_use</c> otherwise).</summary>
    public async Task DeleteAsync(Guid skillId, CancellationToken ct)
    {
        var skill = await FindAsync(skillId, ct);
        RequireWritable(skill);
        await references.EnsureUnreferencedAsync(ReferencedKind.Skill, skill.Id, ct);
        db.Skills.Remove(skill);
        await db.SaveChangesAsync(ct);
    }

    public async Task<Skill> FindAsync(Guid skillId, CancellationToken ct) =>
        await db.Skills.FirstOrDefaultAsync(s => s.Id == skillId, ct)
        ?? throw OtomoException.NotFound("skill_not_found", "The skill does not exist.");

    /// <summary>The unpacked folder of a skill's current version.</summary>
    public async Task<SkillArchive> ReadArchiveAsync(Skill skill, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (BuiltInSkills.TryGet(skill, out var builtIn))
        {
            return builtIn;
        }
        if (Cache.TryGetValue(skill.ContentHash, out var cached))
        {
            return cached;
        }
        var (_, content) = await files.OpenAsync(skill.PackageFileId, ct);
        await using (content)
        {
            var archive = await SkillArchive.ReadZipAsync(content, ct);
            if (Cache.Count >= CacheLimit)
            {
                Cache.Clear();
            }
            Cache[archive.ContentHash] = archive;
            return archive;
        }
    }

    public async Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(Skill skill, CancellationToken ct)
    {
        var archive = await ReadArchiveAsync(skill, ct);
        return archive.Files.ToDictionary(f => f.Key, f => new SkillFileContent(f.Value.Content, f.Value.Executable), StringComparer.Ordinal);
    }

    private async Task<(Skill Skill, SkillArchive Archive)> LoadWritableAsync(Guid skillId, CancellationToken ct)
    {
        var skill = await FindAsync(skillId, ct);
        RequireWritable(skill);
        return (skill, await ReadArchiveAsync(skill, ct));
    }

    private async Task<Skill> SaveAsync(Skill skill, SkillArchive archive, CancellationToken ct)
    {
        if (archive.ContentHash == skill.ContentHash)
        {
            return skill;
        }
        await ApplyAsync(skill, archive, ct);
        await db.SaveChangesAsync(ct);
        return skill;
    }

    private async Task ApplyAsync(Skill skill, SkillArchive archive, CancellationToken ct)
    {
        var zip = archive.ToZip();
        var package = await files.CreateAsync(new MemoryStream(zip), $"{archive.Name}.zip", "application/zip", FileOrigin.Skill, ct);
        skill.Name = archive.Name;
        skill.Description = archive.Frontmatter.Description;
        skill.PackageFileId = package.Id;
        skill.Manifest = archive.Manifest;
        skill.SkillMd = archive.SkillMd;
        skill.ContentHash = archive.ContentHash;
        skill.Version++;
        Cache[archive.ContentHash] = archive;
    }

    private static void RequireWritable(Skill skill)
    {
        if (skill.Source == SkillSource.BuiltIn)
        {
            throw OtomoException.Conflict("skill_read_only", "Built-in skills cannot be changed. Duplicate the skill to edit a copy.");
        }
    }
}
