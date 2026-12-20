using System.Globalization;
using System.Text;

namespace Otomo.OpenUi;

/// <summary>
/// Values of OpenUI Lang as the parser and evaluator see them: null, <see cref="string"/>, <see cref="double"/>,
/// <see cref="bool"/>, <see cref="List{T}"/> of values, <see cref="Dictionary{TKey,TValue}"/> by string key,
/// <see cref="OpenUiElement"/> and, for expressions left to the runtime, <see cref="AstNode"/>. Coercions follow
/// ECMA-262 as OpenUI Lang 1.x §3.1 requires.
/// </summary>
internal static class JsValues
{
    /// <summary>ECMA-262 ToNumber of a string: NaN when it is not a number.</summary>
    public static double StringToNumber(string text)
    {
        var s = text.Trim(' ', '\t', '\n', '\r', '\v', '\f', '\u00a0', '\ufeff', '\u2028', '\u2029');
        if (s.Length == 0)
        {
            return 0;
        }
        if (s.Length > 2 && s[0] == '0' && (s[1] is 'x' or 'X' or 'o' or 'O' or 'b' or 'B'))
        {
            var radix = s[1] is 'x' or 'X' ? 16 : s[1] is 'o' or 'O' ? 8 : 2;
            double value = 0;
            foreach (var c in s.AsSpan(2))
            {
                var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'z' ? c - 'a' + 10 : c is >= 'A' and <= 'Z' ? c - 'A' + 10 : 99;
                if (digit >= radix)
                {
                    return double.NaN;
                }
                value = (value * radix) + digit;
            }
            return value;
        }
        var body = s[0] is '+' or '-' ? s[1..] : s;
        if (body == "Infinity")
        {
            return s[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        }
        foreach (var c in body)
        {
            if (c is not ((>= '0' and <= '9') or '.' or 'e' or 'E' or '+' or '-'))
            {
                return double.NaN;
            }
        }
        return double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var result)
            ? result
            : double.NaN;
    }

    /// <summary>OpenUI's <c>toNumber</c> (§3.1): numbers as they are, strings parsed (else 0), true is 1, else 0.</summary>
    public static double ToNumber(object? value) => value switch
    {
        double d => d,
        string s => StringToNumber(s) is var n && double.IsNaN(n) ? 0 : n,
        bool b => b ? 1 : 0,
        _ => 0,
    };

    /// <summary>ECMA-262 ToBoolean.</summary>
    public static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        string s => s.Length > 0,
        _ => true,
    };

    /// <summary>ECMA-262 Number::toString(10).</summary>
    public static string NumberToString(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }
        if (double.IsInfinity(value))
        {
            return value > 0 ? "Infinity" : "-Infinity";
        }
        if (value == 0)
        {
            return "0";
        }
        var negative = value < 0;
        // The shortest round-trip digits and the decimal exponent n, as in ECMA-262 (value = 0.d1d2… × 10^n).
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var (digits, n) = Decompose(shortest);
        var k = digits.Length;
        var builder = new StringBuilder();
        if (negative)
        {
            builder.Append('-');
        }
        if (k <= n && n <= 21)
        {
            builder.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            builder.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            builder.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            var e = n - 1;
            builder.Append(digits[0]);
            if (k > 1)
            {
                builder.Append('.').Append(digits, 1, k - 1);
            }
            builder.Append('e').Append(e >= 0 ? '+' : '-').Append(Math.Abs(e).ToString(CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    private static (string Digits, int Exponent) Decompose(string text)
    {
        var exponent = 0;
        var e = text.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            text = text[..e];
        }
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var intPart = dot >= 0 ? text[..dot] : text;
        var fraction = dot >= 0 ? text[(dot + 1)..] : "";
        var all = intPart + fraction;
        var leading = 0;
        while (leading < all.Length - 1 && all[leading] == '0')
        {
            leading++;
        }
        var digits = all[leading..].TrimEnd('0');
        if (digits.Length == 0)
        {
            digits = "0";
        }
        var n = intPart.Length - leading + exponent;
        return (digits, n);
    }

    /// <summary>ECMA-262 ToString, with null as "" (OpenUI's <c>+</c>, §3.2).</summary>
    public static string ToJsString(object? value) => value switch
    {
        null => "",
        string s => s,
        double d => NumberToString(d),
        bool b => b ? "true" : "false",
        List<object?> list => string.Join(",", list.Select(ToJsString)),
        _ => "[object Object]",
    };

    /// <summary>ECMA-262 IsLooselyEqual over OpenUI values (no undefined: null equals only null).</summary>
    public static bool LooselyEqual(object? a, object? b)
    {
        while (true)
        {
            if (a is null || b is null)
            {
                return a is null && b is null;
            }
            switch (a, b)
            {
                case (double x, double y):
                    return x == y;
                case (string x, string y):
                    return string.Equals(x, y, StringComparison.Ordinal);
                case (bool x, bool y):
                    return x == y;
                case (double x, string y):
                    return x == StringToNumber(y);
                case (string x, double y):
                    return StringToNumber(x) == y;
                case (bool x, _):
                    a = x ? 1d : 0d;
                    continue;
                case (_, bool y):
                    b = y ? 1d : 0d;
                    continue;
            }
            var aObject = a is not (double or string);
            var bObject = b is not (double or string);
            if (aObject && bObject)
            {
                return ReferenceEquals(a, b);
            }
            // An object against a primitive compares its primitive form (arrays join, objects are "[object Object]").
            if (aObject)
            {
                a = ToJsString(a);
            }
            else
            {
                b = ToJsString(b);
            }
        }
    }

    /// <summary>Whether two values are the same for "did validation change this" (JS <c>===</c> on primitives).</summary>
    public static bool Same(object? a, object? b) =>
        ReferenceEquals(a, b) || (a is string or double or bool && Equals(a, b));
}
