using Otomo.Runtime.Tools.Builtin;

namespace Otomo.Server.Home;

/// <summary>
/// Testing only (<c>Otomo:Testing:HomeFetchDir</c>, set by the Playwright server): answers
/// <c>https://&lt;host&gt;/&lt;path&gt;</c> with the file <c>&lt;dir&gt;/&lt;host&gt;/&lt;path&gt;</c>, so gallery indexes,
/// previews and pack zips come from fixtures without network access. Never set in production.
/// </summary>
public sealed class DirectoryHomePackFetcher(string root) : IHomePackFetcher
{
    public const string ConfigKey = "Otomo:Testing:HomeFetchDir";

    public async Task<FetchedContent> GetAsync(Uri uri, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var baseDir = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(baseDir, uri.Host, Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/')));
        if (uri.Scheme != Uri.UriSchemeHttps || !path.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path))
        {
            return new FetchedContent(uri, 404, "text/plain", null, []);
        }
        var body = await File.ReadAllBytesAsync(path, ct);
        if (body.Length > maxBytes)
        {
            throw new Core.OtomoException("response_too_large", $"The response is larger than {maxBytes} bytes.");
        }
        return new FetchedContent(uri, 200, "application/octet-stream", null, body);
    }
}
