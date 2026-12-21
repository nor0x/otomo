namespace Otomo.App.Shared.WebHost;

/// <summary>
/// The microphone rule of the web hosts (spec 29 §8, SP-09): a page may capture audio only on an allowed origin of
/// <see cref="WebNavigationPolicy"/> (the bundled SPA or the active server) and only audio, never the camera or the
/// screen. The platform's own microphone permission is asked after this rule allows a request. Frames of untrusted
/// content are sandboxed (opaque origins, <see cref="NativeFrames"/>), so they never match an allowed origin.
/// </summary>
public static class MediaCapturePolicy
{
    /// <summary>Whether a capture request may go on to the platform's permission.</summary>
    /// <param name="navigation">The host's navigation policy, for the allowed origins now.</param>
    /// <param name="origin">The origin of the page (or frame) that asks, as the platform reports it; null when unknown.</param>
    /// <param name="audio">The request includes a microphone.</param>
    /// <param name="video">The request includes a camera or a screen.</param>
    public static bool Allows(WebNavigationPolicy navigation, string? origin, bool audio, bool video)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        return audio && !video && navigation.IsAllowedOrigin(Normalize(origin));
    }

    /// <summary>
    /// Platforms report origins in different shapes (<c>https://host:443</c>, a trailing slash, upper case); this
    /// gives the <see cref="WebOrigin"/> form.
    /// </summary>
    public static string? Normalize(string? origin) =>
        origin is null ? null : WebOrigin.OfNavigation(origin.TrimEnd('/') + "/");
}
