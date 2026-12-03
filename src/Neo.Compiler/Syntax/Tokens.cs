using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Syntax;

public enum TokenType : byte
{
    Unknown,
    Eof,

    Identifier,
    TypeId,

    Import,
    Inline,
    Final,
    Module,
    Extern,

    Fun,
    If,
    Else,
    For,
    Foreach,
    With,
    While,

    Class,
    Struct,
    Interface,
    Attribute,
    Enum,

    Ctor,
    Dtor,
    Prop,

    Private,
    Protected,
    Async,
    Await,
    Static,
    Virtual,
    Internal,
    Override,
    Impl,

    Var,
    Val,
    Const,

    Add,
    Sub,
    Mul,
    Div,
    Mod,

    IsEqual,

    LBracket,
    RBracket,
    LBraces,
    RBraces,
    LParen,
    RParen,

    CharLit,
    StringLit,
    IntLit,
    HexLit,
    FloatLit,

    True,
    False,
    Null,

    FuncCall,
    Return,

    Comma,
    Dot,
    Colon,
    DoubleColon,
    Semicolon,
    Question,
    Arrow,

    LAnd,
    LOr,
    LNot,

    Eq,
    Neq,
    Lt,
    Gt,
    Le,
    Ge,

    Inc,
    Dec,
    Shl,
    Shr,
    BitAnd,
    BitOr,
    BitXor,
    BitNot,

    Assign,
    AddAssign,
    SubAssign,
    MulAssign,
    DivAssign,
    ModAssign,
    ShlAssign,
    ShrAssign,
    AndAssign,
    OrAssign,
    XorAssign,

    Try,
    Catch,
    Finally,
    Throw,
    Break,
    Continue,
    New,
    Cast,
    This,
    Super,
    TypeOf,
    Default,
}

public readonly record struct Token(TokenType Type, string Value, int Line, int Cursor)
{
    internal int StartOffset { get; init; }
    internal int EndOffset { get; init; }

    public static readonly Token Invalid = new(TokenType.Unknown, string.Empty, 0, 0);

    private static readonly Dictionary<string, TokenType> Keywords = new(StringComparer.Ordinal)
    {
        ["var"] = TokenType.Var,
        ["val"] = TokenType.Val,
        ["fun"] = TokenType.Fun,
        ["class"] = TokenType.Class,
        ["struct"] = TokenType.Struct,
        ["import"] = TokenType.Import,
        ["module"] = TokenType.Module,
        ["const"] = TokenType.Const,
        ["ctor"] = TokenType.Ctor,
        ["dtor"] = TokenType.Dtor,
        ["private"] = TokenType.Private,
        ["protected"] = TokenType.Protected,
        ["async"] = TokenType.Async,
        ["await"] = TokenType.Await,
        ["static"] = TokenType.Static,
        ["internal"] = TokenType.Internal,
        ["override"] = TokenType.Override,
        ["impl"] = TokenType.Impl,
        ["if"] = TokenType.If,
        ["else"] = TokenType.Else,
        ["inline"] = TokenType.Inline,
        ["while"] = TokenType.While,
        ["for"] = TokenType.For,
        ["foreach"] = TokenType.Foreach,
        ["with"] = TokenType.With,
        ["interface"] = TokenType.Interface,
        ["virtual"] = TokenType.Virtual,
        ["enum"] = TokenType.Enum,
        ["false"] = TokenType.False,
        ["true"] = TokenType.True,
        ["null"] = TokenType.Null,
        ["prop"] = TokenType.Prop,
        ["try"] = TokenType.Try,
        ["catch"] = TokenType.Catch,
        ["finally"] = TokenType.Finally,
        ["throw"] = TokenType.Throw,
        ["continue"] = TokenType.Continue,
        ["break"] = TokenType.Break,
        ["new"] = TokenType.New,
        ["extern"] = TokenType.Extern,
        ["final"] = TokenType.Final,
        ["super"] = TokenType.Super,
        ["this"] = TokenType.This,
        ["typeof"] = TokenType.TypeOf,
        ["default"] = TokenType.Default,
        ["cast"] = TokenType.Cast,
        ["return"] = TokenType.Return,
    };

    public static TokenType CheckIdentifier(string text)
        => Keywords.GetValueOrDefault(text, TokenType.Unknown);

    public static string TypeString(TokenType type) => type switch
    {
        TokenType.Eof => "EOF",
        _ => type.ToString(),
    };

    public string TypeName => TypeString(Type);

    public SourceLoc Location(NeoSourceFile? file = null) => new(Line, Cursor, file);

    public override string ToString() => $"{{ {TypeName} : {Value} }}";
}
