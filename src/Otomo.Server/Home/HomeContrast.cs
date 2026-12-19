using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Otomo.Server.Home;

/// <summary>
/// The contrast check of themes (spec 26 §6.3, §6.7): for each color scheme the theme supports, the token pairs below
/// must reach 4.5:1 (WCAG AA for text). Values may be hex, <c>rgb()</c>, <c>hsl()</c>, <c>oklch()</c>, <c>oklab()</c>,
/// named colors and <c>var(--token)</c>; tokens the theme leaves out take the app's defaults.
/// </summary>
public static partial class HomeContrast
{
    public const double Minimum = 4.5;

    /// <summary>Foreground and background token of each checked pair.</summary>
    public static readonly IReadOnlyList<(string Foreground, string Background)> Pairs =
    [
        ("foreground", "background"),
        ("surface-foreground", "surface"),
        ("primary-foreground", "primary"),
        ("muted-foreground", "background"),
    ];

    /// <summary>The default theme's values of the checked tokens (<c>web/src/routes/layout.css</c>).</summary>
    private static readonly FrozenDictionary<string, FrozenDictionary<string, string>> Defaults = new Dictionary<string, FrozenDictionary<string, string>>
    {
        ["light"] = new Dictionary<string, string>
        {
            ["accent-hue"] = "265",
            ["background"] = "oklch(0.99 0 0)",
            ["foreground"] = "oklch(0.2 0.01 var(--accent-hue))",
            ["muted-foreground"] = "oklch(0.5 0.015 var(--accent-hue))",
            ["surface"] = "oklch(1 0 0)",
            ["surface-foreground"] = "var(--foreground)",
            ["primary"] = "oklch(0.49 0.2 var(--accent-hue))",
            ["primary-foreground"] = "oklch(0.99 0 0)",
        }.ToFrozenDictionary(),
        ["dark"] = new Dictionary<string, string>
        {
            ["accent-hue"] = "265",
            ["background"] = "oklch(0.17 0.008 var(--accent-hue))",
            ["foreground"] = "oklch(0.95 0.005 var(--accent-hue))",
            ["muted-foreground"] = "oklch(0.7 0.015 var(--accent-hue))",
            ["surface"] = "oklch(0.2 0.01 var(--accent-hue))",
            ["surface-foreground"] = "var(--foreground)",
            ["primary"] = "oklch(0.68 0.17 var(--accent-hue))",
            ["primary-foreground"] = "oklch(0.16 0.01 var(--accent-hue))",
        }.ToFrozenDictionary(),
    }.ToFrozenDictionary();

    /// <summary>Adds an issue per pair below 4.5:1, as an error when the theme is app-wide and a warning otherwise.</summary>
    public static void Check(string file, JsonElement theme, List<HomePackIssue> errors, List<HomePackIssue> warnings)
    {
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentNullException.ThrowIfNull(warnings);
        var appWide = theme.TryGetProperty("appWide", out var wide) && wide.ValueKind == JsonValueKind.True;
        var target = appWide ? errors : warnings;
        var scheme = theme.TryGetProperty("scheme", out var s) ? s.GetString() : "both";
        var tokens = theme.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        foreach (var name in scheme == "both" ? ["light", "dark"] : new[] { scheme ?? "light" })
        {
            var values = Values(tokens, name);
            foreach (var (fg, bg) in Pairs)
            {
                var (fgValue, fgPointer) = values[fg];
                var (bgValue, bgPointer) = values[bg];
                // Two defaults stay checked defaults unless the theme changes what they are made of.
                if (fgPointer.Length == 0 && bgPointer.Length == 0 && values["accent-hue"].Pointer.Length == 0)
                {
                    continue;
                }
                var at = $"{file}#{(fgPointer.Length > 0 ? fgPointer : bgPointer.Length > 0 ? bgPointer : "/tokens")}";
                var foreground = Resolve(fgValue, values);
                var background = Resolve(bgValue, values);
                if (foreground is null || background is null)
                {
                    target.Add(new HomePackIssue(at, "contrast_unchecked",
                        $"The contrast of {fg} on {bg} ({name}) cannot be checked: use hex, rgb(), hsl(), oklch() or a color name."));
                    continue;
                }
                var ratio = Ratio(foreground.Value.Over(background.Value), background.Value);
                if (ratio < Minimum)
                {
                    target.Add(new HomePackIssue(at, "contrast",
                        string.Create(CultureInfo.InvariantCulture, $"{fg} on {bg} has a contrast of {ratio:0.##}:1 in the {name} scheme; at least {Minimum}:1 is needed{(appWide ? " for a theme that applies to the whole app" : "")}.")));
                }
            }
        }
    }

    /// <summary>The least contrast of a status or risk color the theme sets against its background, to apply app-wide.</summary>
    public const double StatusMinimum = 3;

    /// <summary>The status and risk tokens (spec 26 §6.7): they keep the checked defaults unless the theme's pass.</summary>
    public static readonly IReadOnlyList<string> StatusTokens =
    [
        "status-ok", "status-running", "status-waiting", "status-error", "status-idle", "status-offline", "risk-low", "risk-medium", "risk-high",
    ];

    /// <summary>
    /// The status and risk tokens a theme sets in <paramref name="scheme"/> (<c>light</c> or <c>dark</c>) that are below
    /// 3:1 against its background there, or that this check cannot read. Applied app-wide, they keep the defaults (§6.7).
    /// </summary>
    public static IReadOnlySet<string> WeakStatusTokens(JsonElement theme, string scheme)
    {
        var tokens = theme.TryGetProperty("tokens", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        var values = Values(tokens, scheme);
        var background = Resolve(values["background"].Value, values);
        var weak = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in StatusTokens)
        {
            if (!values.TryGetValue(name, out var token))
            {
                continue;
            }
            var color = Resolve(token.Value, values);
            if (color is null || background is null || Ratio(color.Value.Over(background.Value), background.Value) < StatusMinimum)
            {
                weak.Add(name);
            }
        }
        return weak;
    }

    /// <summary>The defaults of a scheme with the theme's shared tokens and its tokens for that scheme over them, with JSON pointers.</summary>
    private static Dictionary<string, (string Value, string Pointer)> Values(JsonElement tokens, string scheme)
    {
        var values = new Dictionary<string, (string Value, string Pointer)>(StringComparer.Ordinal);
        foreach (var (key, value) in Defaults[scheme])
        {
            values[key] = (value, "");
        }
        if (tokens.ValueKind == JsonValueKind.Object)
        {
            foreach (var token in tokens.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
            {
                values[token.Name] = (token.Value.GetString()!, $"/tokens/{token.Name}");
            }
            if (tokens.TryGetProperty(scheme, out var own) && own.ValueKind == JsonValueKind.Object)
            {
                foreach (var token in own.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
                {
                    values[token.Name] = (token.Value.GetString()!, $"/tokens/{scheme}/{token.Name}");
                }
            }
        }
        return values;
    }

    /// <summary>The contrast ratio of two opaque colors.</summary>
    public static double Ratio(Rgb a, Rgb b)
    {
        var (l1, l2) = (a.Luminance, b.Luminance);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    /// <summary>A color value, or null when it is not one this check understands.</summary>
    public static Rgb? Parse(string value) => Resolve(value, new Dictionary<string, (string, string)>(StringComparer.Ordinal));

    private static Rgb? Resolve(string value, IReadOnlyDictionary<string, (string Value, string Pointer)> tokens)
    {
        var text = value.Trim();
        for (var depth = 0; depth < 8 && text.Contains("var(", StringComparison.OrdinalIgnoreCase); depth++)
        {
            text = Var().Replace(text, m =>
                tokens.TryGetValue(m.Groups[1].Value, out var token) ? token.Value : m.Groups[2].Success ? m.Groups[2].Value.Trim() : m.Value);
        }
        return text.Contains("var(", StringComparison.OrdinalIgnoreCase) ? null : ParseColor(text.Trim().ToLowerInvariant());
    }

    private static Rgb? ParseColor(string text)
    {
        if (Named.TryGetValue(text, out var hex))
        {
            text = hex;
        }
        if (text.StartsWith('#'))
        {
            var digits = text[1..];
            if (digits.Length is 3 or 4)
            {
                digits = string.Concat(digits.Select(c => $"{c}{c}"));
            }
            if (digits.Length is not (6 or 8) || !digits.All(char.IsAsciiHexDigit))
            {
                return null;
            }
            double Byte(int i) => int.Parse(digits.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return new Rgb(Byte(0), Byte(2), Byte(4), digits.Length == 8 ? Byte(6) : 1);
        }
        var function = Function().Match(text);
        if (!function.Success)
        {
            return null;
        }
        var name = function.Groups[1].Value;
        var parts = function.Groups[2].Value.Replace(",", " ", StringComparison.Ordinal).Replace("/", " / ", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var slash = Array.IndexOf(parts, "/");
        var channels = slash < 0 ? parts : parts[..slash];
        var alphaText = slash >= 0 && slash + 1 < parts.Length ? parts[slash + 1] : channels.Length == 4 ? channels[3] : null;
        if (channels.Length is not (3 or 4))
        {
            return null;
        }
        var alpha = alphaText is null ? 1 : Number(alphaText, 1);
        if (alpha is null)
        {
            return null;
        }
        switch (name)
        {
            case "rgb" or "rgba":
                var r = Number(channels[0], 255);
                var g = Number(channels[1], 255);
                var b = Number(channels[2], 255);
                return r is null || g is null || b is null ? null : new Rgb(r.Value, g.Value, b.Value, alpha.Value);
            case "hsl" or "hsla":
                var h = Angle(channels[0]);
                var sat = Number(channels[1], 100);
                var light = Number(channels[2], 100);
                return h is null || sat is null || light is null ? null : FromHsl(h.Value, sat.Value, light.Value, alpha.Value);
            case "oklch":
                var lc = Number(channels[0], 1);
                var c = Number(channels[1], 0.4);
                var hue = Angle(channels[2]);
                if (lc is null || c is null || hue is null)
                {
                    return null;
                }
                var radians = hue.Value * Math.PI / 180;
                return FromOklab(lc.Value, c.Value * Math.Cos(radians), c.Value * Math.Sin(radians), alpha.Value);
            case "oklab":
                var lab = Number(channels[0], 1);
                var a = Number(channels[1], 0.4);
                var bb = Number(channels[2], 0.4);
                return lab is null || a is null || bb is null ? null : FromOklab(lab.Value, a.Value, bb.Value, alpha.Value);
            default:
                return null;
        }
    }

    /// <summary>A number, or a percentage of <paramref name="percentOf"/>; scaled so that <paramref name="percentOf"/> = 1 for rgb/alpha.</summary>
    private static double? Number(string text, double percentOf)
    {
        var percent = text.EndsWith('%');
        if (!double.TryParse(percent ? text[..^1] : text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            return text == "none" ? 0 : null;
        }
        return percentOf switch
        {
            255 => Math.Clamp(percent ? n / 100 : n / 255, 0, 1),
            100 => Math.Clamp(percent ? n / 100 : n / 100, 0, 1),
            _ => percent ? n / 100 * percentOf : n,
        };
    }

    private static double? Angle(string text)
    {
        var unit = AngleUnit().Match(text);
        if (!unit.Success || !double.TryParse(unit.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
        {
            return text == "none" ? 0 : null;
        }
        return unit.Groups[2].Value switch
        {
            "rad" => n * 180 / Math.PI,
            "grad" => n * 0.9,
            "turn" => n * 360,
            _ => n,
        };
    }

    private static Rgb FromHsl(double h, double s, double l, double alpha)
    {
        h = ((h % 360) + 360) % 360 / 360;
        double Channel(double n)
        {
            var k = (n + h * 12) % 12;
            return l - s * Math.Min(l, 1 - l) * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
        }
        return new Rgb(Channel(0), Channel(8), Channel(4), alpha);
    }

    private static Rgb FromOklab(double l, double a, double b, double alpha)
    {
        var l_ = Math.Pow(l + 0.3963377774 * a + 0.2158037573 * b, 3);
        var m_ = Math.Pow(l - 0.1055613458 * a - 0.0638541728 * b, 3);
        var s_ = Math.Pow(l - 0.0894841775 * a - 1.2914855480 * b, 3);
        var r = 4.0767416621 * l_ - 3.3077115913 * m_ + 0.2309699292 * s_;
        var g = -1.2684380046 * l_ + 2.6097574011 * m_ - 0.3413193965 * s_;
        var bl = -0.0041960863 * l_ - 0.7034186147 * m_ + 1.7076147010 * s_;
        static double Gamma(double c)
        {
            c = Math.Clamp(c, 0, 1);
            return c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
        }
        return new Rgb(Gamma(r), Gamma(g), Gamma(bl), alpha);
    }

    /// <summary>A color in sRGB with channels 0–1.</summary>
    public readonly record struct Rgb(double R, double G, double B, double A)
    {
        public double Luminance => 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);

        /// <summary>This color drawn over an opaque one.</summary>
        public Rgb Over(Rgb below) => A >= 1 ? this : new Rgb(R * A + below.R * (1 - A), G * A + below.G * (1 - A), B * A + below.B * (1 - A), 1);

        private static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    private static readonly FrozenDictionary<string, string> Named = new Dictionary<string, string>
    {
        ["black"] = "#000000",
        ["white"] = "#ffffff",
        ["red"] = "#ff0000",
        ["green"] = "#008000",
        ["blue"] = "#0000ff",
        ["yellow"] = "#ffff00",
        ["cyan"] = "#00ffff",
        ["aqua"] = "#00ffff",
        ["magenta"] = "#ff00ff",
        ["fuchsia"] = "#ff00ff",
        ["gray"] = "#808080",
        ["grey"] = "#808080",
        ["silver"] = "#c0c0c0",
        ["maroon"] = "#800000",
        ["olive"] = "#808000",
        ["lime"] = "#00ff00",
        ["navy"] = "#000080",
        ["purple"] = "#800080",
        ["teal"] = "#008080",
        ["orange"] = "#ffa500",
        ["pink"] = "#ffc0cb",
        ["gold"] = "#ffd700",
        ["hotpink"] = "#ff69b4",
        ["darkgray"] = "#a9a9a9",
        ["lightgray"] = "#d3d3d3",
        ["dimgray"] = "#696969",
        ["whitesmoke"] = "#f5f5f5",
        ["ivory"] = "#fffff0",
        ["beige"] = "#f5f5dc",
        ["indigo"] = "#4b0082",
        ["violet"] = "#ee82ee",
        ["crimson"] = "#dc143c",
        ["tomato"] = "#ff6347",
        ["coral"] = "#ff7f50",
        ["khaki"] = "#f0e68c",
        ["darkblue"] = "#00008b",
        ["darkgreen"] = "#006400",
        ["darkred"] = "#8b0000",
        ["midnightblue"] = "#191970",
        ["transparent"] = "#00000000",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    [GeneratedRegex(@"var\(\s*--([a-z][a-z0-9-]*)\s*(?:,\s*([^()]*))?\)", RegexOptions.IgnoreCase)]
    private static partial Regex Var();

    [GeneratedRegex(@"^(rgba?|hsla?|oklch|oklab)\(\s*([^()]*)\)$")]
    private static partial Regex Function();

    [GeneratedRegex(@"^(-?[0-9.]+(?:e-?\d+)?)(deg|rad|grad|turn)?$")]
    private static partial Regex AngleUnit();
}
