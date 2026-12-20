namespace Otomo.OpenUi;

/// <summary>An action step of an evaluated action (OpenUI Lang §6).</summary>
internal sealed record ActionStep(string Type, IReadOnlyDictionary<string, object?> Fields);

/// <summary>An evaluated action: its steps in order.</summary>
internal sealed record ActionPlan(IReadOnlyList<ActionStep> Steps);

/// <summary>A prop bound to <c>$name</c> (a reactive prop given a state reference).</summary>
internal sealed record Binding(string Target);

/// <summary>
/// Evaluates expressions as the client does (lang-core 1.3 runtime/evaluator.ts, OpenUI Lang §3). The server
/// never renders: it evaluates state defaults (built-in functions only) and, in tests, the tree at stream end.
/// </summary>
internal sealed class Evaluator(
    Func<string, object?> getState,
    Func<string, object?> resolveRef,
    IReadOnlyDictionary<string, Func<Dictionary<string, object?>, object?>>? functions = null,
    OpenUiLibrarySpec? library = null,
    IReadOnlySet<string>? bindable = null)
{
    private const int MaxDepth = 512;
    private int _depth;

    public object? Evaluate(AstNode node)
    {
        if (++_depth > MaxDepth)
        {
            _depth--;
            return null;
        }
        try
        {
            return EvaluateCore(node);
        }
        finally
        {
            _depth--;
        }
    }

    private object? EvaluateCore(AstNode node)
    {
        switch (node)
        {
            case StrNode s:
                return s.Value;
            case NumNode n:
                return n.Value;
            case BoolNode b:
                return b.Value;
            case NullNode or PlaceholderNode:
                return null;
            case StateRefNode s:
                return getState(s.Name);
            case RefNode r:
                return resolveRef(r.Name);
            case RuntimeRefNode r:
                return resolveRef(r.Name);
            case ArrNode a:
                return a.Elements.Select(Evaluate).ToList();
            case ObjNode o:
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (k, v) in o.Entries)
                    {
                        dict[k] = Evaluate(v);
                    }
                    return dict;
                }
            case CompNode c:
                return EvaluateCall(c);
            case BinaryNode b:
                return EvaluateBinary(b);
            case UnaryNode u:
                return u.Op == "!" ? !JsValues.Truthy(Evaluate(u.Operand)) : -JsValues.ToNumber(Evaluate(u.Operand));
            case TernaryNode t:
                return JsValues.Truthy(Evaluate(t.Condition)) ? Evaluate(t.Then) : Evaluate(t.Else);
            case MemberNode m:
                {
                    var target = Evaluate(m.Target);
                    return target switch
                    {
                        null => null,
                        List<object?> list when m.Field == "length" => (double)list.Count,
                        List<object?> list => list.Select(item => Field(item, m.Field)).ToList(),
                        string s when m.Field == "length" => (double)s.Length,
                        _ => Field(target, m.Field),
                    };
                }
            case IndexNode i:
                {
                    var target = Evaluate(i.Target);
                    var index = Evaluate(i.Index);
                    if (target is null || index is null)
                    {
                        return null;
                    }
                    if (target is List<object?> list)
                    {
                        var n = JsValues.ToNumber(index);
                        return n >= 0 && n < list.Count && n == Math.Floor(n) ? list[(int)n] : null;
                    }
                    return Field(target, JsValues.ToJsString(index));
                }
            case AssignNode a:
                return new Binding(a.Target);
            default:
                return null;
        }
    }

    /// <summary>A property as JavaScript reads it: object keys, element props, and array indexes written as "0", "1", …</summary>
    private static object? Field(object? target, string field) => target switch
    {
        Dictionary<string, object?> dict => dict.GetValueOrDefault(field),
        OpenUiElement element => element.Props.GetValueOrDefault(field),
        List<object?> list when field == "length" => (double)list.Count,
        List<object?> list when int.TryParse(field, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i)
            && JsValues.NumberToString(i) == field && i < list.Count => list[i],
        string s when field == "length" => (double)s.Length,
        _ => null,
    };

    private object? EvaluateBinary(BinaryNode b)
    {
        if (b.Op == "&&")
        {
            var l = Evaluate(b.Left);
            return JsValues.Truthy(l) ? Evaluate(b.Right) : l;
        }
        if (b.Op == "||")
        {
            var l = Evaluate(b.Left);
            return JsValues.Truthy(l) ? l : Evaluate(b.Right);
        }
        var left = Evaluate(b.Left);
        var right = Evaluate(b.Right);
        double L() => JsValues.ToNumber(left);
        double R() => JsValues.ToNumber(right);
        return b.Op switch
        {
            "+" when left is string || right is string => JsValues.ToJsString(left) + JsValues.ToJsString(right),
            "+" => L() + R(),
            "-" => L() - R(),
            "*" => L() * R(),
            "/" => R() == 0 ? 0d : L() / R(),
            "%" => R() == 0 ? 0d : JsRemainder(L(), R()),
            "==" => JsValues.LooselyEqual(left, right),
            "!=" => !JsValues.LooselyEqual(left, right),
            ">" => L() > R(),
            "<" => L() < R(),
            ">=" => L() >= R(),
            "<=" => L() <= R(),
            _ => null,
        };
    }

    // C# % on doubles is JavaScript's remainder (truncating, sign of the dividend).
    private static double JsRemainder(double a, double b) => a % b;

    private Dictionary<string, object?> Args(CompNode c, IReadOnlyList<ParamDef> parameters)
    {
        var named = c.MappedProps ?? parameters.Zip(c.Args).ToDictionary(p => p.First.Name, p => p.Second, StringComparer.Ordinal);
        return named.ToDictionary(e => e.Key, e => Evaluate(e.Value), StringComparer.Ordinal);
    }

    private object? EvaluateCall(CompNode c)
    {
        if (Builtins.Calls.TryGetValue(c.Name, out var builtin))
        {
            if (builtin.Kind == CallKind.Function)
            {
                return builtin.Lazy ? Each(c) : Function(c.Name, Args(c, builtin.Params));
            }
            return Action(c, builtin);
        }
        if (functions?.TryGetValue(c.Name, out var fn) == true && library?.Calls.TryGetValue(c.Name, out var def) == true)
        {
            var args = Args(c, def.Params);
            foreach (var key in args.Where(a => a.Value is null).Select(a => a.Key).ToList())
            {
                if (!def.Params.Any(p => p.Name == key && p.Required))
                {
                    args.Remove(key);
                }
            }
            return def.Params.Any(p => p.Required && args.GetValueOrDefault(p.Name) is null && !p.HasDefault) ? null : fn(args);
        }
        if (library?.Calls.TryGetValue(c.Name, out var action) == true && action.Kind == CallKind.Action)
        {
            var args = Args(c, action.Params);
            return action.Params.Any(p => p.Required && args.GetValueOrDefault(p.Name) is null)
                ? new ActionPlan([])
                : new ActionPlan([new ActionStep("custom_action", new Dictionary<string, object?> { ["name"] = c.Name, ["params"] = args })]);
        }
        if (c.MappedProps is { } mapped)
        {
            var props = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in mapped)
            {
                props[key] = EvaluateProp(c.Name, key, value);
            }
            return new OpenUiElement { TypeName = c.Name, Props = props };
        }
        return null;
    }

    /// <summary>A prop of a component: a state reference on a bindable prop is a binding, not its value.</summary>
    public object? EvaluateProp(string component, string key, object? value)
    {
        var reactive = bindable?.Contains($"{component}.{key}") == true;
        switch (value)
        {
            case StateRefNode s when reactive:
                return new Binding(s.Name);
            case AstNode node:
                {
                    return Evaluate(node) switch
                    {
                        Binding b when !reactive => getState(b.Target),
                        OpenUiElement e => EvaluateElement(e),
                        List<object?> l => l.Select(x => x is OpenUiElement el ? EvaluateElement(el) : x).ToList(),
                        var result => result,
                    };
                }
            case OpenUiElement element:
                return EvaluateElement(element);
            case List<object?> list:
                return list.Select(item => EvaluateProp(component, key, item)).ToList();
            case Dictionary<string, object?> dict:
                return dict.ToDictionary(e => e.Key, e => EvaluateProp(component, key, e.Value), StringComparer.Ordinal);
            default:
                return value;
        }
    }

    /// <summary>An element with its props evaluated. A tree that contains itself (<c>$v = root</c>) stops at the depth guard.</summary>
    public OpenUiElement EvaluateElement(OpenUiElement element)
    {
        if (++_depth > MaxDepth)
        {
            _depth--;
            return new OpenUiElement { TypeName = element.TypeName, Props = [], StatementId = element.StatementId, Partial = element.Partial };
        }
        try
        {
            return EvaluateElementCore(element);
        }
        finally
        {
            _depth--;
        }
    }

    private OpenUiElement EvaluateElementCore(OpenUiElement element)
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in element.Props)
        {
            props[key] = EvaluateProp(element.TypeName, key, value);
        }
        return new OpenUiElement { TypeName = element.TypeName, Props = props, StatementId = element.StatementId, Partial = element.Partial };
    }

    private List<object?> Each(CompNode c)
    {
        if (c.Args.Count < 3 || Evaluate(c.Args[0]) is not List<object?> items)
        {
            return [];
        }
        var variable = c.Args[1] switch { RefNode r => r.Name, StrNode s => s.Value, _ => null };
        if (string.IsNullOrEmpty(variable))
        {
            return [];
        }
        var result = new List<object?>(items.Count);
        foreach (var item in items)
        {
            var inner = new Evaluator(getState, name => name == variable ? item : resolveRef(name), functions, library, bindable);
            var value = inner.Evaluate(c.Args[2]);
            result.Add(value is OpenUiElement e ? inner.EvaluateElement(e) : value);
        }
        return result;
    }

    private ActionPlan Action(CompNode c, CallDef def)
    {
        switch (c.Name)
        {
            case "Action":
                {
                    var list = c.Args.Count > 0 ? Evaluate(c.Args[0]) : null;
                    return new ActionPlan(list is List<object?> items ? [.. items.OfType<ActionPlan>().SelectMany(p => p.Steps)] : []);
                }
            case "Run":
                return new ActionPlan(c.Args.Count > 0 && c.Args[0] is RuntimeRefNode r
                    ? [new ActionStep("run", new Dictionary<string, object?> { ["statementId"] = r.Name })]
                    : []);
            case "Set":
                return new ActionPlan(c.Args.Count >= 2 && c.Args[0] is StateRefNode s
                    ? [new ActionStep("set", new Dictionary<string, object?> { ["target"] = s.Name, ["value"] = Evaluate(c.Args[1]) })]
                    : []);
            case "Reset":
                {
                    var targets = c.Args.OfType<StateRefNode>().Select(s => (object?)s.Name).ToList();
                    return new ActionPlan(targets.Count > 0 ? [new ActionStep("reset", new Dictionary<string, object?> { ["targets"] = targets })] : []);
                }
            case "ToAssistant":
                {
                    var args = Args(c, def.Params);
                    return new ActionPlan([new ActionStep("continue_conversation", new Dictionary<string, object?>
                {
                    ["message"] = JsValues.ToJsString(args.GetValueOrDefault("message")),
                    ["context"] = args.GetValueOrDefault("context"),
                })]);
                }
            case "OpenUrl":
                return new ActionPlan([new ActionStep("open_url", new Dictionary<string, object?> { ["url"] = JsValues.ToJsString(Args(c, def.Params).GetValueOrDefault("url")) })]);
            default:
                return new ActionPlan([]);
        }
    }

    private static object? Function(string name, Dictionary<string, object?> args)
    {
        var array = args.GetValueOrDefault("array") as List<object?>;
        var numbers = args.GetValueOrDefault("numbers") as List<object?>;
        var number = args.GetValueOrDefault("number");
        switch (name)
        {
            case "Count":
                return (double)(array?.Count ?? 0);
            case "First":
                return array is { Count: > 0 } ? array[0] : null;
            case "Last":
                return array is { Count: > 0 } ? array[^1] : null;
            case "Sum":
                return numbers?.Sum(JsValues.ToNumber) ?? 0d;
            case "Avg":
                return numbers is { Count: > 0 } ? numbers.Sum(JsValues.ToNumber) / numbers.Count : 0d;
            case "Min":
                return numbers is { Count: > 0 } ? numbers.Skip(1).Aggregate(JsValues.ToNumber(numbers[0]), (acc, b) => JsMin(acc, JsValues.ToNumber(b))) : 0d;
            case "Max":
                return numbers is { Count: > 0 } ? numbers.Skip(1).Aggregate(JsValues.ToNumber(numbers[0]), (acc, b) => JsMax(acc, JsValues.ToNumber(b))) : 0d;
            case "Sort":
                return Sort(args.GetValueOrDefault("array"), JsValues.ToJsString(args.GetValueOrDefault("field")), JsValues.ToJsString(args.GetValueOrDefault("direction") ?? "asc") == "desc");
            case "Filter":
                return Filter(array, JsValues.ToJsString(args.GetValueOrDefault("field")), JsValues.ToJsString(args.GetValueOrDefault("operator") ?? "=="), args.GetValueOrDefault("value"));
            case "Round":
                {
                    var decimals = args.GetValueOrDefault("decimals") is { } d ? JsValues.ToNumber(d) : 0;
                    var factor = Math.Pow(10, decimals);
                    return Elementwise(number, n => JsRound(n * factor) / factor);
                }
            case "Abs":
                return Elementwise(number, Math.Abs);
            case "Floor":
                return Elementwise(number, Math.Floor);
            case "Ceil":
                return Elementwise(number, Math.Ceiling);
            default:
                return null;
        }
    }

    private static double JsMin(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Min(a, b);

    private static double JsMax(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? double.NaN : Math.Max(a, b);

    /// <summary>JavaScript's Math.round: halves round up.</summary>
    private static double JsRound(double n) => Math.Floor(n + 0.5);

    private static object Elementwise(object? value, Func<double, double> fn) =>
        value is List<object?> list ? list.Select(item => (object?)Elementwise(item, fn)).ToList() : fn(JsValues.ToNumber(value));

    private static object? ResolveField(object? item, string path)
    {
        foreach (var part in path.Split('.'))
        {
            item = item is Dictionary<string, object?> dict ? dict.GetValueOrDefault(part) : null;
        }
        return item;
    }

    private static bool IsNumeric(object? value) =>
        value is double || (value is string s && s.Length > 0 && !double.IsNaN(JsValues.StringToNumber(s)));

    private static object? Sort(object? value, string field, bool descending)
    {
        if (value is not List<object?> list)
        {
            return value;
        }
        var sorted = list.ToList();
        // A stable sort, as Array.prototype.sort is.
        var ordered = sorted.Select((item, index) => (item, index)).ToList();
        ordered.Sort((x, y) =>
        {
            var a = field.Length > 0 ? ResolveField(x.item, field) : x.item;
            var b = field.Length > 0 ? ResolveField(y.item, field) : y.item;
            int cmp;
            if (IsNumeric(a) && IsNumeric(b))
            {
                cmp = JsValues.ToNumber(a).CompareTo(JsValues.ToNumber(b));
            }
            else
            {
                cmp = string.Compare(JsValues.ToJsString(a), JsValues.ToJsString(b), StringComparison.InvariantCulture);
            }
            cmp = descending ? -cmp : cmp;
            return cmp != 0 ? cmp : x.index.CompareTo(y.index);
        });
        return ordered.Select(o => o.item).ToList();
    }

    private static List<object?> Filter(List<object?>? array, string field, string op, object? value)
    {
        if (array is null)
        {
            return [];
        }
        return
        [
            .. array.Where(item =>
            {
                var v = field.Length > 0 ? ResolveField(item, field) : item;
                return op switch
                {
                    "==" => JsValues.LooselyEqual(v, value),
                    "!=" => !JsValues.LooselyEqual(v, value),
                    ">" => JsValues.ToNumber(v) > JsValues.ToNumber(value),
                    "<" => JsValues.ToNumber(v) < JsValues.ToNumber(value),
                    ">=" => JsValues.ToNumber(v) >= JsValues.ToNumber(value),
                    "<=" => JsValues.ToNumber(v) <= JsValues.ToNumber(value),
                    "contains" => JsValues.ToJsString(v).Contains(JsValues.ToJsString(value), StringComparison.Ordinal),
                    _ => false,
                };
            }),
        ];
    }
}
