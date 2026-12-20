using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Otomo.TestKit;

namespace Otomo.OpenUi.Tests;

/// <summary>
/// The vendored OpenUI 1.0 fixtures (tests/fixtures/openui/1.0) and a level-1 runner as their README describes it:
/// parse, evaluate the tree at stream end, summarize, compare.
/// </summary>
internal static partial class Fixtures
{
    public static string Folder { get; } = Path.Combine(RepoPaths.Root, "tests", "fixtures", "openui", "1.0");

    private static readonly JsonNode s_spec = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "library.json")))!;

    public static OpenUiLibrarySpec Library { get; } = OpenUiLibrarySpec.Parse(s_spec);

    /// <summary>Bindable props, "Component.prop": the ones whose signature prints <c>$binding&lt;</c>.</summary>
    private static readonly HashSet<string> s_bindable = BindableProps();

    /// <summary>The implementations of library.json's functions, which a runner supplies.</summary>
    private static readonly Dictionary<string, Func<Dictionary<string, object?>, object?>> s_functions = new()
    {
        ["Upper"] = args => JsValues.ToJsString(args.GetValueOrDefault("text")).ToUpperInvariant(),
    };

    [GeneratedRegex(@"(\w+)\??: \$binding<")]
    private static partial Regex BindingProp();

    private static HashSet<string> BindableProps()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, component) in s_spec["components"]!.AsObject())
        {
            foreach (Match match in BindingProp().Matches(component!["signature"]!.GetValue<string>()))
            {
                set.Add($"{name}.{match.Groups[1].Value}");
            }
        }
        return set;
    }

    /// <summary>The cases of an area, by folder name.</summary>
    public static IEnumerable<string> Cases(string area) =>
        Directory.EnumerateDirectories(Path.Combine(Folder, area)).Select(Path.GetFileName).Order(StringComparer.Ordinal)!;

    /// <summary>The program of a case: input.oui, or the joined chunks of a streaming case; null for validation cases.</summary>
    public static string? Program(string area, string name)
    {
        var dir = Path.Combine(Folder, area, name);
        var input = Path.Combine(dir, "input.oui");
        if (File.Exists(input))
        {
            return File.ReadAllText(input);
        }
        var chunks = Path.Combine(dir, "chunks.json");
        return File.Exists(chunks) ? string.Concat(JsonSerializer.Deserialize<string[]>(File.ReadAllText(chunks))!) : null;
    }

    public static JsonObject Expected(string area, string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, area, name, "expected.json")))!.AsObject();

    /// <summary>Every program in the fixtures (inputs, patches, joined chunks), for the fuzz and cross-check tests.</summary>
    public static IEnumerable<(string Id, string Program)> AllPrograms()
    {
        foreach (var area in Directory.EnumerateDirectories(Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal))
        {
            foreach (var name in Cases(area!))
            {
                if (Program(area!, name) is { } program)
                {
                    yield return ($"{area}/{name}", program);
                }
                var patch = Path.Combine(Folder, area!, name, "patch.oui");
                if (File.Exists(patch))
                {
                    yield return ($"{area}/{name}/patch", File.ReadAllText(patch));
                }
            }
        }
    }

    // ── Evaluation at stream end ──────────────────────────────────────────────────────────────────

    public sealed record Canonical(JsonNode? Root, List<(string Code, string? StatementId)> Errors, OpenUiElement? Tree);

    public static Canonical Evaluate(OpenUiParseResult result)
    {
        var mutations = result.Statements.Where(s => s.Kind == OpenUiStatementKind.Mutation).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        Evaluator? evaluator = null;
        object? ResolveRef(string name)
        {
            var query = result.Queries.FirstOrDefault(q => q.Id == name);
            if (query.Id is not null)
            {
                return query.Args.Count > 2 ? evaluator!.Evaluate(query.Args[2]) : null;
            }
            return mutations.Contains(name)
                ? new Dictionary<string, object?> { ["status"] = "idle", ["data"] = null, ["error"] = null }
                : null;
        }
        evaluator = new Evaluator(name => result.State.GetValueOrDefault(name), ResolveRef, s_functions, Library, s_bindable);

        var errors = result.Errors.Select(e => (e.Code, e.StatementId)).ToList();
        OpenUiElement? tree = null;
        if (result.RootElement is { } root)
        {
            tree = evaluator.EvaluateElement(root);
        }
        else if (result.RootExpression is { } expression)
        {
            if (evaluator.Evaluate(expression) is OpenUiElement element)
            {
                tree = evaluator.EvaluateElement(element);
            }
            else
            {
                errors.Add(("no-root", "root"));
            }
        }
        return new Canonical(Summarize(tree), errors, tree);
    }

    /// <summary>The README's summary of a value: components as {type, props} without null props, actions, bindings.</summary>
    public static JsonNode? Summarize(object? value) => value switch
    {
        null => null,
        string s => JsonValue.Create(s),
        double d => JsonValue.Create(d),
        bool b => JsonValue.Create(b),
        List<object?> list => new JsonArray([.. list.Select(Summarize)]),
        OpenUiElement e => new JsonObject
        {
            ["type"] = e.TypeName,
            ["props"] = new JsonObject(e.Props.Select(p => KeyValuePair.Create(p.Key, Summarize(p.Value))).Where(p => p.Value is not null)),
        },
        ActionPlan plan => new JsonObject { ["actions"] = new JsonArray([.. plan.Steps.Select(SummarizeStep)]) },
        Binding binding => new JsonObject { ["$binding"] = binding.Target },
        Dictionary<string, object?> dict => new JsonObject(dict.Select(p => KeyValuePair.Create(p.Key, Summarize(p.Value)))),
        _ => null,
    };

    private static JsonNode SummarizeStep(ActionStep step)
    {
        var f = step.Fields;
        (string Action, List<object?> Args) summary = step.Type switch
        {
            "continue_conversation" => ("ToAssistant", f["context"] is null ? [f["message"]] : [f["message"], f["context"]]),
            "open_url" => ("OpenUrl", [f["url"]]),
            "set" => ("Set", [f["target"], f["value"]]),
            "reset" => ("Reset", (List<object?>)f["targets"]!),
            "run" => ("Run", [f["statementId"]]),
            _ => ((string)f["name"]!, [.. Library.Calls[(string)f["name"]!].Params.Select(p => ((Dictionary<string, object?>)f["params"]!).GetValueOrDefault(p.Name))]),
        };
        return new JsonObject { ["action"] = summary.Action, ["args"] = new JsonArray([.. summary.Args.Select(Summarize)]) };
    }

    // ── Comparison ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Deep equality of JSON as JavaScript's isDeepStrictEqual sees parsed JSON: key order does not matter.</summary>
    public static bool Same(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.TryGetPropertyValue(p.Key, out var other) && Same(p.Value, other));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(p => Same(p.First, p.Second));
            case (JsonValue x, JsonValue y):
                if (x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number)
                {
                    return x.GetValue<double>() == y.GetValue<double>();
                }
                return x.GetValueKind() == y.GetValueKind() && x.ToJsonString() == y.ToJsonString();
            default:
                return false;
        }
    }

    /// <summary>Each expected error claims an actual one that agrees on the keys it lists (no statementId matches any).</summary>
    public static bool ErrorsMatch(JsonArray expected, List<(string Code, string? StatementId)> actual)
    {
        if (expected.Count != actual.Count)
        {
            return false;
        }
        var pool = actual.ToList();
        foreach (var e in expected.Select(e => e!.AsObject()).OrderByDescending(e => e.Count))
        {
            var code = e["code"]!.GetValue<string>();
            var hasStatement = e.ContainsKey("statementId");
            var statement = e["statementId"]?.GetValue<string>();
            var at = pool.FindIndex(a => a.Code == code && (!hasStatement || a.StatementId == statement));
            if (at < 0)
            {
                return false;
            }
            pool.RemoveAt(at);
        }
        return true;
    }

    public static bool SameSet(JsonNode? expected, IEnumerable<string> actual) =>
        expected!.AsArray().Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal).SetEquals(actual);

    // ── Roundtrip ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>A rendered tree written back as a one-statement program, with positional args in the library's order.</summary>
    public static string Serialize(OpenUiElement root) => "root = " + Write(root);

    private static string Write(object? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string s:
                return JsonSerializer.Serialize(s);
            case double d:
                return JsValues.NumberToString(d);
            case bool b:
                return b ? "true" : "false";
            case Binding binding:
                return binding.Target;
            case List<object?> list:
                return "[" + string.Join(", ", list.Select(Write)) + "]";
            case Dictionary<string, object?> dict:
                return "{" + string.Join(", ", dict.Select(p => JsonSerializer.Serialize(p.Key) + ": " + Write(p.Value))) + "}";
            case OpenUiElement element:
                {
                    var parameters = Library.Components[element.TypeName];
                    var args = parameters.Select(p => element.Props.GetValueOrDefault(p.Name)).ToList();
                    while (args.Count > 0 && args[^1] is null)
                    {
                        args.RemoveAt(args.Count - 1);
                    }
                    var builder = new StringBuilder(element.TypeName).Append('(');
                    builder.AppendJoin(", ", args.Select(Write));
                    return builder.Append(')').ToString();
                }
            default:
                throw new InvalidOperationException("Cannot write " + value.GetType().Name);
        }
    }

    public static string Format(JsonNode? node) => node?.ToJsonString() ?? "null";

    public static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
