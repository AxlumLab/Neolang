using Neo.Compiler.Ast;

namespace Neo.Compiler.Analyzer;

public enum SemanticTypeKind
{
    Unknown,
    Error,
    Void,
    Bool,
    Int,
    Float,
    String,
    Null,
    Named,
    Class,
    Struct,
    Interface,
    Enum,
    Function,
    GenericParam,
    GenericInstance,
}

[Flags]
public enum TypeQualifier : uint
{
    None = 0,
    Const = 1 << 0,
}

public class SemanticType
{
    public SemanticTypeKind Kind { get; }
    public TypeQualifier Qualifiers { get; set; } = TypeQualifier.None;
    public SemanticType? CanonicalType { get; set; }

    public SemanticType(SemanticTypeKind kind)
    {
        Kind = kind;
    }
}

public sealed class ErrorType : SemanticType
{
    public ErrorType() : base(SemanticTypeKind.Error) { }
}

public sealed class BuiltinType : SemanticType
{
    public string Name { get; }

    public BuiltinType(SemanticTypeKind kind, string name) : base(kind)
    {
        Name = name;
    }
}

public class NamedType : SemanticType
{
    public string Name { get; }
    public AstTypeNode? Syntax { get; set; }

    public NamedType(SemanticTypeKind kind, string name) : base(kind)
    {
        Name = name;
    }
}

public sealed class FunctionType : SemanticType
{
    public List<SemanticType> ParamTypes { get; } = [];
    public SemanticType? ReturnType { get; set; }
    public bool IsMethod { get; set; }

    public FunctionType() : base(SemanticTypeKind.Function) { }
}

public sealed class GenericParamType : SemanticType
{
    public string Name { get; }

    public GenericParamType(string name) : base(SemanticTypeKind.GenericParam)
    {
        Name = name;
    }
}

public sealed class GenericInstanceType : SemanticType
{
    public SemanticType PrimaryType { get; }
    public List<SemanticType> Arguments { get; } = [];

    public GenericInstanceType(SemanticType primaryType) : base(SemanticTypeKind.GenericInstance)
    {
        PrimaryType = primaryType;
    }
}
