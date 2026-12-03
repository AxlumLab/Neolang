using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

namespace Neo.Compiler.Analyzer;

public sealed class SemanticAnalyzer
{
    private readonly SemanticContext _ctx;
    private readonly SymbolCollector _collector;

    public SemanticAnalyzer(DiagnosticCollector diagnostics)
    {
        _ctx = new SemanticContext(diagnostics);
        _collector = new SymbolCollector(_ctx);
    }

    public SemanticContext Context => _ctx;

    public Result Analyze(NeoParsedFile file)
    {
        var collectResult = _collector.Collect(file);
        if (collectResult.HasError) return collectResult;

        var typeResult = ResolveTopLevelTypes(file);
        if (typeResult.HasError) return typeResult;

        var bodyResult = AnalyzeBodies(file);
        if (bodyResult.HasError) return bodyResult;

        var contractResult = CheckContracts(file);
        if (contractResult.HasError) return contractResult;

        return Result.Success();
    }

    private Result ResolveTopLevelTypes(NeoParsedFile file)
    {
        foreach (var node in file.Nodes)
        {
            if (node is not AstDecl decl) continue;
            var r = AnalyzeDecl(decl);
            if (r.HasError) return r;
        }
        return Result.Success();
    }

    private Result AnalyzeBodies(NeoParsedFile file)
    {
        foreach (var node in file.Nodes)
        {
            if (node is not AstDecl decl) continue;
            var r = AnalyzeDecl(decl);
            if (r.HasError) return r;
        }
        return Result.Success();
    }

    private static Result CheckContracts(NeoParsedFile _) => Result.Success();

    private Result AnalyzeDecl(AstDecl? decl)
    {
        if (decl is null) return Result.Success();

        switch (decl)
        {
            case TopLevelDecls top:
                foreach (var child in top.Decls)
                {
                    var r = AnalyzeDecl(child);
                    if (r.HasError) return r;
                }
                break;

            case ModuleDecl mod when mod.Children is not null:
                return AnalyzeDecl(mod.Children);

            case ClassDecl cls:
                foreach (var baseType in cls.BaseClasses)
                {
                    var r = ResolveTypeNode(baseType);
                    if (r.HasError) return r;
                }
                break;

            case FuncDecl func:
                foreach (var param in func.Args)
                {
                    if (param.Type is not null)
                    {
                        var r = ResolveTypeNode(param.Type);
                        if (r.HasError) return r;
                    }
                }
                if (func.ReturnType is not null)
                {
                    var r = ResolveTypeNode(func.ReturnType);
                    if (r.HasError) return r;
                }
                break;

            case VarDecl varDecl when varDecl.Type is not null:
                return ResolveTypeNode(varDecl.Type);

            case FieldDecl field when field.Type is not null:
                return ResolveTypeNode(field.Type);
        }

        return Result.Success();
    }

    private Result ResolveTypeNode(AstTypeNode? typeNode)
    {
        if (typeNode is null) return Result.Success();
        if (_ctx.GetResolvedType(typeNode) is null)
        {
            _ctx.BindResolvedType(typeNode, _ctx.Builtins.TypeError);
        }
        return Result.Success();
    }
}
