using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private static void CheckOutParameter(FuncDecl function, string name, AstExpr? expressionBody = null)
    {
        void Require(bool assigned, AstNode node)
        {
            if (!assigned) throw Error(node, $"Out parameter {name} must be assigned before this point.");
        }

        bool Arguments(IEnumerable<AstExpr> args, bool assigned)
        {
            bool writes = false;
            foreach (var arg in args)
            {
                if (arg is ByRefArgumentExpr { IsOut: true, Target: AstIdent id } && id.Name == name) writes = true;
                else assigned = Expression(arg, assigned);
            }
            return assigned || writes;
        }

        bool Expression(AstExpr? expr, bool assigned)
        {
            if (assigned || expr == null) return assigned;
            switch (expr)
            {
                case AstIdent id:
                    if (id.Name == name) Require(false, id);
                    return false;
                case BinaryExpr { Op: BinaryOp.Assign, Left: AstIdent lhs } b when lhs.Name == name:
                    Expression(b.Right, false);
                    return true;
                case BinaryExpr b:
                    var left = Expression(b.Left, false);
                    var right = Expression(b.Right, left);
                    return b.Op is BinaryOp.LAnd or BinaryOp.LOr ? left : right;
                case ConditionalExpr c:
                    var condition = Expression(c.CondExpr, false);
                    return Expression(c.TrueExpr, condition) & Expression(c.FalseExpr, condition);
                case CallExpr c: return Arguments(c.CallArgs, Expression(c.FuncTag, false));
                case NewExpr n: return Arguments(n.Arguments, false);
                case SubscriptExpr s: return Arguments(s.Indices, Expression(s.TargetExpr, false));
                case ArrayLiteralExpr a: return Arguments(a.Elements, false);
                case CastExpr c: return Expression(c.ObjectExpr, false);
                case UnaryExpr u: return Expression(u.Operand, false);
                case PostfixExpr p: return Expression(p.TargetExpr, false);
                case MemberAccessExpr m: return Expression(m.ObjectExpr, false);
                case ByRefArgumentExpr r: return Expression(r.Target, false);
                default: return false;
            }
        }

        // A path that throws or returns cannot reach the following statement.
        bool Statement(AstStmt stmt, bool assigned)
        {
            if (assigned) return true;
            switch (stmt)
            {
                case CompoundStmt block:
                    foreach (var child in block.Statements) assigned = Statement(child, assigned);
                    return assigned;
                case ExprStmt e: return Expression(e.Expr, false);
                case DeclStmt { Decl: VarDecl v }: return Expression(v.InitExpr, false);
                case ReturnStmt r:
                    Require(Expression(r.Ret, false), r);
                    return true;
                case ThrowStmt t:
                    Expression(t.Expr, false);
                    return true;
                case IfStmt conditional:
                    bool all = true;
                    foreach (var arm in conditional.ElseIfBranches.Prepend(conditional).Cast<IfStmt>())
                    {
                        assigned = Expression(arm.IfExpr, assigned);
                        all &= Statement(arm.DefaultBranch!, assigned);
                    }
                    return all & (conditional.ElseBranch == null ? assigned : Statement(conditional.ElseBranch, assigned));
                default:
                    throw Error(stmt, $"Cannot prove definite assignment of out parameter {name} across this statement.");
            }
        }

        bool complete = expressionBody != null ? Expression(expressionBody, false) :
            function.FuncBody is {} block && Statement(block, false);
        Require(complete, function);
    }
}
