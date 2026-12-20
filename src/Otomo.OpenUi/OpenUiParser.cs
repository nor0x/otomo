using System.Text.RegularExpressions;

namespace Otomo.OpenUi;

/// <summary>
/// A problem the parser or validator found (OpenUI Lang 1.x §8, plus otomo's codes of spec 27 §5.3).
/// <see cref="Severity"/> is <c>error</c> or <c>warning</c>.
/// </summary>
public sealed record OpenUiError(string Code, string Severity, string? StatementId, string? Component, string? Path, string Message)
{
    public bool IsError => Severity == OpenUiSeverity.Error;
}

public static class OpenUiSeverity
{
    public const string Error = "error";
    public const string Warning = "warning";
}

public enum OpenUiStatementKind
{
    Value,
    State,
    Query,
    Mutation,
}

public sealed record OpenUiStatement(string Id, OpenUiStatementKind Kind);

/// <summary>A parsed program: the entry statement (<see cref="Root"/>) and what OpenUI's recovery rules removed.</summary>
public sealed record OpenUiParseResult(
    string? Root,
    IReadOnlyList<OpenUiStatement> Statements,
    IReadOnlyList<OpenUiError> Errors,
    IReadOnlyList<string> Unresolved,
    IReadOnlyList<string> Orphans)
{
    /// <summary>The entry's component after materialization, or null (no entry, or it is not a component).</summary>
    public OpenUiElement? RootElement { get; init; }

    /// <summary>The entry is an expression the runtime picks a component with (<c>root = $t ? A : B</c>).</summary>
    internal AstNode? RootExpression { get; init; }

    /// <summary>The text ended inside a string or bracket and was closed (§4).</summary>
    public bool Incomplete { get; init; }

    /// <summary>A statement nests deeper than the parser follows.</summary>
    internal bool TooDeep { get; init; }

    internal IReadOnlyDictionary<string, AstNode> Expressions { get; init; } = new Dictionary<string, AstNode>();

    /// <summary>State defaults by <c>$name</c>, as the runtime starts with them.</summary>
    internal IReadOnlyDictionary<string, object?> State { get; init; } = new Dictionary<string, object?>();

    /// <summary>Query statements in order, with their arguments materialized (tool, args, defaults, refresh).</summary>
    internal IReadOnlyList<(string Id, IReadOnlyList<AstNode> Args)> Queries { get; init; } = [];
}

/// <summary>The batch parser of OpenUI Lang 1.x, a port of lang-core 1.3's <c>parse</c> (D76).</summary>
public static partial class OpenUiParser
{
    [GeneratedRegex(@"^\s*\$?[A-Za-z_]\w*\s*=(?!=)")]
    private static partial Regex StatementStart();

    [GeneratedRegex(@"^[ \t]*```[ \t]*([\w.+-]*)[ \t]*(.*?)[ \t]*\r?$")]
    private static partial Regex FenceLine();

    [GeneratedRegex(@"^=(?!=)")]
    private static partial Regex EqualsStart();

    [GeneratedRegex(@"^(\s*(//|#)[^\n]*\n)+")]
    private static partial Regex LeadingComments();

    public static OpenUiParseResult Parse(string program, OpenUiLibrarySpec library)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(library);
        var text = StripComments(StripFences(program.Trim())).Trim();
        if (text.Length == 0)
        {
            return Empty(true);
        }
        var (closed, incomplete) = Statements.AutoClose(text);
        var tokens = Lexer.Tokenize(closed);
        var raw = Statements.Split(tokens);
        if (raw.Count == 0)
        {
            return Empty(incomplete);
        }

        var statements = new OrderedDictionary<string, (RawStatement Raw, AstNode Expr, OpenUiStatementKind Kind)>(StringComparer.Ordinal);
        var tooDeep = false;
        foreach (var s in raw)
        {
            var expr = ExpressionParser.Parse(s.Tokens, out var deep);
            tooDeep |= deep;
            var kind = expr switch
            {
                CompNode { Name: "Query" } => OpenUiStatementKind.Query,
                CompNode { Name: "Mutation" } => OpenUiStatementKind.Mutation,
                _ when s.IdKind == TokenKind.StateVar => OpenUiStatementKind.State,
                _ => OpenUiStatementKind.Value,
            };
            statements[s.Id] = (s, expr, kind);
        }
        return Build(statements, incomplete, library) with { TooDeep = tooDeep };
    }

    private static OpenUiParseResult Empty(bool incomplete) => new(null, [], [], [], []) { Incomplete = incomplete };

    private static bool IsComponentCall(AstNode? node) =>
        node is CompNode { Fn: false } c && !Builtins.IsBuiltin(c.Name) && !Builtins.IsReservedCall(c.Name);

    private static OpenUiParseResult Build(
        OrderedDictionary<string, (RawStatement Raw, AstNode Expr, OpenUiStatementKind Kind)> statements,
        bool incomplete,
        OpenUiLibrarySpec library)
    {
        // Entry: `root`, else the first value statement that calls the root component (§2.2).
        string? entry = null;
        var fallback = false;
        if (statements.ContainsKey("root"))
        {
            entry = "root";
        }
        else
        {
            foreach (var (id, s) in statements)
            {
                if (s.Kind == OpenUiStatementKind.Value && IsComponentCall(s.Expr) && ((CompNode)s.Expr).Name == library.Root)
                {
                    entry = id;
                    fallback = true;
                    break;
                }
            }
        }

        var symbols = statements.ToDictionary(s => s.Key, s => s.Value.Expr, StringComparer.Ordinal);
        var unreached = new HashSet<string>(
            statements.Where(s => s.Key != entry && s.Value.Kind == OpenUiStatementKind.Value).Select(s => s.Key),
            StringComparer.Ordinal);
        var m = new Materializer(symbols, library, incomplete, unreached) { CurrentStatement = entry };

        OpenUiElement? root = null;
        AstNode? rootExpression = null;
        if (entry is not null)
        {
            var value = m.MaterializeValue(symbols[entry]);
            if (value is OpenUiElement element)
            {
                root = element.WithStatementId(entry);
            }
            else if (value is AstNode node && Ast.Walk(node).Any(IsComponentCall))
            {
                rootExpression = node;
            }
        }

        // State defaults, queries and mutations.
        var state = new Dictionary<string, object?>(StringComparer.Ordinal);
        var queries = new List<(string, IReadOnlyList<AstNode>)>();
        foreach (var (id, s) in statements)
        {
            switch (s.Kind)
            {
                case OpenUiStatementKind.State:
                    state[id] = StateDefault(m.MaterializeValue(s.Expr), state);
                    break;
                case OpenUiStatementKind.Query:
                    queries.Add((id, m.WithStatement(id, () => ((CompNode)s.Expr).Args.Select(m.MaterializeExpression).ToList())));
                    break;
                case OpenUiStatementKind.Mutation:
                    m.WithStatement(id, () => ((CompNode)s.Expr).Args.Select(m.MaterializeExpression).ToList());
                    break;
            }
        }
        foreach (var cycle in QueryCycles(queries))
        {
            m.WithStatement(cycle[0], () =>
            {
                m.Report("Query", "", "query-cycle", $"Queries {string.Join(", ", cycle)} read each other's results, so none of them can run");
                return 0;
            });
        }
        foreach (var (_, s) in statements)
        {
            foreach (var node in s.Kind is OpenUiStatementKind.Query or OpenUiStatementKind.Mutation ? ((CompNode)s.Expr).Args : [s.Expr])
            {
                foreach (var dep in Ast.Walk(node).OfType<StateRefNode>())
                {
                    state.TryAdd(dep.Name, null);
                }
            }
        }

        m.CurrentStatement = entry;
        var component = library.Root ?? "";
        if (entry is null)
        {
            m.Report(component, "", "no-root", "No root statement: write `root = " + component + "(...)` first");
        }
        else if (root is null && rootExpression is null && !ResolvesToComponentCall(symbols[entry], symbols))
        {
            m.Report(component, "", "no-root", $"Statement \"{entry}\" is not a component, so there is nothing to render");
        }
        else if (fallback)
        {
            if (root is not null)
            {
                m.Report(component, "", "no-root", $"No `root` statement: rendering \"{entry}\" instead", OpenUiSeverity.Warning);
            }
            else
            {
                m.Report(component, "", "no-root", "No root statement: write `root = " + component + "(...)` first");
            }
        }

        return new OpenUiParseResult(
            entry,
            [.. statements.Select(s => new OpenUiStatement(s.Key, s.Value.Kind))],
            m.Errors,
            m.Unresolved,
            entry is null ? [] : [.. unreached])
        {
            RootElement = root,
            RootExpression = rootExpression,
            Incomplete = incomplete,
            Expressions = symbols,
            State = state,
            Queries = queries,
        };
    }

    private static bool ResolvesToComponentCall(AstNode? node, Dictionary<string, AstNode> symbols)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (node is RefNode r && seen.Add(r.Name))
        {
            node = symbols.GetValueOrDefault(r.Name);
        }
        return IsComponentCall(node);
    }

    /// <summary>A state default, evaluated once with the defaults above it; one that calls more than built-in functions is null.</summary>
    private static object? StateDefault(object? value, Dictionary<string, object?> declared)
    {
        switch (value)
        {
            case AstNode node:
                return Ast.Walk(node).All(n => n is not CompNode c || Builtins.Calls.GetValueOrDefault(c.Name)?.Kind == CallKind.Function)
                    ? new Evaluator(name => declared.GetValueOrDefault(name), _ => null).Evaluate(node)
                    : null;
            case List<object?> list:
                return list.Select(item => StateDefault(item, declared)).ToList();
            case Dictionary<string, object?> dict:
                return dict.ToDictionary(e => e.Key, e => StateDefault(e.Value, declared), StringComparer.Ordinal);
            default:
                return value;
        }
    }

    private static List<List<string>> QueryCycles(List<(string Id, IReadOnlyList<AstNode> Args)> queries)
    {
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        var reads = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 0; i < queries.Count; i++)
        {
            var (id, args) = queries[i];
            order.TryAdd(id, i);
            reads[id] = [.. args.Take(2).SelectMany(Ast.Walk).OfType<RuntimeRefNode>().Where(r => !r.Mutation).Select(r => r.Name).Distinct()];
        }
        var done = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        var cycles = new List<List<string>>();
        void Visit(string id)
        {
            path.Add(id);
            foreach (var dep in reads[id])
            {
                var at = path.IndexOf(dep);
                if (at >= 0)
                {
                    cycles.Add([.. path.Skip(at).OrderBy(x => order[x])]);
                }
                else if (reads.ContainsKey(dep) && !done.Contains(dep))
                {
                    Visit(dep);
                }
            }
            path.RemoveAt(path.Count - 1);
            done.Add(id);
        }
        foreach (var (id, _) in queries)
        {
            if (!done.Contains(id))
            {
                Visit(id);
            }
        }
        return cycles;
    }

    // ── Source text (§1.2) ───────────────────────────────────────────────────────────────────────

    private static string? OpenerCode(string tag, string rest)
    {
        if (StatementStart().IsMatch(rest))
        {
            return rest;
        }
        return tag.Length > 0 && EqualsStart().IsMatch(rest) ? tag + " " + rest : null;
    }

    private static void ScanCode(string line, ref bool open, ref int depth)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (open)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    open = false;
                }
            }
            else if (c == '"')
            {
                open = true;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}' && depth > 0)
            {
                depth--;
            }
        }
    }

    private static bool StartsProgram(string block) => StatementStart().IsMatch(LeadingComments().Replace(block, "", 1));

    /// <summary>The program out of markdown code fences, or the input when no fence holds one.</summary>
    internal static string StripFences(string input)
    {
        if (!input.Contains("```", StringComparison.Ordinal))
        {
            return input;
        }
        var blocks = new List<string>();
        var outside = new List<string>();
        List<string>? body = null;
        var script = false;
        var open = false;
        var depth = 0;
        foreach (var line in input.Split('\n'))
        {
            var fence = open ? null : FenceLine().Match(line);
            if (fence is not { Success: true })
            {
                if (script)
                {
                    continue;
                }
                (body ?? outside).Add(line);
                if (open || depth > 0 || body is not null || StatementStart().IsMatch(line))
                {
                    ScanCode(line, ref open, ref depth);
                }
                continue;
            }
            depth = 0;
            var tag = fence.Groups[1].Value;
            var rest = fence.Groups[2].Value;
            if (body is not null)
            {
                if (!script)
                {
                    blocks.Add(string.Join('\n', body));
                }
                body = null;
                script = false;
                continue;
            }
            if (rest.Contains("```", StringComparison.Ordinal))
            {
                continue;
            }
            var code = OpenerCode(tag, rest);
            script = tag.Equals("openui-js", StringComparison.OrdinalIgnoreCase);
            body = code is null ? [] : [code];
        }
        if (body is not null && !script)
        {
            blocks.Add(string.Join('\n', body));
        }
        if (blocks.Any(StartsProgram))
        {
            return string.Join('\n', blocks);
        }
        var unfenced = outside.Any(l => StatementStart().IsMatch(l));
        return unfenced || blocks.All(b => b.Trim().Length == 0) ? string.Join('\n', outside) : string.Join('\n', blocks);
    }

    /// <summary>Removes <c>//</c> and <c>#</c> comments outside strings (strings may span lines).</summary>
    internal static string StripComments(string input)
    {
        char? inString = null;
        var lines = input.Split('\n');
        for (var l = 0; l < lines.Length; l++)
        {
            var line = lines[l];
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (inString is { } quote)
                {
                    if (c == '\\' && i + 1 < line.Length)
                    {
                        i++;
                        continue;
                    }
                    if (c == quote)
                    {
                        inString = null;
                    }
                    continue;
                }
                if (c is '"' or '\'')
                {
                    inString = c;
                    continue;
                }
                if ((c == '/' && i + 1 < line.Length && line[i + 1] == '/') || c == '#')
                {
                    lines[l] = line[..i].TrimEnd();
                    break;
                }
            }
        }
        return string.Join('\n', lines);
    }
}
