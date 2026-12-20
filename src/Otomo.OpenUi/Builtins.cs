namespace Otomo.OpenUi;

internal enum CallKind
{
    Function,
    Action,
}

internal sealed record ParamDef(string Name, bool Required, object? DefaultValue, bool HasDefault, JsonSchemaNode? Schema);

internal sealed record CallDef(CallKind Kind, IReadOnlyList<ParamDef> Params, bool Builtin = false, bool Lazy = false);

/// <summary>The built-in functions, steps and reserved calls of OpenUI Lang 1.x (§1.3, lang-core builtins.ts).</summary>
internal static class Builtins
{
    private static ParamDef P(string name) => new(name, false, null, false, null);

    public static readonly IReadOnlyDictionary<string, CallDef> Calls = new Dictionary<string, CallDef>(StringComparer.Ordinal)
    {
        ["Count"] = new(CallKind.Function, [P("array")], true),
        ["First"] = new(CallKind.Function, [P("array")], true),
        ["Last"] = new(CallKind.Function, [P("array")], true),
        ["Sum"] = new(CallKind.Function, [P("numbers")], true),
        ["Avg"] = new(CallKind.Function, [P("numbers")], true),
        ["Min"] = new(CallKind.Function, [P("numbers")], true),
        ["Max"] = new(CallKind.Function, [P("numbers")], true),
        ["Sort"] = new(CallKind.Function, [P("array"), P("field"), P("direction")], true),
        ["Filter"] = new(CallKind.Function, [P("array"), P("field"), P("operator"), P("value")], true),
        ["Round"] = new(CallKind.Function, [P("number"), P("decimals")], true),
        ["Abs"] = new(CallKind.Function, [P("number")], true),
        ["Floor"] = new(CallKind.Function, [P("number")], true),
        ["Ceil"] = new(CallKind.Function, [P("number")], true),
        ["Each"] = new(CallKind.Function, [P("array"), P("varName"), P("template")], true, true),
        ["Run"] = new(CallKind.Action, [P("ref")], true, true),
        ["ToAssistant"] = new(CallKind.Action, [P("message"), P("context")], true),
        ["OpenUrl"] = new(CallKind.Action, [P("url")], true),
        ["Set"] = new(CallKind.Action, [P("variable"), P("value")], true, true),
        ["Reset"] = new(CallKind.Action, [P("variable")], true, true),
        ["Action"] = new(CallKind.Action, [new ParamDef("steps", true, null, false, null)], true, true),
    };

    /// <summary>The action <c>$defs</c> lang-core adds to every library.</summary>
    public static readonly IReadOnlySet<string> ActionDefs = new HashSet<string>(StringComparer.Ordinal) { "ActionExpression", "OpenUrl", "ToAssistant" };

    public static bool IsBuiltin(string name) => Calls.ContainsKey(name);

    public static bool IsReservedCall(string name) => name is "Query" or "Mutation";
}
