using Neo.Compiler.Syntax;

namespace Neo.Compiler.Ast;

public class AstTypeNode : AstNode
{
    public string TypeStr { get; set; }

    public AstTypeNode(string typeStr) : base(AstNodeType.Type)
    {
        TypeStr = typeStr;
    }

    protected AstTypeNode(AstNodeType nodeType, string typeStr) : base(nodeType)
    {
        TypeStr = typeStr;
    }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("TypeNode");
        output.PrintItem("type", TypeStr);
        output.EndObject();
    }
}

public sealed class AstArrayType : AstTypeNode
{
    public IReadOnlyList<int> Ranks { get; init; } = [1];
    public IReadOnlyList<bool> NullableRanks { get; init; } = [];
    public bool IsVector => Size.Count == 0 && Ranks is [1];
    public bool IsReceiver { get; set; }
    public int Dimension { get; set; }
    public List<int> Size { get; }

    public AstArrayType(string typeStr, bool isReceiver, IEnumerable<int> sizes)
        : base(AstNodeType.TypeArray, typeStr)
    {
        IsReceiver = isReceiver;
        Size = [.. sizes];
        Dimension = Size.Count;
    }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ArrayType");
        output.PrintItem("isReceiver", IsReceiver ? "true" : "false");
        output.PrintItem("dimension", Dimension);
        output.PrintArray("ranks", Ranks, static (o, v) => o.PrintArrayItem(v.ToString()));
        output.PrintArray("size", Size, static (o, v) => o.PrintArrayItem(v.ToString()));
        output.EndObject();
    }
}

public sealed class AstPointerType(string typeStr) : AstTypeNode(AstNodeType.TypePointer, typeStr)
{
    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("PointerType");
        output.PrintItem("type", TypeStr);
        output.EndObject();
    }
}
