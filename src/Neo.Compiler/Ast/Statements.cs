using Neo.Compiler.Syntax;

namespace Neo.Compiler.Ast;

public sealed class CompoundStmt(List<AstStmt>? statements = null) : AstStmt(StmtKind.Compound)
{
    public List<AstStmt> Statements { get; set; } = statements ?? [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("CompoundStmt");
        output.PrintChildren("statements", Statements);
        output.EndObject();
    }
}

public sealed class IfStmt(AstExpr? ifExpr = null, AstStmt? defaultBranch = null, AstStmt? elseBranch = null)
    : AstStmt(StmtKind.If)
{
    public AstExpr? IfExpr { get; set; } = ifExpr;
    public AstStmt? DefaultBranch { get; set; } = defaultBranch;
    public List<AstStmt> ElseIfBranches { get; } = [];
    public AstStmt? ElseBranch { get; set; } = elseBranch;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("IfStmt");
        output.PrintChild("condition", IfExpr);
        output.PrintChild("then", DefaultBranch);
        output.PrintChildren("elseIf", ElseIfBranches);
        output.PrintChild("else", ElseBranch);
        output.EndObject();
    }
}

public sealed class WhileStmt(AstExpr? condition = null, AstStmt? body = null) : AstStmt(StmtKind.While)
{
    public AstExpr? Condition { get; set; } = condition;
    public AstStmt? Body { get; set; } = body;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("WhileStmt");
        output.PrintChild("condition", Condition);
        output.PrintChild("body", Body);
        output.EndObject();
    }
}

public sealed class ForStmt(VarDecl? declVar = null, AstExpr? cond = null, AstExpr? update = null, AstStmt? body = null)
    : AstStmt(StmtKind.For)
{
    public VarDecl? DeclVar { get; set; } = declVar;
    public AstExpr? Cond { get; set; } = cond;
    public AstExpr? Update { get; set; } = update;
    public AstStmt? Body { get; set; } = body;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ForStmt");
        output.PrintChild("init", DeclVar);
        output.PrintChild("cond", Cond);
        output.PrintChild("update", Update);
        output.PrintChild("body", Body);
        output.EndObject();
    }
}

public sealed class ForeachStmt(AstStmt? declaration = null, AstExpr? obj = null) : AstStmt(StmtKind.Foreach)
{
    public AstStmt? Body { get; set; }
    public AstStmt? Declaration { get; set; } = declaration;
    public AstExpr? Object { get; set; } = obj;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ForeachStmt");
        output.PrintChild("declaration", Declaration);
        output.PrintChild("object", Object);
        output.PrintChild("body", Body);
        output.EndObject();
    }
}

public sealed class ReturnStmt(AstExpr? ret = null) : AstStmt(StmtKind.Return)
{
    public AstExpr? Ret { get; set; } = ret;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ReturnStmt");
        output.PrintChild("value", Ret);
        output.EndObject();
    }
}

public sealed class BreakStmt() : AstStmt(StmtKind.Break)
{
    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("BreakStmt");
        output.EndObject();
    }
}

public sealed class ContinueStmt() : AstStmt(StmtKind.Continue)
{
    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ContinueStmt");
        output.EndObject();
    }
}

public sealed class CatchClause(string varName = "", AstTypeNode? errorType = null, AstStmt? handlerBody = null)
    : AstNode(AstNodeType.Statement)
{
    public string VarName { get; set; } = varName;
    public AstTypeNode? ErrorType { get; set; } = errorType;
    public AstStmt? HandlerBody { get; set; } = handlerBody;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("CatchClause");
        output.PrintItem("varName", VarName);
        output.PrintChild("errorType", ErrorType);
        output.PrintChild("body", HandlerBody);
        output.EndObject();
    }
}

public sealed class TryStmt(AstStmt? body = null) : AstStmt(StmtKind.Try)
{
    public AstStmt? Body { get; set; } = body;
    public List<CatchClause> Handlers { get; } = [];
    public AstStmt? FinallyBody { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("TryStmt");
        output.PrintChild("body", Body);
        output.PrintChildren("handlers", Handlers);
        output.PrintChild("finally", FinallyBody);
        output.EndObject();
    }
}

public sealed class ThrowStmt(AstExpr? expr = null) : AstStmt(StmtKind.Throw)
{
    public AstExpr? Expr { get; set; } = expr;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ThrowStmt");
        output.PrintChild("expr", Expr);
        output.EndObject();
    }
}

public sealed class ImportStmt(string moduleName) : AstStmt(StmtKind.Import)
{
    public string ModuleName { get; } = moduleName;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ImportStmt");
        output.PrintItem("module", ModuleName);
        output.EndObject();
    }
}

public sealed class DeclStmt(AstDecl? decl = null) : AstStmt(StmtKind.Decl)
{
    public AstDecl? Decl { get; set; } = decl;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("DeclStmt");
        output.PrintChild("decl", Decl);
        output.EndObject();
    }
}

public sealed class ExprStmt(AstExpr? expr = null) : AstStmt(StmtKind.Expr)
{
    public AstExpr? Expr { get; set; } = expr;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ExprStmt");
        output.PrintChild("expr", Expr);
        output.EndObject();
    }
}

public sealed class ErrorStmt() : AstStmt(StmtKind.Error)
{
    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ErrorStmt");
        output.EndObject();
    }
}

public sealed class InitialStmt() : AstNode(AstNodeType.Initializer)
{
    public List<AstExpr> InitialStmts { get; } = [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("InitialStmt");
        output.PrintChildren("items", InitialStmts);
        output.EndObject();
    }
}

public sealed class WithStmt(VarDecl? binding, AstExpr resource, CompoundStmt? body, bool isAsync = false) : AstStmt(StmtKind.With)
{
    public bool IsAsync { get; } = isAsync;
    public VarDecl? Binding { get; } = binding;
    public AstExpr Resource { get; } = resource;
    public CompoundStmt? Body { get; } = body;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject(IsAsync ? "AsyncWithStmt" : "WithStmt");
        output.PrintChild("binding", Binding);
        if (Binding == null) output.PrintChild("resource", Resource);
        output.PrintChild("body", Body);
        output.EndObject();
    }
}
