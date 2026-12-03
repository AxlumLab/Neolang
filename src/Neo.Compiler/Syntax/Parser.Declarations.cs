using System.Text;
using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Syntax;

public sealed partial class Parser
{
    private Expected<ImportDecl> ParseImport()
    {
        var start = Current();
        if (!Check(TokenType.Import))
        {
            return UnexpectedToken("import declaration");
        }

        var moduleName = new StringBuilder();
        while (true)
        {
            Advance();
            if (PeekPrevious().Type == TokenType.Identifier && AtImplicitTerminator() &&
                Current().Type is not (TokenType.Dot or TokenType.Semicolon or TokenType.LBraces))
                break;
            if (Check(TokenType.Identifier))
            {
                moduleName.Append(Current().Value);
            }
            else if (Check(TokenType.Dot))
            {
                moduleName.Append('.');
            }
            else if (Check(TokenType.Semicolon))
            {
                Advance();
                break;
            }
            else
            {
                return UnexpectedToken("module path");
            }
        }

        return SetLoc(new ImportDecl(moduleName.ToString()), start);
    }

    private Expected<ModuleDecl?> ParseModule()
    {
        var start = Current();
        if (!Check(TokenType.Module))
        {
            return null;
        }

        var moduleName = new StringBuilder();
        while (true)
        {
            Advance();
            if (PeekPrevious().Type == TokenType.Identifier && AtImplicitTerminator() &&
                Current().Type is not (TokenType.Dot or TokenType.Semicolon or TokenType.LBraces))
                break;
            if (Check(TokenType.Identifier))
            {
                moduleName.Append(Current().Value);
            }
            else if (Check(TokenType.Dot))
            {
                moduleName.Append('.');
            }
            else if (Check(TokenType.Semicolon) || Check(TokenType.LBraces))
            {
                break;
            }
            else
            {
                return UnexpectedToken("module declaration");
            }
        }

        var decl = new ModuleDecl(moduleName.ToString());

        if (Check(TokenType.Semicolon))
        {
            Advance(); // Skip ';'
        }
        else if (Check(TokenType.LBraces))
        {
            var children = SetLoc(new TopLevelDecls(), Current());
            Advance(); // eat '{'

            while (true)
            {
                if (Check(TokenType.RBraces))
                {
                    Advance(); // eat '}'
                    break;
                }

                var r = ParseDecl();
                if (!r)
                {
                    return r.Result;
                }
                if (r.Value is null)
                {
                    return UnexpectedToken("module body");
                }
                children.Decls.Add(r.Value);
            }

            decl.Children = children;
        }
        else if (!AtImplicitTerminator())
        {
            return ExpectedToken("';' or '{'", "module declaration");
        }

        return (ModuleDecl?)SetLoc(decl, start);
    }

    private Expected<AstDecl?> ParseDecl()
    {
        var mdResult = ParseModifier();
        if (!mdResult) return mdResult.Result;
        var md = mdResult.Value;
        var attrs = new List<AttributeNode>();

        bool IsRecoverableDeclToken(TokenType t) =>
            t is TokenType.Fun or TokenType.Class or TokenType.Struct or TokenType.Interface or
                TokenType.Enum or TokenType.Module or TokenType.Var or TokenType.Val || IsModifier(t);

        Result MergeModifier(ref AstModifier dst, AstModifier src)
        {
            if (src.IsAsync && dst.IsAsync) return FailCurrent("duplicated modifier async");
            if (src.IsStatic && dst.IsStatic) return FailCurrent("duplicated modifier static");
            if (src.IsFinal && dst.IsFinal) return FailCurrent("duplicated modifier final");
            if (src.IsConst && dst.IsConst) return FailCurrent("duplicated modifier const");
            if (src.IsPrivate && dst.IsPrivate) return FailCurrent("duplicated modifier private");
            if (src.IsProtected && dst.IsProtected) return FailCurrent("duplicated modifier protected");
            if (src.IsInternal && dst.IsInternal) return FailCurrent("duplicated modifier internal");
            if (src.IsInline && dst.IsInline) return FailCurrent("duplicated modifier inline");
            if (src.IsVirtual && dst.IsVirtual) return FailCurrent("duplicated modifier virtual");
            if (src.IsOverride && dst.IsOverride) return FailCurrent("duplicated modifier override");
            if (src.IsImpl && dst.IsImpl) return FailCurrent("duplicated modifier impl");

            dst.IsAsync |= src.IsAsync;
            dst.IsStatic |= src.IsStatic;
            dst.IsFinal |= src.IsFinal;
            dst.IsConst |= src.IsConst;
            dst.IsPrivate |= src.IsPrivate;
            dst.IsProtected |= src.IsProtected;
            dst.IsInternal |= src.IsInternal;
            dst.IsInline |= src.IsInline;
            dst.IsVirtual |= src.IsVirtual;
            dst.IsOverride |= src.IsOverride;
            dst.IsImpl |= src.IsImpl;
            return Result.Success();
        }

        if (Check(TokenType.LBracket))
        {
            var rAttr = ParseAttributes();
            if (!rAttr)
            {
                if (!Check(TokenType.Eof) && IsRecoverableDeclToken(Current().Type))
                {
                    attrs.Clear();
                }
                else
                {
                    return rAttr.Result;
                }
            }
            else
            {
                attrs = rAttr.Value;
            }
        }

        var md2Result = ParseModifier();
        if (!md2Result) return md2Result.Result;
        var mergeResult = MergeModifier(ref md, md2Result.Value);
        if (mergeResult.HasError) return mergeResult;

        AstDecl? Apply(AstDecl? node)
        {
            if (node is not null)
            {
                node.Modifier = md;
                node.Attributes = attrs;
            }
            return node;
        }

        if (Check(TokenType.Module))
        {
            var r = ParseModule();
            if (!r) return r.Result;
            return Apply(r.Value);
        }
        if (Check(TokenType.Fun))
        {
            var r = ParseFunc();
            if (!r) return r.Result;
            return Apply(r.Value);
        }
        if (Check(TokenType.Class))
        {
            var r = ParseClass();
            if (!r) return r.Result;
            return Apply(r.Value);
        }
        if (Check(TokenType.Struct))
        {
            var r = ParseStruct();
            if (!r) return r.Result;
            return Apply(r.Value);
        }
        if (Check(TokenType.Interface))
        {
            var r = ParseInterface();
            if (!r) return r.Result;
            return Apply(r.Value);
        }
        if (Check(TokenType.Enum))
        {
            var r = ParseEnum();
            if (!r) return r.Result;
            return Apply(r.Value);
        }
        if (Check(TokenType.Val) || Check(TokenType.Var))
        {
            var r = ParseVarDecl();
            if (!r) return r.Result;
            return Apply(r.Value);
        }

        return null;
    }

    private Expected<FuncDecl> ParseFunc(bool isLambda = false)
    {
        var start = Current();
        bool isCtor = Check(TokenType.Ctor);
        bool isDtor = Check(TokenType.Dtor);

        if (!Check(TokenType.Fun) && !isCtor && !isDtor)
        {
            return UnexpectedToken("function declaration");
        }
        if (!isLambda && !isCtor && !isDtor && !Expect(TokenType.Identifier) && !Expect(TokenType.Eq) && !Expect(TokenType.Neq))
        {
            return ExpectedToken("a function name", "function declaration");
        }

        string name = string.Empty;
        Advance(); // Skip fun/ctor/dtor

        InitialStmt? initStmt = null;
        var genericParams = new List<GenericParamDecl>();

        if (!isLambda)
        {
            if (isCtor || isDtor)
            {
                name = start.Value;
            }
            else
            {
                name = Current().Value;
                Advance(); // Skip name

                var genericSuffix = new StringBuilder();
                var rGeneric = ParseGenericSuffix(genericSuffix, genericParams);
                if (!rGeneric) return rGeneric.Result;
            }
        }

        if (!Check(TokenType.LParen))
        {
            return ExpectedToken("'('", "function parameter list");
        }

        var oldGenericTypeNames = _activeGenericTypeNames;
        _activeGenericTypeNames = genericParams.Select(p => p.Name).ToList();
        var argsResult = ParseFuncArgs();
        _activeGenericTypeNames = oldGenericTypeNames;
        if (!argsResult) return argsResult.Result;

        foreach (var arg in argsResult.Value.Where(arg => arg.Location.File is null))
        {
            arg.Location = start.Location(args.File);
        }

        AstTypeNode? returnType = null;

        while (true)
        {
            if (Check(TokenType.Semicolon))
            {
                Advance();
                if (!isCtor && !isDtor && returnType is null)
                {
                    returnType = SetLoc(new AstTypeNode("void"), start);
                }
                return SetLoc(new FuncDecl(name, genericParams, returnType, argsResult.Value, initStmt), start);
            }

            switch (isCtor)
            {
                case true when Check(TokenType.Colon):
                {
                    Advance(); // Skip ':'
                    initStmt = SetLoc(new InitialStmt(), Current());

                    while (true)
                    {
                        if (Check(TokenType.Comma))
                        {
                            Advance();
                            continue;
                        }
                        if (Check(TokenType.Identifier))
                        {
                            var label = Current();
                            Advance();
                            if (!Check(TokenType.LParen))
                            {
                                return ExpectedToken("'('", "initial statement value expression.");
                            }
                            var callArgs = ParseFuncCallArgs();
                            if (!callArgs) return callArgs.Result;
                            var callee = SetLoc(new AstIdent(label.Value), label);
                            var callExpr = SetLoc(new CallExpr(callee, callArgs.Value), label);
                            initStmt.InitialStmts.Add(callExpr);
                        }
                        else if (Check(TokenType.LBraces) || Check(TokenType.Semicolon))
                        {
                            break;
                        }
                        else
                        {
                            return UnexpectedToken("initial statements");
                        }
                    }
                    continue;
                }
                case false when !isDtor:
                {
                    if (Check(TokenType.Colon))
                    {
                        Advance(); // Skip ':'
                        var t = ParseType();
                        if (!t) return t.Result;
                        if (t.Value is null)
                        {
                            return ExpectedToken("a return type", "function declaration");
                        }
                        returnType = t.Value;
                    }
                    else if (Check(TokenType.Identifier))
                    {
                        var t = ParseType();
                        if (!t) return t.Result;
                        returnType = t.Value;
                    }

                    break;
                }
            }

            if (Check(TokenType.LBraces))
            {
                var scope = ParseScope();
                if (!scope) return scope.Result;
                if (!isCtor && !isDtor && returnType is null)
                {
                    returnType = SetLoc(new AstTypeNode("void"), start);
                }
                return SetLoc(new FuncDecl(name, genericParams, returnType, argsResult.Value, initStmt, scope.Value), start);
            }

            return ExpectedToken("';' or '{'", "function declaration");
        }
    }

    private enum ParamSyncResult { Comma, RParen, RBrace, Eof }

    private Expected<List<VarDecl>> ParseFuncArgs(ClassDecl? primaryOwner = null)
    {
        var args1 = new List<VarDecl>();
        var attrs = new List<AttributeNode>();

        ParamSyncResult SyncParam()
        {
            while (!Check(TokenType.Eof))
            {
                if (Check(TokenType.Comma))
                {
                    Advance();
                    return ParamSyncResult.Comma;
                }
                if (Check(TokenType.RParen))
                {
                    Advance();
                    return ParamSyncResult.RParen;
                }
                if (Check(TokenType.RBraces))
                {
                    return ParamSyncResult.RBrace;
                }
                Advance();
            }
            return ParamSyncResult.Eof;
        }

        if (!Check(TokenType.LParen))
        {
            return args1;
        }
        Advance(); // Skip '('

        while (true)
        {
            if (Check(TokenType.Eof))
            {
                Diagnostics.Hint(Previous().Location(args.File), "insert ')' to finish the parameter list");
                return FailCurrent("expected ')' to close function parameter list");
            }
            if (Check(TokenType.RBraces))
            {
                Diagnostics.Hint(Previous().Location(args.File), "insert ')' before the block starts");
                return FailCurrent("expected ')' to close function parameter list");
            }
            if (Check(TokenType.RParen))
            {
                Advance();
                break;
            }
            if (Check(TokenType.LBracket))
            {
                var att = ParseAttributes();
                if (!att)
                {
                    var sr = SyncParam();
                    attrs = [];
                    if (sr != ParamSyncResult.Comma) break;
                    continue;
                }
                attrs = att.Value;
            }

            var rMod = ParseModifier();
            if (!rMod) return rMod.Result;
            var md = rMod.Value;
            bool promoted = primaryOwner != null && Current().Type is (TokenType.Val or TokenType.Var) && Peek().Type == TokenType.Identifier;
            bool mutable = Check(TokenType.Var);
            if (promoted) Advance();
            var mode = ParameterMode.Value;
            if (Check(TokenType.Identifier) && Current().Value is ("ref" or "out") && Peek().Type == TokenType.Identifier)
            {
                mode = Current().Value == "out" ? ParameterMode.Out : ParameterMode.Ref;
                Advance();
            }

            if ((Check(TokenType.Identifier) || Check(TokenType.Val) || Check(TokenType.Var)) && Expect(TokenType.Colon))
            {
                var argStart = Current();
                string argName = Current().Value;
                Advance();
                if (!Check(TokenType.Colon))
                {
                    Diagnostics.Error(Current().Location(args.File), "expected ':' after function parameter name");
                    var sr = SyncParam();
                    attrs = [];
                    if (sr != ParamSyncResult.Comma) break;
                    continue;
                }
                Advance(); // Skip ':'

                var t = ParseType();
                if (!t)
                {
                    var sr = SyncParam();
                    attrs = [];
                    if (sr != ParamSyncResult.Comma) break;
                    continue;
                }
                if (t.Value is null)
                {
                    Diagnostics.Error(Current().Location(args.File), "expected parameter type");
                    var sr = SyncParam();
                    attrs = [];
                    if (sr != ParamSyncResult.Comma) break;
                    continue;
                }

                AstExpr? initial = null;
                if (Check(TokenType.Assign))
                {
                    Advance();
                    var expr = ParseExpr();
                    if (!expr) return expr.Result;
                    initial = expr.Value;
                }
                if (Check(TokenType.Comma) || Check(TokenType.RParen))
                {
                    var vd = new VarDecl(argName, t.Value, initial)
                    {
                        Location = argStart.Location(args.File),
                        Attributes = attrs,
                        Modifier = md,
                        ParameterMode = mode,
                    };
                    if (promoted)
                    {
                        if (mode != ParameterMode.Value) return FailCurrent("A property parameter must be passed by value.");
                        primaryOwner!.Fields.Add(new FieldDecl(argName, t.Value, SetLoc(new AstIdent(argName), argStart))
                        {
                            Location = vd.Location, HasSetter = mutable, Modifier = md
                        });
                        vd.Modifier = new AstModifier();
                    }
                    args1.Add(vd);
                    attrs = [];
                    if (Check(TokenType.RParen))
                    {
                        Advance();
                        break;
                    }
                    Advance();
                    continue;
                }

                Diagnostics.Error(Current().Location(args.File), "unexpected token after function parameter declaration");
                var syncRes = SyncParam();
                attrs = [];
                if (syncRes != ParamSyncResult.Comma) break;
                continue;
            }

            if (Check(TokenType.Identifier) && _activeGenericTypeNames.Contains(Current().Value) && Peek().Type == TokenType.Identifier)
            {
                var argStart = Current();
                var rType = ParseType();
                if (!rType)
                {
                    var sr = SyncParam();
                    attrs = [];
                    if (sr != ParamSyncResult.Comma) break;
                    continue;
                }

                string argName = Current().Value;
                Advance();

                AstExpr? initExpr = null;
                if (Check(TokenType.Assign))
                {
                    Advance();
                    var expr = ParseExpr();
                    if (!expr) return expr.Result;
                    initExpr = expr.Value;
                }

                var vd = new VarDecl(argName, rType.Value, initExpr)
                {
                    Location = argStart.Location(args.File),
                    Attributes = attrs,
                    Modifier = md,
                    ParameterMode = mode,
                };
                args1.Add(vd);
                attrs = [];

                if (Check(TokenType.RParen))
                {
                    Advance();
                    break;
                }
                if (!Check(TokenType.Comma))
                {
                    Diagnostics.Error(Current().Location(args.File), "expected ',' or ')' in function argument list");
                    var sr = SyncParam();
                    attrs = [];
                    if (sr != ParamSyncResult.Comma) break;
                    continue;
                }
                Advance();
                continue;
            }

            if (Check(TokenType.Comma))
            {
                Advance();
                continue;
            }
            if (Check(TokenType.RParen))
            {
                Advance();
                break;
            }

            Diagnostics.Error(Current().Location(args.File), $"unexpected token {TokenText(Current())} in function argument list");
            var srFallback = SyncParam();
            attrs = [];
            if (srFallback != ParamSyncResult.Comma) break;
        }

        return args1;
    }

    private Expected<List<AstTypeNode>> ParseParents(FuncDecl? primary = null)
    {
        var baseClasses = new List<AstTypeNode>();
        if (!Check(TokenType.Colon))
        {
            return baseClasses;
        }
        Advance(); // Skip ':'

        while (true)
        {
            if (Check(TokenType.LBraces) || Check(TokenType.Semicolon))
            {
                break;
            }
            if (Check(TokenType.Comma))
            {
                Advance();
                continue;
            }

            var tp = ParseType();
            if (!tp) return tp.Result;
            if (tp.Value is null) return ExpectedToken("a base type", "base type list");
            baseClasses.Add(tp.Value);
            if (primary != null && Check(TokenType.LParen))
            {
                if (primary.InitStmt != null) return FailCurrent("Only one base constructor can be called.");
                var token = Current();
                var callArgs = ParseFuncCallArgs();
                if (!callArgs) return callArgs.Result;
                primary.InitStmt = SetLoc(new InitialStmt(), token);
                primary.InitStmt.InitialStmts.Add(SetLoc(new CallExpr(new AstIdent(tp.Value.TypeStr.Split("::").Last()), callArgs.Value), token));
            }
            if (!Check(TokenType.Comma)) break;
        }

        return baseClasses;
    }

    private Expected<ClassDecl?> ParseClass()
    {
        var start = Current();
        if (!Check(TokenType.Class))
        {
            return null;
        }
        Advance();

        if (!Check(TokenType.Identifier))
        {
            return FailCurrent($"expected class name, found {TokenText(Current())}");
        }
        var name = Current().Value;
        Advance();

        var cls = new ClassDecl(name);
        var suffix = ParseGenericSuffix(new StringBuilder(), cls.GenericParams);
        if (!suffix) return suffix.Result;
        var attrs = new List<AttributeNode>();
        var md = new AstModifier();

        void SyncMember()
        {
            int braceDepth = 0;
            while (!Check(TokenType.Eof))
            {
                if (Check(TokenType.LBraces))
                {
                    braceDepth++;
                    Advance();
                    continue;
                }
                if (Check(TokenType.RBraces))
                {
                    if (braceDepth == 0)
                    {
                        if (IsClassMemberStartToken(Peek().Type))
                        {
                            Advance();
                            continue;
                        }
                        return;
                    }
                    braceDepth--;
                    Advance();
                    continue;
                }
                if (braceDepth == 0 && IsClassMemberStartToken(Current().Type))
                {
                    return;
                }
                Advance();
            }
        }

        if (Check(TokenType.LParen))
        {
            var parameters = ParseFuncArgs(cls);
            if (!parameters) return parameters.Result;
            cls.PrimaryConstructor = SetLoc(new FuncDecl("ctor", args: parameters.Value, funcBody: new CompoundStmt()), start);
            cls.Ctors.Add(cls.PrimaryConstructor);
        }
        if (Check(TokenType.Colon))
        {
            var parents = ParseParents(cls.PrimaryConstructor);
            if (!parents) return parents.Result;
            cls.BaseClasses = parents.Value;
        }

        if (Check(TokenType.Semicolon))
        {
            Advance();
            return (ClassDecl?)SetLoc(cls, start);
        }

        if (!Check(TokenType.LBraces))
        {
            if (cls.PrimaryConstructor != null && (Check(TokenType.Eof) || Current().Line > PeekPrevious().Line))
                return (ClassDecl?)SetLoc(cls, start);
            return FailCurrent($"unexpected token {TokenText(Current())} after class declaration");
        }

        Advance(); // eat '{'

        while (true)
        {
            if (Check(TokenType.Eof)) return ExpectedToken("'}'", "class body");
            if (Check(TokenType.LBracket))
            {
                var rq = ParseAttributes();
                if (!rq) return rq.Result;
                attrs = rq.Value;
            }
            else if (IsModifier(Current().Type))
            {
                var r = ParseModifier();
                if (!r) return r.Result;
                md = r.Value;
            }
            else if (Check(TokenType.Fun) || Check(TokenType.Dtor) || Check(TokenType.Ctor))
            {
                int kind = Check(TokenType.Ctor) ? 1 : (Check(TokenType.Dtor) ? 2 : 0);
                var memberStart = Current();
                var r = ParseFunc();
                if (!r)
                {
                    cls.ErrorMembers.Add(MakeErrorDecl(memberStart));
                    SyncMember();
                    attrs = [];
                    md = new AstModifier();
                    if (Check(TokenType.RBraces)) continue;
                    if (Current() == memberStart && !Check(TokenType.Eof)) Advance();
                    continue;
                }

                var func = r.Value;
                func.Modifier = md;
                md = new AstModifier();
                func.Attributes = attrs;
                attrs = [];

                if (kind == 1)
                {
                    cls.Ctors.Add(func);
                }
                else if (kind == 2)
                {
                    if (cls.Dtor is not null)
                    {
                        return FailCurrent("destructor is already declared in this class");
                    }
                    cls.Dtor = func;
                }
                else
                {
                    cls.Functions.Add(func);
                }
            }
            else if (Check(TokenType.Prop))
            {
                var memberStart = Current();
                var r = ParseField();
                if (!r)
                {
                    cls.ErrorMembers.Add(MakeErrorDecl(memberStart));
                    SyncMember();
                    attrs = [];
                    md = new AstModifier();
                    if (Check(TokenType.RBraces)) continue;
                    if (Current() == memberStart && !Check(TokenType.Eof)) Advance();
                    continue;
                }

                var field = r.Value!;
                field.Modifier = md;
                md = new AstModifier();
                field.Attributes = attrs;
                attrs = [];
                cls.Fields.Add(field);
            }
            else if (Check(TokenType.RBraces))
            {
                Advance();
                return (ClassDecl?)SetLoc(cls, start);
            }
            else
            {
                var memberStart = Current();
                var dr = ParseDecl();
                if (!dr)
                {
                    cls.ErrorMembers.Add(MakeErrorDecl(memberStart));
                    SyncMember();
                    if (Check(TokenType.RBraces)) break;
                    if (Current() == memberStart && !Check(TokenType.Eof)) Advance();
                    continue;
                }
                if (dr.Value is null)
                {
                    Diagnostics.Error(Current().Location(args.File), $"unexpected token {TokenText(Current())} in class member declaration");
                    cls.ErrorMembers.Add(MakeErrorDecl(memberStart));
                    SyncMember();
                    if (Check(TokenType.RBraces)) break;
                    if (Current() == memberStart && !Check(TokenType.Eof)) Advance();
                    continue;
                }

                var dk = dr.Value;
                dk.Modifier = md;
                md = new AstModifier();
                dk.Attributes = attrs;
                attrs = [];

                switch (dk)
                {
                    case ClassDecl or StructDecl or InterfaceDecl or EnumDecl:
                        cls.SubDataTypes.Add(dk);
                        break;
                    case VarDecl dVar:
                        cls.Variables.Add(dVar);
                        break;
                    default:
                        return FailCurrent("unexpected declaration kind in class body");
                }
            }
        }

        if (Check(TokenType.Semicolon))
        {
            Advance();
        }
        return (ClassDecl?)SetLoc(cls, start);

        bool IsClassMemberStartToken(TokenType t) =>
            t is TokenType.LBracket or TokenType.Fun or TokenType.Ctor or TokenType.Dtor or
                TokenType.Prop or TokenType.Var or TokenType.Val or TokenType.Class or
                TokenType.Struct or TokenType.Interface or TokenType.Enum || IsModifier(t);
    }

    private Expected<VarDecl?> ParseVarDecl(bool consumeTerminator = true)
    {
        var start = Current();
        if (!Check(TokenType.Val) && !Check(TokenType.Var))
        {
            return null;
        }
        Advance();

        if (!Check(TokenType.Identifier))
        {
            return FailCurrent($"expected variable name, found {TokenText(Current())}");
        }
        var name = Current().Value;
        Advance();

        var vd = new VarDecl(name) { IsReadOnly = start.Type == TokenType.Val };

        if (Check(TokenType.Colon))
        {
            Advance();
            var r = ParseType();
            if (!r) return r.Result;
            vd.Type = r.Value;
        }

        if (Check(TokenType.Assign))
        {
            Advance();
            var r = ParseExpr();
            if (!r) return r.Result;
            vd.InitExpr = r.Value;
        }

        if (vd.Type is null && vd.InitExpr is null)
        {
            return ExpectedToken("':' or '='", "variable declaration");
        }

        if (consumeTerminator)
        {
            if (!ConsumeStatementEnd())
            {
                var stmtBoundary = Current().Type is TokenType.RBraces or TokenType.Eof or TokenType.If or
                                       TokenType.While or TokenType.For or TokenType.Return or TokenType.Continue or
                                       TokenType.Try or TokenType.Throw or TokenType.Break or TokenType.Val or TokenType.Var or
                                       TokenType.Fun or TokenType.Class or TokenType.Struct or TokenType.Interface or
                                       TokenType.Enum or TokenType.Module or TokenType.Identifier or TokenType.IntLit or
                                       TokenType.FloatLit or TokenType.StringLit or TokenType.LParen or TokenType.New
                                   || IsModifier(Current().Type);

                if (!stmtBoundary) 
                    return ExpectedToken("';'", "variable declaration");
                Diagnostics.Error(Current().Location(args.File), "expected ';' after variable declaration");
                return (VarDecl?)SetLoc(vd, start);
            }
        }

        return (VarDecl?)SetLoc(vd, start);
    }

    private Expected<VarDecl?> ParseTypedVarDecl(bool consumeTerminator = true)
    {
        if (!IsTypeAt(_lexer.TokenIndex, out int endIdx))
            return null;
        if (endIdx >= _lexer.Tokens.Count || _lexer.Tokens[endIdx].Type != TokenType.Identifier)
            return null;

        var start = Current();
        var rType = ParseType();
        if (!rType) return rType.Result;

        if (!Check(TokenType.Identifier))
        {
            return FailCurrent("expected variable name after type");
        }
        var name = Current().Value;
        Advance();

        var vd = new VarDecl(name, rType.Value);

        if (Check(TokenType.Assign))
        {
            Advance();
            var rExpr = ParseExpr();
            if (!rExpr) return rExpr.Result;
            vd.InitExpr = rExpr.Value;
        }

        if (consumeTerminator)
        {
            if (!ConsumeStatementEnd())
            {
                return FailCurrent("expected ';' after typed variable declaration");
            }
        }

        return (VarDecl?)SetLoc(vd, start);
    }

    private Expected<VarDecl?> ParseColonVarDecl(bool consumeTerminator = true)
    {
        if (!Check(TokenType.Identifier) || !Expect(TokenType.Colon))
            return null;

        var start = Current();
        var name = Current().Value;
        Advance();

        if (!Check(TokenType.Colon))
        {
            return FailCurrent("expected ':' after variable name");
        }
        Advance();

        var rType = ParseType();
        if (!rType) return rType.Result;
        if (rType.Value is null)
        {
            return FailCurrent("expected type after ':' in variable declaration");
        }

        var vd = new VarDecl(name, rType.Value);

        if (Check(TokenType.Assign))
        {
            Advance();
            var rExpr = ParseExpr();
            if (!rExpr) return rExpr.Result;
            vd.InitExpr = rExpr.Value;
        }

        if (consumeTerminator)
        {
            if (!ConsumeStatementEnd())
            {
                return FailCurrent("expected ';' after variable declaration");
            }
        }

        return (VarDecl?)SetLoc(vd, start);
    }

    private Expected<EnumDecl?> ParseEnum()
    {
        var start = Current();
        if (!Check(TokenType.Enum))
            return null;
        Advance();

        if (!Check(TokenType.Identifier))
        {
            return FailCurrent($"expected enum name, found {TokenText(Current())}");
        }
        string name = Current().Value;
        Advance();

        var en = new EnumDecl(name);

        if (Check(TokenType.Colon))
        {
            Advance();
            var t = ParseType();
            if (!t) return t.Result;
            en.BaseType = t.Value;

            if (Check(TokenType.Semicolon))
            {
                Advance();
                return (EnumDecl?)SetLoc(en, start);
            }
            if (!Check(TokenType.LBraces))
            {
                return FailCurrent($"unexpected token {TokenText(Current())} after enum base type");
            }
        }
        else if (!Check(TokenType.LBraces))
        {
            return FailCurrent($"unexpected token {TokenText(Current())} after enum declaration");
        }

        Advance(); // Skip '{'
        while (true)
        {
            if (Check(TokenType.RBraces))
            {
                Advance();
                break;
            }
            if (Check(TokenType.Comma))
            {
                Advance();
                continue;
            }
            if (!Check(TokenType.Identifier))
            {
                Diagnostics.Error(Current().Location(args.File), "invalid declaration in enum body");
                Synchronize([TokenType.Comma, TokenType.RBraces]);
                if (Check(TokenType.Comma)) { Advance(); continue; }
                if (Check(TokenType.RBraces)) continue;
                break;
            }

            var itemStart = Current();
            string itemName = Current().Value;
            Advance();

            AstExpr? initExpr = null;
            if (Check(TokenType.Assign))
            {
                Advance();
                var eas = ParseExpr();
                if (!eas) return eas.Result;
                initExpr = eas.Value;
            }

            en.Children.Add(SetLoc(new VarDecl(itemName, null, initExpr), itemStart));

            if (Check(TokenType.Comma))
            {
                Advance();
                continue;
            }
            if (Check(TokenType.RBraces))
            {
                continue;
            }

            Diagnostics.Error(Current().Location(args.File), "invalid declaration in enum body");
            Synchronize([TokenType.Comma, TokenType.RBraces]);
            if (Check(TokenType.Comma)) { Advance(); continue; }
            if (Check(TokenType.RBraces)) continue;
            break;
        }

        return (EnumDecl?)SetLoc(en, start);
    }

    private FieldDecl? accessorProperty;

    private Expected<FieldDecl?> ParseField(bool contract = false)
    {
        var start = Current();
        Advance();
        var property = SetLoc(new FieldDecl(), start);
        bool explicitAccess = Check(TokenType.LParen);
        if (explicitAccess)
        {
            Advance();
            property.HasGetter = property.HasSetter = false;
            while (true)
            {
                bool isPrivate = Check(TokenType.Private);
                if (isPrivate) Advance();
                if (!Check(TokenType.Identifier)) return ExpectedToken("get or set", "property access list");
                switch (Current().Value)
                {
                    case "get" when !isPrivate && !property.HasGetter:
                        property.HasGetter = true;
                        break;
                    case "set" when !property.HasSetter:
                        property.HasSetter = true;
                        property.PrivateSetter = isPrivate;
                        break;
                    default: return FailCurrent("Invalid or duplicate property accessor.");
                }
                Advance();
                if (!Check(TokenType.Comma)) break;
                Advance();
            }
            if (!Check(TokenType.RParen)) return ExpectedToken("')'", "property access list");
            Advance();
        }
        if (!Check(TokenType.Identifier)) return ExpectedToken("property name", "property declaration");
        property.Name = Current().Value;
        Advance();
        if (!Check(TokenType.Colon)) return ExpectedToken("':'", "property declaration");
        Advance();
        var type = ParseType();
        if (!type) return type.Result;
        if (type.Value == null) return ExpectedToken("property type", "property declaration");
        property.Type = type.Value;

        if (Check(TokenType.Assign))
        {
            Advance();
            var initial = ParseExpr();
            if (!initial) return initial.Result;
            property.Init = initial.Value;
        }
        if (Check(TokenType.Arrow))
        {
            if (contract || explicitAccess && (!property.HasGetter || property.HasSetter))
                return FailCurrent("A computed property requires a getter-only contract.");
            property.HasSetter = false;
            var getter = ParseAccessor(property, true);
            if (!getter) return getter.Result;
            property.Getter = getter.Value;
        }
        else if (Check(TokenType.LBraces))
        {
            if (contract) return FailCurrent("Interface properties declare accessors without bodies.");
            Advance();
            do
            {
                if (!Check(TokenType.Identifier) || Current().Value is not ("get" or "set"))
                    return ExpectedToken("get or set", "property body");
                bool getter = Current().Value == "get";
                if (getter ? !property.HasGetter || property.Getter != null : !property.HasSetter || property.Setter != null)
                    return FailCurrent("Duplicate accessor or accessor excluded by the property contract.");
                Advance();
                var accessor = ParseAccessor(property, getter);
                if (!accessor) return accessor.Result;
                if (getter) property.Getter = accessor.Value;
                else property.Setter = accessor.Value;
                if (Check(TokenType.Semicolon)) Advance();
            } while (!Check(TokenType.RBraces));
            Advance();
            if (!explicitAccess && property is { Getter: not null, Setter: null }) property.HasSetter = false;
        }
        if (Check(TokenType.Semicolon)) Advance();
        return (FieldDecl?)property;
    }

    private Expected<FuncDecl> ParseAccessor(FieldDecl property, bool getter)
    {
        var start = Current();
        var function = SetLoc(new FuncDecl((getter ? "get_" : "set_") + property.Name), start);
        if (getter) function.ReturnType = property.Type;
        else function.Args.Add(SetLoc(new VarDecl("value", property.Type), start));

        var outer = accessorProperty;
        accessorProperty = property;
        try
        {
            if (Check(TokenType.Arrow))
            {
                Advance();
                var expression = ParseExpr();
                if (!expression) return expression.Result;
                AstStmt statement = getter ? new ReturnStmt(expression.Value) : new ExprStmt(expression.Value);
                function.FuncBody = SetLoc(new CompoundStmt([SetLoc(statement, start)]), start);
            }
            else
            {
                if (!Check(TokenType.LBraces)) return ExpectedToken("'->' or '{'", "property accessor");
                var body = ParseScope();
                if (!body) return body.Result;
                function.FuncBody = body.Value;
            }
        }
        finally { accessorProperty = outer; }
        return function;
    }

    private Expected<InterfaceDecl?> ParseInterface()
    {
        var start = Current();
        if (!Check(TokenType.Interface))
        {
            return null;
        }
        Advance();

        if (!Check(TokenType.Identifier))
        {
            return FailCurrent($"expected interface name, found {TokenText(Current())}");
        }
        var intf = new InterfaceDecl(Current().Value);
        Advance();
        var suffixResult = ParseGenericSuffix(new StringBuilder(), intf.GenericParams);
        if (!suffixResult) return suffixResult.Result;

        if (Check(TokenType.Colon))
        {
            var parents = ParseParents();
            if (!parents) return parents.Result;
            intf.BaseInterfaces = parents.Value;
        }

        if (Check(TokenType.LBraces))
        {
            Advance(); // Skip '{'
            var md = new AstModifier();
            var attr = new List<AttributeNode>();

            void SyncInterfaceMember()
            {
                while (!Check(TokenType.Eof))
                {
                    if (Check(TokenType.Identifier) || Check(TokenType.Prop) || IsModifier(Current().Type) || Check(TokenType.LBracket))
                    {
                        return;
                    }
                    if (Check(TokenType.Comma) || Check(TokenType.Semicolon))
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

            while (true)
            {
                if (Check(TokenType.Eof))
                {
                    return Result.Failure("expected '}' to close interface body", Diagnostics, start, args.File);
                }

                if (Check(TokenType.LBracket))
                {
                    var rA = ParseAttributes();
                    if (!rA)
                    {
                        SyncInterfaceMember();
                        attr = [];
                        continue;
                    }
                    attr = rA.Value;
                }
                else if (IsModifier(Current().Type))
                {
                    var r = ParseModifier();
                    if (!r) return r.Result;
                    md = r.Value;
                }
                else if (Check(TokenType.Prop))
                {
                    var property = ParseField(contract: true);
                    if (property && property.Value != null)
                    {
                        property.Value.Modifier = md;
                        property.Value.Attributes = attr;
                        intf.Fields.Add(property.Value);
                    }
                    else SyncInterfaceMember();
                    md = new AstModifier();
                    attr = [];
                }
                else if (Check(TokenType.Identifier))
                {
                    var fnStart = Current();
                    string funcName = Current().Value;
                    Advance();
                    var fnc = new FuncDecl(funcName);
                    var suffix = ParseGenericSuffix(new StringBuilder(), fnc.GenericParams);
                    if (!suffix) return suffix.Result;

                    if (!Check(TokenType.LParen))
                    {
                        Diagnostics.Error(Current().Location(args.File), "expected '(' after interface method name");
                        SyncInterfaceMember();
                        md = new AstModifier();
                        attr = [];
                        continue;
                    }

                    var enclosingNames = _activeGenericTypeNames;
                    _activeGenericTypeNames = fnc.GenericParams.Select(p => p.Name).ToList();
                    var rArgs = ParseFuncArgs();
                    _activeGenericTypeNames = enclosingNames;
                    if (!rArgs)
                    {
                        fnc.Modifier = md;
                        md = new AstModifier();
                        fnc.Attributes = attr;
                        attr = [];
                        intf.Children.Add(SetLoc(fnc, fnStart));
                        SyncInterfaceMember();
                        continue;
                    }
                    fnc.Args = rArgs.Value;

                    if (Check(TokenType.Colon))
                    {
                        Advance();
                        var rRet = ParseType();
                        if (!rRet || rRet.Value is null)
                        {
                            if (rRet && rRet.Value is null)
                            {
                                Diagnostics.Error(Current().Location(args.File), "expected a return type in interface method declaration");
                            }
                            fnc.ReturnType = SetLoc(new AstTypeNode("<error>"), Current());
                            fnc.Modifier = md;
                            md = new AstModifier();
                            fnc.Attributes = attr;
                            attr = [];
                            intf.Children.Add(SetLoc(fnc, fnStart));
                            SyncInterfaceMember();
                            continue;
                        }
                        fnc.ReturnType = rRet.Value;
                    }
                    else if (IsType())
                    {
                        Diagnostics.Error(Current().Location(args.File), "expected ':' before interface method return type");
                        var rRet = ParseType();
                        if (rRet && rRet.Value is not null)
                        {
                            fnc.ReturnType = rRet.Value;
                        }
                    }

                    fnc.Modifier = md;
                    md = new AstModifier();
                    fnc.Attributes = attr;
                    attr = [];
                    intf.Children.Add(SetLoc(fnc, fnStart));

                    if (!Check(TokenType.Semicolon) && !Check(TokenType.Comma))
                    {
                        Diagnostics.Error(Current().Location(args.File), "expected ',' or ';' after interface method declaration");
                        SyncInterfaceMember();
                        continue;
                    }
                    Advance();
                }
                else if (Check(TokenType.RBraces))
                {
                    Advance();
                    break;
                }
                else
                {
                    Diagnostics.Error(Current().Location(args.File), "invalid declaration in interface body");
                    SyncInterfaceMember();
                }
            }
        }
        else if (Check(TokenType.Semicolon))
        {
            Advance();
        }
        else
        {
            return FailCurrent($"unexpected token {TokenText(Current())} after interface declaration");
        }

        return (InterfaceDecl?)SetLoc(intf, start);
    }

    private Expected<StructDecl?> ParseStruct()
    {
        var start = Current();
        if (!Check(TokenType.Struct))
        {
            return null;
        }
        Advance();

        if (!Check(TokenType.Identifier))
        {
            return FailCurrent($"expected struct name, found {TokenText(Current())}");
        }
        var st = new StructDecl(Current().Value);
        Advance();
        var suffix = ParseGenericSuffix(new StringBuilder(), st.GenericParams);
        if (!suffix) return suffix.Result;

        if (Check(TokenType.Colon))
        {
            var parents = ParseParents();
            if (!parents) return parents.Result;
            st.BaseInterfaces.AddRange(parents.Value);
        }

        if (!Check(TokenType.LBraces))
        {
            return FailCurrent($"unexpected token {TokenText(Current())} after struct declaration");
        }

        Advance(); // Skip '{'
        var md = new AstModifier();

        var attributes = new List<AttributeNode>();
        while (true)
        {
            if (Check(TokenType.Val) || Check(TokenType.Var) || Check(TokenType.Identifier) && Expect(TokenType.Colon))
            {
                var field = Check(TokenType.Identifier) ? ParseColonVarDecl(false) : ParseVarDecl(false);
                if (!field) return field.Result;
                if (field.Value is null) return UnexpectedToken("struct field declaration");
                field.Value.Modifier = md;
                field.Value.Attributes = attributes;
                attributes = [];
                md = default;
                st.Variables.Add(field.Value);
                if (Check(TokenType.Comma) || Check(TokenType.Semicolon)) Advance();
                else if (!Check(TokenType.RBraces) && Current().Line == PeekPrevious().Line)
                    return FailCurrent("expected a separator after struct field declaration");
            }
            else if (Check(TokenType.Prop))
            {
                var property = ParseField();
                if (!property) return property.Result;
                property.Value!.Modifier = md;
                property.Value.Attributes = attributes;
                st.Fields.Add(property.Value);
                attributes = [];
                md = default;
            }
            else if (Check(TokenType.Fun) || Check(TokenType.Ctor))
            {
                var members = Check(TokenType.Ctor) ? st.Ctors : st.Functions;
                var function = ParseFunc();
                if (!function) return function.Result;
                function.Value.Modifier = md;
                function.Value.Attributes = attributes;
                members.Add(function.Value);
                attributes = [];
                md = default;
            }
            else if (Check(TokenType.LBracket))
            {
                var parsed = ParseAttributes();
                if (!parsed) return parsed.Result;
                attributes = parsed.Value;
            }
            else if (IsModifier(Current().Type))
            {
                var rM = ParseModifier();
                if (!rM) return rM.Result;
                md = rM.Value;
            }
            else if (Check(TokenType.RBraces))
            {
                Advance();
                break;
            }
            else
            {
                return FailCurrent($"unexpected token {TokenText(Current())} in struct body");
            }
        }

        return (StructDecl?)SetLoc(st, start);
    }
}
