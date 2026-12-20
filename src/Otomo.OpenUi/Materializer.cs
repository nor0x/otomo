using System.Globalization;
using System.Text.Json;

namespace Otomo.OpenUi;

/// <summary>Markers of the validator: a value that failed its schema, and one to leave out.</summary>
internal static class Marker
{
    public static readonly object Invalid = new();
    public static readonly object Omit = new();
}

/// <summary>
/// Schema-aware lowering of a program (lang-core 1.3 parser/materialize.ts and validation.ts): resolves references,
/// maps arguments to props, checks them against the library and applies OpenUI's recovery rules (§8), reporting
/// every removal. Expressions for the runtime stay <see cref="AstNode"/>s.
/// </summary>
internal sealed class Materializer(
    Dictionary<string, AstNode> symbols,
    OpenUiLibrarySpec library,
    bool partial,
    HashSet<string> unreached)
{
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _memo = new(StringComparer.Ordinal);
    /// <summary>Guards the recursion of a self-similar tree far above the depth limit.</summary>
    private int _depth;
    private const int MaxDepth = 512;

    public List<OpenUiError> Errors { get; } = [];

    public List<string> Unresolved { get; } = [];

    public string? CurrentStatement { get; set; }

    public T WithStatement<T>(string id, Func<T> action)
    {
        var previous = CurrentStatement;
        CurrentStatement = id;
        try
        {
            return action();
        }
        finally
        {
            CurrentStatement = previous;
        }
    }

    // ── Errors ───────────────────────────────────────────────────────────────────────────────────

    public void Report(string component, string path, string code, string message, string? severity = null) =>
        Errors.Add(new OpenUiError(code, severity ?? OpenUiSeverity.Error, CurrentStatement, component, path, message));

    public static string Signature(string component, IReadOnlyList<ParamDef> parameters) =>
        $"{component}({string.Join(", ", parameters.Select(p =>
        {
            var type = TypeOf(p.Schema);
            var name = p.Required ? p.Name + "*" : p.Name;
            return type is null ? name : $"{name}: {type}";
        }))})";

    private static string? TypeOf(JsonSchemaNode? schema)
    {
        if (schema is null)
        {
            return null;
        }
        if (schema.RefName is { } refName)
        {
            return refName;
        }
        var enumValues = EnumOf(schema);
        if (enumValues is not null)
        {
            return string.Join("|", enumValues.Select(Json));
        }
        return schema.Type is "integer" ? "number" : schema.Type;
    }

    private static IReadOnlyList<object?>? EnumOf(JsonSchemaNode schema) =>
        schema.Enum ?? (schema.HasConst ? [schema.Const] : null);

    private static string Json(object? value) => value switch
    {
        string s => JsonSerializer.Serialize(s),
        double d => JsValues.NumberToString(d),
        bool b => b ? "true" : "false",
        null => "null",
        _ => "…",
    };

    private static string JsType(object? value) => value switch
    {
        List<object?> => "array",
        string => "string",
        double => "number",
        bool => "boolean",
        null => "object",
        _ => "object",
    };

    // ── References ───────────────────────────────────────────────────────────────────────────────

    private object? ResolveRef(string name, bool expression)
    {
        if (_visited.Contains(name) || !symbols.TryGetValue(name, out var target))
        {
            Unresolved.Add(name);
            return expression ? new PlaceholderNode(name) : null;
        }
        unreached.Remove(name);
        if (target is CompNode { Name: "Query" or "Mutation" } reserved)
        {
            return new RuntimeRefNode(name, reserved.Name == "Mutation");
        }
        var key = (expression ? "expr:" : "value:") + name;
        if (_memo.TryGetValue(key, out var cached))
        {
            return cached;
        }
        _visited.Add(name);
        try
        {
            return WithStatement(name, () =>
            {
                var before = Unresolved.Count;
                var value = expression ? (object?)MaterializeExpression(target) : MaterializeValue(target);
                if (!expression && value is OpenUiElement element)
                {
                    value = element.WithStatementId(name);
                }
                if (Unresolved.Count == before)
                {
                    _memo[key] = value;
                }
                return value;
            });
        }
        finally
        {
            _visited.Remove(name);
        }
    }

    // ── Calls ────────────────────────────────────────────────────────────────────────────────────

    private static Dictionary<string, AstNode> NameArgs(List<AstNode> args, IReadOnlyList<ParamDef> parameters)
    {
        var named = new Dictionary<string, AstNode>(StringComparer.Ordinal);
        for (var i = 0; i < parameters.Count && i < args.Count; i++)
        {
            named[parameters[i].Name] = args[i];
        }
        return named;
    }

    /// <summary>A library function's or action's literal arguments checked at parse time (§3.6); null when invalid.</summary>
    private Dictionary<string, AstNode>? MapCallArgs(string name, List<AstNode> args, CallDef def)
    {
        if (args.Count > def.Params.Count)
        {
            Report(name, "", "excess-args", $"{name} takes {def.Params.Count} arg(s), got {args.Count} ({args.Count - def.Params.Count} excess dropped)");
        }
        var mapped = NameArgs(args, def.Params);
        var invalid = false;
        var errorsBefore = Errors.Count;
        foreach (var p in def.Params)
        {
            var present = mapped.TryGetValue(p.Name, out var arg);
            object? literal = null;
            if (present && !Ast.TryLiteral(arg!, out literal))
            {
                continue;
            }
            if (literal is null)
            {
                if (!p.Required || p.HasDefault)
                {
                    continue;
                }
                var code = present ? "null-required" : "missing-required";
                Report(name, "/" + p.Name, code, RequiredMessage(code, "/" + p.Name, Signature(name, def.Params)));
                invalid = true;
                continue;
            }
            var next = ValidateSchemaValue(literal, p.Schema, name, "/" + p.Name);
            if (next == Marker.Invalid)
            {
                next = ResolveInvalid(p.Required, p);
            }
            if (next == Marker.Invalid)
            {
                invalid = true;
            }
            else if (next == Marker.Omit)
            {
                mapped.Remove(p.Name);
            }
            else if (!JsValues.Same(next, literal))
            {
                mapped[p.Name] = Ast.FromLiteral(next);
            }
        }
        if (def.Kind == CallKind.Action && Errors.Count > errorsBefore)
        {
            invalid = true;
        }
        return invalid ? null : mapped;
    }

    private static string RequiredMessage(string code, string path, string? signature) => code == "null-required"
        ? $"required field \"{path}\" cannot be null{(signature is null ? "" : " — signature: " + signature)}"
        : $"missing required field \"{path}\"{(signature is null ? "" : " — signature: " + signature)}";

    private AstNode MaterializeCall(CompNode node, Func<AstNode, AstNode> materializeArg)
    {
        var args = node.Args.Select(materializeArg).ToList();
        if (!library.Calls.TryGetValue(node.Name, out var def) || def.Lazy)
        {
            return node with { Args = args };
        }
        var mapped = def.Builtin ? NameArgs(args, def.Params) : MapCallArgs(node.Name, args, def);
        if (mapped is not null)
        {
            return node with { Args = args, MappedProps = mapped };
        }
        return def.Kind == CallKind.Action ? new CompNode("Action", [new ArrNode([])]) : NullNode.Instance;
    }

    private CompNode? MaterializeLazyBuiltin(CompNode node, IReadOnlySet<string> scoped)
    {
        if (!library.Calls.TryGetValue(node.Name, out var def) || def.Kind != CallKind.Function || !def.Lazy || node.Args.Count < 3)
        {
            return null;
        }
        var varName = node.Args[1] switch
        {
            RefNode r => r.Name,
            StrNode s => s.Value,
            _ => null,
        };
        if (string.IsNullOrEmpty(varName))
        {
            return null;
        }
        var inner = new HashSet<string>(scoped, StringComparer.Ordinal) { varName };
        return node with { Args = [.. node.Args.Select((a, i) => i == 1 ? a : MaterializeExpression(a, inner))] };
    }

    // ── Expressions ──────────────────────────────────────────────────────────────────────────────

    public AstNode MaterializeExpression(AstNode node) => MaterializeExpression(node, new HashSet<string>(StringComparer.Ordinal));

    private AstNode MaterializeExpression(AstNode node, IReadOnlySet<string> scoped)
    {
        if (++_depth > MaxDepth)
        {
            _depth--;
            return NullNode.Instance;
        }
        try
        {
            return MaterializeExpressionCore(node, scoped);
        }
        finally
        {
            _depth--;
        }
    }

    private AstNode MaterializeExpressionCore(AstNode node, IReadOnlySet<string> scoped)
    {
        switch (node)
        {
            case RefNode r:
                return scoped.Contains(r.Name) ? r : (AstNode)ResolveRef(r.Name, true)!;
            case CompNode c:
                {
                    if (c.Fn && !library.IsRuntimeCall(c.Name))
                    {
                        Report(c.Name, "", "unknown-function", $"Unknown function \"@{c.Name}\": not a built-in or action step. The call evaluates to null");
                        return NullNode.Instance;
                    }
                    if (MaterializeLazyBuiltin(c, scoped) is { } lazy)
                    {
                        return lazy;
                    }
                    if (library.IsRuntimeCall(c.Name))
                    {
                        return MaterializeCall(c, a => MaterializeExpression(a, scoped));
                    }
                    var args = c.Args.Select(a => MaterializeExpression(a, scoped)).ToList();
                    if (library.Components.TryGetValue(c.Name, out var parameters))
                    {
                        return c with { Args = args, MappedProps = NameArgs(args, parameters) };
                    }
                    ReportUnknownComponent(c.Name);
                    return c with { Args = args };
                }
            case ArrNode a:
                return new ArrNode([.. a.Elements.Select(e => MaterializeExpression(e, scoped))]);
            case ObjNode o:
                return new ObjNode([.. o.Entries.Select(e => new KeyValuePair<string, AstNode>(e.Key, MaterializeExpression(e.Value, scoped)))]);
            case BinaryNode b:
                return b with { Left = MaterializeExpression(b.Left, scoped), Right = MaterializeExpression(b.Right, scoped) };
            case UnaryNode u:
                return u with { Operand = MaterializeExpression(u.Operand, scoped) };
            case TernaryNode t:
                return new TernaryNode(MaterializeExpression(t.Condition, scoped), MaterializeExpression(t.Then, scoped), MaterializeExpression(t.Else, scoped));
            case MemberNode m:
                return m with { Target = MaterializeExpression(m.Target, scoped) };
            case IndexNode i:
                return new IndexNode(MaterializeExpression(i.Target, scoped), MaterializeExpression(i.Index, scoped));
            case AssignNode a:
                return a with { Value = MaterializeExpression(a.Value, scoped) };
            default:
                return node;
        }
    }

    private void ReportUnknownComponent(string name) =>
        Report(name, "", "unknown-component", $"Unknown component \"{name}\" — not found in catalog or builtins. Available components: {string.Join(", ", library.ComponentNames)}");

    // ── Values ───────────────────────────────────────────────────────────────────────────────────

    public object? MaterializeValue(AstNode node)
    {
        if (++_depth > MaxDepth)
        {
            _depth--;
            return null;
        }
        try
        {
            return MaterializeValueCore(node);
        }
        finally
        {
            _depth--;
        }
    }

    private object? MaterializeValueCore(AstNode node)
    {
        switch (node)
        {
            case RefNode r:
                return ResolveRef(r.Name, false);
            case StrNode s:
                return s.Value;
            case NumNode n:
                return n.Value;
            case BoolNode b:
                return b.Value;
            case NullNode or PlaceholderNode:
                return null;
            case ArrNode a:
                {
                    var items = new List<object?>();
                    foreach (var e in a.Elements)
                    {
                        if (e is PlaceholderNode)
                        {
                            continue;
                        }
                        var value = MaterializeValue(e);
                        if (value is null && e is CompNode or RefNode)
                        {
                            continue;
                        }
                        items.Add(value);
                    }
                    return items;
                }
            case ObjNode o:
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (k, v) in o.Entries)
                    {
                        dict[k] = MaterializeValue(v);
                    }
                    return dict;
                }
            case CompNode c:
                return MaterializeComponent(c);
            default:
                return Ast.IsRuntimeExpression(node) ? MaterializeExpression(node) : node;
        }
    }

    private object? MaterializeComponent(CompNode node)
    {
        var name = node.Name;
        if (node.Fn && !library.IsRuntimeCall(name))
        {
            Report(name, "", "unknown-function", $"Unknown function \"@{name}\": not a built-in or action step. The call evaluates to null");
            return null;
        }
        if (Builtins.IsReservedCall(name))
        {
            Report(name, "", "inline-reserved", $"{name}() must be declared as a top-level statement, not used inline as a value");
            return null;
        }
        if (library.IsRuntimeCall(name))
        {
            return MaterializeLazyBuiltin(node, new HashSet<string>(StringComparer.Ordinal))
                ?? MaterializeCall(node, MaterializeExpression);
        }
        if (!library.Components.TryGetValue(name, out var parameters))
        {
            ReportUnknownComponent(name);
            return null;
        }

        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        var drop = false;
        for (var i = 0; i < parameters.Count && i < node.Args.Count; i++)
        {
            var param = parameters[i];
            var value = MaterializeValue(node.Args[i]);
            props[param.Name] = value;
            if (param.Schema is null)
            {
                continue;
            }
            var next = ValidateSchemaValue(value, param.Schema, name, "/" + param.Name);
            if (next == Marker.Invalid)
            {
                next = ResolveInvalid(param.Required, param);
                if (next == Marker.Invalid)
                {
                    drop = true;
                }
                else if (next == Marker.Omit)
                {
                    props.Remove(param.Name);
                }
            }
            if (next != Marker.Invalid && next != Marker.Omit)
            {
                props[param.Name] = next;
            }
        }
        if (node.Args.Count > parameters.Count)
        {
            Report(name, "", "excess-args", $"{name} takes {parameters.Count} arg(s), got {node.Args.Count} ({node.Args.Count - parameters.Count} excess dropped)");
        }
        var missing = parameters.Where(p => p.Required && (!props.TryGetValue(p.Name, out var v) || v is null)).ToList();
        if (missing.Count > 0)
        {
            var still = new List<ParamDef>();
            foreach (var p in missing)
            {
                if (p.HasDefault)
                {
                    props[p.Name] = p.DefaultValue;
                }
                else
                {
                    still.Add(p);
                }
            }
            if (still.Count > 0)
            {
                foreach (var p in still)
                {
                    var code = props.ContainsKey(p.Name) ? "null-required" : "missing-required";
                    Report(name, "/" + p.Name, code, RequiredMessage(code, "/" + p.Name, Signature(name, parameters)));
                }
                return null;
            }
        }
        return drop ? null : new OpenUiElement { TypeName = name, Props = props, Partial = partial };
    }

    // ── Schema checks (validation.ts) ────────────────────────────────────────────────────────────

    private static object ResolveInvalid(bool required, ParamDef? param) =>
        param is { HasDefault: true } ? param.DefaultValue ?? Marker.Omit : required ? Marker.Invalid : Marker.Omit;

    private static object ResolveInvalid(bool required, JsonSchemaNode? schema) =>
        schema is { HasDefault: true } ? schema.Default ?? Marker.Omit : required ? Marker.Invalid : Marker.Omit;

    public object? ValidateSchemaValue(object? value, JsonSchemaNode? schema, string component, string path)
    {
        if (schema is null || value is null || value is AstNode)
        {
            return value;
        }
        if (value is OpenUiElement element)
        {
            return ValidateElementPosition(element, schema, component, path) ? Marker.Invalid : value;
        }
        if (schema.IsComposite)
        {
            if (!IsOnlyComponentSlot(schema))
            {
                return value;
            }
            var actual = value switch { List<object?> => "array", Dictionary<string, object?> => "plain object", _ => JsType(value) };
            Report(component, path, "type-mismatch", $"field \"{path}\" expects {string.Join(" | ", SlotRefNames(schema))} but got {actual}");
            return Marker.Invalid;
        }
        return schema.Type switch
        {
            "object" => ValidateObject(value, schema, component, path),
            "array" => ValidateArray(value, schema, component, path),
            _ => ValidateLeaf(value, schema, component, path) ? Marker.Invalid : value,
        };
    }

    private bool ValidateElementPosition(OpenUiElement element, JsonSchemaNode schema, string component, string path)
    {
        if (schema.IsComposite)
        {
            return false;
        }
        if (schema.Type is not null || schema.Enum is not null || schema.HasConst)
        {
            Report(component, path, "type-mismatch", $"field \"{path}\" expects {schema.Type ?? "a literal value"} but got component \"{element.TypeName}\"");
            return true;
        }
        return false;
    }

    private static IEnumerable<string?> SlotRefNames(JsonSchemaNode schema) =>
        (schema.AnyOf ?? [schema]).Select(s => s?.RefName);

    private bool IsOnlyComponentSlot(JsonSchemaNode schema)
    {
        var names = SlotRefNames(schema).ToList();
        return names.Count > 0 && names.All(n => n is not null && library.HasComponent(n));
    }

    private object ValidateObject(object value, JsonSchemaNode schema, string component, string path)
    {
        if (value is not Dictionary<string, object?> obj)
        {
            Report(component, path, "type-mismatch", $"field \"{path}\" expects object but got {JsType(value)}");
            return Marker.Invalid;
        }
        Dictionary<string, object?>? output = null;
        var invalid = false;
        if (!partial)
        {
            foreach (var key in schema.Required)
            {
                var present = obj.TryGetValue(key, out var v);
                if (!present || v is null)
                {
                    var sub = schema.Property(key);
                    if (sub is { HasDefault: true })
                    {
                        (output ??= new Dictionary<string, object?>(obj, StringComparer.Ordinal))[key] = sub.Default;
                        continue;
                    }
                    var code = present ? "null-required" : "missing-required";
                    Report(component, $"{path}/{key}", code, RequiredMessage(code, $"{path}/{key}", null));
                    invalid = true;
                }
            }
        }
        foreach (var (key, sub) in schema.Properties ?? [])
        {
            if (!obj.TryGetValue(key, out var current))
            {
                continue;
            }
            var next = ValidateSchemaValue(current, sub, component, $"{path}/{key}");
            if (next == Marker.Invalid)
            {
                next = ResolveInvalid(schema.Required.Contains(key), sub);
                if (next == Marker.Invalid)
                {
                    invalid = true;
                    continue;
                }
            }
            if (JsValues.Same(next, current))
            {
                continue;
            }
            output ??= new Dictionary<string, object?>(obj, StringComparer.Ordinal);
            if (next == Marker.Omit)
            {
                output.Remove(key);
            }
            else
            {
                output[key] = next;
            }
        }
        return invalid ? Marker.Invalid : output ?? obj;
    }

    private object ValidateArray(object value, JsonSchemaNode schema, string component, string path)
    {
        if (value is not List<object?> list)
        {
            Report(component, path, "type-mismatch", $"field \"{path}\" expects array but got {JsType(value)}");
            return Marker.Invalid;
        }
        if (schema.Items is null)
        {
            return list;
        }
        List<object?>? output = null;
        for (var i = 0; i < list.Count; i++)
        {
            var next = ValidateSchemaValue(list[i], schema.Items, component, $"{path}/{i.ToString(CultureInfo.InvariantCulture)}");
            if (!JsValues.Same(next, list[i]) && output is null)
            {
                output = list.Take(i).ToList();
            }
            if (output is not null && next != Marker.Invalid)
            {
                output.Add(next == Marker.Omit ? null : next);
            }
        }
        return output ?? list;
    }

    private bool ValidateLeaf(object value, JsonSchemaNode schema, string component, string path)
    {
        var enumValues = EnumOf(schema);
        var expected = schema.Type switch
        {
            "string" => "string",
            "number" or "integer" => "number",
            "boolean" => "boolean",
            _ => null,
        };
        if (enumValues is null && expected is null)
        {
            return false;
        }
        if (enumValues is not null)
        {
            if (partial || value is not (string or double or bool))
            {
                return false;
            }
            if (enumValues.Any(e => JsValues.Same(e, value)))
            {
                return false;
            }
            Report(component, path, "type-mismatch", $"field \"{path}\" expects one of [{string.Join(", ", enumValues.Select(Json))}] but got {Json(value)}");
            return true;
        }
        var actual = value switch { string => "string", double => "number", bool => "boolean", _ => "object" };
        if (expected != actual)
        {
            Report(component, path, "type-mismatch", $"field \"{path}\" expects {expected} but got {JsType(value)}");
            return true;
        }
        return false;
    }
}
