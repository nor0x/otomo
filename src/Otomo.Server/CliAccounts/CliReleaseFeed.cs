using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.ExternalHarness;
using Otomo.Server.Updates;

namespace Otomo.Server.CliAccounts;

/// <summary>The newest release of a CLI as the npm registry's <c>latest</c> tag names it, and when it was asked.</summary>
public sealed record CliRelease(string Version, DateTimeOffset CheckedAt);

/// <summary>
/// The CLIs' newest versions (spec 28 §6.12): a minute after start and then once a day, the server asks the npm registry
/// for the <c>latest</c> dist-tag of each adapter's package. No sandbox and no credential are involved; the request names
/// only the package. It respects the proxy settings of the process (<c>HTTPS_PROXY</c>), fails quietly when offline and
/// keeps the last answer in memory. It never installs anything.
/// </summary>
public sealed partial class CliReleaseFeed : BackgroundService
{
    public const string HttpClientName = "otomo-cli-releases";
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    public const int MaxResponseBytes = 64 * 1024;

    private readonly IHttpClientFactory _http;
    private readonly IReadOnlyList<IExternalCliAdapter> _adapters;
    private readonly CliAccountOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CliReleaseFeed> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<ExternalCliKind, CliRelease> _latest = [];
    private bool _failing;

    public CliReleaseFeed(IHttpClientFactory http, IEnumerable<IExternalCliAdapter> adapters, IOptions<CliAccountOptions> options, TimeProvider time,
        ILogger<CliReleaseFeed> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _adapters = [.. adapters];
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public bool Enabled => _options.CheckReleases && Uri.TryCreate(_options.RegistryUrl, UriKind.Absolute, out _);

    /// <summary>The newest known release of <paramref name="cli"/>; null before the first successful check.</summary>
    public CliRelease? Latest(ExternalCliKind cli)
    {
        lock (_lock)
        {
            return _latest.TryGetValue(cli, out var release) ? release : null;
        }
    }

    /// <summary>The adapter's tested range for <paramref name="cli"/>.</summary>
    public CliVersionRange? Tested(ExternalCliKind cli) => _adapters.FirstOrDefault(a => a.Kind == cli)?.TestedVersions;

    /// <summary>One check of every CLI. Never throws but for cancellation; a failed CLI keeps its last answer.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            return;
        }
        var failed = false;
        foreach (var adapter in _adapters)
        {
            try
            {
                var version = await FetchLatestAsync(adapter.Install.NpmPackage, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    _latest[adapter.Kind] = new CliRelease(version, _time.GetUtcNow());
                }
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException
                || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                failed = true;
                if (!_failing)
                {
                    LogFailed(_logger, adapter.Install.NpmPackage, e is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" : e.GetType().Name);
                }
            }
        }
        _failing = failed;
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
                // CheckAsync handles the failures it expects; anything else must not stop the host either.
                LogUnexpected(_logger, e);
            }
            delay = TimeSpan.FromHours(Math.Max(1, _options.ReleaseCheckHours));
        }
    }

    /// <summary>The registry's dist-tags URL of a package (<c>@scope/name</c> keeps its slash escaped, as npm does).</summary>
    public static Uri DistTagsUrl(string registry, string package)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(package);
        var root = registry.EndsWith('/') ? registry : registry + "/";
        return new Uri(root + "-/package/" + package.Replace("/", "%2F", StringComparison.Ordinal) + "/dist-tags");
    }

    private async Task<string> FetchLatestAsync(string package, CancellationToken ct)
    {
        var client = _http.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, DistTagsUrl(_options.RegistryUrl, package));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("otomo-server", ServerUpdateChecker.CurrentVersion.ToString()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new InvalidDataException("The dist-tags answer is too large.");
        }
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[MaxResponseBytes + 1];
        var length = 0;
        int read;
        while ((read = await body.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false)) > 0)
        {
            length += read;
            if (length > MaxResponseBytes)
            {
                throw new InvalidDataException("The dist-tags answer is too large.");
            }
        }
        return ParseLatest(buffer.AsSpan(0, length));
    }

    /// <summary>The <c>latest</c> tag of a dist-tags answer; untrusted (D16), so only a SemVer string is accepted.</summary>
    public static string ParseLatest(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.String
            && SemanticVersion.TryParse(latest.GetString()) is { } version)
        {
            return version.ToString();
        }
        throw new JsonException("The dist-tags answer has no SemVer latest tag.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The CLI release check for {Package} failed ({Reason}); it tries again later")]
    private static partial void LogFailed(ILogger logger, string package, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The CLI release check failed unexpectedly")]
    private static partial void LogUnexpected(ILogger logger, Exception e);
}
