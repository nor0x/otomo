namespace Otomo.App.Shared.WebHost;

/// <summary>Origins as the web view compares them: <c>scheme://host[:port]</c>, lower case, no path, no user info.</summary>
public static class WebOrigin
{
    /// <summary>The origin of an absolute <c>http</c> or <c>https</c> URL; null for anything else.</summary>
    public static string? Of(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && url.Scheme is "http" or "https" && url.Host.Length > 0
            ? $"{url.Scheme}://{url.Authority}"
            : null;
    }

    /// <summary>
    /// The origin a navigation to <paramref name="url"/> ends up on, for any scheme with a host (the bundled origin's
    /// custom scheme included). A <c>blob:</c> URL has the origin of the URL inside it. Null when there is none.
    /// </summary>
    public static string? OfNavigation(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            url = url[5..];
        }
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0
            ? $"{uri.Scheme}://{uri.Authority}"
            : null;
    }
}
