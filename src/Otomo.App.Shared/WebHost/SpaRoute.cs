namespace Otomo.App.Shared.WebHost;

/// <summary>
/// A route of the SPA (<c>/inbox</c>, <c>/agents/…/threads/…?x=1</c>) as the native side accepts it from untrusted
/// sources (notification routes, deep links; D16): a path on the page's own origin, never a URL of another site.
/// The injected script's <c>isRoute</c> applies the same rule (<see cref="NativeHostScript"/>).
/// </summary>
public static class SpaRoute
{
    public const int MaxLength = 2048;

    /// <summary>
    /// Whether <paramref name="route"/> starts with a single <c>/</c> and has no backslash, whitespace or control
    /// character. <c>//host</c> and <c>/\host</c> are refused: a browser resolves both to another site on http(s) origins.
    /// </summary>
    public static bool IsValid(string? route)
    {
        if (route is not { Length: > 0 and <= MaxLength } || route[0] != '/' || (route.Length > 1 && route[1] == '/'))
        {
            return false;
        }
        foreach (var c in route)
        {
            if (c <= ' ' || c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }
        }
        return true;
    }
}
