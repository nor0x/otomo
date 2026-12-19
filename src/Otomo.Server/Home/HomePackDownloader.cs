using System.Text.Json;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Hosting;

namespace Otomo.Server.Home;

/// <summary>An HTTP GET through the SSRF guard (a seam for tests).</summary>
public interface IHomePackFetcher
{
    Task<FetchedContent> GetAsync(Uri uri, long maxBytes, CancellationToken ct);
}

/// <summary>
/// Downloads through <see cref="PublicHttpFetcher"/> (spec 26 §8.4): no private, loopback or link-local addresses after
/// DNS, redirects checked again, 30 seconds.
/// </summary>
public sealed class PublicHomePackFetcher(PublicHttpFetcher fetcher) : IHomePackFetcher
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public Task<FetchedContent> GetAsync(Uri uri, long maxBytes, CancellationToken ct) => fetcher.GetAsync(uri, maxBytes, Timeout, ct);
}

/// <summary>A downloaded pack zip and where it came from.</summary>
public sealed record DownloadedPack(byte[] Zip, string Url);

/// <summary>
/// URL import (spec 26 §6.9): an <c>https</c> URL of a zip, or <c>https://github.com/&lt;owner&gt;/&lt;repo&gt;</c> (the latest
/// release's asset ending in <c>.otomo-pack.zip</c>, else the default branch's archive).
/// </summary>
public sealed class HomePackDownloader(IHomePackFetcher fetcher, IOptions<OtomoServerOptions> options)
{
    public const string AssetSuffix = ".otomo-pack.zip";

    public async Task<DownloadedPack> DownloadAsync(string url, CancellationToken ct)
    {
        if (!options.Value.Home.AllowUrlImport)
        {
            throw OtomoException.Forbidden("url_import_disabled", "Importing packs from URLs is turned off on this server.");
        }
        var uri = HttpsUri(url);
        var max = options.Value.Home.MaxPackBytes;
        if (GitHubRepository(uri) is { } repository)
        {
            uri = await GitHubZipAsync(repository.Owner, repository.Repo, ct);
        }
        var response = await fetcher.GetAsync(uri, max, ct);
        if (!response.IsSuccess)
        {
            throw new OtomoException("download_failed", $"{uri} answered {response.StatusCode}.", 422);
        }
        if (response.FinalUri.Scheme != Uri.UriSchemeHttps)
        {
            throw OtomoException.Validation("invalid_url", "The download was redirected to a URL that is not https.");
        }
        return new DownloadedPack(response.Body, url.Trim());
    }

    /// <summary>An absolute <c>https</c> URL, else <c>400 invalid_url</c>.</summary>
    public static Uri HttpsUri(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw OtomoException.Validation("invalid_url", "Give an https URL of a pack zip or a GitHub repository.");
        }
        return uri;
    }

    /// <summary><c>https://github.com/&lt;owner&gt;/&lt;repo&gt;</c> (with or without <c>.git</c> or a trailing slash).</summary>
    public static (string Owner, string Repo)? GitHubRepository(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.')))
        {
            return null;
        }
        var repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        return repo.Length == 0 ? null : (parts[0], repo);
    }

    private async Task<Uri> GitHubZipAsync(string owner, string repo, CancellationToken ct)
    {
        const long MaxJson = 1024 * 1024;
        var release = await fetcher.GetAsync(new Uri($"https://api.github.com/repos/{owner}/{repo}/releases/latest"), MaxJson, ct);
        if (release.IsSuccess && ParseJson(release.Body) is { } releaseJson
            && releaseJson.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.TryGetProperty("name", out var name) && name.GetString() is { } file && file.EndsWith(AssetSuffix, StringComparison.OrdinalIgnoreCase)
                    && asset.TryGetProperty("browser_download_url", out var download) && download.GetString() is { } link)
                {
                    return HttpsUri(link);
                }
            }
        }
        var repository = await fetcher.GetAsync(new Uri($"https://api.github.com/repos/{owner}/{repo}"), MaxJson, ct);
        if (!repository.IsSuccess || ParseJson(repository.Body) is not { } repoJson
            || !repoJson.TryGetProperty("default_branch", out var branch) || branch.GetString() is not { Length: > 0 } defaultBranch)
        {
            throw new OtomoException("download_failed", $"GitHub has no public repository {owner}/{repo}.", 422);
        }
        return new Uri($"https://codeload.github.com/{owner}/{repo}/zip/refs/heads/{Uri.EscapeDataString(defaultBranch)}");
    }

    private static JsonElement? ParseJson(byte[] body)
    {
        try
        {
            return JsonElement.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
