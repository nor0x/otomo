using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.Startup;

namespace Otomo.Server.Skills;

/// <summary>
/// The built-in skills (spec 12 §6): the folders of <c>sandbox/skills/</c>, embedded at build time under
/// <c>BuiltInSkills/&lt;name&gt;/</c>. Their content is served from the assembly, never from the file store, so a server
/// update changes them everywhere; <c>scripts/*</c> are executable.
/// </summary>
public static class BuiltInSkills
{
    private const string Prefix = "BuiltInSkills/";

    private static readonly Lazy<IReadOnlyDictionary<string, SkillArchive>> All = new(Load);

    public static IReadOnlyDictionary<string, SkillArchive> Archives => All.Value;

    /// <summary>The archive of a built-in skill when <paramref name="skill"/> is one at the content this server ships.</summary>
    public static bool TryGet(Skill skill, out SkillArchive archive)
    {
        ArgumentNullException.ThrowIfNull(skill);
        archive = null!;
        return skill.Source == SkillSource.BuiltIn
            && All.Value.TryGetValue(skill.Name, out var found)
            && found.ContentHash == skill.ContentHash
            && (archive = found) is not null;
    }

    private static Dictionary<string, SkillArchive> Load()
    {
        var assembly = typeof(BuiltInSkills).Assembly;
        var byName = new Dictionary<string, Dictionary<string, SkillArchiveFile>>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var path = resource.Replace('\\', '/');
            if (!path.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }
            var rest = path[Prefix.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            var (name, file) = (rest[..slash], rest[(slash + 1)..]);
            if (!byName.TryGetValue(name, out var files))
            {
                byName[name] = files = new(StringComparer.Ordinal);
            }
            files[file] = new SkillArchiveFile(Read(assembly, resource), file.StartsWith("scripts/", StringComparison.Ordinal));
        }
        return byName.ToDictionary(p => p.Key, p => SkillArchive.FromFiles(p.Value), StringComparer.Ordinal);
    }

    private static byte[] Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}

/// <summary>
/// Seeds the built-in skills into the default workspace and updates them in place when their content changes (new
/// <see cref="Skill.Version"/>). <see cref="Skill.Enabled"/> stays as the user set it. A user skill that already has a
/// built-in's name keeps it; that built-in is then skipped.
/// </summary>
public sealed partial class BuiltInSkillSeed(ILogger<BuiltInSkillSeed> logger) : ISeedContributor
{
    public int Order => 20;

    public async Task SeedAsync(OtomoDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var existing = await db.Skills.IgnoreQueryFilters().Where(s => s.WorkspaceId == WellKnownIds.DefaultWorkspace).ToListAsync(ct);
        foreach (var (name, archive) in BuiltInSkills.Archives.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!WellKnownIds.BuiltInSkills.TryGetValue(name, out var id))
            {
                throw new InvalidOperationException($"The built-in skill '{name}' has no well-known ID.");
            }
            var skill = existing.FirstOrDefault(s => s.Id == id);
            if (skill is null)
            {
                if (existing.Any(s => s.Name == name))
                {
                    LogNameTaken(name);
                    continue;
                }
                skill = new Skill { Id = id, WorkspaceId = WellKnownIds.DefaultWorkspace, Version = 0, Enabled = true };
                db.Skills.Add(skill);
            }
            else if (skill.ContentHash == archive.ContentHash && skill.Source == SkillSource.BuiltIn && skill.Name == name)
            {
                continue;
            }
            skill.Name = name;
            skill.Description = archive.Frontmatter.Description;
            skill.Source = SkillSource.BuiltIn;
            skill.PackageFileId = Guid.Empty;
            skill.Manifest = archive.Manifest;
            skill.SkillMd = archive.SkillMd;
            skill.ContentHash = archive.ContentHash;
            skill.Version++;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A skill named '{Name}' already exists; the built-in skill of that name is not installed")]
    private partial void LogNameTaken(string name);
}
