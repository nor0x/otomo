using Microsoft.EntityFrameworkCore;
using Otomo.Core;

namespace Otomo.Server.Home;

public sealed partial class HomePackService
{
    /// <summary>The local pack (created when needed) with its current files and its concurrency stamp.</summary>
    public async Task<(Guid Id, Dictionary<string, byte[]> Files, int Stamp)> LocalFilesAsync(CancellationToken ct)
    {
        var pack = await EnsureLocalAsync(ct);
        var current = await CurrentVersionAsync(pack, ct);
        return (pack.Id, await ReadAllAsync(current.Files, ct), pack.ConcurrencyStamp);
    }

    /// <summary>The current files of a pack by key (<c>otomo/otomo</c>, <c>local/local</c> or an installed one).</summary>
    public async Task<(Guid Id, HomePackKind Kind, Dictionary<string, byte[]> Files)> FilesByKeyAsync(string key, CancellationToken ct)
    {
        var snapshot = await SnapshotByKeyAsync(key, ct);
        var files = snapshot.IsBuiltIn
            ? new Dictionary<string, byte[]>(BuiltInHomePack.Files, StringComparer.Ordinal)
            : await ReadAllAsync(snapshot.Stored!, ct);
        return (snapshot.Id, snapshot.Kind, files);
    }

    /// <summary>
    /// The paths of the local pack that designs of it show: each design's file (also when it does not exist yet), and
    /// for existing ones the template, CSS, preview, local theme, local script blocks and assets they use (D71: writing
    /// one of these changes what the user sees).
    /// </summary>
    public static IReadOnlySet<string> PathsShownBy(IReadOnlyDictionary<string, byte[]> local, IEnumerable<string> designs)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(designs);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var design in designs.Distinct(StringComparer.Ordinal))
        {
            paths.Add($"designs/{design}.json");
            if (local.ContainsKey($"designs/{design}.json"))
            {
                paths.UnionWith(DesignsWithWhatTheyUse(local, [design]).Keys);
            }
        }
        return paths;
    }

    /// <summary>The installed version of a pack key, if it is installed.</summary>
    public Task<string?> InstalledVersionAsync(string key, CancellationToken ct) =>
        db.HomePacks.AsNoTracking().Where(p => p.Key == key && p.Kind == HomePackKind.Installed).Select(p => p.Version).FirstOrDefaultAsync(ct);
}
