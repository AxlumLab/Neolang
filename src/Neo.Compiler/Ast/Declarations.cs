using Neo.Compiler.Syntax;

namespace Neo.Compiler.Ast;

public sealed class ErrorDecl() : AstDecl(DeclKind.Error)
{
    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ErrorDecl");
        output.EndObject();
    }
}

public enum ParameterMode { Value, Ref, Out }

public sealed class VarDecl(string name = "", AstTypeNode? type = null, AstExpr? initExpr = null)
    : AstDecl(DeclKind.Var)
{
    public string Name { get; set; } = name;
    public AstTypeNode? Type { get; set; } = type;
    public bool IsReadOnly { get; set; }
    public ParameterMode ParameterMode { get; set; }
    public AstExpr? InitExpr { get; set; } = initExpr;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("VarDecl");
        output.PrintItem("name", Name);
        output.PrintChild("type", Type);
        output.PrintChild("init", InitExpr);
        output.EndObject();
    }
}

public enum GenericTypeKind { Any, Reference, Value }

public sealed class GenericParamDecl(string name = "", AstTypeNode? constraint = null) : AstDecl(DeclKind.GenericParam)
{
    public string Name { get; set; } = name;
    public AstTypeNode? Constraint { get; set; } = constraint;
    public GenericTypeKind TypeKind { get; set; }
    public bool RequiresConstructor { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("GenericParamDecl");
        output.PrintItem("name", Name);
        output.PrintChild("constraint", Constraint);
        if (TypeKind != GenericTypeKind.Any) output.PrintItem("typeKind", TypeKind.ToString());
        if (RequiresConstructor) output.PrintItem("requiresConstructor", "true");
        output.EndObject();
    }
}

public sealed class ImportDecl(string modulePath = "") : AstDecl(DeclKind.Import)
{
    public string ModulePath { get; set; } = modulePath;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ImportDecl");
        output.PrintItem("modulePath", ModulePath);
        output.EndObject();
    }
}

public sealed class FuncDecl(
    string name = "",
    List<GenericParamDecl>? genericParams = null,
    AstTypeNode? returnType = null,
    List<VarDecl>? args = null,
    InitialStmt? initStmt = null,
    CompoundStmt? funcBody = null)
    : AstDecl(DeclKind.Func)
{
    public string Name { get; set; } = name;
    public List<GenericParamDecl> GenericParams { get; set; } = genericParams ?? [];
    public List<VarDecl> Args { get; set; } = args ?? [];
    public AstTypeNode? ReturnType { get; set; } = returnType;
    public CompoundStmt? FuncBody { get; set; } = funcBody;
    public InitialStmt? InitStmt { get; set; } = initStmt;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("FuncDecl");
        output.PrintItem("name", Name);
        output.PrintChildren("genericParams", GenericParams);
        output.PrintChildren("args", Args);
        output.PrintChild("returnType", ReturnType);
        output.PrintChild("initStmt", InitStmt);
        output.PrintChild("body", FuncBody);
        output.EndObject();
    }
}

public sealed class FieldDecl(string name = "", AstTypeNode? type = null, AstExpr? init = null)
    : AstDecl(DeclKind.Field)
{
    public string Name { get; set; } = name;
    public bool HasGetter { get; set; } = true;
    public bool HasSetter { get; set; } = true;
    public bool PrivateSetter { get; set; }
    public bool UsesField { get; set; }
    public bool NeedsStorage => UsesField || HasGetter && Getter == null || HasSetter && Setter == null;
    public string BackingName => $"<{Name}>k__BackingField";
    public FuncDecl? Getter { get; set; }
    public FuncDecl? Setter { get; set; }
    public AstTypeNode? Type { get; set; } = type;
    public AstExpr? Init { get; set; } = init;

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("FieldDecl");
        output.PrintItem("name", Name);
        output.PrintChild("get", Getter);
        output.PrintChild("set", Setter);
        output.PrintChild("type", Type);
        output.PrintChild("init", Init);
        output.EndObject();
    }
}

public sealed class ClassDecl(string name = "", List<AstTypeNode>? baseClasses = null) : AstDecl(DeclKind.Class)
{
    public string Name { get; set; } = name;
    public List<GenericParamDecl> GenericParams { get; } = [];
    public List<AstTypeNode> BaseClasses { get; set; } = baseClasses ?? [];
    public List<AstDecl> SubDataTypes { get; } = [];
    public List<FieldDecl> Fields { get; } = [];
    public List<VarDecl> Variables { get; } = [];
    public List<FuncDecl> Functions { get; } = [];
    public List<AstDecl> ErrorMembers { get; } = [];
    public FuncDecl? PrimaryConstructor { get; set; }
    public List<FuncDecl> Ctors { get; } = [];
    public FuncDecl? Dtor { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ClassDecl");
        output.PrintChildren("genericParams", GenericParams);
        output.PrintItem("name", Name);
        output.PrintChildren("baseClasses", BaseClasses);
        output.PrintChildren("subDataTypes", SubDataTypes);
        output.PrintChildren("fields", Fields);
        output.PrintChildren("variables", Variables);
        output.PrintChildren("ctors", Ctors);
        output.PrintChild("dtor", Dtor);
        output.PrintChildren("functions", Functions);
        if (ErrorMembers.Count > 0)
        {
            output.PrintChildren("errorMembers", ErrorMembers);
        }
        output.EndObject();
    }
}

public sealed class StructDecl(string name = "") : AstDecl(DeclKind.Struct)
{
    public List<GenericParamDecl> GenericParams { get; } = [];
    public List<FuncDecl> Ctors { get; } = [];
    public string Name { get; set; } = name;
    public List<AstTypeNode> BaseInterfaces { get; } = [];
    public List<FieldDecl> Fields { get; } = [];
    public List<FuncDecl> Functions { get; } = [];
    public List<VarDecl> Variables { get; } = [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("StructDecl");
        output.PrintItem("name", Name);
        output.PrintChildren("genericParams", GenericParams);
        output.PrintChildren("ctors", Ctors);
        output.PrintChildren("baseInterfaces", BaseInterfaces);
        output.PrintChildren("fields", Fields);
        output.PrintChildren("variables", Variables);
        output.PrintChildren("functions", Functions);
        output.EndObject();
    }
}

public sealed class InterfaceDecl(string name = "") : AstDecl(DeclKind.Interface)
{
    public List<GenericParamDecl> GenericParams { get; } = [];
    public string Name { get; set; } = name;
    public List<FieldDecl> Fields { get; } = [];
    public List<FuncDecl> Children { get; } = [];
    public List<AstTypeNode> BaseInterfaces { get; set; } = [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("InterfaceDecl");
        output.PrintChildren("genericParams", GenericParams);
        output.PrintItem("name", Name);
        output.PrintChildren("baseInterfaces", BaseInterfaces);
        output.PrintChildren("children", Children);
        output.PrintChildren("fields", Fields);
        output.EndObject();
    }
}

public sealed class EnumDecl(string name = "") : AstDecl(DeclKind.Enum)
{
    public string Name { get; set; } = name;
    public List<VarDecl> Children { get; } = [];
    public AstTypeNode? BaseType { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("EnumDecl");
        output.PrintItem("name", Name);
        output.PrintChild("baseType", BaseType);
        output.PrintChildren("children", Children);
        output.EndObject();
    }
}

public sealed class ModuleDecl(string name = "") : AstDecl(DeclKind.Module)
{
    public string Name { get; set; } = name;
    public TopLevelDecls? Children { get; set; }

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("ModuleDecl");
        output.PrintItem("name", Name);
        output.PrintChild("children", Children);
        output.EndObject();
    }
}

public sealed class TopLevelDecls() : AstDecl(DeclKind.TopLevelDecls)
{
    public List<AstDecl> Decls { get; } = [];

    public override void DebugPrint(DebugOutput output)
    {
        base.DebugPrint(output);
        output.BeginObject("TopLevelDecls");
        output.PrintChildren("decls", Decls);
        output.EndObject();
    }
}
