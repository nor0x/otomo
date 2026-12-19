using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Hosting;
using Otomo.Server.Updates;

namespace Otomo.Server.Home;

/// <summary>An entry of a gallery index (<c>otomo.gallery/v1</c>), as the server checked it (spec 26 §6.9).</summary>
public sealed record HomeGalleryEntry(
    string Key,
    string Title,
    string Version,
    string? Description,
    string AuthorId,
    string? AuthorName,
    string? AuthorUrl,
    IReadOnlyList<string> Tags,
    int HomeApi,
    string Url,
    string Sha256,
    IReadOnlyList<string> Previews,
    IReadOnlyList<string> Designs,
    IReadOnlyList<string> Blocks,
    DateTimeOffset? UpdatedAt);

/// <summary>A page of the gallery (spec 26 §6.9): entries of every configured index, with the indexes' state.</summary>
public sealed record HomeGalleryDto(
    IReadOnlyList<HomeGalleryEntryDto> Items, string? NextCursor, IReadOnlyList<HomeGalleryIndexDto> Indexes, IReadOnlyList<string> Tags);

/// <summary>A configured index: its title, how many entries it has, and why it could not be read.</summary>
public sealed record HomeGalleryIndexDto(string Url, string? Title, int Count, string? Error);

/// <summary>A gallery entry; <c>previews</c> are paths of the server's preview proxy, never the gallery host's URLs.</summary>
public sealed record HomeGalleryEntryDto(
    string IndexUrl,
    string Key,
    string Title,
    string Version,
    string? Description,
    HomeGalleryAuthorDto Author,
    IReadOnlyList<string> Tags,
    int HomeApi,
    bool Supported,
    string Url,
    string Sha256,
    IReadOnlyList<string> Previews,
    IReadOnlyList<string> Designs,
    IReadOnlyList<string> Blocks,
    DateTimeOffset? UpdatedAt,
    string? InstalledVersion,
    bool UpdateAvailable);

public sealed record HomeGalleryAuthorDto(string Id, string? Name, string? Url);

/// <summary>Installs (or previews, <c>dryRun</c>) the pack of a gallery entry: a URL import with the entry's SHA-256.</summary>
public sealed record InstallHomeGalleryPackRequest(string IndexUrl, string Key, bool? DryRun, bool? Downgrade);

/// <summary>A gallery index as last read: its entries, or why it could not be read (the last good entries stay).</summary>
public sealed record HomeGalleryIndex(string Url, string? Title, IReadOnlyList<HomeGalleryEntry> Entries, string? Error, DateTimeOffset? ReadAt);

/// <summary>
/// The gallery (spec 26 §6.9): reads the indexes of <c>Otomo:Home:GalleryIndexes</c> through the SSRF guard (§8.4),
/// keeps each for an hour (and its last good copy when a read fails), and serves preview images by the SHA-256 of their
/// URL, so the browser never contacts a gallery host. Index content is untrusted (D16): every field is checked, and
/// entries that do not pass are left out.
/// </summary>
public sealed partial class HomeGallery(IHomePackFetcher fetcher, IOptions<OtomoServerOptions> options, TimeProvider time, ILogger<HomeGallery> logger)
{
    public const string Schema = "otomo.gallery/v1";
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);
    public const long MaxIndexBytes = 2 * 1024 * 1024;
    public const long MaxPreviewBytes = 2 * 1024 * 1024;
    public const int MaxEntriesPerIndex = 1000;
    public const int MaxPreviewsPerEntry = 6;
    private const long MaxCachedPreviewBytes = 64L * 1024 * 1024;

    private readonly ConcurrentDictionary<string, HomeGalleryIndex> _indexes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string MediaType, DateTimeOffset At)> _previews = new(StringComparer.Ordinal);

    /// <summary>Whether the server has gallery indexes (no Gallery tab without).</summary>
    public bool Enabled => options.Value.Home.GalleryIndexes.Length > 0;

    /// <summary>The configured indexes, read again when older than an hour.</summary>
    public async Task<IReadOnlyList<HomeGalleryIndex>> IndexesAsync(CancellationToken ct)
    {
        var result = new List<HomeGalleryIndex>();
        foreach (var url in options.Value.Home.GalleryIndexes.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct(StringComparer.Ordinal))
        {
            result.Add(await IndexAsync(url, ct));
        }
        return result;
    }

    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>
    /// A page of the entries of every index, in index order (an index is curated), filtered by <c>q</c> (title, key,
    /// description, author, design and block names, tags) and <c>tag</c>. <c>installed</c> maps pack keys to versions.
    /// </summary>
    public async Task<HomeGalleryDto> PageAsync(
        string? q, string? tag, string? cursor, int? limit, IReadOnlyDictionary<string, string> installed, CancellationToken ct)
    {
        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            throw OtomoException.Validation("invalid_limit", $"limit must be between 1 and {MaxPageSize}.");
        }
        var offset = Offset(cursor);
        var indexes = await IndexesAsync(ct);
        var all = indexes.SelectMany(i => i.Entries.Select(e => (Index: i.Url, Entry: e))).ToList();
        var tags = all.SelectMany(e => e.Entry.Tags).GroupBy(t => t, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).Take(30).ToList();
        var words = (q ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var wanted = tag?.Trim().ToLowerInvariant();
        var matches = all.Where(e => (string.IsNullOrEmpty(wanted) || e.Entry.Tags.Contains(wanted)) && words.All(w => Matches(e.Entry, w))).ToList();
        var items = matches.Skip(offset).Take(size).Select(e => Dto(e.Index, e.Entry, installed)).ToList();
        var next = offset + size < matches.Count ? Convert.ToBase64String(Encoding.UTF8.GetBytes($"o:{offset + size}")) : null;
        return new HomeGalleryDto(items, next, indexes.Select(i => new HomeGalleryIndexDto(i.Url, i.Title, i.Entries.Count, i.Error)).ToList(), tags);
    }

    private static int Offset(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return 0;
        }
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            if (text.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(text.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 0)
            {
                return n;
            }
        }
        catch (FormatException)
        {
            // Not base64: invalid below.
        }
        throw OtomoException.Validation("invalid_cursor", "The cursor is not valid.");
    }

    private static bool Matches(HomeGalleryEntry entry, string word) =>
        new[] { entry.Title, entry.Key, entry.Description, entry.AuthorId, entry.AuthorName }.Concat(entry.Designs).Concat(entry.Blocks).Concat(entry.Tags)
            .Any(text => text?.Contains(word, StringComparison.OrdinalIgnoreCase) == true);

    private static HomeGalleryEntryDto Dto(string indexUrl, HomeGalleryEntry e, IReadOnlyDictionary<string, string> installed)
    {
        var current = installed.GetValueOrDefault(e.Key);
        var newer = current is not null && SemanticVersion.TryParse(e.Version) is { } found && SemanticVersion.TryParse(current) is { } have && found > have;
        return new HomeGalleryEntryDto(indexUrl, e.Key, e.Title, e.Version, e.Description, new HomeGalleryAuthorDto(e.AuthorId, e.AuthorName, e.AuthorUrl),
            e.Tags, e.HomeApi, e.HomeApi <= HomePackValidator.HomeApi, e.Url, e.Sha256, e.Previews.Select(PreviewPath).ToList(), e.Designs, e.Blocks,
            e.UpdatedAt, current, newer);
    }

    /// <summary>The URL a preview path stands for, from the indexes as last read.</summary>
    public static string PreviewPath(string url) => $"/api/home/gallery/previews/{Hash(url)}";

    /// <summary>
    /// A preview image by the hash of its URL: only URLs of the configured indexes' entries, downloaded through the SSRF
    /// guard, PNG, JPEG, WebP or GIF by their bytes (never SVG), at most 2 MB; kept for an hour.
    /// </summary>
    public async Task<(byte[] Bytes, string MediaType)> PreviewAsync(string hash, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_previews.TryGetValue(hash, out var cached) && now - cached.At < CacheFor)
        {
            return (cached.Bytes, cached.MediaType);
        }
        var url = (await IndexesAsync(ct)).SelectMany(i => i.Entries).SelectMany(e => e.Previews).FirstOrDefault(u => Hash(u) == hash)
            ?? throw OtomoException.NotFound("preview_not_found", "No gallery entry has this preview.");
        FetchedContent? response;
        try
        {
            response = await fetcher.GetAsync(new Uri(url), MaxPreviewBytes, ct);
        }
        catch (OtomoException ex)
        {
            LogPreviewFailed(logger, url, ex.ErrorCode);
            response = null;
        }
        var type = response is { IsSuccess: true } && response.FinalUri.Scheme == Uri.UriSchemeHttps ? ImageType(response.Body) : null;
        if (type is null)
        {
            throw new OtomoException("preview_unavailable", "The preview image could not be loaded.", 502);
        }
        _previews[hash] = (response!.Body, type, now);
        Trim(now);
        return (response.Body, type);
    }

    /// <summary>A configured index by URL, or <c>400 unknown_gallery</c>.</summary>
    public string RequireIndex(string url) =>
        options.Value.Home.GalleryIndexes.FirstOrDefault(u => string.Equals(u?.Trim(), url.Trim(), StringComparison.Ordinal))?.Trim()
        ?? throw OtomoException.Validation("unknown_gallery", "This server has no gallery index with that URL.");

    /// <summary>The entry of a pack in an index (for installs and updates), or null.</summary>
    public async Task<HomeGalleryEntry?> EntryAsync(string indexUrl, string key, CancellationToken ct) =>
        (await IndexAsync(RequireIndex(indexUrl), ct)).Entries.FirstOrDefault(e => e.Key == key);

    private async Task<HomeGalleryIndex> IndexAsync(string url, CancellationToken ct)
    {
        if (_indexes.TryGetValue(url, out var known) && known.ReadAt is { } at && time.GetUtcNow() - at < CacheFor)
        {
            return known;
        }
        var gate = _locks.GetOrAdd(url, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_indexes.TryGetValue(url, out known) && known.ReadAt is { } again && time.GetUtcNow() - again < CacheFor)
            {
                return known;
            }
            var read = await ReadAsync(url, ct);
            // A failed read keeps the last good entries and tries again after the next hour.
            var index = read.Error is not null && known is { Entries.Count: > 0 } ? known with { Error = read.Error, ReadAt = read.ReadAt } : read;
            _indexes[url] = index;
            return index;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<HomeGalleryIndex> ReadAsync(string url, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        try
        {
            var uri = HomePackDownloader.HttpsUri(url);
            var response = await fetcher.GetAsync(uri, MaxIndexBytes, ct);
            if (!response.IsSuccess || response.FinalUri.Scheme != Uri.UriSchemeHttps)
            {
                return new HomeGalleryIndex(url, null, [], $"The index answered {response.StatusCode}.", now);
            }
            using var document = JsonDocument.Parse(response.Body);
            return Parse(url, document.RootElement, now);
        }
        catch (Exception ex) when (ex is OtomoException or JsonException or HttpRequestException)
        {
            LogReadFailed(logger, url, ex.GetType().Name);
            return new HomeGalleryIndex(url, null, [], ex is JsonException ? "The index is not valid JSON." : ex.Message, now);
        }
    }

    /// <summary>Reads an index document; entries with a missing or invalid field are left out.</summary>
    public static HomeGalleryIndex Parse(string url, JsonElement root, DateTimeOffset readAt)
    {
        if (root.ValueKind != JsonValueKind.Object || Text(root, "schema", 40) != Schema)
        {
            return new HomeGalleryIndex(url, null, [], $"The index is not an {Schema} document.", readAt);
        }
        var entries = new List<HomeGalleryEntry>();
        if (root.TryGetProperty("packs", out var packs) && packs.ValueKind == JsonValueKind.Array)
        {
            foreach (var pack in packs.EnumerateArray().Take(MaxEntriesPerIndex))
            {
                if (Entry(pack) is { } entry && entries.All(e => e.Key != entry.Key))
                {
                    entries.Add(entry);
                }
            }
        }
        return new HomeGalleryIndex(url, Text(root, "title", 100), entries, null, readAt);
    }

    private static HomeGalleryEntry? Entry(JsonElement pack)
    {
        if (pack.ValueKind != JsonValueKind.Object
            || Text(pack, "key", 81) is not { } key || !PackKey().IsMatch(key) || key is HomeRef.LocalKey or HomeRef.BuiltInKey
            || Text(pack, "title", 100) is not { } title
            || Text(pack, "version", 64) is not { } version || SemanticVersion.TryParse(version) is null
            || Text(pack, "url", 2000) is not { } url || !IsHttps(url)
            || Text(pack, "sha256", 64) is not { } sha || !Sha256Hex().IsMatch(sha)
            || !pack.TryGetProperty("author", out var author) || author.ValueKind != JsonValueKind.Object || Text(author, "id", 40) is not { } authorId)
        {
            return null;
        }
        var homeApi = pack.TryGetProperty("homeApi", out var api) && api.TryGetInt32(out var number) ? number : 1;
        DateTimeOffset? updatedAt = pack.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.String && u.TryGetDateTimeOffset(out var when) ? when : null;
        return new HomeGalleryEntry(key, title, version, Text(pack, "description", 500), authorId, Text(author, "name", 100),
            Text(author, "url", 2000) is { } link && IsHttps(link) ? link : null,
            Strings(pack, "tags", 20, 40).Select(t => t.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList(), homeApi, url, sha,
            Strings(pack, "previews", MaxPreviewsPerEntry, 2000).Where(IsHttps).ToList(),
            Strings(pack, "designs", 50, 100), Strings(pack, "blocks", 50, 100), updatedAt);
    }

    private static string? Text(JsonElement value, string property, int max) =>
        value.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String && p.GetString()?.Trim() is { Length: > 0 } text && text.Length <= max
        && !text.Any(char.IsControl)
            ? text
            : null;

    private static List<string> Strings(JsonElement value, string property, int count, int max) =>
        value.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!.Trim())
                .Where(s => s.Length is > 0 && s.Length <= max && !s.Any(char.IsControl)).Take(count).ToList()
            : [];

    private static bool IsHttps(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);

    private static string Hash(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));

    /// <summary>PNG, JPEG, WebP or GIF by their first bytes; anything else (SVG included) is refused.</summary>
    public static string? ImageType(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
        : null;

    /// <summary>Drops expired previews, then the oldest ones while the cache holds more than 64 MB.</summary>
    private void Trim(DateTimeOffset now)
    {
        foreach (var (hash, entry) in _previews)
        {
            if (now - entry.At >= CacheFor)
            {
                _previews.TryRemove(hash, out _);
            }
        }
        var total = _previews.Values.Sum(p => (long)p.Bytes.Length);
        foreach (var (hash, entry) in _previews.OrderBy(p => p.Value.At).ToList())
        {
            if (total <= MaxCachedPreviewBytes)
            {
                break;
            }
            if (_previews.TryRemove(hash, out _))
            {
                total -= entry.Bytes.Length;
            }
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}/[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex PackKey();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();

    [LoggerMessage(Level = LogLevel.Information, Message = "Gallery preview {Url} could not be loaded: {Reason}")]
    private static partial void LogPreviewFailed(ILogger logger, string url, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gallery index {Url} could not be read: {Reason}")]
    private static partial void LogReadFailed(ILogger logger, string url, string reason);
}
