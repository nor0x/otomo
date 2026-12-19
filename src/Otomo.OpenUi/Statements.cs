using System.Text;

namespace Otomo.OpenUi;

internal sealed record RawStatement(string Id, TokenKind IdKind, List<Token> Tokens);

/// <summary>Statement boundaries of OpenUI Lang (§1.4), as lang-core 1.3's statements.ts finds them.</summary>
internal static class Statements
{
    /// <summary>Closes an unterminated string and open brackets, so a partial program parses (§4).</summary>
    public static (string Text, bool WasIncomplete) AutoClose(string input)
    {
        var stack = new Stack<char>();
        char? inString = null;
        var escaped = false;
        foreach (var c in input)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (c == '\\' && inString is not null)
            {
                escaped = true;
                continue;
            }
            if (inString is { } quote)
            {
                if (c == quote)
                {
                    inString = null;
                }
                continue;
            }
            switch (c)
            {
                case '"' or '\'':
                    inString = c;
                    break;
                case '(' or '[' or '{':
                    stack.Push(c);
                    break;
                case ')' when stack.TryPeek(out var open) && open == '(':
                case ']' when stack.TryPeek(out open) && open == '[':
                case '}' when stack.TryPeek(out open) && open == '{':
                    stack.Pop();
                    break;
            }
        }
        if (inString is null && stack.Count == 0)
        {
            return (input, false);
        }
        var output = new StringBuilder(input);
        if (inString is { } q)
        {
            if (escaped)
            {
                output.Append('\\');
            }
            output.Append(q);
        }
        while (stack.Count > 0)
        {
            output.Append(stack.Pop() switch { '(' => ')', '[' => ']', _ => '}' });
        }
        return (output.ToString(), true);
    }

    /// <summary>Splits tokens into <c>name = expression</c> statements; other lines are skipped without an error.</summary>
    public static List<RawStatement> Split(List<Token> tokens)
    {
        var statements = new List<RawStatement>();
        var pos = 0;
        while (pos < tokens.Count)
        {
            while (pos < tokens.Count && tokens[pos].Kind == TokenKind.Newline)
            {
                pos++;
            }
            if (pos >= tokens.Count || tokens[pos].Kind == TokenKind.Eof)
            {
                break;
            }
            var head = tokens[pos];
            if (head.Kind is not (TokenKind.Ident or TokenKind.Type or TokenKind.StateVar))
            {
                SkipLine(tokens, ref pos);
                continue;
            }
            pos++;
            if (pos >= tokens.Count || tokens[pos].Kind != TokenKind.Equals)
            {
                SkipLine(tokens, ref pos);
                continue;
            }
            pos++;

            var expression = new List<Token>();
            var depth = 0;
            var ternary = 0;
            while (pos < tokens.Count && tokens[pos].Kind != TokenKind.Eof)
            {
                var kind = tokens[pos].Kind;
                if (kind == TokenKind.Newline && depth <= 0 && ternary <= 0)
                {
                    var peek = pos + 1;
                    while (peek < tokens.Count && tokens[peek].Kind == TokenKind.Newline)
                    {
                        peek++;
                    }
                    var nextKind = peek < tokens.Count ? tokens[peek].Kind : TokenKind.Eof;
                    if (nextKind == TokenKind.Question || (nextKind == TokenKind.Colon && ternary > 0))
                    {
                        pos++;
                        continue;
                    }
                    break;
                }
                if (kind == TokenKind.Newline)
                {
                    pos++;
                    continue;
                }
                if (kind is TokenKind.LParen or TokenKind.LBrack or TokenKind.LBrace)
                {
                    depth++;
                }
                else if (kind is TokenKind.RParen or TokenKind.RBrack or TokenKind.RBrace && depth > 0)
                {
                    depth--;
                }
                else if (kind == TokenKind.Question && depth == 0)
                {
                    ternary++;
                }
                else if (kind == TokenKind.Colon && depth == 0 && ternary > 0)
                {
                    ternary--;
                }
                expression.Add(tokens[pos++]);
            }
            if (expression.Count > 0)
            {
                statements.Add(new RawStatement(head.Text!, head.Kind, expression));
            }
        }
        return statements;
    }

    private static void SkipLine(List<Token> tokens, ref int pos)
    {
        while (pos < tokens.Count && tokens[pos].Kind is not (TokenKind.Newline or TokenKind.Eof))
        {
            pos++;
        }
    }
}
