using System.Text;

namespace Otomo.OpenUi;

/// <summary>Where a program is shown; it decides the query tools it may use (spec 27 §5.6).</summary>
public enum OpenUiContext
{
    Message,
    Question,
    Artifact,
}

/// <summary>The result of validating a program: every problem, errors and warnings.</summary>
public sealed record OpenUiValidation(IReadOnlyList<OpenUiError> Errors)
{
    /// <summary>True when there is no error (warnings allowed).</summary>
    public bool IsValid => !Errors.Any(e => e.IsError);
}

public interface IOpenUiValidator
{
    /// <summary>Parse, library checks, otomo's limits (§4.4) and rules (§5.6, §8). Never evaluates expressions or runs queries.</summary>
    OpenUiValidation Validate(string program, OpenUiContext context);
}

/// <summary>otomo's validator: OpenUI's checks against otomo's library plus otomo's codes.</summary>
public sealed class OpenUiValidator(OpenUiLibrarySpec library) : IOpenUiValidator
{
    /// <summary>Input types that would collect secrets or files (§8).</summary>
    private static readonly HashSet<string> s_forbiddenInputTypes = new(StringComparer.OrdinalIgnoreCase) { "password", "file" };

    public OpenUiValidator()
        : this(OpenUiLibrarySpec.Otomo)
    {
    }

    public OpenUiValidation Validate(string program, OpenUiContext context)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (Encoding.UTF8.GetByteCount(program) > OpenUiLimits.ProgramBytes)
        {
            return new OpenUiValidation([Error("too-large", null, null, null, $"The program is larger than {OpenUiLimits.ProgramBytes / 1024} KB")]);
        }
        var result = OpenUiParser.Parse(program, library);
        var errors = new List<OpenUiError>();
        if (result.Statements.Count == 0)
        {
            errors.Add(Error("parse-failed", null, null, null, "The program has no statements: write `root = " + library.Root + "(...)`"));
            return new OpenUiValidation(errors);
        }
        if (result.Statements.Count > OpenUiLimits.Statements)
        {
            errors.Add(Error("too-large", null, null, null, $"The program has more than {OpenUiLimits.Statements} statements"));
            return new OpenUiValidation(errors);
        }

        var forbidden = ForbiddenInputs(result);
        errors.AddRange(result.Errors.Where(e => !(e.Code == "type-mismatch" && e.Component == "Input" && e.Path == "/type" && forbidden.Contains(e.StatementId))));
        foreach (var statement in forbidden)
        {
            errors.Add(Error("forbidden-input-type", statement, "Input", "/type", "Inputs cannot be password or file fields: send users to Settings for keys and passwords"));
        }
        if (result.TooDeep)
        {
            errors.Add(Error("too-deep", null, null, null, $"The program nests deeper than {OpenUiLimits.Depth} levels"));
        }
        else if (result.RootElement is { } root)
        {
            var (nodes, depth) = Measure(root);
            if (depth > OpenUiLimits.Depth)
            {
                errors.Add(Error("too-deep", result.Root, null, null, $"Components nest deeper than {OpenUiLimits.Depth} levels"));
            }
            if (nodes > OpenUiLimits.RenderedNodes)
            {
                errors.Add(Error("too-large", result.Root, null, null, $"The UI has more than {OpenUiLimits.RenderedNodes} components"));
            }
        }

        var tools = new HashSet<string>(library.Tools.Where(t => context == OpenUiContext.Artifact || t != "file"), StringComparer.Ordinal);
        foreach (var statement in result.Statements)
        {
            if (statement.Kind == OpenUiStatementKind.Mutation)
            {
                errors.Add(Error("mutation-unavailable", statement.Id, "Mutation", null, "Mutation(...) is not available: UIs read data but never change it"));
            }
            else if (statement.Kind == OpenUiStatementKind.Query)
            {
                var call = (CompNode)result.Expressions[statement.Id];
                if (call.Args.Count == 0 || call.Args[0] is not StrNode tool || !tools.Contains(tool.Value))
                {
                    errors.Add(Error("query-unavailable", statement.Id, "Query", "/tool",
                        $"Query(...) must name one of these tools: {string.Join(", ", tools.Order(StringComparer.Ordinal))}"));
                }
            }
        }
        return new OpenUiValidation(errors);
    }

    private static OpenUiError Error(string code, string? statement, string? component, string? path, string message) =>
        new(code, OpenUiSeverity.Error, statement, component, path, message);

    /// <summary>Statements with an Input whose literal type is a password or file field.</summary>
    private HashSet<string?> ForbiddenInputs(OpenUiParseResult result)
    {
        var found = new HashSet<string?>(StringComparer.Ordinal);
        if (!library.Components.TryGetValue("Input", out var parameters))
        {
            return found;
        }
        var typeIndex = parameters.ToList().FindIndex(p => p.Name == "type");
        if (typeIndex < 0)
        {
            return found;
        }
        foreach (var (id, expression) in result.Expressions)
        {
            if (Ast.Walk(expression).OfType<CompNode>().Any(c => c.Name == "Input" && c.Args.Count > typeIndex
                && c.Args[typeIndex] is StrNode type && s_forbiddenInputTypes.Contains(type.Value.Trim())))
            {
                found.Add(id);
            }
        }
        return found;
    }

    /// <summary>Components in the tree (before <c>@Each</c>) and their deepest nesting, as the renderer counts them.</summary>
    private static (int Nodes, int Depth) Measure(OpenUiElement root)
    {
        var nodes = 0;
        var deepest = 0;
        var stack = new Stack<(object? Value, int Depth)>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        stack.Push((root, 1));
        while (stack.Count > 0)
        {
            var (value, depth) = stack.Pop();
            if (value is null || value is string or double or bool || !seen.Add(value))
            {
                continue;
            }
            switch (value)
            {
                case OpenUiElement element:
                    nodes++;
                    deepest = Math.Max(deepest, depth);
                    if (nodes > OpenUiLimits.RenderedNodes || depth > OpenUiLimits.Depth)
                    {
                        return (nodes, deepest);
                    }
                    foreach (var prop in element.Props.Values)
                    {
                        stack.Push((prop, depth + 1));
                    }
                    break;
                case List<object?> list:
                    foreach (var item in list)
                    {
                        stack.Push((item, depth));
                    }
                    break;
                case Dictionary<string, object?> dict:
                    foreach (var item in dict.Values)
                    {
                        stack.Push((item, depth));
                    }
                    break;
            }
        }
        return (nodes, deepest);
    }
}

/// <summary>Feedback for the model about invalid blocks (spec 27 §6.5): codes and names, never the program's values.</summary>
public static class OpenUiFeedback
{
    private static readonly Dictionary<string, string> s_hints = new(StringComparer.Ordinal)
    {
        ["unknown-component"] = "Use only the components listed in Interactive UI.",
        ["unknown-function"] = "Use only the built-in functions and the functions listed in Interactive UI.",
        ["missing-required"] = "Pass every required argument, in the order of the signature.",
        ["null-required"] = "Required arguments cannot be null.",
        ["type-mismatch"] = "Pass a value of the type the signature names.",
        ["excess-args"] = "Pass no more arguments than the signature has.",
        ["inline-reserved"] = "Declare Query(...) as its own statement and refer to it by name.",
        ["no-root"] = "Start with `root = Stack(...)` or another component.",
        ["query-cycle"] = "Queries cannot read each other's results in a loop.",
        ["parse-failed"] = "Write statements of the form `name = expression`.",
        ["too-large"] = "Make the UI smaller.",
        ["too-deep"] = "Nest components less deeply.",
        ["mutation-unavailable"] = "UIs cannot change data: use @ToAssistant to ask in the thread instead.",
        ["query-unavailable"] = "Use only the query tools listed in Interactive UI.",
        ["forbidden-input-type"] = "Never ask for passwords or files in a UI: point users to Settings.",
    };

    /// <summary>One line per error: "Block 2: `unknown-component` `Chartt` in statement `chart`. Use only …".</summary>
    public static string Format(IEnumerable<(int Index, OpenUiError Error)> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var builder = new StringBuilder();
        foreach (var (index, error) in errors.Where(e => e.Error.IsError))
        {
            builder.Append("Block ").Append(index + 1).Append(": `").Append(error.Code).Append('`');
            if (IsIdentifier(error.Component))
            {
                builder.Append(" `").Append(error.Component).Append('`');
            }
            if (IsPath(error.Path))
            {
                builder.Append(" at `").Append(error.Path).Append('`');
            }
            if (IsIdentifier(error.StatementId))
            {
                builder.Append(" in statement `").Append(error.StatementId).Append('`');
            }
            builder.Append('.');
            if (s_hints.TryGetValue(error.Code, out var hint))
            {
                builder.Append(' ').Append(hint);
            }
            builder.Append('\n');
        }
        return builder.ToString().TrimEnd('\n');
    }

    /// <summary>Names from the program are shown only when they are plain identifiers, so no text from it gets through.</summary>
    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 64 } && (char.IsAsciiLetter(value[0]) || value[0] is '_' or '$')
        && value.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool IsPath(string? value) =>
        value is { Length: > 1 and <= 128 } && value[0] == '/' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '/');
}
