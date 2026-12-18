namespace Otomo.App.Shared.WebHost;

/// <summary>
/// Which link an Android activity start hands to <see cref="DeepLinkRouter"/> (spec 21 §6.5, NA-08): the intent filter
/// on <c>MainActivity</c> and clicked notifications both start it with <c>android.intent.action.VIEW</c> and an
/// <c>otomo:</c> URI. Plain strings, so the rule is tested without Android; the router checks the link itself (D42).
/// </summary>
public static class DeepLinkIntent
{
    /// <summary><c>Intent.ActionView</c>.</summary>
    public const string ActionView = "android.intent.action.VIEW";

    /// <summary>
    /// The link to open, or null. <paramref name="fromHistory"/> (Android's <c>FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY</c>,
    /// the recents screen) and <paramref name="restored"/> (an activity recreated with its saved state) repeat an
    /// intent that was already handled, so they open nothing.
    /// </summary>
    public static string? LinkToOpen(string? action, string? data, bool fromHistory, bool restored)
    {
        if (fromHistory || restored || action != ActionView || string.IsNullOrEmpty(data))
        {
            return null;
        }
        return data.StartsWith(DeepLink.Scheme + ":", StringComparison.OrdinalIgnoreCase) ? data : null;
    }
}
