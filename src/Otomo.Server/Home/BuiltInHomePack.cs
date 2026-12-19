using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;

namespace Otomo.Server.Home;

/// <summary>
/// The built-in pack <c>otomo/otomo</c> (spec 26 §6.2): the files of <c>Home/BuiltIn/</c>, embedded at build time and
/// served from the assembly, so a server update changes it everywhere. It is never stored and cannot be written.
/// </summary>
public static class BuiltInHomePack
{
    private const string Prefix = "HomeBuiltIn/";

    private static readonly Lazy<FrozenDictionary<string, byte[]>> All = new(Load);
    private static readonly Lazy<JsonElement> ManifestValue = new(() => JsonElement.Parse(All.Value[HomePackPaths.Manifest]));

    /// <summary>The built-in pack's files by path.</summary>
    public static IReadOnlyDictionary<string, byte[]> Files => All.Value;

    public static JsonElement Manifest => ManifestValue.Value;

    /// <summary>The built-in pack has one version; it changes with the server.</summary>
    public const int VersionNumber = 1;

    public static IReadOnlySet<string> Themes => ItemNames("themes");

    public static IReadOnlySet<string> Designs => ItemNames("designs");

    public static IReadOnlySet<string> Blocks => ItemNames("blocks");

    /// <summary>The file list with hashes, as stored packs have it.</summary>
    public static IReadOnlyList<(string Path, string MediaType, long SizeBytes, string Sha256)> FileList { get; } =
        [.. Files.OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => (f.Key, HomePackPaths.MediaType(f.Key), (long)f.Value.Length, Convert.ToHexStringLower(SHA256.HashData(f.Value))))];

    private static FrozenSet<string> ItemNames(string property) =>
        Manifest.TryGetProperty(property, out var items)
            ? items.EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToFrozenSet(StringComparer.Ordinal)
            : FrozenSet<string>.Empty;

    private static FrozenDictionary<string, byte[]> Load()
    {
        var assembly = typeof(BuiltInHomePack).Assembly;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var path = resource.Replace('\\', '/');
            if (!path.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            files[path[Prefix.Length..]] = buffer.ToArray();
        }
        return files.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
