using Microsoft.EntityFrameworkCore;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Outputs;
using Otomo.Runtime.Skills;

namespace Otomo.Server.Outputs;

/// <summary>Templates for <see cref="TemplateSync"/>: the stored zip of an output type, unpacked by <see cref="OutputTypeService"/>.</summary>
internal sealed class OutputTemplateContent(OtomoDbContext db, OutputTypeService outputTypes) : IOutputTemplateContent
{
    public async Task<string?> HashAsync(OutputType type, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.TemplateFileId is { } fileId
            ? await db.Files.AsNoTracking().Where(f => f.Id == fileId).Select(f => f.BlobHash).FirstOrDefaultAsync(ct)
            : null;
    }

    public async Task<IReadOnlyDictionary<string, SkillFileContent>> ReadFilesAsync(OutputType type, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.TemplateFileId is not { } fileId)
        {
            return new Dictionary<string, SkillFileContent>();
        }
        var files = await outputTypes.ReadTemplateAsync(fileId, ct);
        return files.ToDictionary(f => f.Key, f => new SkillFileContent(f.Value.Content, f.Value.Executable), StringComparer.Ordinal);
    }
}
