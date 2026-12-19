using System.Text;
using System.Text.Json;

namespace Otomo.OpenUi;

internal enum TokenKind
{
    Newline, LParen, RParen, LBrack, RBrack, LBrace, RBrace, Comma, Colon, Equals, True, False, Null, Eof,
    Str, Num, Ident, Type, StateVar, Dot, Plus, Minus, Star, Slash, Percent, EqEq, NotEq, Greater, Less,
    GreaterEq, LessEq, And, Or, Not, Question, BuiltinCall,
}

internal readonly record struct Token(TokenKind Kind, string? Text = null, double Number = 0);

/// <summary>The tokenizer of lang-core 1.3 (parser/lexer.ts): never fails, skips what matches no rule (§1.3).</summary>
internal static class Lexer
{
    private static bool IsLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_';

    private static bool IsWordChar(char c) => IsLetter(c) || c is >= '0' and <= '9';

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    public static List<Token> Tokenize(string src)
    {
        var tokens = new List<Token>();
        var i = 0;
        var n = src.Length;
        while (i < n)
        {
            while (i < n && src[i] is ' ' or '\t' or '\r')
            {
                i++;
            }
            if (i >= n)
            {
                break;
            }
            var c = src[i];
            var next = i + 1 < n ? src[i + 1] : '\0';
            TokenKind? single = c switch
            {
                '\n' => TokenKind.Newline,
                '(' => TokenKind.LParen,
                ')' => TokenKind.RParen,
                '[' => TokenKind.LBrack,
                ']' => TokenKind.RBrack,
                '{' => TokenKind.LBrace,
                '}' => TokenKind.RBrace,
                ',' => TokenKind.Comma,
                ':' => TokenKind.Colon,
                '.' => TokenKind.Dot,
                '?' => TokenKind.Question,
                '+' => TokenKind.Plus,
                '*' => TokenKind.Star,
                _ => null,
            };
            if (single is { } kind)
            {
                tokens.Add(new Token(kind));
                i++;
                continue;
            }
            switch (c)
            {
                case '=':
                    tokens.Add(new Token(next == '=' ? TokenKind.EqEq : TokenKind.Equals));
                    i += next == '=' ? 2 : 1;
                    continue;
                case '!':
                    tokens.Add(new Token(next == '=' ? TokenKind.NotEq : TokenKind.Not));
                    i += next == '=' ? 2 : 1;
                    continue;
                case '>':
                    tokens.Add(new Token(next == '=' ? TokenKind.GreaterEq : TokenKind.Greater));
                    i += next == '=' ? 2 : 1;
                    continue;
                case '<':
                    tokens.Add(new Token(next == '=' ? TokenKind.LessEq : TokenKind.Less));
                    i += next == '=' ? 2 : 1;
                    continue;
                case '&':
                    tokens.Add(new Token(TokenKind.And));
                    i += next == '&' ? 2 : 1;
                    continue;
                case '|':
                    tokens.Add(new Token(TokenKind.Or));
                    i += next == '|' ? 2 : 1;
                    continue;
                case '#':
                    while (i < n && src[i] != '\n')
                    {
                        i++;
                    }
                    continue;
                case '/':
                    if (next == '/')
                    {
                        while (i < n && src[i] != '\n')
                        {
                            i++;
                        }
                        continue;
                    }
                    tokens.Add(new Token(TokenKind.Slash));
                    i++;
                    continue;
                case '%':
                    tokens.Add(new Token(TokenKind.Percent));
                    i++;
                    continue;
                case '"':
                    tokens.Add(new Token(TokenKind.Str, DoubleQuoted(src, ref i)));
                    continue;
                case '\'':
                    tokens.Add(new Token(TokenKind.Str, SingleQuoted(src, ref i)));
                    continue;
            }

            if (c == '-')
            {
                var afterValue = tokens.Count > 0 && tokens[^1].Kind is TokenKind.Num or TokenKind.Str or TokenKind.Ident
                    or TokenKind.Type or TokenKind.RParen or TokenKind.RBrack or TokenKind.True or TokenKind.False
                    or TokenKind.Null or TokenKind.StateVar or TokenKind.BuiltinCall;
                if (afterValue || !IsDigit(next))
                {
                    tokens.Add(new Token(TokenKind.Minus));
                    i++;
                    continue;
                }
            }

            if (IsDigit(c) || (c == '-' && IsDigit(next)))
            {
                var start = i;
                if (src[i] == '-')
                {
                    i++;
                }
                while (i < n && IsDigit(src[i]))
                {
                    i++;
                }
                if (i + 1 < n && src[i] == '.' && IsDigit(src[i + 1]))
                {
                    i++;
                    while (i < n && IsDigit(src[i]))
                    {
                        i++;
                    }
                }
                if (i < n && src[i] is 'e' or 'E')
                {
                    i++;
                    if (i < n && src[i] is '+' or '-')
                    {
                        i++;
                    }
                    while (i < n && IsDigit(src[i]))
                    {
                        i++;
                    }
                }
                tokens.Add(new Token(TokenKind.Num, Number: JsValues.StringToNumber(src[start..i])));
                continue;
            }

            if ((c == '$' || c == '@') && IsLetter(next))
            {
                var start = i;
                i++;
                while (i < n && IsWordChar(src[i]))
                {
                    i++;
                }
                tokens.Add(c == '$'
                    ? new Token(TokenKind.StateVar, src[start..i])
                    : new Token(TokenKind.BuiltinCall, src[(start + 1)..i]));
                continue;
            }

            if (IsLetter(c))
            {
                var start = i;
                while (i < n && IsWordChar(src[i]))
                {
                    i++;
                }
                var word = src[start..i];
                tokens.Add(word switch
                {
                    "true" => new Token(TokenKind.True),
                    "false" => new Token(TokenKind.False),
                    "null" => new Token(TokenKind.Null),
                    _ => new Token(c is >= 'A' and <= 'Z' ? TokenKind.Type : TokenKind.Ident, word),
                });
                continue;
            }

            i++;
        }
        tokens.Add(new Token(TokenKind.Eof));
        return tokens;
    }

    /// <summary>A "…" string with JSON escapes; an unterminated one is closed; a bad escape keeps the raw text.</summary>
    private static string DoubleQuoted(string src, ref int i)
    {
        var start = i;
        i++;
        var closed = false;
        while (i < src.Length)
        {
            if (src[i] == '\\')
            {
                i += 2;
            }
            else if (src[i] == '"')
            {
                i++;
                closed = true;
                break;
            }
            else
            {
                i++;
            }
        }
        i = Math.Min(i, src.Length);
        var raw = src[start..i];
        try
        {
            return JsonSerializer.Deserialize<string>(closed ? raw : raw + "\"") ?? "";
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            // Not valid JSON, or a lone surrogate (text cut inside an emoji): keep the raw text.
            var stripped = raw.StartsWith('"') ? raw[1..] : raw;
            return stripped.EndsWith('"') ? stripped[..^1] : stripped;
        }
    }

    private static string SingleQuoted(string src, ref int i)
    {
        i++;
        var result = new StringBuilder();
        while (i < src.Length)
        {
            if (src[i] == '\\')
            {
                i++;
                if (i < src.Length)
                {
                    result.Append(src[i] switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        var other => other,
                    });
                    i++;
                }
            }
            else if (src[i] == '\'')
            {
                i++;
                break;
            }
            else
            {
                result.Append(src[i]);
                i++;
            }
        }
        return result.ToString();
    }

    /// <summary>A number token's text form as JavaScript's String() gives it (object keys, member fields).</summary>
    public static string TokenText(Token token) => token.Kind == TokenKind.Num
        ? JsValues.NumberToString(token.Number)
        : token.Text ?? "";
}
