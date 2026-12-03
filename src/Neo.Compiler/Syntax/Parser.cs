using System.Text;
using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Syntax;

public sealed class ParserArgs
{
    public required Lexer Lexer { get; init; }
    public required NeoSourceFile File { get; init; }
    public required NeoParsedFile Output { get; init; }
    public int LangVersion { get; init; } = 1;
}

public sealed partial class Parser(ParserArgs args)
{
    private const int MaxRecoverErrors = 20;

    private static readonly HashSet<TokenType> ModifierTokens =
    [
        TokenType.Inline,
        TokenType.Async,
        TokenType.Static,
        TokenType.Const,
        TokenType.Internal,
        TokenType.Protected,
        TokenType.Private,
        TokenType.Final,
        TokenType.Virtual,
        TokenType.Override,
        TokenType.Impl,
    ];

    private readonly Lexer _lexer = args.Lexer;
    private List<string> _activeGenericTypeNames = [];

    public DiagnosticCollector Diagnostics { get; } = new();

    public bool Parse(bool printDiagnostics = false)
    {
        args.Output.Nodes.Clear();
        Diagnostics.Clear();

        var r = ParseRoot();
        if (!r)
        {
            if (printDiagnostics)
            {
                Diagnostics.PrintAll();
            }
            return false;
        }

        if (Diagnostics.HasError && printDiagnostics)
        {
            Diagnostics.PrintAll();
        }

        return true;
    }

    // In type context each half of >> closes one level. Keep the original lexer stream intact.
    private int _secondGreater = -1;
    private Token Current()
    {
        var token = _lexer.Current();
        return _secondGreater == _lexer.TokenIndex
            ? new Token(TokenType.Gt, ">", token.Line, token.Cursor + 1) : token;
    }
    private bool AtImplicitTerminator() =>
        Current().Type is TokenType.RBraces or TokenType.Eof || Current().Line > PeekPrevious().Line;

    private bool ConsumeStatementEnd()
    {
        if (!Check(TokenType.Semicolon)) return AtImplicitTerminator();
        Advance();
        return true;
    }

    private Token Peek() => _lexer.PeekNext();
    private Token PeekPrevious() => _lexer.PeekPrevious();
    private Token Advance()
    {
        _secondGreater = -1;
        return _lexer.NextToken();
    }
    private Token Previous() => _lexer.PreviousToken();
    private bool Check(TokenType type) => Current().Type == type;
    private bool Expect(TokenType type) => _lexer.ExpectToken(type);
    private bool IsModifier(TokenType type) => ModifierTokens.Contains(type);
    private bool IsType() => IsTypeAt(_lexer.TokenIndex, out _);

    private static string TokenText(Token token)
        => !string.IsNullOrEmpty(token.Value) ? $"'{token.Value}'" : $"'{token.TypeName}'";

    private Result FailCurrent(string message)
        => Result.Failure(message, Diagnostics, Current(), args.File);

    private Result UnexpectedToken(string context)
        => FailCurrent($"unexpected token {TokenText(Current())} in {context}");

    private Result ExpectedToken(string expected, string context)
        => FailCurrent($"expected {expected} in {context}, found {TokenText(Current())}");

    private void Synchronize(ReadOnlySpan<TokenType> tokens, bool consumeToken = false)
    {
        while (!Check(TokenType.Eof))
        {
            foreach (var t in tokens)
            {
                if (Check(t))
                {
                    if (consumeToken)
                    {
                        Advance();
                    }
                    return;
                }
            }
            Advance();
        }
    }

    private void SynchronizeTopLevel()
    {
        Synchronize(
        [
            TokenType.Import, TokenType.Module, TokenType.Fun, TokenType.Class, TokenType.Struct,
            TokenType.Interface, TokenType.Enum, TokenType.Var, TokenType.Val, TokenType.Const,
            TokenType.Private, TokenType.Internal, TokenType.LBracket, TokenType.Eof
        ]);
    }

    private void SynchronizeStmt()
    {
        while (!Check(TokenType.Eof))
        {
            if (Check(TokenType.Semicolon))
            {
                Advance();
                return;
            }
            if (Check(TokenType.RBraces))
            {
                return;
            }
            Advance();
        }
    }

    private void SynchronizeExpr()
    {
        Synchronize([TokenType.Comma, TokenType.RParen, TokenType.RBracket, TokenType.Semicolon, TokenType.RBraces]);
    }

    private bool ShouldAbort() => Diagnostics.ErrorCount >= MaxRecoverErrors;

    private T SetLoc<T>(T node, Token token) where T : AstNode
    {
        node.Location = token.Location(args.File);
        return node;
    }

    private AstExpr MakeErrorExpr(Token start) => SetLoc(new ErrorExpr(), start);
    private AstStmt MakeErrorStmt(Token start) => SetLoc(new ErrorStmt(), start);
    private AstDecl MakeErrorDecl(Token start) => SetLoc(new ErrorDecl(), start);

    private bool IsTypeAt(int idx, out int endIdx)
    {
        endIdx = idx;
        var tokens = _lexer.Tokens;
        if (idx < 0 || idx >= tokens.Count)
        {
            return false;
        }

        if (tokens[idx].Type == TokenType.Const)
        {
            idx++;
        }

        if (idx >= tokens.Count || tokens[idx].Type != TokenType.Identifier)
        {
            return false;
        }

        idx++;
        while (idx < tokens.Count)
        {
            var type = tokens[idx].Type;
            if (type != TokenType.Dot && type != TokenType.DoubleColon)
            {
                break;
            }
            idx++;
            if (idx >= tokens.Count || tokens[idx].Type != TokenType.Identifier)
            {
                return false;
            }
            idx++;
        }

        if (idx < tokens.Count && tokens[idx].Type == TokenType.Lt)
        {
            int depth = 0;
            while (idx < tokens.Count)
            {
                switch (tokens[idx].Type)
                {
                    case TokenType.Lt:
                        depth++;
                        idx++;
                        break;
                    case TokenType.Gt:
                        depth--;
                        idx++;
                        break;
                    case TokenType.Shr:
                        depth -= 2;
                        idx++;
                        break;
                    case TokenType.Identifier:
                    case TokenType.Dot:
                    case TokenType.DoubleColon:
                    case TokenType.Comma:
                    case TokenType.Colon:
                    case TokenType.Mul:
                    case TokenType.LBracket:
                    case TokenType.RBracket:
                    case TokenType.IntLit:
                    case TokenType.Question:
                        idx++;
                        break;
                    default:
                        return false;
                }

                if (depth <= 0)
                {
                    break;
                }
            }

            if (depth != 0)
            {
                return false;
            }
        }

        if (idx < tokens.Count && tokens[idx].Type == TokenType.Question) idx++;

        while (idx < tokens.Count && tokens[idx].Type == TokenType.Mul)
        {
            idx++;
        }

        while (idx < tokens.Count && tokens[idx].Type == TokenType.LBracket)
        {
            idx++;
            while (idx < tokens.Count && tokens[idx].Type != TokenType.RBracket)
            {
                if (tokens[idx].Type != TokenType.IntLit && tokens[idx].Type != TokenType.Comma)
                {
                    return false;
                }
                idx++;
            }
            if (idx >= tokens.Count || tokens[idx].Type != TokenType.RBracket)
            {
                return false;
            }
            idx++;
            if (idx < tokens.Count && tokens[idx].Type == TokenType.Question) idx++;
        }

        endIdx = idx;
        return true;
    }

    private ExpectedVoid ParseRoot()
    {
        var output = args.Output;

        while (true)
        {
            if (Check(TokenType.Import))
            {
                var start = Current();
                var rImport = ParseImport();
                if (!rImport)
                {
                    SynchronizeTopLevel();
                    output.Nodes.Add(MakeErrorDecl(start));
                    if (ShouldAbort())
                    {
                        return rImport.Result;
                    }
                    continue;
                }
                output.Nodes.Add(rImport.Value);
            }
            else if (Check(TokenType.Eof))
            {
                Advance();
                break;
            }
            else
            {
                var start = Current();
                var r = ParseDecl();
                if (!r)
                {
                    SynchronizeTopLevel();
                    if (Current() == start && !Check(TokenType.Eof))
                    {
                        Advance();
                    }
                    output.Nodes.Add(MakeErrorDecl(start));
                    if (ShouldAbort())
                    {
                        return r.Result;
                    }
                    continue;
                }

                if (r.Value is null)
                {
                    Diagnostics.Error(start.Location(args.File), $"unexpected token {TokenText(start)} in top-level declaration");
                    SynchronizeTopLevel();
                    if (Current() == start && !Check(TokenType.Eof))
                    {
                        Advance();
                    }
                    output.Nodes.Add(MakeErrorDecl(start));
                    if (ShouldAbort())
                    {
                        return Result.Failure("too many errors, aborting parse");
                    }
                    continue;
                }

                output.Nodes.Add(r.Value);
            }
        }

        return ExpectedVoid.Ok;
    }

    private ExpectedVoid ParseGenericSuffix(StringBuilder output, List<GenericParamDecl>? genericParams)
    {
        if (!Check(TokenType.Lt))
        {
            return ExpectedVoid.Ok;
        }

        if (genericParams is not null)
        {
            var genericStart = Current();
            bool terminated = false;
            Advance(); // Skip '<'

            while (!Check(TokenType.Eof))
            {
                if (Check(TokenType.Gt))
                {
                    Advance(); // Skip '>'
                    terminated = true;
                    break;
                }

                if (!Check(TokenType.Identifier))
                {
                    Diagnostics.Error(Current().Location(args.File), "expected generic parameter name");
                    while (!Check(TokenType.Eof) && !Check(TokenType.Comma) && !Check(TokenType.Gt))
                    {
                        Advance();
                    }
                    if (Check(TokenType.Comma))
                    {
                        Advance();
                        continue;
                    }
                    if (Check(TokenType.Gt))
                    {
                        Advance();
                        terminated = true;
                    }
                    break;
                }

                var paramStart = Current();
                AstTypeNode? constraint = null;
                var typeKind = GenericTypeKind.Any;
                bool requiresConstructor = false;
                string name = Current().Value;
                Advance();

                if (Check(TokenType.Colon))
                {
                    do
                    {
                        Advance(); // ':' or '&'
                        if (Check(TokenType.Class) || Check(TokenType.Struct))
                        {
                            if (typeKind != GenericTypeKind.Any || constraint != null)
                                return FailCurrent("class or struct must be the first and only type-kind constraint");
                            typeKind = Check(TokenType.Class) ? GenericTypeKind.Reference : GenericTypeKind.Value;
                            Advance();
                        }
                        else if (Check(TokenType.New))
                        {
                            if (typeKind == GenericTypeKind.Value) return FailCurrent("struct already implies new()");
                            Advance();
                            if (!Check(TokenType.LParen)) return FailCurrent("expected '(' in new() constraint");
                            Advance();
                            if (!Check(TokenType.RParen)) return FailCurrent("new() constraint takes no arguments");
                            Advance();
                            requiresConstructor = true;
                            if (Check(TokenType.BitAnd)) return FailCurrent("new() must be the last constraint");
                        }
                        else
                        {
                            if (constraint != null) return FailCurrent("only one named type constraint is supported");
                            var parsed = ParseType();
                            if (!parsed) return parsed.Result;
                            if (parsed.Value == null) return FailCurrent("expected generic constraint");
                            constraint = parsed.Value;
                        }
                    } while (Check(TokenType.BitAnd));
                }

                var param = SetLoc(new GenericParamDecl(name, constraint)
                    { TypeKind = typeKind, RequiresConstructor = requiresConstructor }, paramStart);
                genericParams.Add(param);

                if (Check(TokenType.Comma))
                {
                    Advance(); // Skip ','
                    continue;
                }
                if (Check(TokenType.Gt))
                {
                    Advance(); // Skip '>'
                    terminated = true;
                    break;
                }

                Diagnostics.Error(Current().Location(args.File), "expected ',' or '>' in generic parameter list");
                while (!Check(TokenType.Eof) && !Check(TokenType.Comma) && !Check(TokenType.Gt))
                {
                    Advance();
                }
                if (Check(TokenType.Comma))
                {
                    Advance();
                    continue;
                }
                if (Check(TokenType.Gt))
                {
                    Advance();
                    terminated = true;
                }
                break;
            }

            if (!terminated)
            {
                return Result.Failure("unterminated generic parameter list", Diagnostics, genericStart, args.File);
            }

            return ExpectedVoid.Ok;
        }

        var start = Current();
        int depth = 0;
        do
        {
            if (Check(TokenType.Lt))
            {
                depth++;
            }
            else if (Check(TokenType.Gt))
            {
                depth--;
            }
            else if (Check(TokenType.Shr))
            {
                if (depth == 1)
                {
                    output.Append('>');
                    _secondGreater = _lexer.TokenIndex;
                    depth = 0;
                    break;
                }
                output.Append(Current().Value);
                depth -= 2;
                Advance();
                if (depth <= 0)
                {
                    break;
                }
                continue;
            }

            output.Append(Current().Value);
            Advance();
        } while (depth > 0 && !Check(TokenType.Eof));

        if (depth != 0)
        {
            return Result.Failure("unterminated generic parameter list", Diagnostics, start, args.File);
        }

        return ExpectedVoid.Ok;
    }

    private Expected<AstTypeNode?> ParseType(bool parseArraySuffix = true)
    {
        var start = Current();
        bool isConst = false;
        if (Check(TokenType.Const) || (Check(TokenType.Identifier) && Current().Value == "const"))
        {
            isConst = true;
            Advance();
        }

        if (!Check(TokenType.Identifier))
        {
            if (isConst)
            {
                return ExpectedToken("type identifier", "type");
            }
            return null;
        }

        var typeStr = new StringBuilder();
        if (isConst)
        {
            typeStr.Append("const ");
        }
        typeStr.Append(Current().Value);
        Advance();

        while (Check(TokenType.Dot) || Check(TokenType.DoubleColon))
        {
            string sep = Current().Type == TokenType.DoubleColon ? "::" : ".";
            Advance();

            if (!Check(TokenType.Identifier))
            {
                return ExpectedToken("an identifier", "qualified type name");
            }

            typeStr.Append(sep);
            typeStr.Append(Current().Value);
            Advance();
        }

        var rGeneric = ParseGenericSuffix(typeStr, null);
        if (!rGeneric)
        {
            return rGeneric.Result;
        }

        if (Check(TokenType.Question))
        {
            typeStr.Append('?');
            Advance();
        }

        bool hasPointer = false;
        while (Check(TokenType.Mul))
        {
            hasPointer = true;
            typeStr.Append('*');
            Advance();
        }

        if (parseArraySuffix && Check(TokenType.LBracket))
        {
            var sizes = new List<int>();
            var ranks = new List<int>();
            var nullableRanks = new List<bool>();
            do
            {
                Advance();
                int rank = 0;
                do
                {
                    if (rank > 0) Advance(); // dimension separator
                    rank++;
                    if (Check(TokenType.IntLit))
                    {
                        if (!int.TryParse(Current().Value, out int size)) return FailCurrent("invalid array size");
                        sizes.Add(size);
                        Advance();
                    }
                } while (Check(TokenType.Comma));
                if (!Check(TokenType.RBracket)) return FailCurrent("expected ']' to close array type");
                Advance();
                ranks.Add(rank);
                nullableRanks.Add(Check(TokenType.Question));
                if (Check(TokenType.Question)) Advance();
            } while (Check(TokenType.LBracket));

            var arr = new AstArrayType(typeStr.ToString(), sizes.Count == 0, sizes)
                { Ranks = ranks, NullableRanks = nullableRanks, Dimension = ranks[0] };
            return SetLoc(arr, start);
        }

        if (hasPointer)
        {
            return SetLoc(new AstPointerType(typeStr.ToString()), start);
        }

        return (AstTypeNode?)SetLoc(new AstTypeNode(typeStr.ToString()), start);
    }

    private Expected<AstModifier> ParseModifier()
    {
        var mf = new AstModifier();

        while (true)
        {
            TokenType curType = Current().Type;
            if (curType == TokenType.Identifier)
            {
                curType = Current().Value switch
                {
                    "private" => TokenType.Private,
                    "protected" => TokenType.Protected,
                    "internal" => TokenType.Internal,
                    "inline" => TokenType.Inline,
                    "static" => TokenType.Static,
                    "const" => TokenType.Const,
                    "virtual" => TokenType.Virtual,
                    "override" => TokenType.Override,
                    "impl" => TokenType.Impl,
                    "final" => TokenType.Final,
                    _ => curType,
                };
            }

            if (!IsModifier(curType))
            {
                break;
            }

            switch (curType)
            {
                case TokenType.Private:
                    if (mf.IsPrivate) return Result.Failure("duplicated modifier private");
                    mf.IsPrivate = true;
                    break;
                case TokenType.Protected:
                    if (mf.IsProtected) return Result.Failure("duplicated modifier protected");
                    mf.IsProtected = true;
                    break;
                case TokenType.Internal:
                    if (mf.IsInternal) return Result.Failure("duplicated modifier internal");
                    mf.IsInternal = true;
                    break;
                case TokenType.Inline:
                    if (mf.IsInline) return Result.Failure("duplicated modifier inline");
                    mf.IsInline = true;
                    break;
                case TokenType.Async:
                    if (mf.IsAsync) return Result.Failure("duplicated modifier async");
                    mf.IsAsync = true;
                    break;
                case TokenType.Static:
                    if (mf.IsStatic) return Result.Failure("duplicated modifier static");
                    mf.IsStatic = true;
                    break;
                case TokenType.Const:
                    if (mf.IsConst) return Result.Failure("duplicated modifier const");
                    mf.IsConst = true;
                    break;
                case TokenType.Virtual:
                    if (mf.IsVirtual) return Result.Failure("duplicated modifier virtual");
                    mf.IsVirtual = true;
                    break;
                case TokenType.Override:
                    if (mf.IsOverride) return Result.Failure("duplicated modifier override");
                    mf.IsOverride = true;
                    break;
                case TokenType.Final:
                    if (mf.IsFinal) return Result.Failure("duplicated modifier final");
                    mf.IsFinal = true;
                    break;
                case TokenType.Impl:
                    if (mf.IsImpl) return Result.Failure("duplicated modifier impl");
                    mf.IsImpl = true;
                    break;
            }

            Advance();
        }

        return mf;
    }

    private Expected<List<AttributeNode>> ParseAttributes()
    {
        var attrs = new List<AttributeNode>();

        do
        {
            if (!(Check(TokenType.LBracket) && Expect(TokenType.Identifier)))
            {
                return attrs;
            }
            Advance(); // Skip '['

            var attr = new AttributeNode { Name = Current().Value };
            Advance(); // Skip name
            while (Check(TokenType.Dot) || Check(TokenType.DoubleColon))
            {
                Advance();
                if (!Check(TokenType.Identifier)) return ExpectedToken("identifier", "attribute name");
                attr.Name += "." + Current().Value;
                Advance();
            }

            if (Check(TokenType.RBracket))
            {
                attrs.Add(attr);
                Advance(); // Skip ']'
                continue;
            }

            if (Check(TokenType.LParen))
            {
                var r = ParseFuncCallArgs();
                if (!r)
                {
                    return r.Result;
                }
                attr.Arguments.AddRange(r.Value);
                if (!Check(TokenType.RBracket))
                {
                    var hintLoc = attr.Arguments.Count == 0
                        ? Current().Location(args.File)
                        : attr.Arguments[^1].Location;
                    Diagnostics.Hint(hintLoc, "insert ']' after the attribute arguments");
                    return FailCurrent($"expected ']' to close attribute, found {TokenText(Current())}");
                }
                Advance(); // Skip ']'
                attrs.Add(attr);
            }
            else
            {
                return FailCurrent($"unexpected token {TokenText(Current())} after attribute name");
            }
        } while (Check(TokenType.LBracket));

        return attrs;
    }
}
