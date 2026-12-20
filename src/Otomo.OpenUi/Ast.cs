namespace Otomo.OpenUi;

// The expression tree of OpenUI Lang, as lang-core 1.3 builds it (parser/ast.ts).

internal abstract record AstNode;

/// <summary>A call: a component, a built-in or library function (<c>@Name</c>), an action step, Query or Mutation.</summary>
internal sealed record CompNode(string Name, IReadOnlyList<AstNode> Args) : AstNode
{
    /// <summary>An <c>@Name(...)</c> call whose name is not a built-in or step.</summary>
    public bool Fn { get; init; }

    /// <summary>Arguments by parameter name, once the library is known.</summary>
    public IReadOnlyDictionary<string, AstNode>? MappedProps { get; init; }
}

internal sealed record StrNode(string Value) : AstNode;

internal sealed record NumNode(double Value) : AstNode;

internal sealed record BoolNode(bool Value) : AstNode;

internal sealed record NullNode : AstNode
{
    public static readonly NullNode Instance = new();
}

internal sealed record ArrNode(IReadOnlyList<AstNode> Elements) : AstNode;

internal sealed record ObjNode(IReadOnlyList<KeyValuePair<string, AstNode>> Entries) : AstNode;

/// <summary>A reference to a statement.</summary>
internal sealed record RefNode(string Name) : AstNode;

/// <summary>A reference that could not be resolved (missing or cyclic).</summary>
internal sealed record PlaceholderNode(string Name) : AstNode;

internal sealed record StateRefNode(string Name) : AstNode;

/// <summary>A reference to a query or mutation statement, resolved by the runtime.</summary>
internal sealed record RuntimeRefNode(string Name, bool Mutation) : AstNode;

internal sealed record BinaryNode(string Op, AstNode Left, AstNode Right) : AstNode;

internal sealed record UnaryNode(string Op, AstNode Operand) : AstNode;

internal sealed record TernaryNode(AstNode Condition, AstNode Then, AstNode Else) : AstNode;

internal sealed record MemberNode(AstNode Target, string Field) : AstNode;

internal sealed record IndexNode(AstNode Target, AstNode Index) : AstNode;

internal sealed record AssignNode(string Target, AstNode Value) : AstNode;

internal static class Ast
{
    /// <summary>Every node of a tree, depth first.</summary>
    public static IEnumerable<AstNode> Walk(AstNode node)
    {
        var stack = new Stack<AstNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            foreach (var child in Children(current).Reverse())
            {
                stack.Push(child);
            }
        }
    }

    public static IEnumerable<AstNode> Children(AstNode node) => node switch
    {
        CompNode c => c.MappedProps is { } m ? c.Args.Concat(m.Values) : c.Args,
        ArrNode a => a.Elements,
        ObjNode o => o.Entries.Select(e => e.Value),
        BinaryNode b => [b.Left, b.Right],
        UnaryNode u => [u.Operand],
        TernaryNode t => [t.Condition, t.Then, t.Else],
        MemberNode m => [m.Target],
        IndexNode i => [i.Target, i.Index],
        AssignNode a => [a.Value],
        _ => [],
    };

    /// <summary>Nodes that the runtime evaluates (they survive materialization as expressions).</summary>
    public static bool IsRuntimeExpression(AstNode node) =>
        node is StateRefNode or RuntimeRefNode or BinaryNode or UnaryNode or TernaryNode or MemberNode or IndexNode or AssignNode;

    /// <summary>A literal's value, or false when the node is not a literal (a reference, call or operator).</summary>
    public static bool TryLiteral(AstNode node, out object? value)
    {
        switch (node)
        {
            case StrNode s:
                value = s.Value;
                return true;
            case NumNode n:
                value = n.Value;
                return true;
            case BoolNode b:
                value = b.Value;
                return true;
            case NullNode:
                value = null;
                return true;
            case ArrNode a:
                {
                    var list = new List<object?>(a.Elements.Count);
                    foreach (var e in a.Elements)
                    {
                        if (!TryLiteral(e, out var item))
                        {
                            value = null;
                            return false;
                        }
                        list.Add(item);
                    }
                    value = list;
                    return true;
                }
            case ObjNode o:
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (k, e) in o.Entries)
                    {
                        if (!TryLiteral(e, out var item))
                        {
                            value = null;
                            return false;
                        }
                        dict[k] = item;
                    }
                    value = dict;
                    return true;
                }
            default:
                value = null;
                return false;
        }
    }

    public static AstNode FromLiteral(object? value) => value switch
    {
        null => NullNode.Instance,
        string s => new StrNode(s),
        double d => new NumNode(d),
        bool b => new BoolNode(b),
        List<object?> list => new ArrNode([.. list.Select(FromLiteral)]),
        Dictionary<string, object?> dict => new ObjNode([.. dict.Select(e => new KeyValuePair<string, AstNode>(e.Key, FromLiteral(e.Value)))]),
        _ => NullNode.Instance,
    };
}

/// <summary>A component instance after materialization: its type and props by name.</summary>
public sealed class OpenUiElement
{
    public required string TypeName { get; init; }

    public required Dictionary<string, object?> Props { get; init; }

    /// <summary>The statement it came from, when it is a statement's own value.</summary>
    public string? StatementId { get; set; }

    public bool Partial { get; init; }

    internal OpenUiElement WithStatementId(string id)
    {
        if (StatementId is null || StatementId == id)
        {
            StatementId = id;
            return this;
        }
        return new OpenUiElement { TypeName = TypeName, Props = Props, StatementId = id, Partial = Partial };
    }
}
