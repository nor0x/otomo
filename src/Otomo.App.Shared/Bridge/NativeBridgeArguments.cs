using System.Text.RegularExpressions;

namespace Otomo.App.Shared.Bridge;

/// <summary>
/// Checks of bridge arguments, which are untrusted (D16). Failures throw <see cref="NativeBridgeException"/> with
/// <see cref="NativeBridgeErrorCodes.InvalidArgument"/> and a message that names the rule, never the value (it could be
/// large or carry a token).
/// </summary>
internal static partial class NativeBridgeArguments
{
    /// <summary>A URL the bridge accepts (a server's base URL, a URL to share).</summary>
    public const int MaxUrlLength = 2048;

    public static NativeBridgeException Invalid(string message) => new(NativeBridgeErrorCodes.InvalidArgument, message);

    /// <summary>A non-empty string of at most <paramref name="maxLength"/> characters without control characters.</summary>
    public static string Line(string? value, int maxLength, string message) =>
        value is { Length: > 0 } && value.Length <= maxLength && !value.Any(char.IsControl) && value.Trim().Length > 0
            ? value
            : throw Invalid(message);

    /// <summary>A string of at most <paramref name="maxLength"/> characters; line breaks and tabs are allowed, other control characters are not.</summary>
    public static string Text(string? value, int maxLength, string message) =>
        value is not null && value.Length <= maxLength && !value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
            ? value
            : throw Invalid(message);

    /// <summary>An absolute <c>http</c> or <c>https</c> URL with a host, without user info, of at most <see cref="MaxUrlLength"/> characters.</summary>
    public static Uri WebUrl(string? value, string message) =>
        value is { Length: > 0 and <= MaxUrlLength }
        && Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https"
        && url.Host.Length > 0
        && url.UserInfo.Length == 0
            ? url
            : throw Invalid(message);

    /// <summary>A server profile ID: 1–64 letters, digits, <c>.</c>, <c>_</c> or <c>-</c> (a GUID, or <c>local</c>).</summary>
    public static string ProfileId(string? value, string method) =>
        value is not null && ProfileIdPattern().IsMatch(value)
            ? value
            : throw Invalid($"{method} needs a profileId of 1 to 64 letters, digits, '.', '_' or '-'.");

    /// <summary>A pairing code: 4–32 letters, digits or <c>-</c> (spec 03 §5.6: <c>K7QP-M3XD</c>).</summary>
    public static string PairingCode(string? value) =>
        value is not null && PairingCodePattern().IsMatch(value)
            ? value
            : throw Invalid("addProfileByPairing needs a code of 4 to 32 letters, digits or '-'.");

    /// <summary>
    /// An entry of a file picker's accept list, as HTML's <c>accept</c> takes it: an extension (<c>.pdf</c>) or a MIME
    /// type with an optional wildcard subtype (<c>image/*</c>, <c>text/markdown</c>).
    /// </summary>
    public static bool IsAcceptEntry(string? value) =>
        value is not null && (ExtensionPattern().IsMatch(value) || MimeTypePattern().IsMatch(value));

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex ProfileIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9-]{4,32}$")]
    private static partial Regex PairingCodePattern();

    [GeneratedRegex(@"^\.[A-Za-z0-9][A-Za-z0-9_+-]{0,31}$")]
    private static partial Regex ExtensionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]{0,63}/(\*|[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]{0,63})$")]
    private static partial Regex MimeTypePattern();
}
