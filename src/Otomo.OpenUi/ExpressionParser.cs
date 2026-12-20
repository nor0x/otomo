namespace Otomo.OpenUi;

/// <summary>The Pratt parser of lang-core 1.3 (parser/expressions.ts): precedence of §1.5, never fails.</summary>
internal sealed class ExpressionParser
{
    private const int PrecTernary = 1;
    private const int PrecOr = 2;
    private const int PrecAnd = 3;
    private const int PrecEq = 4;
    private const int PrecCmp = 5;
    private const int PrecAdd = 6;
    private const int PrecMul = 7;
    private const int PrecUnary = 8;
    private const int PrecMember = 9;
    /// <summary>Deeper nesting than this parses as null: a guard against stack overflow, far above the §4.4 limit.</summary>
    private const int MaxNesting = 256;

    private readonly List<Token> _tokens;
    private int _pos;
    private int _nesting;

    private ExpressionParser(List<Token> tokens) => _tokens = tokens;

    public static AstNode Parse(List<Token> tokens, out bool tooDeep)
    {
        var parser = new ExpressionParser(tokens);
        var node = parser.ParseExpr(0);
        tooDeep = parser._tooDeep;
        return node;
    }

    private bool _tooDeep;

    private Token Cur => _pos < _tokens.Count ? _tokens[_pos] : new Token(TokenKind.Eof);

    private Token Peek(int offset) => _pos + offset < _tokens.Count ? _tokens[_pos + offset] : new Token(TokenKind.Eof);

    private Token Advance() => _pos < _tokens.Count ? _tokens[_pos++] : new Token(TokenKind.Eof);

    private void Eat(TokenKind kind)
    {
        if (Cur.Kind == kind)
        {
            _pos++;
        }
    }

    private static int InfixPrecedence(TokenKind kind) => kind switch
    {
        TokenKind.Question => PrecTernary,
        TokenKind.Or => PrecOr,
        TokenKind.And => PrecAnd,
        TokenKind.EqEq or TokenKind.NotEq => PrecEq,
        TokenKind.Greater or TokenKind.Less or TokenKind.GreaterEq or TokenKind.LessEq => PrecCmp,
        TokenKind.Plus or TokenKind.Minus => PrecAdd,
        TokenKind.Star or TokenKind.Slash or TokenKind.Percent => PrecMul,
        TokenKind.Dot or TokenKind.LBrack => PrecMember,
        _ => 0,
    };

    private AstNode ParseExpr(int minPrecedence)
    {
        if (++_nesting > MaxNesting)
        {
            // Consume the rest so callers end their loops; the statement is too deep to use (OpenUiLimits.Depth).
            _pos = _tokens.Count;
            _nesting--;
            _tooDeep = true;
            return NullNode.Instance;
        }
        var left = ParsePrefix();
        while (InfixPrecedence(Cur.Kind) > minPrecedence)
        {
            left = ParseInfix(left);
        }
        _nesting--;
        return left;
    }

    private AstNode ParsePrefix()
    {
        var token = Cur;
        switch (token.Kind)
        {
            case TokenKind.Str:
                Advance();
                return new StrNode(token.Text!);
            case TokenKind.Num:
                Advance();
                return new NumNode(token.Number);
            case TokenKind.True:
                Advance();
                return new BoolNode(true);
            case TokenKind.False:
                Advance();
                return new BoolNode(false);
            case TokenKind.Null:
                Advance();
                return NullNode.Instance;
            case TokenKind.LBrack:
                return ParseArray();
            case TokenKind.LBrace:
                return ParseObject();
            case TokenKind.StateVar:
                Advance();
                if (Cur.Kind == TokenKind.Equals)
                {
                    Advance();
                    return new AssignNode(token.Text!, ParseExpr(0));
                }
                return new StateRefNode(token.Text!);
            case TokenKind.Type:
                if (Peek(1).Kind == TokenKind.LParen && (!Builtins.IsBuiltin(token.Text!) || token.Text == "Action"))
                {
                    return ParseCall();
                }
                Advance();
                return new RefNode(token.Text!);
            case TokenKind.BuiltinCall:
                if (Peek(1).Kind == TokenKind.LParen)
                {
                    var call = ParseCall();
                    return Builtins.IsBuiltin(call.Name) ? call : call with { Fn = true };
                }
                Advance();
                return new RefNode(token.Text!);
            case TokenKind.Ident:
                Advance();
                return new RefNode(token.Text!);
            case TokenKind.Not:
                Advance();
                return new UnaryNode("!", ParseExpr(PrecUnary));
            case TokenKind.Minus:
                Advance();
                return new UnaryNode("-", ParseExpr(PrecUnary));
            case TokenKind.LParen:
                {
                    Advance();
                    var inner = ParseExpr(0);
                    Eat(TokenKind.RParen);
                    return inner;
                }
            default:
                Advance();
                return NullNode.Instance;
        }
    }

    private AstNode ParseInfix(AstNode left)
    {
        var kind = Cur.Kind;
        string? op = kind switch
        {
            TokenKind.Plus => "+",
            TokenKind.Minus => "-",
            TokenKind.Star => "*",
            TokenKind.Slash => "/",
            TokenKind.Percent => "%",
            TokenKind.EqEq => "==",
            TokenKind.NotEq => "!=",
            TokenKind.Greater => ">",
            TokenKind.Less => "<",
            TokenKind.GreaterEq => ">=",
            TokenKind.LessEq => "<=",
            TokenKind.And => "&&",
            TokenKind.Or => "||",
            _ => null,
        };
        if (op is not null)
        {
            Advance();
            return new BinaryNode(op, left, ParseExpr(InfixPrecedence(kind)));
        }
        switch (kind)
        {
            case TokenKind.Question:
                {
                    Advance();
                    var then = ParseExpr(0);
                    Eat(TokenKind.Colon);
                    var otherwise = ParseExpr(0);
                    return new TernaryNode(left, then, otherwise);
                }
            case TokenKind.Dot:
                {
                    Advance();
                    var field = Advance();
                    var name = field.Kind switch
                    {
                        TokenKind.Ident or TokenKind.Type or TokenKind.Str or TokenKind.Num => Lexer.TokenText(field),
                        TokenKind.StateVar => field.Text![1..],
                        _ => "?",
                    };
                    return new MemberNode(left, name);
                }
            case TokenKind.LBrack:
                {
                    Advance();
                    var index = ParseExpr(0);
                    Eat(TokenKind.RBrack);
                    return new IndexNode(left, index);
                }
            default:
                return left;
        }
    }

    private CompNode ParseCall()
    {
        var name = Advance().Text!;
        Eat(TokenKind.LParen);
        var args = new List<AstNode>();
        while (Cur.Kind is not (TokenKind.RParen or TokenKind.Eof))
        {
            args.Add(ParseExpr(0));
            if (Cur.Kind == TokenKind.Comma)
            {
                Advance();
            }
        }
        Eat(TokenKind.RParen);
        return new CompNode(name, args);
    }

    private ArrNode ParseArray()
    {
        Advance();
        var elements = new List<AstNode>();
        while (Cur.Kind is not (TokenKind.RBrack or TokenKind.Eof))
        {
            elements.Add(ParseExpr(0));
            if (Cur.Kind == TokenKind.Comma)
            {
                Advance();
            }
        }
        Eat(TokenKind.RBrack);
        return new ArrNode(elements);
    }

    private ObjNode ParseObject()
    {
        Advance();
        var entries = new List<KeyValuePair<string, AstNode>>();
        while (Cur.Kind is not (TokenKind.RBrace or TokenKind.Eof))
        {
            var keyToken = Advance();
            var key = keyToken.Kind switch
            {
                TokenKind.Ident or TokenKind.Str or TokenKind.Type or TokenKind.Num => Lexer.TokenText(keyToken),
                TokenKind.StateVar => keyToken.Text![1..],
                _ => "?",
            };
            Eat(TokenKind.Colon);
            entries.Add(new KeyValuePair<string, AstNode>(key, ParseExpr(0)));
            if (Cur.Kind == TokenKind.Comma)
            {
                Advance();
            }
        }
        Eat(TokenKind.RBrace);
        return new ObjNode(entries);
    }
}
