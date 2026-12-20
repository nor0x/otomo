using System.Text.RegularExpressions;

namespace Otomo.ExternalHarness;

/// <summary>
/// What a CLI's error message means (spec 28 §6.8, §6.11; the texts from CA-01's spike): a reached plan limit, a rejected
/// credential, or another error. Only the CLI's own error messages are classified, never tool output.
/// </summary>
public static partial class ExternalCliErrorText
{
    public static string Classify(string? message) =>
        string.IsNullOrEmpty(message) ? ExternalCliErrors.CliError
        : LimitText().IsMatch(message) ? ExternalCliErrors.LimitReached
        : AuthText().IsMatch(message) ? ExternalCliErrors.NotSignedIn
        : ExternalCliErrors.CliError;

    // Claude Code: "You've hit your limit · resets …"; Codex: "You’ve hit your usage limit …", "Quota exceeded".
    [GeneratedRegex(@"\bhit your (usage )?limit\b|\bquota exceeded\b|\busage limit (reached|exceeded)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitText();

    // Claude Code: "Failed to authenticate", "OAuth token has expired", "Invalid API key", HTTP 401; Codex: "Your access
    // token could not be refreshed …", "unexpected status 401 Unauthorized".
    [GeneratedRegex(@"failed to authenticate|oauth token has expired|invalid api key|\b401 unauthorized\b|\bstatus 401\b|access token could not be refreshed",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthText();
}
