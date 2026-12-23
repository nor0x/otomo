using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Server.Endpoints;
using Otomo.Server.Hosting;

namespace Otomo.Server.Updates;

/// <summary>
/// What the owner sees about newer otomo releases (spec 25 §5.2). <c>Status</c>: <c>disabled</c>, <c>managedByApp</c>,
/// <c>notChecked</c>, <c>upToDate</c>, <c>available</c> or <c>failed</c>; <c>Deployment</c>: <c>container</c>,
/// <c>binary</c> or <c>embedded</c>. <c>ReleaseNotes</c>: the changes of <c>LatestVersion</c> as Markdown (D84), from
/// its GitHub release; null when the release has none. Untrusted text: the SPA renders it sanitized.
/// </summary>
public sealed record ServerUpdateDto(
    string Status,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? CheckedAt,
    string Deployment,
    string? ReleaseNotes);

/// <summary>
/// The release check of the server update notice (spec 25 §6.1, D69): in server mode, a minute after start and every
/// 6 hours, it asks GitHub (anonymously) for the repository's releases and remembers the newest one this server would
/// update to. It never updates anything; the result lives in memory only.
/// </summary>
public sealed partial class ServerUpdateChecker : BackgroundService
{
    public const string HttpClientName = "otomo-server-updates";
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    /// <summary>"Check now" within this time of the last check answers with that check's result.</summary>
    public static readonly TimeSpan MinimumSpacing = TimeSpan.FromMinutes(1);

    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>Longer release notes are cut here; the release page has the rest.</summary>
    public const int MaxNotesChars = 20_000;

    /// <summary>The markers <c>scripts/release.sh notes</c> puts around a release's changes (D84).</summary>
    public const string NotesStart = "<!-- otomo:changes -->";
    public const string NotesEnd = "<!-- /otomo:changes -->";

    private readonly IHttpClientFactory _http;
    private readonly TimeProvider _time;
    private readonly ILogger<ServerUpdateChecker> _logger;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly Lock _lock = new();
    private readonly string? _repository;
    private readonly Uri? _releasesApi;
    private readonly string _status;

    private string? _result;
    private SemanticVersion? _latest;
    private DateTimeOffset? _publishedAt;
    private string? _notes;
    private DateTimeOffset? _checkedAt;
    private bool _failing;
    private SemanticVersion? _announced;

    public ServerUpdateChecker(IHttpClientFactory http, IOptions<OtomoServerOptions> options, TimeProvider time, ILogger<ServerUpdateChecker> logger)
    {
        _http = http;
        _time = time;
        _logger = logger;
        var o = options.Value;
        Deployment = ServerDeployment.Detect(o.Mode);
        _repository = CheckRepository(o.Updates.Repository ?? BuildRepository());
        _releasesApi = !string.IsNullOrWhiteSpace(o.Updates.ReleasesUrl)
            ? CheckReleasesUrl(o.Updates.ReleasesUrl)
            : _repository is null ? null : new Uri($"https://api.github.com/repos/{_repository["https://github.com/".Length..]}/releases?per_page=30");
        _status = o.Mode == OtomoHostMode.Embedded ? "managedByApp"
            : !o.Updates.Check || _repository is null || _releasesApi is null ? "disabled"
            : "notChecked";
    }

    /// <summary>This server's version: the informational version without build metadata.</summary>
    public static SemanticVersion CurrentVersion { get; } =
        SemanticVersion.TryParse(typeof(ServerUpdateChecker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        ?? SemanticVersion.TryParse(ServerInfo.Version)!;

    public string Deployment { get; }

    public bool Enabled => _status == "notChecked";

    public ServerUpdateDto Current
    {
        get
        {
            lock (_lock)
            {
                var latest = _latest?.ToString();
                return new ServerUpdateDto(
                    _result ?? _status,
                    CurrentVersion.ToString(),
                    latest,
                    _repository is null ? null : latest is null ? $"{_repository}/releases" : $"{_repository}/releases/tag/v{latest}",
                    _publishedAt,
                    _checkedAt,
                    Deployment,
                    _notes);
            }
        }
    }

    /// <summary>"Check now": checks unless the last check is less than <see cref="MinimumSpacing"/> old.</summary>
    public async Task<ServerUpdateDto> CheckNowAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            throw OtomoException.Conflict("updates_disabled", _status == "managedByApp"
                ? "The desktop app updates this server."
                : "This server does not look for updates (Otomo:Updates:Check).");
        }
        DateTimeOffset? last;
        lock (_lock)
        {
            last = _checkedAt;
        }
        if (last is null || _time.GetUtcNow() - last >= MinimumSpacing)
        {
            await CheckAsync(ct).ConfigureAwait(false);
        }
        return Current;
    }

    /// <summary>One check: asks the releases API and updates the state. Never throws but for cancellation.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            return;
        }
        await _checking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<Release> releases;
            try
            {
                releases = await FetchAsync(ct).ConfigureAwait(false);
            }
            // A refused request is a failure even when the server is stopping: only the cancellation itself is not.
            catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException
                || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                bool first;
                lock (_lock)
                {
                    first = !_failing;
                    _failing = true;
                    _result = "failed";
                    _checkedAt = _time.GetUtcNow();
                }
                if (first)
                {
                    LogFailed(_logger, e is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" : e.GetType().Name);
                }
                return;
            }

            var newest = Choose(releases, CurrentVersion);
            SemanticVersion? announce = null;
            lock (_lock)
            {
                _failing = false;
                _checkedAt = _time.GetUtcNow();
                _latest = newest?.Version;
                _publishedAt = newest?.PublishedAt;
                _notes = newest?.Notes;
                _result = newest is not null && newest.Version > CurrentVersion ? "available" : "upToDate";
                if (_result == "available" && _announced != newest!.Version)
                {
                    _announced = announce = newest.Version;
                }
            }
            if (announce is not null)
            {
                LogAvailable(_logger, announce.ToString(), CurrentVersion.ToString());
            }
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>
    /// The newest release this server would update to: tags <c>v&lt;SemVer&gt;</c>, no drafts, and prereleases only for a
    /// prerelease server. Null when there is none.
    /// </summary>
    public static Release? Choose(IEnumerable<Release> releases, SemanticVersion current) =>
        releases
            .Where(r => !r.Draft && (current.IsPrerelease || !r.Prerelease))
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();

    public override void Dispose()
    {
        _checking.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            return;
        }
        var delay = FirstCheckDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, _time, stoppingToken).ConfigureAwait(false);
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // CheckAsync handles the failures it expects; anything else must not stop the host either (spec 25 §6.1).
                LogUnexpected(_logger, e);
            }
            delay = CheckInterval;
        }
    }

    private async Task<IReadOnlyList<Release>> FetchAsync(CancellationToken ct)
    {
        var client = _http.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, _releasesApi);
        // GitHub refuses requests without a User-Agent; nothing in it names the owner or the workspace.
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("otomo-server", CurrentVersion.ToString()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new InvalidDataException("The releases list is too large.");
        }
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidDataException("The releases list is too large.");
            }
            buffer.Write(chunk, 0, read);
        }
        return Parse(buffer.ToArray());
    }

    /// <summary>The releases of a GitHub releases list whose tag is <c>v&lt;SemVer&gt;</c>; anything else is skipped.</summary>
    public static IReadOnlyList<Release> Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The releases list is not an array.");
        }
        var releases = new List<Release>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
                || SemanticVersion.TryParse(tag.GetString(), allowV: true) is not { } version
                || !tag.GetString()!.StartsWith('v'))
            {
                continue;
            }
            var draft = item.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
            var prerelease = version.IsPrerelease || (item.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True);
            DateTimeOffset? published = item.TryGetProperty("published_at", out var at) && at.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.ToUniversalTime()
                : null;
            var notes = item.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                ? Notes(body.GetString())
                : null;
            releases.Add(new Release(version, draft, prerelease, published, notes));
        }
        return releases;
    }

    /// <summary>
    /// The changes of a release body: the text between <see cref="NotesStart"/> and <see cref="NotesEnd"/> (or the end),
    /// trimmed and cut at <see cref="MaxNotesChars"/>. Null for a body without the markers (releases before D84).
    /// </summary>
    public static string? Notes(string? body)
    {
        var start = body?.IndexOf(NotesStart, StringComparison.Ordinal) ?? -1;
        if (start < 0)
        {
            return null;
        }
        var text = body![(start + NotesStart.Length)..];
        var end = text.IndexOf(NotesEnd, StringComparison.Ordinal);
        if (end >= 0)
        {
            text = text[..end];
        }
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (text.Length > MaxNotesChars)
        {
            // Not inside a surrogate pair; at the last line break before the limit when there is one.
            var cut = text.LastIndexOf('\n', MaxNotesChars - 1);
            text = text[..(cut > 0 ? cut : char.IsHighSurrogate(text[MaxNotesChars - 1]) ? MaxNotesChars - 1 : MaxNotesChars)].TrimEnd() + "\n\n…";
        }
        return text.Length == 0 ? null : text;
    }

    private static string? BuildRepository() =>
        typeof(ServerUpdateChecker).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "OtomoUpdateRepository")?.Value;

    /// <summary><c>https://github.com/&lt;owner&gt;/&lt;repo&gt;</c> without a trailing slash, or null (disabled).</summary>
    public static string? CheckRepository(string? value)
    {
        var trimmed = value?.Trim().TrimEnd('/');
        return trimmed is not null && RepositoryPattern().IsMatch(trimmed) ? trimmed : null;
    }

    private static Uri? CheckReleasesUrl(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;

    [GeneratedRegex("^https://github\\.com/[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "otomo {Latest} is available; this server runs {Current} (Settings → About)")]
    private static partial void LogAvailable(ILogger logger, string latest, string current);

    [LoggerMessage(Level = LogLevel.Information, Message = "Looking for otomo releases failed ({Reason}); trying again later")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Looking for otomo releases failed unexpectedly; trying again later")]
    private static partial void LogUnexpected(ILogger logger, Exception exception);

    /// <summary>One release of the list; <paramref name="Notes"/> as <see cref="ServerUpdateChecker.Notes(string?)"/> reads them.</summary>
    public sealed record Release(SemanticVersion Version, bool Draft, bool Prerelease, DateTimeOffset? PublishedAt, string? Notes = null);
}

/// <summary>How this server runs (spec 25 §3): <c>container</c>, <c>embedded</c> or <c>binary</c>.</summary>
public static class ServerDeployment
{
    public static string Detect(OtomoHostMode mode) =>
        mode == OtomoHostMode.Embedded ? "embedded"
        : File.Exists("/.dockerenv") || File.Exists("/run/.containerenv")
            || string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)
            ? "container"
            : "binary";
}
