using System.Collections.Frozen;
using System.Text;

namespace Otomo.Server.Home;

/// <summary>Sanitized, scoped CSS and what was removed from it.</summary>
public sealed record HomeCssResult(string Css, IReadOnlyList<HomePackIssue> Removed);

/// <summary>
/// The CSS of themes, template designs and <c>style</c> attributes (spec 26 §8.1, D70). The CSS is tokenized and rebuilt
/// from the author's own text, without normalizing values, so modern CSS stays as written:
/// <list type="bullet">
/// <item>every selector is scoped to <see cref="Scope"/>; <c>:root</c>, <c>html</c> and <c>body</c> become the surface;</item>
/// <item><c>@keyframes</c> names and the names in <c>animation</c>/<c>animation-name</c> get the prefix <see cref="KeyframePrefix"/>,
/// so a design cannot replace the app's animations;</item>
/// <item>removed: <c>@import</c>, <c>@namespace</c>, <c>@charset</c>, <c>@font-face</c> and every at-rule that is not grouping
/// (<c>@media</c>, <c>@supports</c>, <c>@container</c>, <c>@layer</c>, <c>@starting-style</c>) or <c>@keyframes</c>;
/// declarations with <c>url()</c> other than <c>asset:</c>, <c>image-set()</c> with other strings, <c>src()</c>,
/// <c>element()</c>, <c>expression()</c>, <c>javascript:</c>, <c>behavior</c>, <c>-moz-binding</c>, and escapes outside
/// strings (which could spell any of these).</item>
/// </list>
/// <c>asset:</c> URLs are rewritten by the caller's function (to <c>/api/home/assets/{sha256}</c>), or kept when there is none.
/// </summary>
public static class HomeCss
{
    public const string Scope = "[data-home-surface]";
    public const string KeyframePrefix = "home-";

    private static readonly FrozenSet<string> GroupingRules = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "media", "supports", "container", "layer", "starting-style");

    private static readonly FrozenSet<string> KeyframeRules = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "keyframes", "-webkit-keyframes");

    private static readonly FrozenSet<string> ForbiddenProperties = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "behavior", "-ms-behavior", "-moz-binding");

    private static readonly FrozenSet<string> ForbiddenFunctions = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "expression", "src", "element", "-moz-element", "paint");

    private static readonly FrozenSet<string> ImageSetFunctions = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "image-set", "-webkit-image-set");

    /// <summary>Words of <c>animation</c> that are not keyframe names.</summary>
    private static readonly FrozenSet<string> AnimationKeywords = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        "none", "infinite", "linear", "ease", "ease-in", "ease-out", "ease-in-out", "step-start", "step-end", "alternate",
        "alternate-reverse", "normal", "reverse", "forwards", "backwards", "both", "running", "paused", "initial", "inherit",
        "unset", "revert", "revert-layer", "auto", "replace", "add", "accumulate");

    /// <summary>Sanitizes and scopes a style sheet.</summary>
    public static HomeCssResult Sanitize(string css, string file, Func<string, string?>? assetUrl = null)
    {
        ArgumentNullException.ThrowIfNull(css);
        var reader = new Reader(Tokenize(css), file, assetUrl);
        var output = new StringBuilder(css.Length + 256);
        reader.Rules(output, nested: false, inKeyframes: false);
        return new HomeCssResult(output.ToString().Trim(), reader.Removed);
    }

    /// <summary>Sanitizes the declarations of a <c>style</c> attribute (no selectors, no rules).</summary>
    public static HomeCssResult SanitizeDeclarations(string declarations, string file, Func<string, string?>? assetUrl = null, int line = 1, int column = 1)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        var reader = new Reader(Tokenize(declarations, line, column), file, assetUrl);
        var output = new StringBuilder(declarations.Length);
        reader.Declarations(output, inKeyframes: false, allowRules: false);
        return new HomeCssResult(output.ToString().Trim(), reader.Removed);
    }

    // ---- Tokens ----

    private enum Kind { Whitespace, Ident, Function, AtKeyword, Hash, String, Url, BadUrl, Delim, Colon, Semicolon, Comma, OpenBrace, CloseBrace, OpenParen, CloseParen, OpenBracket, CloseBracket, Comment, Escape }

    private readonly record struct Token(Kind Kind, string Text, string Value, int Line, int Column);

    private static List<Token> Tokenize(string css, int startLine = 1, int startColumn = 1)
    {
        var tokens = new List<Token>();
        var i = 0;
        var line = startLine;
        var column = startColumn;
        while (i < css.Length)
        {
            var start = i;
            var (l, c) = (line, column);
            var ch = css[i];
            Kind kind;
            var value = "";
            if (ch == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? css.Length : end + 2;
                kind = Kind.Comment;
            }
            else if (char.IsWhiteSpace(ch))
            {
                while (i < css.Length && char.IsWhiteSpace(css[i]))
                {
                    i++;
                }
                kind = Kind.Whitespace;
            }
            else if (ch is '"' or '\'')
            {
                i = StringEnd(css, i);
                kind = Kind.String;
                value = css[(start + 1)..Math.Max(start + 1, i - 1)];
            }
            else if (ch == '\\')
            {
                i = Math.Min(css.Length, i + 2);
                kind = Kind.Escape;
            }
            else if (ch == '@' && i + 1 < css.Length && IsNameChar(css[i + 1]))
            {
                i = NameEnd(css, i + 1);
                kind = Kind.AtKeyword;
                value = css[(start + 1)..i];
            }
            else if (ch == '#' && i + 1 < css.Length && IsNameChar(css[i + 1]))
            {
                i = NameEnd(css, i + 1);
                kind = Kind.Hash;
                value = css[(start + 1)..i];
            }
            else if (IsNameChar(ch))
            {
                i = NameEnd(css, i);
                value = css[start..i];
                if (i < css.Length && css[i] == '(')
                {
                    i++;
                    kind = Kind.Function;
                    if (value.Equals("url", StringComparison.OrdinalIgnoreCase))
                    {
                        // An unquoted url( … ) is one token; a quoted one is a function with a string inside.
                        var j = i;
                        while (j < css.Length && char.IsWhiteSpace(css[j]))
                        {
                            j++;
                        }
                        if (j < css.Length && css[j] is not ('"' or '\''))
                        {
                            var close = css.IndexOf(')', j);
                            i = close < 0 ? css.Length : close + 1;
                            var inner = css[j..(close < 0 ? css.Length : close)].Trim();
                            kind = inner.Contains('\\') || inner.Contains('(') ? Kind.BadUrl : Kind.Url;
                            value = inner;
                        }
                    }
                }
                else
                {
                    kind = Kind.Ident;
                }
            }
            else
            {
                i++;
                kind = ch switch
                {
                    ':' => Kind.Colon,
                    ';' => Kind.Semicolon,
                    ',' => Kind.Comma,
                    '{' => Kind.OpenBrace,
                    '}' => Kind.CloseBrace,
                    '(' => Kind.OpenParen,
                    ')' => Kind.CloseParen,
                    '[' => Kind.OpenBracket,
                    ']' => Kind.CloseBracket,
                    _ => Kind.Delim,
                };
            }
            var text = css[start..i];
            foreach (var t in text)
            {
                if (t == '\n')
                {
                    line++;
                    column = 1;
                }
                else
                {
                    column++;
                }
            }
            tokens.Add(new Token(kind, text, value, l, c));
        }
        return tokens;
    }

    private static int StringEnd(string css, int start)
    {
        var quote = css[start];
        var i = start + 1;
        while (i < css.Length && css[i] != quote && css[i] != '\n')
        {
            i += css[i] == '\\' ? 2 : 1;
        }
        return Math.Min(css.Length, i + 1);
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '%' || c > 0x7f;

    private static int NameEnd(string css, int i)
    {
        while (i < css.Length && IsNameChar(css[i]))
        {
            i++;
        }
        return i;
    }

    // ---- Rules ----

    private sealed class Reader(List<Token> tokens, string file, Func<string, string?>? assetUrl)
    {
        private int _i;

        public List<HomePackIssue> Removed { get; } = [];

        private bool End => _i >= tokens.Count;

        private Token Current => tokens[_i];

        /// <summary>A list of rules until the end or the closing brace of the enclosing block.</summary>
        public void Rules(StringBuilder output, bool nested, bool inKeyframes)
        {
            while (!End)
            {
                var token = Current;
                if (token.Kind is Kind.Whitespace or Kind.Comment or Kind.Semicolon)
                {
                    _i++;
                    continue;
                }
                if (token.Kind == Kind.CloseBrace)
                {
                    if (nested)
                    {
                        return;
                    }
                    Remove(token, "a '}' without its '{'");
                    _i++;
                    continue;
                }
                if (token.Kind == Kind.AtKeyword)
                {
                    AtRule(output, inKeyframes);
                }
                else
                {
                    QualifiedRule(output, inKeyframes, scoped: true);
                }
            }
        }

        private void AtRule(StringBuilder output, bool inKeyframes)
        {
            var at = Current;
            _i++;
            var prelude = Until(Kind.OpenBrace, Kind.Semicolon);
            var hasBlock = !End && Current.Kind == Kind.OpenBrace;
            var name = at.Value;
            if (inKeyframes || !(GroupingRules.Contains(name) || KeyframeRules.Contains(name)) || prelude.Any(t => t.Kind is Kind.Escape or Kind.Url or Kind.BadUrl))
            {
                Remove(at, $"@{name}");
                Skip(hasBlock);
                return;
            }
            if (!hasBlock)
            {
                // Only "@layer a, b;" has no block.
                if (name.Equals("layer", StringComparison.OrdinalIgnoreCase))
                {
                    output.Append('@').Append(name).Append(' ').Append(Text(prelude).Trim()).Append(";\n");
                }
                else
                {
                    Remove(at, $"@{name} without a block");
                }
                Skip(false);
                return;
            }
            _i++; // {
            if (KeyframeRules.Contains(name))
            {
                var keyframes = Text(prelude).Trim();
                output.Append('@').Append(name).Append(' ').Append(KeyframePrefix).Append(keyframes.Trim('"', '\'')).Append(" {\n");
                Rules(output, nested: true, inKeyframes: true);
            }
            else
            {
                output.Append('@').Append(name).Append(' ').Append(Text(prelude).Trim()).Append(" {\n");
                Rules(output, nested: true, inKeyframes: false);
            }
            output.Append("}\n");
            Close();
        }

        private void QualifiedRule(StringBuilder output, bool inKeyframes, bool scoped)
        {
            var first = Current;
            var prelude = Until(Kind.OpenBrace, Kind.CloseBrace);
            if (End || Current.Kind != Kind.OpenBrace)
            {
                Remove(first, "a rule without a block");
                return;
            }
            _i++; // {
            if (prelude.Any(t => t.Kind is Kind.Escape or Kind.Url or Kind.BadUrl))
            {
                Remove(first, "a selector with escapes or URLs");
                SkipBlock();
                return;
            }
            var outside = false;
            var selector = inKeyframes || !scoped ? Text(prelude).Trim() : ScopeSelectors(prelude, out outside);
            if (outside)
            {
                // '~' and '+' after the surface reach the app around it (the rail, dialogs).
                Remove(first, "a selector that reaches outside the surface");
                if (selector.Length == 0)
                {
                    SkipBlock();
                    return;
                }
            }
            output.Append(selector).Append(" {\n");
            Declarations(output, inKeyframes, allowRules: !inKeyframes);
            output.Append("}\n");
            Close();
        }

        /// <summary>Declarations (and nested rules) until the end or the closing brace.</summary>
        public void Declarations(StringBuilder output, bool inKeyframes, bool allowRules)
        {
            while (!End && Current.Kind != Kind.CloseBrace)
            {
                if (Current.Kind is Kind.Whitespace or Kind.Comment or Kind.Semicolon)
                {
                    _i++;
                    continue;
                }
                if (Current.Kind == Kind.AtKeyword)
                {
                    if (allowRules)
                    {
                        AtRule(output, inKeyframes);
                    }
                    else
                    {
                        Remove(Current, $"@{Current.Value}");
                        _i++;
                        Skip(HasBlockAhead());
                    }
                    continue;
                }
                // A nested rule has a '{' before the next ';' or '}'.
                if (HasBlockAhead())
                {
                    if (allowRules)
                    {
                        QualifiedRule(output, inKeyframes, scoped: false);
                    }
                    else
                    {
                        Remove(Current, "a nested rule");
                        Until(Kind.OpenBrace, Kind.CloseBrace);
                        if (!End && Current.Kind == Kind.OpenBrace)
                        {
                            _i++;
                            SkipBlock();
                        }
                    }
                    continue;
                }
                Declaration(output);
            }
        }

        private void Declaration(StringBuilder output)
        {
            var start = Current;
            var tokensOf = Until(Kind.Semicolon, Kind.CloseBrace);
            if (!End && Current.Kind == Kind.Semicolon)
            {
                _i++;
            }
            var colon = tokensOf.FindIndex(t => t.Kind == Kind.Colon);
            var nameTokens = colon < 0 ? tokensOf : tokensOf[..colon];
            var name = Text(nameTokens).Trim();
            if (colon < 0 || nameTokens.Count(t => t.Kind == Kind.Ident) != 1 || nameTokens.Any(t => t.Kind is not (Kind.Ident or Kind.Whitespace or Kind.Comment)))
            {
                Remove(start, $"'{Short(Text(tokensOf))}' (not a declaration)");
                return;
            }
            if (ForbiddenProperties.Contains(name))
            {
                Remove(start, $"the property {name}");
                return;
            }
            var value = tokensOf[(colon + 1)..];
            if (Problem(value) is { } problem)
            {
                Remove(start, $"{name}: {problem}");
                return;
            }
            var text = Rewrite(value, name);
            output.Append(name).Append(": ").Append(text.Trim()).Append(";\n");
        }

        /// <summary>Why a declaration value is removed, or null.</summary>
        private static string? Problem(List<Token> value)
        {
            for (var k = 0; k < value.Count; k++)
            {
                var token = value[k];
                switch (token.Kind)
                {
                    case Kind.Escape:
                        return "an escape outside a string";
                    case Kind.BadUrl:
                        return "a url() that is not an asset of the pack";
                    case Kind.Url when !IsAsset(token.Value):
                        return $"url({Short(token.Value)}): only asset: URLs of the pack";
                    case Kind.Function when ForbiddenFunctions.Contains(token.Value):
                        return $"{token.Value}()";
                    case Kind.Function when token.Value.Equals("url", StringComparison.OrdinalIgnoreCase):
                        var inner = NextNonSpace(value, k + 1);
                        if (inner is not { Kind: Kind.String } s || !IsAsset(s.Value))
                        {
                            return "url(): only asset: URLs of the pack";
                        }
                        break;
                    case Kind.Function when ImageSetFunctions.Contains(token.Value):
                        foreach (var argument in Arguments(value, k + 1))
                        {
                            if (argument.Kind == Kind.String && !IsAsset(argument.Value))
                            {
                                return $"{token.Value}(): only asset: URLs of the pack";
                            }
                            if (argument.Kind == Kind.Function && argument.Value.Equals("var", StringComparison.OrdinalIgnoreCase))
                            {
                                return $"{token.Value}() with var()";
                            }
                        }
                        break;
                    case Kind.Ident or Kind.String when token.Text.Contains("javascript:", StringComparison.OrdinalIgnoreCase):
                        return "javascript:";
                }
            }
            return null;
        }

        /// <summary>The value as written, with asset URLs rewritten and keyframe names prefixed.</summary>
        private string Rewrite(List<Token> value, string property)
        {
            var animation = property.Equals("animation", StringComparison.OrdinalIgnoreCase) || property.Equals("animation-name", StringComparison.OrdinalIgnoreCase);
            var builder = new StringBuilder();
            var depth = 0;
            foreach (var token in value)
            {
                switch (token.Kind)
                {
                    case Kind.Comment:
                        continue;
                    case Kind.Url:
                        builder.Append("url(\"").Append(Asset(token.Value)).Append("\")");
                        continue;
                    case Kind.String when IsAsset(token.Value):
                        builder.Append('"').Append(Asset(token.Value)).Append('"');
                        continue;
                    case Kind.Function or Kind.OpenParen:
                        depth++;
                        break;
                    case Kind.CloseParen:
                        depth--;
                        break;
                    case Kind.Ident when animation && depth == 0 && !AnimationKeywords.Contains(token.Value) && !char.IsAsciiDigit(token.Value[0])
                        && !token.Value.StartsWith('.') && !token.Value.StartsWith("--", StringComparison.Ordinal) && !token.Value.StartsWith('-'):
                        builder.Append(KeyframePrefix).Append(token.Text);
                        continue;
                }
                builder.Append(token.Text);
            }
            return builder.ToString();
        }

        private string Asset(string value)
        {
            var path = value.Trim()["asset:".Length..];
            return assetUrl?.Invoke(path) ?? value.Trim();
        }

        private static bool IsAsset(string value)
        {
            var trimmed = value.Trim();
            return trimmed.StartsWith("asset:assets/", StringComparison.Ordinal) && !trimmed.Contains('\\') && !trimmed.Contains("..", StringComparison.Ordinal)
                && HomePackPaths.Problem(trimmed["asset:".Length..]) is null;
        }

        /// <summary>Scopes each selector of a list to the surface; <c>:root</c>, <c>html</c> and <c>body</c> at the start become it.</summary>
        private static string ScopeSelectors(List<Token> prelude, out bool outside)
        {
            var selectors = new List<List<Token>> { new() };
            var depth = 0;
            foreach (var token in prelude)
            {
                if (token.Kind is Kind.OpenParen or Kind.Function or Kind.OpenBracket)
                {
                    depth++;
                }
                else if (token.Kind is Kind.CloseParen or Kind.CloseBracket)
                {
                    depth--;
                }
                if (token.Kind == Kind.Comma && depth == 0)
                {
                    selectors.Add([]);
                    continue;
                }
                if (token.Kind != Kind.Comment)
                {
                    selectors[^1].Add(token);
                }
            }
            var scopedSelectors = selectors.Select(ScopeOne).ToList();
            outside = scopedSelectors.Any(s => s is null);
            return string.Join(", ", scopedSelectors.Where(s => s is { Length: > 0 }));
        }

        /// <summary>The selector scoped to the surface; null when it starts at the surface with a sibling combinator.</summary>
        private static string? ScopeOne(List<Token> selector)
        {
            var parts = selector.SkipWhile(t => t.Kind == Kind.Whitespace).ToList();
            if (parts.Count == 0)
            {
                return "";
            }
            // Leading html, body and :root compounds are the surface itself; their classes stay on it (body.dark).
            var k = 0;
            var replaced = false;
            var suffix = new StringBuilder();
            while (k < parts.Count)
            {
                if (parts[k].Kind == Kind.Ident && RootElement(parts[k].Value) is { } rest)
                {
                    suffix.Append(rest);
                    k++;
                    replaced = true;
                }
                else if (parts[k].Kind == Kind.Colon && k + 1 < parts.Count && parts[k + 1].Kind == Kind.Ident
                    && parts[k + 1].Value.Equals("root", StringComparison.OrdinalIgnoreCase))
                {
                    k += 2;
                    replaced = true;
                }
                else if (replaced && parts[k].Kind == Kind.Whitespace && k + 1 < parts.Count
                    && (parts[k + 1].Kind == Kind.Ident && RootElement(parts[k + 1].Value) is not null
                        || parts[k + 1].Kind == Kind.Colon && k + 2 < parts.Count && parts[k + 2].Value.Equals("root", StringComparison.OrdinalIgnoreCase)))
                {
                    k++;
                }
                else
                {
                    break;
                }
            }
            var remainder = Text(parts[k..]).TrimEnd();
            if (remainder.TrimStart().StartsWith('~') || remainder.TrimStart().StartsWith('+'))
            {
                return null;
            }
            return replaced ? Scope + suffix + remainder : $"{Scope} {remainder}";
        }

        /// <summary>For <c>html</c>, <c>body</c>, <c>body.dark</c>: what follows the element name; else null.</summary>
        private static string? RootElement(string ident)
        {
            var dot = ident.IndexOf('.', StringComparison.Ordinal);
            var head = dot < 0 ? ident : ident[..dot];
            return head.Equals("html", StringComparison.OrdinalIgnoreCase) || head.Equals("body", StringComparison.OrdinalIgnoreCase)
                ? ident[head.Length..]
                : null;
        }

        private List<Token> Until(params Kind[] stops)
        {
            var result = new List<Token>();
            var depth = 0;
            while (!End)
            {
                var token = Current;
                if (depth == 0 && stops.Contains(token.Kind))
                {
                    break;
                }
                if (token.Kind is Kind.OpenParen or Kind.Function or Kind.OpenBracket)
                {
                    depth++;
                }
                else if (token.Kind is Kind.CloseParen or Kind.CloseBracket && depth > 0)
                {
                    depth--;
                }
                result.Add(token);
                _i++;
            }
            return result;
        }

        private bool HasBlockAhead()
        {
            var depth = 0;
            for (var k = _i; k < tokens.Count; k++)
            {
                var kind = tokens[k].Kind;
                if (kind is Kind.OpenParen or Kind.Function or Kind.OpenBracket)
                {
                    depth++;
                }
                else if (kind is Kind.CloseParen or Kind.CloseBracket && depth > 0)
                {
                    depth--;
                }
                else if (depth == 0 && kind is Kind.Semicolon or Kind.CloseBrace)
                {
                    return false;
                }
                else if (depth == 0 && kind == Kind.OpenBrace)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Skips the rest of a statement: to after its block, or after its ';'.</summary>
        private void Skip(bool hasBlock)
        {
            if (hasBlock)
            {
                if (!End && Current.Kind == Kind.OpenBrace)
                {
                    _i++;
                }
                SkipBlock();
            }
            else if (!End && Current.Kind == Kind.Semicolon)
            {
                _i++;
            }
        }

        /// <summary>Skips to after the brace that closes the current block.</summary>
        private void SkipBlock()
        {
            var depth = 1;
            while (!End && depth > 0)
            {
                depth += Current.Kind switch { Kind.OpenBrace => 1, Kind.CloseBrace => -1, _ => 0 };
                _i++;
            }
        }

        private void Close()
        {
            if (!End && Current.Kind == Kind.CloseBrace)
            {
                _i++;
            }
        }

        private void Remove(Token at, string what) =>
            Removed.Add(new HomePackIssue(file, "css_removed", $"Removed {what}.", at.Line, at.Column));

        private static Token? NextNonSpace(List<Token> list, int from)
        {
            for (var k = from; k < list.Count; k++)
            {
                if (list[k].Kind is not (Kind.Whitespace or Kind.Comment))
                {
                    return list[k];
                }
            }
            return null;
        }

        /// <summary>The tokens inside the parentheses of the function that ends at <paramref name="from"/> - 1.</summary>
        private static IEnumerable<Token> Arguments(List<Token> list, int from)
        {
            var depth = 1;
            for (var k = from; k < list.Count && depth > 0; k++)
            {
                depth += list[k].Kind switch { Kind.Function or Kind.OpenParen => 1, Kind.CloseParen => -1, _ => 0 };
                if (depth > 0)
                {
                    yield return list[k];
                }
            }
        }

        private static string Text(IEnumerable<Token> list) => string.Concat(list.Where(t => t.Kind != Kind.Comment).Select(t => t.Text));

        private static string Short(string text)
        {
            var trimmed = text.Trim().ReplaceLineEndings(" ");
            return trimmed.Length > 60 ? trimmed[..60] + "…" : trimmed;
        }
    }
}
