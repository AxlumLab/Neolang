using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

namespace Neo.Compiler.Ast;

public enum AstNodeType
{
    Unknown,
    Statement,
    Declaration,
    Type,
    TypeArray,
    TypePointer,
    Expression,
    Initializer,
}

public enum StmtKind
{
    Unknown,
    Error,
    Expression,
    Compound,
    If,
    While,
    For,
    Foreach,
    With,
    Return,
    Break,
    Continue,
    Import,
    Decl,
    Expr,
    Try,
    Catch,
    Throw,
    Initial,
}

public enum ExprKind
{
    Unknown,
    Error,
    NumberLit,
    BoolLit,
    Binary,
    Unary,
    FuncCall,
    MemberAccess,
    Var,
    Cast,
    New,
    StringLit,
    CharLit,
    Ident,
    Null,
    Lambda,
    This,
    Super,
    ArrayLit,
    ByRefArgument,
    Subscript,
    Postfix,
    Cond,
    Comma,
    TypeOf,
    Default,
}

public enum DeclKind
{
    Unknown,
    Error,
    GenericParam,
    Import,
    Var,
    Func,
    Class,
    Field,
    Struct,
    Module,
    Interface,
    Enum,
    TopLevelDecls,
}

public struct AstModifier : IEquatable<AstModifier>
{
    public bool IsAsync;
    public bool IsStatic;
    public bool IsFinal;
    public bool IsConst;
    public bool IsPrivate;
    public bool IsProtected;
    public bool IsInternal;
    public bool IsInline;
    public bool IsVirtual;
    public bool IsOverride;
    public bool IsImpl;

    public bool Equals(AstModifier other) =>
        IsAsync == other.IsAsync &&
        IsStatic == other.IsStatic &&
        IsFinal == other.IsFinal &&
        IsConst == other.IsConst &&
        IsPrivate == other.IsPrivate &&
        IsProtected == other.IsProtected &&
        IsInternal == other.IsInternal &&
        IsInline == other.IsInline &&
        IsVirtual == other.IsVirtual &&
        IsOverride == other.IsOverride &&
        IsImpl == other.IsImpl;

    public override bool Equals(object? obj) => obj is AstModifier other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(IsAsync);
        hash.Add(IsStatic);
        hash.Add(IsFinal);
        hash.Add(IsConst);
        hash.Add(IsPrivate);
        hash.Add(IsProtected);
        hash.Add(IsInternal);
        hash.Add(IsInline);
        hash.Add(IsVirtual);
        hash.Add(IsOverride);
        hash.Add(IsImpl);
        return hash.ToHashCode();
    }

    public static bool operator ==(AstModifier left, AstModifier right) => left.Equals(right);
    public static bool operator !=(AstModifier left, AstModifier right) => !left.Equals(right);
}

public sealed class AttributeNode : IDebugPrintable
{
    public string Name { get; set; } = string.Empty;
    public List<AstExpr> Arguments { get; } = [];

    public void DebugPrint(DebugOutput output)
    {
        output.BeginObject("Attribute");
        output.PrintItem("name", Name);
        output.PrintChildren("arguments", Arguments);
        output.EndObject();
    }
}

public abstract class AstNode(AstNodeType nodeType) : IDebugPrintable
{
    public AstNodeType NodeType { get; } = nodeType;
    public SourceLoc Location { get; set; }

    public virtual void DebugPrint(DebugOutput output)
    {
        output.PrintItem("nodeType", NodeType.ToString());
        output.PrintItem("loc", Location.ToString());
    }
}

public abstract class AstStmt(StmtKind kind) : AstNode(AstNodeType.Statement)
{
    public StmtKind StmtKind { get; } = kind;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.PrintItem("stmtKind", StmtKind.ToString());
    }
}

public abstract class AstExpr(ExprKind kind) : AstNode(AstNodeType.Expression)
{
    public ExprKind ExprKind { get; } = kind;
    internal Range? SourceRange { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.PrintItem("exprKind", ExprKind.ToString());
    }
}

public abstract class AstDecl(DeclKind kind) : AstNode(AstNodeType.Declaration)
{
    public DeclKind DeclKind { get; } = kind;
    public List<AttributeNode> Attributes { get; set; } = [];
    public AstModifier Modifier { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.PrintItem("declKind", DeclKind.ToString());
        if (Attributes.Count > 0)
        {
            output.PrintChildren("attributes", Attributes);
        }
    }
}
