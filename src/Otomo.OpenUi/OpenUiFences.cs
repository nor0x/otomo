namespace Otomo.OpenUi;

/// <summary>An <c>openui</c> block of a message: its program and its index among the message's blocks.</summary>
public sealed record OpenUiBlock(int Index, string Program);

/// <summary>Finds the <c>openui</c> blocks of markdown (spec 27 §5.1).</summary>
public static class OpenUiFences
{
    /// <summary>The info string tags of a block (<c>openui-lang</c> is the tag of OpenUI's own inline mode).</summary>
    public static bool IsOpenUiTag(string? tag) =>
        string.Equals(tag, "openui", StringComparison.OrdinalIgnoreCase) || string.Equals(tag, "openui-lang", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The openui blocks of a markdown text in order. Fences are CommonMark's, as the SPA's markdown renderer reads
    /// them: up to three spaces of indent, three or more backticks or tildes, closed by a fence of the same
    /// character at least as long; an unclosed block runs to the end of the text. The first word of the info string
    /// is the tag. Blocks with other tags (<c>openui-js</c> among them) are not programs.
    /// </summary>
    public static IReadOnlyList<OpenUiBlock> Extract(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var blocks = new List<OpenUiBlock>();
        var lines = markdown.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!TryOpen(lines[i], out var marker, out var length, out var indent, out var tag))
            {
                continue;
            }
            var body = new List<string>();
            i++;
            for (; i < lines.Length; i++)
            {
                if (IsClose(lines[i], marker, length))
                {
                    break;
                }
                body.Add(StripIndent(lines[i].TrimEnd('\r'), indent));
            }
            if (IsOpenUiTag(tag))
            {
                blocks.Add(new OpenUiBlock(blocks.Count, string.Join('\n', body)));
            }
        }
        return blocks;
    }

    private static int Indent(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == ' ')
        {
            n++;
        }
        return n;
    }

    private static bool TryOpen(string line, out char marker, out int length, out int indent, out string tag)
    {
        line = line.TrimEnd('\r');
        marker = '\0';
        length = 0;
        tag = "";
        indent = Indent(line);
        if (indent > 3 || indent >= line.Length || line[indent] is not ('`' or '~'))
        {
            return false;
        }
        marker = line[indent];
        var end = indent;
        while (end < line.Length && line[end] == marker)
        {
            end++;
        }
        length = end - indent;
        if (length < 3)
        {
            return false;
        }
        var info = line[end..].Trim();
        if (marker == '`' && info.Contains('`', StringComparison.Ordinal))
        {
            return false;
        }
        var space = info.IndexOfAny([' ', '\t']);
        tag = space < 0 ? info : info[..space];
        return true;
    }

    private static bool IsClose(string line, char marker, int length)
    {
        line = line.TrimEnd('\r');
        var indent = Indent(line);
        if (indent > 3)
        {
            return false;
        }
        var end = indent;
        while (end < line.Length && line[end] == marker)
        {
            end++;
        }
        return end - indent >= length && line[end..].Trim().Length == 0;
    }

    private static string StripIndent(string line, int indent)
    {
        var n = 0;
        while (n < indent && n < line.Length && line[n] == ' ')
        {
            n++;
        }
        return line[n..];
    }
}
