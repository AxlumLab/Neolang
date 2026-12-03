using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Syntax;

public sealed partial class Parser
{
    private Expected<CompoundStmt?> ParseScope()
    {
        if (!Check(TokenType.LBraces))
        {
            return null;
        }
        var scopeStart = Current();
        Advance(); // eat '{'
        var start = Current();
        var compound = new CompoundStmt();

        while (true)
        {
            if (Check(TokenType.RBraces))
            {
                Advance(); // eat '}'
                break;
            }

            var stmtStart = Current();
            if (stmtStart.Type == TokenType.Eof)
            {
                Diagnostics.Hint(scopeStart.Location(args.File), "insert '}' to match this opening brace");
                return Result.Failure("expected '}' to close scope", Diagnostics, scopeStart, args.File);
            }

            var r = ParseStmt();
            if (!r)
            {
                SynchronizeStmt();
                if (Current() == stmtStart && !Check(TokenType.Eof))
                {
                    Advance();
                }
                compound.Statements.Add(MakeErrorStmt(stmtStart));
                if (ShouldAbort())
                {
                    return r.Result;
                }
                continue;
            }

            if (r.Value is null)
            {
                SynchronizeStmt();
                if (Current() == stmtStart && !Check(TokenType.Eof))
                {
                    Advance();
                }
                compound.Statements.Add(MakeErrorStmt(stmtStart));
                if (ShouldAbort())
                {
                    return Result.Failure("too many errors, aborting parse");
                }
                continue;
            }

            compound.Statements.Add(r.Value);
        }

        return (CompoundStmt?)SetLoc(compound, start);
    }

    private Expected<AstStmt?> ParseStmt()
    {
        var start = Current();

        bool IsStmtRecoveryBoundary() =>
            Current().Type is TokenType.RBraces or TokenType.Eof or TokenType.If or TokenType.While or
                TokenType.For or TokenType.Return or TokenType.Continue or TokenType.Try or TokenType.Throw or
                TokenType.Break or TokenType.Val or TokenType.Var or TokenType.Fun or TokenType.Class or
                TokenType.Struct or TokenType.Interface or TokenType.Enum or TokenType.Module
            || IsModifier(Current().Type);

        if (Check(TokenType.RBraces) || Check(TokenType.Eof))
        {
            return null;
        }

        switch (Current().Type)
        {
            case TokenType.If:
            {
                var rIf = ParseIfStmt();
                if (!rIf) return rIf.Result;
                return rIf.Value;
            }
            case TokenType.While:
            {
                var rWhile = ParseWhileStmt();
                if (!rWhile) return rWhile.Result;
                return rWhile.Value;
            }
            case TokenType.Async when Peek().Type == TokenType.With:
            case TokenType.With:
                return ParseWith();
            case TokenType.Foreach:
                return ParseForeach();
            case TokenType.For:
            {
                var rFor = ParseForStmt();
                if (!rFor) return rFor.Result;
                return rFor.Value;
            }
            case TokenType.Return:
            {
                var rRtn = ParseReturnStmt();
                if (!rRtn) return rRtn.Result;
                return rRtn.Value;
            }
            case TokenType.Continue:
            {
                Advance();
                if (!ConsumeStatementEnd())
                {
                    return FailCurrent("expected ';' after continue statement");
                }
                return SetLoc(new ContinueStmt(), start);
            }
            case TokenType.Try:
            {
                var rTry = ParseTryCatch();
                if (!rTry) return rTry.Result;
                return rTry.Value;
            }
            case TokenType.Throw:
            {
                Advance();
                if (ConsumeStatementEnd())
                {
                    return SetLoc(new ThrowStmt(), start);
                }
                var rTro = ParseExpr();
                if (!rTro) return rTro.Result;
                if (!ConsumeStatementEnd())
                {
                    var errTok = (Check(TokenType.RBraces) || Check(TokenType.Eof)) ? Previous() : Current();
                    Diagnostics.Error(errTok.Location(args.File), "expected ';' after throw statement");
                    if (!Check(TokenType.RBraces) && !Check(TokenType.Eof))
                    {
                        SynchronizeStmt();
                    }
                    return SetLoc(new ThrowStmt(rTro.Value), start);
                }
                return SetLoc(new ThrowStmt(rTro.Value), start);
            }
            case TokenType.Break:
            {
                Advance();
                if (!ConsumeStatementEnd())
                {
                    return FailCurrent("expected ';' after break statement");
                }
                return SetLoc(new BreakStmt(), start);
            }
            default:
            {
                var rDecl = ParseDecl();
                if (!rDecl) return rDecl.Result;
                if (rDecl.Value is not null)
                {
                    return SetLoc(new DeclStmt(rDecl.Value), start);
                }

                var rTypedDecl = ParseTypedVarDecl();
                if (!rTypedDecl) return rTypedDecl.Result;
                if (rTypedDecl.Value is not null)
                {
                    return SetLoc(new DeclStmt(rTypedDecl.Value), start);
                }

                var rExpr = ParseExpr();
                if (!rExpr) return rExpr.Result;
                if (rExpr.Value.ExprKind == ExprKind.Error)
                {
                    SynchronizeStmt();
                    return SetLoc(new ErrorStmt(), start);
                }
                if (!ConsumeStatementEnd())
                {
                    var errTok = (Check(TokenType.RBraces) || Check(TokenType.Eof)) ? Previous() : Current();
                    Diagnostics.Error(errTok.Location(args.File), "expected ';' after expression statement");
                    if (!IsStmtRecoveryBoundary())
                    {
                        SynchronizeStmt();
                    }
                    return SetLoc(new ExprStmt(rExpr.Value), start);
                }
                return SetLoc(new ExprStmt(rExpr.Value), start);
            }
        }
    }

    private Expected<AstStmt?> ParseWith()
    {
        var start = Current();
        Advance();
        bool isAsync = start.Type == TokenType.Async;
        if (isAsync) Advance();
        bool block = Check(TokenType.LParen);
        if (block) Advance();
        VarDecl? binding = null;
        AstExpr resource;
        if (Check(TokenType.Val) || Check(TokenType.Var))
        {
            var decl = ParseVarDecl(false);
            if (!decl) return decl.Result;
            binding = decl.Value;
            if (binding?.InitExpr == null) return FailCurrent("with requires an initialized resource");
            resource = binding.InitExpr;
        }
        else
        {
            var expr = ParseExpr();
            if (!expr) return expr.Result;
            resource = expr.Value;
        }
        CompoundStmt? body = null;
        if (block)
        {
            if (!Check(TokenType.RParen)) return ExpectedToken("')'", "with");
            Advance();
            if (!Check(TokenType.LBraces)) return ExpectedToken("'{'", "with body");
            var parsed = ParseScope();
            if (!parsed) return parsed.Result;
            body = parsed.Value;
        }
        else if (!ConsumeStatementEnd()) return ExpectedToken("end of statement", "with");
        return SetLoc(new WithStmt(binding, resource, body, isAsync), start);
    }

    private Expected<AstStmt?> ParseForeach()
    {
        var start = Current();
        Advance();
        if (!Check(TokenType.LParen)) return ExpectedToken("'('", "foreach");
        Advance();
        if (!Check(TokenType.Var) && !Check(TokenType.Val)) return ExpectedToken("var or val", "foreach");
        bool readOnly = Check(TokenType.Val);
        Advance();
        if (!Check(TokenType.Identifier)) return ExpectedToken("iteration variable", "foreach");
        var variable = SetLoc(new VarDecl(Current().Value) { IsReadOnly = readOnly }, Current());
        Advance();
        if (!Check(TokenType.Identifier) || Current().Value != "in") return ExpectedToken("'in'", "foreach");
        Advance();
        var source = ParseExpr();
        if (!source) return source.Result;
        if (!Check(TokenType.RParen)) return ExpectedToken("')'", "foreach");
        Advance();
        if (!Check(TokenType.LBraces)) return ExpectedToken("'{'", "foreach body");
        var body = ParseScope();
        if (!body) return body.Result;
        return SetLoc(new ForeachStmt(new DeclStmt(variable), source.Value) { Body = body.Value }, start);
    }

    private Expected<IfStmt?> ParseIfStmt(bool onlyIf = false)
    {
        var start = Current();
        if (!Check(TokenType.If)) return null;
        Advance();

        if (!Check(TokenType.LParen))
        {
            return ExpectedToken("'('", "if condition");
        }

        var stmt = new IfStmt();
        Advance(); // Skip '('

        var rE = ParseExpr();
        if (!rE) return rE.Result;
        stmt.IfExpr = rE.Value;

        if (!Check(TokenType.RParen))
        {
            return ExpectedToken("')'", "if condition");
        }
        Advance(); // Skip ')'

        if (Check(TokenType.LBraces))
        {
            var rS = ParseScope();
            if (!rS) return rS.Result;
            stmt.DefaultBranch = rS.Value;
        }
        else
        {
            var rB = ParseStmt();
            if (!rB) return rB.Result;
            stmt.DefaultBranch = rB.Value;
        }

        if (onlyIf)
        {
            return (IfStmt?)SetLoc(stmt, start);
        }

        while (Check(TokenType.Else))
        {
            Advance(); // Skip 'else'
            if (Check(TokenType.If))
            {
                var rN = ParseIfStmt(onlyIf: true);
                if (!rN) return rN.Result;
                if (rN.Value is not null) stmt.ElseIfBranches.Add(rN.Value);
            }
            else if (Check(TokenType.LBraces))
            {
                var rS = ParseScope();
                if (!rS) return rS.Result;
                stmt.ElseBranch = rS.Value;
                break;
            }
            else
            {
                var rB = ParseStmt();
                if (!rB) return rB.Result;
                stmt.ElseBranch = rB.Value;
                break;
            }
        }

        return (IfStmt?)SetLoc(stmt, start);
    }

    private Expected<ReturnStmt?> ParseReturnStmt()
    {
        var start = Current();
        if (!Check(TokenType.Return)) return null;
        Advance();

        var stmt = new ReturnStmt();
        if (!Check(TokenType.Semicolon) && !AtImplicitTerminator())
        {
            var rE = ParseExpr();
            if (!rE) return rE.Result;
            stmt.Ret = rE.Value;
        }

        if (!ConsumeStatementEnd())
        {
            var errTok = (Check(TokenType.RBraces) || Check(TokenType.Eof)) ? Previous() : Current();
            Diagnostics.Error(errTok.Location(args.File), "expected ';' after return statement");
            if (!Check(TokenType.RBraces) && !Check(TokenType.Eof))
            {
                SynchronizeStmt();
            }
            return (ReturnStmt?)SetLoc(stmt, start);
        }

        return (ReturnStmt?)SetLoc(stmt, start);
    }

    private Expected<TryStmt?> ParseTryCatch()
    {
        var start = Current();
        if (!Check(TokenType.Try) || !Expect(TokenType.LBraces))
        {
            return null;
        }
        Advance(); // Skip 'try'

        var rS = ParseScope();
        if (!rS) return rS.Result;
        var stmt = new TryStmt(rS.Value);

        void SyncCatch()
        {
            while (!Check(TokenType.Eof))
            {
                if (Check(TokenType.Catch) || Check(TokenType.Finally) || Check(TokenType.LBraces) || Check(TokenType.RBraces))
                {
                    return;
                }
                Advance();
            }
        }

        if (!Check(TokenType.Catch) && !Check(TokenType.Finally))
        {
            return FailCurrent("try statement requires at least one catch handler");
        }

        while (Check(TokenType.Catch))
        {
            Advance(); // Skip 'catch'
            var handler = new CatchClause { Location = Current().Location(args.File) };

            if (Check(TokenType.LParen))
            {
                var rArgs = ParseFuncArgs();
                if (!rArgs)
                {
                    SyncCatch();
                    if (!Check(TokenType.LBraces))
                    {
                        Diagnostics.Error(Current().Location(args.File), "catch handler declaration is invalid");
                        continue;
                    }
                }
                else
                {
                    if (rArgs.Value.Count != 1)
                    {
                        Diagnostics.Error(Current().Location(args.File), "catch handler only supports a single exception type");
                    }
                    else
                    {
                        handler.VarName = rArgs.Value[0].Name;
                        handler.ErrorType = rArgs.Value[0].Type;
                    }
                }
            }

            if (!Check(TokenType.LBraces))
            {
                Diagnostics.Error(Current().Location(args.File), "expected '{' to start catch body");
                SyncCatch();
                continue;
            }

            var rSh = ParseScope();
            if (!rSh) return rSh.Result;
            handler.HandlerBody = rSh.Value;
            stmt.Handlers.Add(handler);
        }

        if (Check(TokenType.Finally))
        {
            Advance(); // Skip 'finally'
            if (!Check(TokenType.LBraces))
            {
                return ExpectedToken("'{'", "finally block");
            }
            var rFinally = ParseScope();
            if (!rFinally) return rFinally.Result;
            stmt.FinallyBody = rFinally.Value;
        }

        return (TryStmt?)SetLoc(stmt, start);
    }

    private Expected<ForStmt?> ParseForStmt()
    {
        var start = Current();
        if (!Check(TokenType.For)) return null;
        Advance();

        var stmt = new ForStmt();

        if (Check(TokenType.LParen))
        {
            Advance(); // Skip '('
            if (!Check(TokenType.Semicolon))
            {
                var rVar = ParseVarDecl(false);
                if (!rVar) return rVar.Result;
                if (rVar.Value is not null)
                {
                    stmt.DeclVar = rVar.Value;
                }
                else
                {
                    var rColonVar = ParseColonVarDecl(false);
                    if (!rColonVar) return rColonVar.Result;
                    if (rColonVar.Value is not null)
                    {
                        stmt.DeclVar = rColonVar.Value;
                    }
                    else
                    {
                        var rTypedVar = ParseTypedVarDecl(false);
                        if (!rTypedVar) return rTypedVar.Result;
                        if (rTypedVar.Value is not null)
                        {
                            stmt.DeclVar = rTypedVar.Value;
                        }
                        else
                        {
                            return FailCurrent("for-loop initializer must be a variable declaration");
                        }
                    }
                }
            }

            if (!Check(TokenType.Semicolon)) return ExpectedToken("';'", "for-loop initializer");
            Advance();

            if (!Check(TokenType.Semicolon))
            {
                var rExpr = ParseExpr();
                if (!rExpr) return rExpr.Result;
                stmt.Cond = rExpr.Value;
            }

            if (!Check(TokenType.Semicolon)) return ExpectedToken("';'", "for-loop condition");
            Advance();

            if (!Check(TokenType.RParen))
            {
                var rUpdate = ParseExpr();
                if (!rUpdate) return rUpdate.Result;
                stmt.Update = rUpdate.Value;
            }

            if (!Check(TokenType.RParen)) return ExpectedToken("')'", "for-loop update");
            Advance();

            if (Check(TokenType.LBraces))
            {
                var rScp = ParseScope();
                if (!rScp) return rScp.Result;
                stmt.Body = rScp.Value;
            }
            else
            {
                var rB = ParseStmt();
                if (!rB) return rB.Result;
                stmt.Body = rB.Value;
            }
        }
        else if (Check(TokenType.LBraces))
        {
            var rScp = ParseScope();
            if (!rScp) return rScp.Result;
            stmt.Body = rScp.Value;
        }
        else
        {
            return ExpectedToken("'(' or '{'", "for statement");
        }

        return (ForStmt?)SetLoc(stmt, start);
    }

    private Expected<WhileStmt?> ParseWhileStmt()
    {
        var start = Current();
        if (!Check(TokenType.While)) return null;
        Advance();

        var stmt = new WhileStmt();

        if (Check(TokenType.LParen))
        {
            Advance();
            var rExpr = ParseExpr();
            if (!rExpr) return rExpr.Result;
            stmt.Condition = rExpr.Value;

            if (!Check(TokenType.RParen)) return ExpectedToken("')'", "while condition");
            Advance();

            if (Check(TokenType.LBraces))
            {
                var rScp = ParseScope();
                if (!rScp) return rScp.Result;
                stmt.Body = rScp.Value;
            }
            else
            {
                var rB = ParseStmt();
                if (!rB) return rB.Result;
                stmt.Body = rB.Value;
            }
        }
        else if (Check(TokenType.LBraces))
        {
            var rScp = ParseScope();
            if (!rScp) return rScp.Result;
            stmt.Body = rScp.Value;
        }
        else
        {
            return ExpectedToken("'(' or '{'", "while statement");
        }

        return (WhileStmt?)SetLoc(stmt, start);
    }
}
