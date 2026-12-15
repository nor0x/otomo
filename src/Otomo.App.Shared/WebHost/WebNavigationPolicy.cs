namespace Otomo.App.Shared.WebHost;

/// <summary>What a web host does with a navigation (spec 21 §8).</summary>
public enum NavigationDecision
{
    /// <summary>The web view navigates.</summary>
    Allow,

    /// <summary>The web view stays; the URL goes to the external browser (<see cref="Platform.IExternalLauncher"/>).</summary>
    OpenExternal,

    /// <summary>The web view stays and nothing else happens.</summary>
    Block,
}

/// <summary>
/// The navigation rule of spec 21 §8: the web view only shows the bundled origin and the active server's origin;
/// other web pages open in the external browser. Platform-neutral, so every web host applies the same rule.
/// </summary>
/// <param name="bundledOrigin">The origin the host serves the bundled SPA from, such as <c>app://0.0.0.1</c>.</param>
/// <param name="activeServerOrigin">The active server's origin now, or null without one (read on every decision).</param>
public sealed class WebNavigationPolicy(string bundledOrigin, Func<string?> activeServerOrigin)
{
    /// <summary>Schemes the external browser may get. Anything else (<c>file:</c>, <c>data:</c>, other apps' schemes) is blocked.</summary>
    private static readonly string[] ExternalSchemes = ["http", "https", "mailto"];

    public string BundledOrigin { get; } = bundledOrigin;

    /// <summary>The origins the web view may show, the injected script runs on, and the page's CSP admits (D38).</summary>
    public IReadOnlyList<string> AllowedOrigins()
    {
        var server = activeServerOrigin();
        return server is null || string.Equals(server, BundledOrigin, StringComparison.Ordinal) ? [BundledOrigin] : [BundledOrigin, server];
    }

    public bool IsAllowedOrigin(string? origin) =>
        origin is not null && AllowedOrigins().Contains(origin, StringComparer.OrdinalIgnoreCase);

    /// <summary>Decides a navigation of the page or of one of its frames.</summary>
    /// <param name="url">The target URL.</param>
    /// <param name="newWindow">The page asked for a new window (<c>target="_blank"</c>, <c>window.open</c>). The app has one window.</param>
    /// <param name="userGesture">The user started it (a click or key press), not a script on its own.</param>
    public NavigationDecision Decide(string url, bool newWindow, bool userGesture)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!newWindow && (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase) || url.Equals("about:srcdoc", StringComparison.OrdinalIgnoreCase)))
        {
            // Empty frames take their creator's origin.
            return NavigationDecision.Allow;
        }
        if (IsAllowedOrigin(WebOrigin.OfNavigation(url)))
        {
            return newWindow ? NavigationDecision.Block : NavigationDecision.Allow;
        }
        // Only what the user asked for leaves the app: a page or frame must not open the browser by itself (D16).
        return userGesture && Uri.TryCreate(url, UriKind.Absolute, out var target) && CanOpenExternally(target)
            ? NavigationDecision.OpenExternal
            : NavigationDecision.Block;
    }

    /// <summary>Whether <paramref name="url"/> may go to the external browser: absolute <c>http</c>, <c>https</c> or <c>mailto</c>.</summary>
    public static bool CanOpenExternally(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && ExternalSchemes.Contains(url.Scheme);
    }
}
