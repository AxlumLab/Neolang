using System.Globalization;
using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

namespace Neo.Compiler.Ast;

public sealed class TypeOfExpr(AstTypeNode type) : AstExpr(ExprKind.TypeOf)
{
    public AstTypeNode Type { get; } = type;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.PrintChild("type", Type);
    }
}

public sealed class DefaultExpr(AstTypeNode type) : AstExpr(ExprKind.Default)
{
    public AstTypeNode Type { get; } = type;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.PrintChild("type", Type);
    }
}

public sealed class AstIdent(string name = "") : AstExpr(ExprKind.Ident)
{
    public string Name { get; set; } = name;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("Ident");
        output.PrintItem("name", Name);
        output.EndObject();
    }
}

public sealed class ErrorExpr() : AstExpr(ExprKind.Error)
{
    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ErrorExpr");
        output.EndObject();
    }
}

public enum LiteralType : byte
{
    Unknown,
    U8,
    U16,
    U32,
    U64,
    I8,
    I16,
    I32,
    I64,
    F32,
    F64,
    F128,
    Bool,
}

public sealed class NumberLiteralExpr : AstExpr
{
    public LiteralType LiteralType { get; private set; }
    public object Value { get; private set; }

    private NumberLiteralExpr(LiteralType literalType, object value) : base(ExprKind.NumberLit)
    {
        LiteralType = literalType;
        Value = value;
    }

    public static NumberLiteralExpr FromByte(byte v) => new(LiteralType.U8, v);
    public static NumberLiteralExpr FromUInt16(ushort v) => new(LiteralType.U16, v);
    public static NumberLiteralExpr FromUInt32(uint v) => new(LiteralType.U32, v);
    public static NumberLiteralExpr FromUInt64(ulong v) => new(LiteralType.U64, v);
    public static NumberLiteralExpr FromSByte(sbyte v) => new(LiteralType.I8, v);
    public static NumberLiteralExpr FromInt16(short v) => new(LiteralType.I16, v);
    public static NumberLiteralExpr FromInt32(int v) => new(LiteralType.I32, v);
    public static NumberLiteralExpr FromInt64(long v) => new(LiteralType.I64, v);
    public static NumberLiteralExpr FromSingle(float v) => new(LiteralType.F32, v);
    public static NumberLiteralExpr FromDouble(double v) => new(LiteralType.F64, v);
    public static NumberLiteralExpr FromDecimal(decimal v) => new(LiteralType.F128, v);

    public string GetNumberString() => LiteralType switch
    {
        LiteralType.F32 => ((float)Value).ToString(CultureInfo.InvariantCulture),
        LiteralType.F64 => ((double)Value).ToString(CultureInfo.InvariantCulture),
        LiteralType.F128 => ((decimal)Value).ToString(CultureInfo.InvariantCulture),
        LiteralType.Unknown or LiteralType.Bool => string.Empty,
        _ => Value.ToString() ?? string.Empty,
    };

    public static Expected<NumberLiteralExpr> ParseFloatToken(string num)
    {
        var lower = num.ToLowerInvariant();
        var ty = LiteralType.F64;
        var numStr = lower;

        if (numStr.EndsWith('f'))
        {
            ty = LiteralType.F32;
            numStr = numStr[..^1];
        }
        else if (numStr.EndsWith('l'))
        {
            ty = LiteralType.F128;
            numStr = numStr[..^1];
        }

        numStr = string.Concat(numStr.Where(c => !char.IsWhiteSpace(c)));

        try
        {
            return ty switch
            {
                LiteralType.F32 => FromSingle(float.Parse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture)),
                LiteralType.F64 => FromDouble(double.Parse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture)),
                LiteralType.F128 => FromDecimal(decimal.Parse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture)),
                _ => Result.Failure("Unknown float literal type"),
            };
        }
        catch (Exception ex)
        {
            return Result.Failure($"Invalid float literal: {ex.Message}");
        }
    }

    public static Expected<NumberLiteralExpr> ParseNumberToken(string txt)
    {
        int cut = txt.Length;
        while (cut > 0 && txt[cut - 1] is 'u' or 'U' or 'l' or 'L') cut--;
        var suffix = txt[cut..].ToLowerInvariant();
        if (suffix is not ("" or "u" or "l" or "ll" or "ul" or "lu" or "ull" or "llu"))
            return Result.Failure($"Invalid integer suffix: {txt}");
        bool isUnsigned = suffix.Contains('u');
        bool isLong = suffix.Contains('l');
        var num = txt[..cut];

        int numberBase = 10;
        if (num.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            numberBase = 16;
            num = num[2..];
        }
        else if (num.StartsWith('0') && num.Length > 1)
        {
            numberBase = 8;
            num = num[1..];
        }

        ulong val;
        try
        {
            val = Convert.ToUInt64(num, numberBase);
        }
        catch
        {
            return Result.Failure($"Invalid integer literal: {txt}");
        }

        bool unsigned = isUnsigned || numberBase != 10;
        if (!unsigned && val > long.MaxValue)
            return Result.Failure($"Signed integer literal out of range: {txt}");
        var ty = unsigned
            ? (isLong || val > uint.MaxValue ? LiteralType.U64 : LiteralType.U32)
            : (isLong || val > int.MaxValue ? LiteralType.I64 : LiteralType.I32);

        return ty switch
        {
            LiteralType.I32 => FromInt32((int)val),
            LiteralType.I64 => FromInt64((long)val),
            LiteralType.U32 => FromUInt32((uint)val),
            LiteralType.U64 => FromUInt64(val),
            _ => Result.Failure("Unknown literal type"),
        };
    }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("NumberLiteral");
        output.PrintItem("type", LiteralType.ToString().ToLowerInvariant());
        output.PrintItem("value", GetNumberString());
        output.EndObject();
    }
}

public sealed class StringLiteralExpr(string value = "") : AstExpr(ExprKind.StringLit)
{
    public string Value { get; set; } = value;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("StringLiteralExpr");
        output.PrintItem("value", Value);
        output.EndObject();
    }
}

public sealed class CharLiteralExpr(char value = '\0') : AstExpr(ExprKind.CharLit)
{
    public char Value { get; set; } = value;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("CharLiteralExpr");
        output.PrintItem("value", Value.ToString());
        output.EndObject();
    }
}

public sealed class BoolLiteralExpr(bool value) : AstExpr(ExprKind.BoolLit)
{
    public bool Value { get; set; } = value;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("BoolLiteralExpr");
        output.PrintItem("value", Value ? "true" : "false");
        output.EndObject();
    }
}

public enum BinaryOp
{
    Unknown,
    Add,
    Sub,
    Mul,
    Div,
    Mod,
    Eq,
    Neq,
    Lt,
    Le,
    Gt,
    Ge,
    BitAnd,
    BitOr,
    BitXor,
    Shl,
    Shr,
    LAnd,
    LOr,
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
    Comma,
}

public sealed class BinaryExpr(BinaryOp op, AstExpr left, AstExpr right) : AstExpr(ExprKind.Binary)
{
    public BinaryOp Op { get; } = op;
    public AstExpr Left { get; set; } = left;
    public AstExpr Right { get; set; } = right;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("BinaryExpr");
        output.PrintItem("op", Op.ToString());
        output.PrintChild("left", Left);
        output.PrintChild("right", Right);
        output.EndObject();
    }
}

public enum UnaryOp
{
    Unknown,
    Await,
    Plus,
    Minus,
    Bang,
    Tilde,
    PrePlus,
    PreMinus,
    Amp,
    Star,
    Cast,
}

public sealed class UnaryExpr(UnaryOp op, AstExpr operand) : AstExpr(ExprKind.Unary)
{
    public UnaryOp Op { get; set; } = op;
    public AstExpr Operand { get; set; } = operand;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("UnaryExpr");
        output.PrintItem("op", Op.ToString());
        output.PrintChild("operand", Operand);
        output.EndObject();
    }
}

public sealed class ByRefArgumentExpr(AstExpr target, bool isOut) : AstExpr(ExprKind.ByRefArgument)
{
    public AstExpr Target { get; } = target;
    public bool IsOut { get; } = isOut;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.PrintItem("mode", IsOut ? "out" : "ref");
        output.PrintChild("target", Target);
    }
}

public sealed class CallExpr(AstExpr? funcTag = null, List<AstExpr>? args = null) : AstExpr(ExprKind.FuncCall)
{
    public AstExpr? FuncTag { get; set; } = funcTag;
    public List<AstTypeNode> TypeArguments { get; } = [];
    public List<AstExpr> CallArgs { get; set; } = args ?? [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("CallExpr");
        output.PrintChild("funcTag", FuncTag);
        if (TypeArguments.Count > 0) output.PrintChildren("typeArguments", TypeArguments);
        output.PrintChildren("args", CallArgs);
        output.EndObject();
    }
}

public sealed class MemberAccessExpr(AstExpr? objectExpr = null, string member = "") : AstExpr(ExprKind.MemberAccess)
{
    public AstExpr? ObjectExpr { get; set; } = objectExpr;
    public string Member { get; set; } = member;
    public Neo.Compiler.Diagnose.SourceLoc MemberLocation { get; set; }
    public bool IsUnsafeAccess { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("MemberAccessExpr");
        output.PrintChild("object", ObjectExpr);
        output.PrintItem("member", Member);
        output.EndObject();
    }
}

public sealed class ArrayLiteralExpr(List<AstExpr>? elements = null) : AstExpr(ExprKind.ArrayLit)
{
    public List<AstExpr> Elements { get; set; } = elements ?? [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ArrayLiteralExpr");
        output.PrintChildren("elements", Elements);
        output.EndObject();
    }
}

public sealed class VariableRefExpr(string variableName = "") : AstExpr(ExprKind.Var)
{
    public string VariableName { get; set; } = variableName;
    public bool MoveVariable { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("VariableRefExpr");
        output.PrintItem("name", VariableName);
        output.EndObject();
    }
}

public sealed class CastExpr(AstExpr? objectExpr = null, AstTypeNode? castTo = null) : AstExpr(ExprKind.Cast)
{
    public AstTypeNode? CastTo { get; set; } = castTo;
    public AstExpr? ObjectExpr { get; set; } = objectExpr;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("CastExpr");
        output.PrintChild("castTo", CastTo);
        output.PrintChild("object", ObjectExpr);
        output.EndObject();
    }
}

public sealed class NewExpr(AstTypeNode? type = null, List<AstExpr>? arguments = null) : AstExpr(ExprKind.New)
{
    public AstTypeNode? Type { get; set; } = type;
    public List<AstExpr> Arguments { get; set; } = arguments ?? [];
    public bool IsStackAlloc { get; set; }
    public bool IsArrayAllocation { get; init; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject(IsArrayAllocation ? "NewArrayExpr" : "NewExpr");
        output.PrintChild("type", Type);
        output.PrintChildren("arguments", Arguments);
        output.EndObject();
    }
}

public sealed class NullExpr() : AstExpr(ExprKind.Null)
{
    public static NullExpr Instance { get; } = new();

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("NullExpr");
        output.EndObject();
    }
}

public sealed class ThisExpr() : AstExpr(ExprKind.This)
{
    public static ThisExpr Instance { get; } = new();

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ThisExpr");
        output.EndObject();
    }
}

public sealed class SuperExpr() : AstExpr(ExprKind.Super)
{
    public static SuperExpr Instance { get; } = new();

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("SuperExpr");
        output.EndObject();
    }
}

public sealed class LambdaFuncExpr(FuncDecl? function = null) : AstExpr(ExprKind.Lambda)
{
    public FuncDecl? Function { get; set; } = function;

    public AstExpr? ExpressionBody { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("LambdaFuncExpr");
        output.PrintChild("function", Function);
        output.PrintChild("expressionBody", ExpressionBody);
        output.EndObject();
    }
}

public sealed class SubscriptExpr : AstExpr
{
    public AstExpr? TargetExpr { get; set; }
    public List<AstExpr> Indices { get; } = [];
    public AstExpr? IndexExpr
    {
        get => Indices.FirstOrDefault();
        set
        {
            if (value == null) Indices.Clear();
            else if (Indices.Count == 0) Indices.Add(value);
            else Indices[0] = value;
        }
    }

    public SubscriptExpr(AstExpr? indexExpr = null, AstExpr? targetExpr = null) : base(ExprKind.Subscript)
    {
        IndexExpr = indexExpr;
        TargetExpr = targetExpr;
    }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("SubscriptExpr");
        output.PrintChild("target", TargetExpr);
        output.PrintChildren("indices", Indices);
        output.EndObject();
    }
}

public enum PostPrefixOp : byte
{
    Unknown,
    Inc,
    Dec,
}

public sealed class PostfixExpr(PostPrefixOp op = PostPrefixOp.Unknown, AstExpr? targetExpr = null)
    : AstExpr(ExprKind.Postfix)
{
    public PostPrefixOp Op { get; set; } = op;
    public AstExpr? TargetExpr { get; set; } = targetExpr;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("PostfixExpr");
        output.PrintItem("op", Op.ToString());
        output.PrintChild("expr", TargetExpr);
        output.EndObject();
    }
}

public sealed class ConditionalExpr(AstExpr? cond = null, AstExpr? trueExpr = null, AstExpr? falseExpr = null)
    : AstExpr(ExprKind.Cond)
{
    public AstExpr? CondExpr { get; set; } = cond;
    public AstExpr? TrueExpr { get; set; } = trueExpr;
    public AstExpr? FalseExpr { get; set; } = falseExpr;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ConditionalExpr");
        output.PrintChild("cond", CondExpr);
        output.PrintChild("true", TrueExpr);
        output.PrintChild("false", FalseExpr);
        output.EndObject();
    }
}

public sealed class CommaExpr(AstExpr? left = null, AstExpr? right = null) : AstExpr(ExprKind.Comma)
{
    public AstExpr? LeftExpr { get; set; } = left;
    public AstExpr? RightExpr { get; set; } = right;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("CommaExpr");
        output.PrintChild("left", LeftExpr);
        output.PrintChild("right", RightExpr);
        output.EndObject();
    }
}
