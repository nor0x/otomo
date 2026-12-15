using System.Text;

namespace Otomo.Core.Agents;

/// <summary>What a tool's approval key is (spec 15 §6.2). Shell commands are split before they are matched.</summary>
public enum ApprovalKeyKind { Value, ShellCommand }

/// <summary>
/// One allow or block pattern (spec 15 §6.2): <c>tool</c> (exact name or a glob on it, e.g. <c>mcp__github__*</c>) or
/// <c>tool(keyGlob)</c> (also a glob on the call's approval key: the shell command, the URL host, the file path). Globs
/// know <c>*</c> (any characters) and <c>?</c> (one character) and are case-sensitive.
/// </summary>
public sealed record ApprovalPattern(string Text, string ToolGlob, string? KeyGlob)
{
    public const int MaxLength = 500;

    /// <summary>Parses <paramref name="text"/>; null with an <paramref name="error"/> when it is not a valid pattern.</summary>
    public static ApprovalPattern? Parse(string? text, out string? error)
    {
        error = null;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            error = "A pattern cannot be empty.";
            return null;
        }
        if (trimmed.Length > MaxLength)
        {
            error = $"A pattern can have at most {MaxLength} characters.";
            return null;
        }
        var open = trimmed.IndexOf('(', StringComparison.Ordinal);
        string tool;
        string? key = null;
        if (open < 0)
        {
            if (trimmed.Contains(')', StringComparison.Ordinal))
            {
                error = $"'{trimmed}' has a ')' without '('.";
                return null;
            }
            tool = trimmed;
        }
        else
        {
            if (trimmed[^1] != ')')
            {
                error = $"'{trimmed}' must end with ')': write tool(pattern).";
                return null;
            }
            tool = trimmed[..open];
            key = trimmed[(open + 1)..^1];
            if (key.Length == 0)
            {
                error = $"'{trimmed}' has an empty key pattern; leave out the parentheses to match every call.";
                return null;
            }
        }
        // '.' for the tools of external CLI agents (cli.Bash, spec 08 §5.3).
        if (tool.Length == 0 || !tool.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '*' or '?'))
        {
            error = $"'{trimmed}' does not start with a tool name (letters, digits, _, -, ., * and ?).";
            return null;
        }
        return new ApprovalPattern(trimmed, tool, key);
    }

    public bool MatchesTool(string toolName) => Glob.IsMatch(ToolGlob, toolName);
}

/// <summary>A pattern that matched; for shell commands, one pattern per part (spec 15 HL-10 shows them).</summary>
public sealed record ApprovalMatch(IReadOnlyList<string> Patterns)
{
    public string Rule => string.Join(", ", Patterns.Distinct(StringComparer.Ordinal));
}

/// <summary>
/// Matches tool calls against allow and block lists (spec 15 §6.2).
/// <para>
/// Shell commands are split into parts on <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, <c>&amp;</c>, newlines,
/// <c>$(</c>, <c>&lt;(</c>, <c>&gt;(</c> and backticks, without regard to quotes (which errs on the safe side). An allow
/// list matches only if <b>every</b> part matches some allow pattern, as written. A block list matches if <b>any</b> part
/// matches a block pattern, as written or after removing what only wraps a command: leading <c>NAME=value</c>
/// assignments, grouping brackets and wrappers such as <c>env</c>, <c>sudo</c>, <c>exec</c>, <c>nohup</c>; the string of
/// <c>bash -c</c>, <c>sh -c</c> and <c>eval</c> is split and checked too. So <c>shell(git status*)</c> does not allow
/// <c>git status &amp;&amp; rm -rf ~</c>, and <c>shell(rm *)</c> blocks <c>FOO=1 sudo rm -rf ~</c>.
/// </para>
/// </summary>
public static class ApprovalMatcher
{
    private static readonly string[] Separators = ["&&", "||", ";", "|", "&", "\r\n", "\n", "\r", "$(", "<(", ">(", "`"];

    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal)
    {
        "env", "sudo", "doas", "exec", "command", "builtin", "nohup", "time", "nice", "ionice", "setsid", "stdbuf", "timeout", "xargs",
    };

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "bash", "sh", "zsh", "dash", "ksh", "fish", "/bin/bash", "/bin/sh", "/usr/bin/bash", "/usr/bin/env" };

    /// <summary>The valid patterns of a list; invalid ones are skipped (the config validator rejects them on save).</summary>
    public static IReadOnlyList<ApprovalPattern> ParseAll(IEnumerable<string>? patterns) =>
        [.. (patterns ?? []).Select(p => ApprovalPattern.Parse(p, out _)).OfType<ApprovalPattern>()];

    /// <summary>The first block pattern that matches the call, or null.</summary>
    public static ApprovalMatch? FindBlock(IReadOnlyList<ApprovalPattern> block, string toolName, string? key, ApprovalKeyKind kind)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(toolName);
        foreach (var pattern in block.Where(p => p.MatchesTool(toolName)))
        {
            if (pattern.KeyGlob is null)
            {
                return new ApprovalMatch([pattern.Text]);
            }
            if (key is null)
            {
                continue;
            }
            var candidates = kind == ApprovalKeyKind.ShellCommand ? BlockViews(key, depth: 0) : [key];
            if (candidates.Any(c => Glob.IsMatch(pattern.KeyGlob, c)))
            {
                return new ApprovalMatch([pattern.Text]);
            }
        }
        return null;
    }

    /// <summary>
    /// The allow patterns that cover the call, or null. A shell command needs a matching pattern for every part; a
    /// pattern with a key glob never matches a call without a key.
    /// </summary>
    public static ApprovalMatch? FindAllow(IReadOnlyList<ApprovalPattern> allow, string toolName, string? key, ApprovalKeyKind kind)
    {
        ArgumentNullException.ThrowIfNull(allow);
        ArgumentNullException.ThrowIfNull(toolName);
        var forTool = allow.Where(p => p.MatchesTool(toolName)).ToList();
        if (forTool.FirstOrDefault(p => p.KeyGlob is null) is { } whole)
        {
            return new ApprovalMatch([whole.Text]);
        }
        if (key is null || forTool.Count == 0)
        {
            return null;
        }
        if (kind != ApprovalKeyKind.ShellCommand)
        {
            return forTool.FirstOrDefault(p => Glob.IsMatch(p.KeyGlob!, key)) is { } match ? new ApprovalMatch([match.Text]) : null;
        }
        var parts = SplitShell(key);
        if (parts.Count == 0)
        {
            return null;
        }
        var used = new List<string>();
        foreach (var part in parts)
        {
            if (forTool.FirstOrDefault(p => Glob.IsMatch(p.KeyGlob!, part)) is not { } match)
            {
                return null;
            }
            used.Add(match.Text);
        }
        return new ApprovalMatch(used);
    }

    /// <summary>
    /// The patterns that allow exactly this call again (spec 15 §6.3 "remember"): the tool name when there is no key,
    /// else <c>tool(key)</c>, one per part of a shell command. Globs cannot be escaped, so a <c>*</c> or <c>?</c> in the
    /// key becomes <c>?</c> (one character), which keeps the pattern as narrow as the syntax allows. Parts that do not
    /// make a valid pattern (too long) are left out.
    /// </summary>
    public static IReadOnlyList<string> ExactPatterns(string toolName, string? key, ApprovalKeyKind kind)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (key is null)
        {
            return [toolName];
        }
        var keys = kind == ApprovalKeyKind.ShellCommand ? SplitShell(key) : [key];
        return [.. keys
            .Select(k => $"{toolName}({k.Replace('*', '?')})")
            .Where(p => ApprovalPattern.Parse(p, out _) is { KeyGlob.Length: > 0 } parsed && parsed.Text == p)
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The parts of a shell command (trimmed, empty ones dropped).</summary>
    public static IReadOnlyList<string> SplitShell(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var parts = new List<string>();
        var current = new StringBuilder();
        var i = 0;
        while (i < command.Length)
        {
            var separator = Separators.FirstOrDefault(s => string.CompareOrdinal(command, i, s, 0, s.Length) == 0);
            if (separator is "&" or "|" && IsRedirection(command, i))
            {
                separator = null;
            }
            if (separator is null)
            {
                current.Append(command[i]);
                i++;
                continue;
            }
            Flush();
            i += separator.Length;
        }
        Flush();
        return parts;

        void Flush()
        {
            var part = current.ToString().Trim();
            current.Clear();
            if (part.Length > 0)
            {
                parts.Add(part);
            }
        }
    }

    /// <summary><c>2&gt;&amp;1</c>, <c>&amp;&gt;file</c>, <c>&lt;&amp;3</c> and <c>&gt;|file</c> redirect output; they do not start a command.</summary>
    private static bool IsRedirection(string command, int i)
    {
        var previous = i > 0 ? command[i - 1] : '\0';
        var next = i + 1 < command.Length ? command[i + 1] : '\0';
        return previous is '>' or '<' || (command[i] == '&' && next == '>');
    }

    /// <summary>
    /// Every view of a command a block pattern is checked against: each part as written and with its wrappers removed,
    /// plus the parts of strings run by <c>bash -c</c>, <c>sh -c</c> and <c>eval</c>.
    /// </summary>
    private static List<string> BlockViews(string command, int depth)
    {
        var views = new List<string>();
        foreach (var part in SplitShell(command))
        {
            views.Add(part);
            var words = Words(part);
            var stripped = StripWrappers(words);
            if (stripped.Count == 0)
            {
                continue;
            }
            var bare = string.Join(' ', stripped);
            if (bare != part)
            {
                views.Add(bare);
            }
            if (depth < 3 && InnerScript(stripped) is { } inner)
            {
                views.AddRange(BlockViews(inner, depth + 1));
            }
        }
        return views;
    }

    /// <summary>Removes leading assignments, brackets, wrapper commands and their options.</summary>
    private static List<string> StripWrappers(List<string> words)
    {
        var rest = new List<string>(words);
        var changed = true;
        while (changed && rest.Count > 0)
        {
            changed = false;
            var first = rest[0];
            if (first is "(" or "{" or "!" || IsAssignment(first))
            {
                rest.RemoveAt(0);
                changed = true;
            }
            else if (first.Length > 1 && first[0] is '(' or '{')
            {
                rest[0] = first[1..];
                changed = true;
            }
            else if (Wrappers.Contains(first) || first.EndsWith("/env", StringComparison.Ordinal) || first.EndsWith("/sudo", StringComparison.Ordinal))
            {
                rest.RemoveAt(0);
                while (rest.Count > 0 && rest[0].StartsWith('-'))
                {
                    rest.RemoveAt(0);
                }
                changed = true;
            }
        }
        while (rest.Count > 0 && rest[^1] is ")" or "}")
        {
            rest.RemoveAt(rest.Count - 1);
        }
        return rest;
    }

    /// <summary>The script of <c>bash -c '…'</c> or <c>eval …</c>, without its outer quotes.</summary>
    private static string? InnerScript(List<string> words)
    {
        if (words[0] == "eval" && words.Count > 1)
        {
            return Unquote(string.Join(' ', words.Skip(1)));
        }
        if (!Shells.Contains(words[0]) && !words[0].EndsWith("/bash", StringComparison.Ordinal) && !words[0].EndsWith("/sh", StringComparison.Ordinal))
        {
            return null;
        }
        var c = words.FindIndex(w => w.StartsWith('-') && w.Contains('c', StringComparison.Ordinal) && !w.StartsWith("--", StringComparison.Ordinal));
        return c >= 0 && c + 1 < words.Count ? Unquote(string.Join(' ', words.Skip(c + 1))) : null;
    }

    private static string Unquote(string text)
    {
        var t = text.Trim();
        return t.Length >= 2 && (t[0] is '\'' or '"') && t[^1] == t[0] ? t[1..^1] : t.Replace("'", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal);
    }

    private static bool IsAssignment(string word)
    {
        var eq = word.IndexOf('=', StringComparison.Ordinal);
        return eq > 0 && (char.IsAsciiLetter(word[0]) || word[0] == '_') && word[..eq].All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static List<string> Words(string part) =>
        [.. part.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)];
}

/// <summary>Case-sensitive glob with <c>*</c> (any characters, also none) and <c>?</c> (exactly one).</summary>
public static class Glob
{
    public static bool IsMatch(string pattern, string text)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(text);
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }
        return p == pattern.Length;
    }
}
