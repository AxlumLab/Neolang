using System.Text;
using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Syntax;

public sealed partial class Parser
{
    private Expected<List<AstExpr>> ParseFuncCallArgs()
    {
        var astExprs = new List<AstExpr>();
        if (!Check(TokenType.LParen))
        {
            return astExprs;
        }
        Advance(); // Skip '('

        while (true)
        {
            if (Check(TokenType.Comma))
            {
                Advance();
            }
            else if (Check(TokenType.RParen))
            {
                Advance();
                break;
            }
            else if (Check(TokenType.Eof))
            {
                return ExpectedToken("')'", "call argument list");
            }
            else
            {
                var start = Current();
                var byRef = Check(TokenType.Identifier) && start.Value is ("out" or "ref")
                                                        && (Expect(TokenType.Identifier) || Expect(TokenType.This));
                if (byRef) Advance();
                var begin = Current().StartOffset;
                var r = ParseExpr(skipCommaExpr: true);
                if (!r) return r.Result;
                var argument = byRef ? SetLoc(new ByRefArgumentExpr(r.Value, start.Value == "out"), start) : r.Value;
                argument.SourceRange = begin..PeekPrevious().EndOffset;
                astExprs.Add(argument);
            }
        }

        return astExprs;
    }

    private Expected<AstExpr> ParseExpr(bool skipCommaExpr = true)
        => ParseAssignExpr();

    private Expected<AstExpr> ParsePrimaryExpr()
    {
        var start = Current();

        if (Check(TokenType.Identifier))
        {
            var id = SetLoc(new AstIdent(Current().Value), start);
            if (accessorProperty != null && id.Name == "field")
            {
                id.Name = accessorProperty.BackingName;
                accessorProperty.UsesField = true;
            }
            Advance();
            while (Check(TokenType.DoubleColon))
            {
                Advance();
                if (!Check(TokenType.Identifier)) return ExpectedToken("identifier", "qualified name");
                id.Name += "::" + Current().Value;
                Advance();
            }
            return id;
        }

        if (Check(TokenType.CharLit))
        {
            var c = Current().Value.Length > 0 ? Current().Value[0] : '\0';
            var lit = SetLoc(new CharLiteralExpr(c), start);
            Advance();
            return lit;
        }

        if (Check(TokenType.StringLit))
        {
            var sb = new StringBuilder(Current().Value);
            while (Expect(TokenType.StringLit))
            {
                Advance();
                sb.Append(Current().Value);
            }
            var lit = SetLoc(new StringLiteralExpr(sb.ToString()), start);
            Advance();
            return lit;
        }

        if (Check(TokenType.IntLit) || Check(TokenType.HexLit))
        {
            var rNum = NumberLiteralExpr.ParseNumberToken(Current().Value);
            if (!rNum) return rNum.Result;
            Advance();
            return SetLoc(rNum.Value, start);
        }

        if (Check(TokenType.FloatLit))
        {
            var rFlt = NumberLiteralExpr.ParseFloatToken(Current().Value);
            if (!rFlt) return rFlt.Result;
            Advance();
            return SetLoc(rFlt.Value, start);
        }

        if (Check(TokenType.LParen))
        {
            Advance();
            var inner = ParseExpr();
            if (!inner) return inner.Result;
            if (!Check(TokenType.RParen))
            {
                return ExpectedToken("')'", "parenthesized expression");
            }
            Advance();
            return inner.Value;
        }

        if (Check(TokenType.True) || Check(TokenType.False))
        {
            var lit = SetLoc(new BoolLiteralExpr(Current().Type == TokenType.True), start);
            Advance();
            return lit;
        }

        if (Check(TokenType.Null))
        {
            var expr = SetLoc(new NullExpr(), start);
            Advance();
            return expr;
        }

        if (Check(TokenType.This))
        {
            var expr = SetLoc(new ThisExpr(), start);
            Advance();
            return expr;
        }

        if (Check(TokenType.Super))
        {
            var expr = SetLoc(new SuperExpr(), start);
            Advance();
            return expr;
        }

        if (Check(TokenType.Fun))
        {
            var rLambda = ParseFunc(isLambda: true);
            if (!rLambda) return rLambda.Result;
            return SetLoc(new LambdaFuncExpr(rLambda.Value), start);
        }

        if (Check(TokenType.TypeOf) || Check(TokenType.Default))
        {
            Advance();
            if (!Check(TokenType.LParen)) return FailCurrent($"expected '(' after {start.Value}");
            Advance();
            var type = ParseType();
            if (!type) return type.Result;
            if (type.Value == null) return FailCurrent($"expected type in {start.Value} expression");
            if (!Check(TokenType.RParen)) return FailCurrent($"expected ')' after {start.Value} operand");
            Advance();
            if (start.Type == TokenType.Default) return SetLoc(new DefaultExpr(type.Value), start);
            return SetLoc(new TypeOfExpr(type.Value), start);
        }

        if (Check(TokenType.Cast))
        {
            Advance();
            if (!Check(TokenType.Lt)) return FailCurrent("expected type in cast expression");
            Advance();
            var rType = ParseType();
            if (!rType) return rType.Result;
            if (!Check(TokenType.Gt)) return FailCurrent("expected '>' to close cast type");
            Advance();
            if (!Check(TokenType.LParen)) return FailCurrent("expected cast operand");
            Advance();
            var rExpr = ParseExpr();
            if (!rExpr) return rExpr.Result;
            if (!Check(TokenType.RParen)) return FailCurrent("expected ')' to close cast expression");
            Advance();
            return SetLoc(new CastExpr(rExpr.Value, rType.Value), start);
        }

        if (Check(TokenType.New))
        {
            Advance();
            var rType = ParseType(parseArraySuffix: false);
            if (!rType) return rType.Result;
            if (rType.Value is null) return ExpectedToken("a type after 'new'", "new expression");
            var argsValue = new List<AstExpr>();
            if (Check(TokenType.LBracket))
            {
                Advance();
                while (true)
                {
                    var length = ParseExpr();
                    if (!length) return length.Result;
                    argsValue.Add(length.Value);
                    if (!Check(TokenType.Comma)) break;
                    Advance();
                }
                if (!Check(TokenType.RBracket)) return ExpectedToken("']'", "array allocation");
                Advance();
                return SetLoc(new NewExpr(rType.Value, argsValue) { IsArrayAllocation = true }, start);
            }
            if (Check(TokenType.LParen))
            {
                var rArgs = ParseFuncCallArgs();
                if (!rArgs) return rArgs.Result;
                argsValue = rArgs.Value;
            }
            return SetLoc(new NewExpr(rType.Value, argsValue), start);
        }

        if (Check(TokenType.LBracket))
        {
            Advance();
            var elements = new List<AstExpr>();
            if (!Check(TokenType.RBracket))
            {
                while (true)
                {
                    var elem = ParseExpr();
                    if (!elem) return elem.Result;
                    elements.Add(elem.Value);
                    if (Check(TokenType.Comma)) Advance();
                    else break;
                }
            }
            if (!Check(TokenType.RBracket)) return FailCurrent("expected ']' to close array literal");
            Advance();
            return SetLoc(new ArrayLiteralExpr(elements), start);
        }

        Diagnostics.Error(start.Location(args.File), $"unexpected token {TokenText(Current())} in expression");
        SynchronizeExpr();
        return MakeErrorExpr(start);
    }

    private bool StartsGenericCall()
    {
        if (!Check(TokenType.Lt)) return false;
        var tokens = _lexer.Tokens;
        int depth = 1;
        for (int i = _lexer.TokenIndex + 1; i < tokens.Count; i++)
        {
            switch (tokens[i].Type)
            {
                case TokenType.Lt: depth++; break;
                case TokenType.Gt: depth--; break;
                case TokenType.Shr: depth -= 2; break;
                case TokenType.Identifier or TokenType.Dot or TokenType.DoubleColon or TokenType.Comma or
                    TokenType.Question or TokenType.LBracket or TokenType.RBracket or TokenType.IntLit or TokenType.Mul: break;
                default: return false;
            }
            if (depth <= 0) return depth == 0 && i + 1 < tokens.Count && tokens[i + 1].Type == TokenType.LParen;
        }
        return false;
    }

    private Expected<AstExpr> ParsePostfixExpr()
    {
        int begin = Current().StartOffset;
        var left = ParsePrimaryExpr();
        if (!left) return left.Result;
        var leftExpr = left.Value;
        var startLoc = leftExpr.Location;

        while (true)
        {
            if (Check(TokenType.LParen) || (leftExpr is AstIdent or MemberAccessExpr && StartsGenericCall()))
            {
                var call = new CallExpr(leftExpr) { Location = startLoc };
                if (Check(TokenType.Lt))
                {
                    Advance();
                    while (true)
                    {
                        var type = ParseType();
                        if (!type) return type.Result;
                        if (type.Value == null) return FailCurrent("expected a method type argument");
                        call.TypeArguments.Add(type.Value);
                        if (!Check(TokenType.Comma)) break;
                        Advance();
                    }
                    if (!Check(TokenType.Gt)) return FailCurrent("expected '>' after method type arguments");
                    Advance();
                }
                var callArgs = ParseFuncCallArgs();
                if (!callArgs) return callArgs.Result;
                call.CallArgs = callArgs.Value;
                leftExpr = call;
            }
            else if (Check(TokenType.Dot))
            {
                if (!Expect(TokenType.Identifier))
                {
                    return FailCurrent($"expected member name after '.', found {TokenText(Current())}");
                }
                leftExpr.SourceRange = begin..PeekPrevious().EndOffset;
                Advance(); // Skip '.'
                leftExpr = new MemberAccessExpr(leftExpr, Current().Value) { Location = startLoc, MemberLocation = Current().Location(args.File) };
                Advance(); // Skip member identifier
            }
            else if (Check(TokenType.LBracket))
            {
                Advance(); // Skip '['
                var index = ParseExpr();
                if (!index) return index.Result;
                var subscript = new SubscriptExpr(index.Value, leftExpr) { Location = startLoc };
                while (Check(TokenType.Comma))
                {
                    Advance();
                    var additional = ParseExpr();
                    if (!additional) return additional.Result;
                    subscript.Indices.Add(additional.Value);
                }
                if (!Check(TokenType.RBracket))
                {
                    return FailCurrent("expected ']' to close subscript expression");
                }
                Advance(); // Skip ']'
                leftExpr = subscript;
            }
            else if (Check(TokenType.Inc))
            {
                Advance();
                return new PostfixExpr(PostPrefixOp.Inc, leftExpr) { Location = startLoc };
            }
            else if (Check(TokenType.Dec))
            {
                Advance();
                return new PostfixExpr(PostPrefixOp.Dec, leftExpr) { Location = startLoc };
            }
            else
            {
                break;
            }
        }

        return leftExpr;
    }

    private Expected<AstExpr> ParseUnaryExpr()
    {
        var start = Current();
        if (Check(TokenType.Add))
        {
            Advance();
            return ParseUnaryExpr();
        }

        if (Check(TokenType.LParen))
        {
            if (Peek().Type == TokenType.Identifier &&
                IsTypeAt(_lexer.TokenIndex + 1, out int endIdx) &&
                endIdx < _lexer.Tokens.Count &&
                _lexer.Tokens[endIdx].Type == TokenType.RParen)
            {
                Advance(); // Skip '('
                var rType = ParseType();
                if (!rType) return rType.Result;
                if (!Check(TokenType.RParen)) return FailCurrent("expected ')' to close type expression");
                Advance(); // Skip ')'
                var rOperand = ParseUnaryExpr();
                if (!rOperand) return rOperand.Result;
                return SetLoc(new CastExpr(rOperand.Value, rType.Value), start);
            }

            return ParsePostfixExpr();
        }

        var op = Current().Type switch
        {
            TokenType.Await => UnaryOp.Await,
            TokenType.Inc => UnaryOp.PrePlus,
            TokenType.Dec => UnaryOp.PreMinus,
            TokenType.Sub => UnaryOp.Minus,
            TokenType.LNot => UnaryOp.Bang,
            TokenType.BitNot => UnaryOp.Tilde,
            TokenType.BitAnd => UnaryOp.Amp,
            TokenType.Mul => UnaryOp.Star,
            _ => UnaryOp.Unknown,
        };

        if (op != UnaryOp.Unknown)
        {
            Advance();
            var operand = ParseUnaryExpr();
            if (!operand) return operand.Result;
            return SetLoc(new UnaryExpr(op, operand.Value), start);
        }

        return ParsePostfixExpr();
    }

    private Expected<AstExpr> ParseBinaryExpr(
        Func<Expected<AstExpr>> subExpr,
        ReadOnlySpan<(TokenType Token, BinaryOp Op)> ops)
    {
        var left = subExpr();
        if (!left) return left.Result;
        var leftExpr = left.Value;
        var startLoc = leftExpr.Location;

        while (true)
        {
            var matched = BinaryOp.Unknown;
            foreach (var (token, op) in ops)
            {
                if (Current().Type == token)
                {
                    matched = op;
                    break;
                }
            }

            if (matched == BinaryOp.Unknown)
            {
                break;
            }

            Advance();
            var right = subExpr();
            if (!right) return right.Result;

            leftExpr = new BinaryExpr(matched, leftExpr, right.Value) { Location = startLoc };
        }

        return leftExpr;
    }

    private Expected<AstExpr> ParseMultiplicativeExpr() =>
        ParseBinaryExpr(ParseUnaryExpr, [(TokenType.Mul, BinaryOp.Mul), (TokenType.Div, BinaryOp.Div), (TokenType.Mod, BinaryOp.Mod)]);

    private Expected<AstExpr> ParseAdditiveExpr() =>
        ParseBinaryExpr(ParseMultiplicativeExpr, [(TokenType.Add, BinaryOp.Add), (TokenType.Sub, BinaryOp.Sub)]);

    private Expected<AstExpr> ParseShiftExpr() =>
        ParseBinaryExpr(ParseAdditiveExpr, [(TokenType.Shl, BinaryOp.Shl), (TokenType.Shr, BinaryOp.Shr)]);

    private Expected<AstExpr> ParseRelationalExpr() =>
        ParseBinaryExpr(ParseShiftExpr, [(TokenType.Lt, BinaryOp.Lt), (TokenType.Gt, BinaryOp.Gt), (TokenType.Le, BinaryOp.Le), (TokenType.Ge, BinaryOp.Ge)]);

    private Expected<AstExpr> ParseEqualityExpr() =>
        ParseBinaryExpr(ParseRelationalExpr, [(TokenType.Eq, BinaryOp.Eq), (TokenType.Neq, BinaryOp.Neq)]);

    private Expected<AstExpr> ParseBitwiseAndExpr() =>
        ParseBinaryExpr(ParseEqualityExpr, [(TokenType.BitAnd, BinaryOp.BitAnd)]);

    private Expected<AstExpr> ParseBitwiseXorExpr() =>
        ParseBinaryExpr(ParseBitwiseAndExpr, [(TokenType.BitXor, BinaryOp.BitXor)]);

    private Expected<AstExpr> ParseBitwiseOrExpr() =>
        ParseBinaryExpr(ParseBitwiseXorExpr, [(TokenType.BitOr, BinaryOp.BitOr)]);

    private Expected<AstExpr> ParseLogicalAndExpr() =>
        ParseBinaryExpr(ParseBitwiseOrExpr, [(TokenType.LAnd, BinaryOp.LAnd)]);

    private Expected<AstExpr> ParseLogicalOrExpr() =>
        ParseBinaryExpr(ParseLogicalAndExpr, [(TokenType.LOr, BinaryOp.LOr)]);

    private Expected<AstExpr> ParseConditionalExpr()
    {
        var left = ParseLogicalOrExpr();
        if (!left) return left.Result;

        if (!Check(TokenType.Question)) return left.Value;
        Advance();

        var trueExpr = ParseExpr();
        if (!trueExpr) return trueExpr.Result;

        if (!Check(TokenType.Colon)) return FailCurrent("expected ':' in conditional expression");
        Advance();

        var falseExpr = ParseExpr();
        if (!falseExpr) return falseExpr.Result;

        return new ConditionalExpr(left.Value, trueExpr.Value, falseExpr.Value)
        {
            Location = left.Value.Location,
        };
    }

    private bool StartsArrowLambda()
    {
        if (Check(TokenType.Identifier)) return Peek().Type == TokenType.Arrow;
        if (!Check(TokenType.LParen)) return false;
        var tokens = _lexer.Tokens;
        int index = _lexer.TokenIndex + 1;
        while (tokens[index].Type == TokenType.Identifier)
        {
            if (tokens[index].Value is ("ref" or "out") && tokens[index + 1].Type == TokenType.Identifier) index++;
            index++;
            if (tokens[index].Type != TokenType.Comma) break;
            if (tokens[++index].Type != TokenType.Identifier) return false;
        }
        return tokens[index].Type == TokenType.RParen && tokens[index + 1].Type == TokenType.Arrow;
    }

    private Expected<AstExpr> ParseArrowLambda()
    {
        var start = Current();
        var function = SetLoc(new FuncDecl(), start);
        bool parenthesized = Check(TokenType.LParen);
        if (parenthesized) Advance();
        while (Check(TokenType.Identifier))
        {
            var mode = ParameterMode.Value;
            if (parenthesized && Current().Value is "ref" or "out" && Peek().Type == TokenType.Identifier)
            {
                mode = Current().Value == "out" ? ParameterMode.Out : ParameterMode.Ref;
                Advance();
            }
            function.Args.Add(SetLoc(new VarDecl(Current().Value) { ParameterMode = mode }, Current()));
            Advance();
            if (!Check(TokenType.Comma)) break;
            Advance();
        }
        if (parenthesized) Advance();
        Advance(); // arrow
        var lambda = SetLoc(new LambdaFuncExpr(function), start);
        if (Check(TokenType.LBraces))
        {
            var block = ParseScope();
            if (!block) return block.Result;
            function.FuncBody = block.Value;
        }
        else
        {
            var body = ParseAssignExpr();
            if (!body) return body.Result;
            lambda.ExpressionBody = body.Value;
        }
        return lambda;
    }

    private Expected<AstExpr> ParseAssignExpr()
    {
        if (StartsArrowLambda()) return ParseArrowLambda();
        var left = ParseConditionalExpr();
        if (!left) return left.Result;

        var op = Current().Type switch
        {
            TokenType.Assign => BinaryOp.Assign,
            TokenType.AddAssign => BinaryOp.AddAssign,
            TokenType.SubAssign => BinaryOp.SubAssign,
            TokenType.MulAssign => BinaryOp.MulAssign,
            TokenType.DivAssign => BinaryOp.DivAssign,
            TokenType.ModAssign => BinaryOp.ModAssign,
            TokenType.AndAssign => BinaryOp.AndAssign,
            TokenType.OrAssign => BinaryOp.OrAssign,
            TokenType.XorAssign => BinaryOp.XorAssign,
            TokenType.ShlAssign => BinaryOp.ShlAssign,
            TokenType.ShrAssign => BinaryOp.ShrAssign,
            _ => BinaryOp.Unknown,
        };

        if (op == BinaryOp.Unknown) return left.Value;
        Advance();

        var right = ParseAssignExpr();
        if (!right) return right.Result;

        return new BinaryExpr(op, left.Value, right.Value)
        {
            Location = left.Value.Location,
        };
    }
}
