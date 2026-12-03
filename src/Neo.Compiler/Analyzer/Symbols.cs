using Neo.Compiler.Ast;

namespace Neo.Compiler.Analyzer;

public enum SymbolKind
{
    Unknown,
    Error,
    Module,
    Function,
    Variable,
    Parameter,
    Field,
    Property,
    Class,
    Struct,
    Interface,
    Enum,
    EnumItem,
    GenericParam,
}

public class Symbol
{
    public SymbolKind Kind { get; }
    public string Name { get; set; }
    public Scope? OwnerScope { get; set; }
    public AstDecl? Decl { get; set; }
    public AstModifier Modifier { get; set; }

    public Symbol(SymbolKind kind, string name, AstDecl? decl = null)
    {
        Kind = kind;
        Name = name;
        Decl = decl;
        if (decl is not null)
        {
            Modifier = decl.Modifier;
        }
    }
}

public sealed class ErrorSymbol : Symbol
{
    public ErrorSymbol(string name) : base(SymbolKind.Error, name) { }
}

public sealed class ModuleSymbol : Symbol
{
    public Scope? ModuleScope { get; set; }

    public ModuleSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Module, name, decl) { }
}

public class TypeSymbol : Symbol
{
    public Scope? MemberScope { get; set; }
    public List<GenericParamSymbol> GenericParams { get; } = [];

    public TypeSymbol(SymbolKind kind, string name, AstDecl? decl = null) : base(kind, name, decl) { }
}

public sealed class ClassSymbol : TypeSymbol
{
    // Supports Neolang multiple class inheritance + interface implementation.
    public List<TypeSymbol> BaseClasses { get; } = [];
    public List<TypeSymbol> Interfaces { get; } = [];

    public ClassSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Class, name, decl) { }
}

public sealed class StructSymbol : TypeSymbol
{
    public StructSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Struct, name, decl) { }
}

public sealed class InterfaceSymbol : TypeSymbol
{
    public List<TypeSymbol> BaseInterfaces { get; } = [];

    public InterfaceSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Interface, name, decl) { }
}

public sealed class EnumSymbol : TypeSymbol
{
    public SemanticType? UnderlyingType { get; set; }

    public EnumSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Enum, name, decl) { }
}

public sealed class FunctionSymbol : Symbol
{
    public Scope? FunctionScope { get; set; }
    public List<VariableSymbol> Params { get; } = [];
    public List<GenericParamSymbol> GenericParams { get; } = [];
    public SemanticType? ReturnType { get; set; }
    public TypeSymbol? OwnerType { get; set; }
    public bool IsMethod { get; set; }
    public bool IsCtor { get; set; }
    public bool IsDtor { get; set; }
    public bool IsVirtual { get; set; }
    public bool IsOverride { get; set; }
    public bool IsImpl { get; set; }

    public FunctionSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Function, name, decl) { }
}

public class VariableSymbol : Symbol
{
    public SemanticType? Type { get; set; }
    public bool IsMutable { get; set; }
    public bool IsLocal { get; set; }
    public bool IsGlobal { get; set; }

    public VariableSymbol(SymbolKind kind, string name, AstDecl? decl = null) : base(kind, name, decl) { }
}

public sealed class FieldSymbol : VariableSymbol
{
    public TypeSymbol? OwnerType { get; set; }

    public FieldSymbol(string name, AstDecl? decl = null) : base(SymbolKind.Field, name, decl) { }
}

public sealed class PropertySymbol : Symbol
{
    public SemanticType? Type { get; set; }
    public TypeSymbol? OwnerType { get; set; }

    public PropertySymbol(string name, AstDecl? decl = null) : base(SymbolKind.Property, name, decl) { }
}

public sealed class EnumItemSymbol : Symbol
{
    public EnumSymbol? OwnerEnum { get; set; }

    public EnumItemSymbol(string name, AstDecl? decl = null) : base(SymbolKind.EnumItem, name, decl) { }
}

public sealed class GenericParamSymbol : Symbol
{
    public List<SemanticType> Constraints { get; } = [];
    public int Index { get; set; } = -1;

    public GenericParamSymbol(string name, AstDecl? decl = null) : base(SymbolKind.GenericParam, name, decl) { }
}
