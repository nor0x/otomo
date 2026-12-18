using System.Buffers.Text;
using System.Text;
using System.Text.RegularExpressions;

namespace Otomo.App.Shared.WebHost;

/// <summary>
/// An <c>otomo://</c> link the app was opened with (glossary: deep link; spec 21 §6.5, D42): <see cref="Open"/>
/// (<c>otomo://open?route=/…</c>) or <see cref="Pair"/> (a pairing link, spec 03 §5.6). Links come from any program of
/// the user, from notifications and from scanned or pasted text, so they are untrusted (D16): <see cref="Parse"/> keeps
/// only what passes the rules and drops everything else.
/// </summary>
public abstract partial record DeepLink
{
    public const string Scheme = "otomo";

    /// <summary>Longer text is not a deep link.</summary>
    public const int MaxLength = 4096;

    /// <summary>The longest server URL a pairing link may carry (the bridge's limit for URLs).</summary>
    public const int MaxServerUrlLength = 2048;

    private DeepLink()
    {
    }

    /// <summary><c>otomo://open?route=/…</c>: opens <paramref name="Route"/>, a <see cref="SpaRoute"/>, in the SPA.</summary>
    public sealed record Open(string Route) : DeepLink
    {
        public override string? ToSpaRoute() => Route;
    }

    /// <summary>
    /// A pairing link: <paramref name="ServerUrl"/> (absolute http or https, without user info, query or fragment, no
    /// trailing <c>/</c>) and <paramref name="Code"/>. It never pairs by itself: it opens <c>/connect</c> with both filled in.
    /// </summary>
    public sealed record Pair(string ServerUrl, string Code) : DeepLink
    {
        /// <summary>The link rebuilt from its checked parts: nothing else of the original reaches the page.</summary>
        public string ToLink() =>
            $"{Scheme}://pair?url={Base64Url.EncodeToString(Encoding.UTF8.GetBytes(ServerUrl))}&code={Code}";

        /// <summary><c>/connect?pair=&lt;link&gt;</c>, or null when the result is longer than a route may be.</summary>
        public override string? ToSpaRoute()
        {
            var route = "/connect?pair=" + Uri.EscapeDataString(ToLink());
            return SpaRoute.IsValid(route) ? route : null;
        }
    }

    /// <summary>The route the SPA opens for this link, or null when there is none.</summary>
    public abstract string? ToSpaRoute();

    /// <summary>The link that opens <paramref name="route"/> (a notification's click target), or null for an invalid route.</summary>
    public static string? OpenLink(string? route) =>
        SpaRoute.IsValid(route) ? $"{Scheme}://open?route={Uri.EscapeDataString(route!)}" : null;

    /// <summary>The link in <paramref name="text"/>, or null when it is not one the app accepts.</summary>
    /// <remarks>
    /// Query values are decoded as a browser's <c>URLSearchParams</c> does (<c>+</c> is a space), which the SPA's
    /// <c>parsePairingLink</c> uses too. A parameter the link needs must appear once; other parameters are ignored.
    /// </remarks>
    public static DeepLink? Parse(string? text)
    {
        if (text is null)
        {
            return null;
        }
        text = text.Trim();
        if (text.Length is 0 or > MaxLength
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            || uri.UserInfo.Length > 0
            || !uri.IsDefaultPort
            || uri.AbsolutePath is not ("" or "/"))
        {
            return null;
        }
        var query = Query(uri.Query);
        if (query is null)
        {
            return null;
        }
        return uri.Host switch
        {
            "open" => Single(query, "route") is { } route && SpaRoute.IsValid(route) ? new Open(route) : null,
            "pair" => ParsePair(query),
            _ => null,
        };
    }

    private static Pair? ParsePair(List<KeyValuePair<string, string>> query)
    {
        if (Single(query, "code") is not { } code || !PairingCode().IsMatch(code)
            || Single(query, "url") is not { } encoded || !Base64UrlText().IsMatch(encoded))
        {
            return null;
        }
        string decoded;
        try
        {
            decoded = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(Base64Url.DecodeFromChars(encoded));
        }
        catch (FormatException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        return CheckedServerUrl(decoded) is { } url ? new Pair(url, code) : null;
    }

    /// <summary>The rule of <c>serverUrl</c> in <c>web/src/lib/native/pairing.ts</c>: absolute http(s) with a host, no user info, query or fragment.</summary>
    private static string? CheckedServerUrl(string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > MaxServerUrlLength
            || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https")
            || url.Host.Length == 0
            || url.UserInfo.Length > 0
            || url.Query.Length > 0
            || url.Fragment.Length > 0
            || text.Contains('?', StringComparison.Ordinal)
            || text.Contains('#', StringComparison.Ordinal))
        {
            return null;
        }
        return url.AbsoluteUri.TrimEnd('/');
    }

    private static string? Single(List<KeyValuePair<string, string>> query, string name)
    {
        string? value = null;
        foreach (var (key, v) in query)
        {
            if (key == name)
            {
                if (value is not null)
                {
                    return null;
                }
                value = v;
            }
        }
        return value;
    }

    private static List<KeyValuePair<string, string>>? Query(string query)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var name = Decode(equals < 0 ? part : part[..equals]);
            var value = Decode(equals < 0 ? "" : part[(equals + 1)..]);
            if (name is null || value is null)
            {
                return null;
            }
            result.Add(new(name, value));
        }
        return result;
    }

    private static string? Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]{4,32}$")]
    private static partial Regex PairingCode();

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex Base64UrlText();
}
