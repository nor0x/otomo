namespace Otomo.App.Shared.Platform;

/// <summary>
/// The rule for text a QR scanner hands to the SPA (spec 21 §9.1 NA-04, NA-07): 1 to 4,096 characters. Longer text is
/// not a pairing link and counts as nothing scanned. Scanned text is untrusted (D16): <c>/connect</c> parses it.
/// </summary>
public static class ScannedText
{
    public const int MaxLength = 4096;

    public static bool IsUsable(string? text) => text is { Length: > 0 and <= MaxLength };

    /// <summary>The first usable text of what a camera frame decoded, or null; a scanner keeps scanning on null.</summary>
    public static string? FirstUsable(IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.FirstOrDefault(IsUsable);
    }
}
