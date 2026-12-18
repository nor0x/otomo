namespace Otomo.Core.Mentions;

/// <summary>A mention as written: the slug in lower case, and where <c>@slug</c> stands in the text (UTF-16 code units).</summary>
public sealed record ParsedMention(string Slug, int Start, int Length);

/// <summary>
/// Finds <c>@slug</c> mentions in a user's message (spec 23 §6.4.2): <c>@</c> at the start of the text or after whitespace or
/// one of <c>([{"'</c>, then a slug of 2 to 64 characters <c>[a-z0-9-]</c> (case is ignored), then the end of the text,
/// whitespace or punctuation other than <c>_</c>. Code spans and fenced code blocks hold no mentions; <c>\@slug</c> is none
/// either. Each slug counts once, at its first place.
/// </summary>
public static class MentionParser
{
    public const int MinSlugLength = 2;
    public const int MaxSlugLength = 64;

    public static IReadOnlyList<ParsedMention> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@', StringComparison.Ordinal))
        {
            return [];
        }
        var code = CodeMask(text);
        var found = new List<ParsedMention>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '@' || code[i] || !StartsMention(text, i))
            {
                continue;
            }
            var end = i + 1;
            while (end < text.Length && IsSlugChar(text[end]))
            {
                end++;
            }
            var length = end - i - 1;
            if (length is < MinSlugLength or > MaxSlugLength || !EndsMention(text, end))
            {
                i = end - 1;
                continue;
            }
            var slug = text.Substring(i + 1, length).ToLowerInvariant();
            if (seen.Add(slug))
            {
                found.Add(new ParsedMention(slug, i, length + 1));
            }
            i = end - 1;
        }
        return found;
    }

    private static bool IsSlugChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '-';

    private static bool StartsMention(string text, int at)
    {
        if (at == 0)
        {
            return true;
        }
        var before = text[at - 1];
        return char.IsWhiteSpace(before) || before is '(' or '[' or '{' or '"' or '\'';
    }

    private static bool EndsMention(string text, int end)
    {
        if (end == text.Length)
        {
            return true;
        }
        var after = text[end];
        return char.IsWhiteSpace(after) || (char.IsPunctuation(after) && after != '_');
    }

    /// <summary>True for every character inside a fenced code block or a code span (CommonMark rules, simplified).</summary>
    private static bool[] CodeMask(string text)
    {
        var mask = new bool[text.Length];
        var segmentStart = 0;
        var lineStart = 0;
        char fenceChar = '\0';
        var fenceLength = 0;
        var fenceStart = 0;
        while (lineStart < text.Length)
        {
            var lineEnd = text.IndexOf('\n', lineStart);
            var next = lineEnd < 0 ? text.Length : lineEnd + 1;
            var (ch, len, rest) = Fence(text, lineStart, lineEnd < 0 ? text.Length : lineEnd);
            if (fenceChar == '\0')
            {
                if (len >= 3 && (ch == '~' || !rest.Contains('`', StringComparison.Ordinal)))
                {
                    MaskSpans(text, segmentStart, lineStart, mask);
                    fenceChar = ch;
                    fenceLength = len;
                    fenceStart = lineStart;
                }
            }
            else if (ch == fenceChar && len >= fenceLength && string.IsNullOrWhiteSpace(rest))
            {
                Array.Fill(mask, true, fenceStart, next - fenceStart);
                fenceChar = '\0';
                segmentStart = next;
            }
            lineStart = next;
        }
        if (fenceChar != '\0')
        {
            Array.Fill(mask, true, fenceStart, text.Length - fenceStart); // an unclosed fence runs to the end
        }
        else
        {
            MaskSpans(text, segmentStart, text.Length, mask);
        }
        return mask;
    }

    /// <summary>A fence line: up to three spaces, then three or more backticks or tildes. Returns the char, the run and the rest of the line.</summary>
    private static (char Char, int Length, string Tail) Fence(string text, int start, int end)
    {
        var i = start;
        while (i < end && i - start < 3 && text[i] == ' ')
        {
            i++;
        }
        if (i >= end || text[i] is not ('`' or '~'))
        {
            return ('\0', 0, "");
        }
        var ch = text[i];
        var runStart = i;
        while (i < end && text[i] == ch)
        {
            i++;
        }
        return (ch, i - runStart, text[i..end]);
    }

    /// <summary>Code spans in <c>[start, end)</c>: a run of n backticks up to the next run of exactly n backticks.</summary>
    private static void MaskSpans(string text, int start, int end, bool[] mask)
    {
        var i = start;
        while (i < end)
        {
            if (text[i] != '`')
            {
                i++;
                continue;
            }
            var open = Run(text, i, end);
            var j = i + open;
            var closed = false;
            while (j < end)
            {
                if (text[j] != '`')
                {
                    j++;
                    continue;
                }
                var close = Run(text, j, end);
                if (close == open)
                {
                    Array.Fill(mask, true, i, j + close - i);
                    i = j + close;
                    closed = true;
                    break;
                }
                j += close;
            }
            if (!closed)
            {
                i += open; // no closing run: the backticks are literal
            }
        }
    }

    private static int Run(string text, int at, int end)
    {
        var j = at;
        while (j < end && text[j] == '`')
        {
            j++;
        }
        return j - at;
    }
}
