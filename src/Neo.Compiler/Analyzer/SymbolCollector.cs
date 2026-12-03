using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

namespace Neo.Compiler.Analyzer;

public sealed class SymbolCollector
{
    private readonly SemanticContext _ctx;

    public SymbolCollector(SemanticContext ctx)
    {
        _ctx = ctx;
    }

    public Result Collect(NeoParsedFile file)
    {
        foreach (var node in file.Nodes)
        {
            var result = CollectNode(node);
            if (result.HasError) return result;
        }
        return Result.Success();
    }

    private Result CollectNode(AstNode? node)
    {
        if (node is not AstDecl decl) return Result.Success();
        return CollectDecl(decl);
    }

    private Result CollectDecl(AstDecl? decl)
    {
        if (decl is null) return Result.Success();

        var symbol = CreateDeclSymbol(decl);
        if (symbol is not null)
        {
            _ctx.CurrentScope.Declare(symbol);
            _ctx.BindDeclSymbol(decl, symbol);
        }

        return decl switch
        {
            TopLevelDecls top => CollectContainer(top),
            ModuleDecl mod => CollectModule(mod),
            ClassDecl cls => CollectTypeMembers(cls),
            StructDecl st => CollectTypeMembers(st),
            InterfaceDecl intf => CollectTypeMembers(intf),
            EnumDecl en => CollectTypeMembers(en),
            _ => Result.Success(),
        };
    }

    private Result CollectContainer(TopLevelDecls? decls)
    {
        if (decls is null) return Result.Success();
        foreach (var decl in decls.Decls)
        {
            var r = CollectDecl(decl);
            if (r.HasError) return r;
        }
        return Result.Success();
    }

    private Result CollectModule(ModuleDecl decl)
    {
        if (decl.Children is null) return Result.Success();
        if (_ctx.GetDeclSymbol(decl) is not ModuleSymbol symbol) return Result.Success();

        symbol.ModuleScope = _ctx.CreateScope(ScopeKind.Module, decl);
        _ctx.PushScope(symbol.ModuleScope);
        var result = CollectContainer(decl.Children);
        _ctx.PopScope();
        return result;
    }

    private Result CollectTypeMembers(ClassDecl decl)
    {
        if (_ctx.GetDeclSymbol(decl) is not ClassSymbol symbol) return Result.Success();

        symbol.MemberScope = _ctx.CreateScope(ScopeKind.Type, decl);
        _ctx.PushScope(symbol.MemberScope);
        try
        {
            foreach (var field in decl.Fields)
            {
                var r = CollectDecl(field);
                if (r.HasError) return r;
            }
            foreach (var v in decl.Variables)
            {
                var r = CollectDecl(v);
                if (r.HasError) return r;
            }
            foreach (var func in decl.Functions)
            {
                var r = CollectDecl(func);
                if (r.HasError) return r;
            }
            foreach (var ctor in decl.Ctors)
            {
                var r = CollectDecl(ctor);
                if (r.HasError) return r;
            }
            if (decl.Dtor is not null)
            {
                var r = CollectDecl(decl.Dtor);
                if (r.HasError) return r;
            }
            foreach (var sub in decl.SubDataTypes)
            {
                var r = CollectDecl(sub);
                if (r.HasError) return r;
            }
            foreach (var err in decl.ErrorMembers)
            {
                var r = CollectDecl(err);
                if (r.HasError) return r;
            }
        }
        finally
        {
            _ctx.PopScope();
        }
        return Result.Success();
    }

    private Result CollectTypeMembers(StructDecl decl)
    {
        if (_ctx.GetDeclSymbol(decl) is not StructSymbol symbol) return Result.Success();

        symbol.MemberScope = _ctx.CreateScope(ScopeKind.Type, decl);
        _ctx.PushScope(symbol.MemberScope);
        try
        {
            foreach (var v in decl.Fields.Cast<AstDecl>().Concat(decl.Variables).Concat(decl.Functions).Concat(decl.Ctors))
            {
                var r = CollectDecl(v);
                if (r.HasError) return r;
            }
        }
        finally
        {
            _ctx.PopScope();
        }
        return Result.Success();
    }

    private Result CollectTypeMembers(InterfaceDecl decl)
    {
        if (_ctx.GetDeclSymbol(decl) is not InterfaceSymbol symbol) return Result.Success();

        symbol.MemberScope = _ctx.CreateScope(ScopeKind.Type, decl);
        _ctx.PushScope(symbol.MemberScope);
        try
        {
            foreach (var member in decl.Children.Cast<AstDecl>().Concat(decl.Fields))
            {
                var r = CollectDecl(member);
                if (r.HasError) return r;
            }
        }
        finally
        {
            _ctx.PopScope();
        }
        return Result.Success();
    }

    private Result CollectTypeMembers(EnumDecl decl)
    {
        if (_ctx.GetDeclSymbol(decl) is not EnumSymbol symbol) return Result.Success();

        symbol.MemberScope = _ctx.CreateScope(ScopeKind.Type, decl);
        _ctx.PushScope(symbol.MemberScope);
        try
        {
            foreach (var item in decl.Children)
            {
                var r = CollectDecl(item);
                if (r.HasError) return r;
            }
        }
        finally
        {
            _ctx.PopScope();
        }
        return Result.Success();
    }

    private static Symbol? CreateDeclSymbol(AstDecl decl) => decl switch
    {
        ImportDecl or TopLevelDecls => null,
        ErrorDecl => new ErrorSymbol("<error>"),
        VarDecl v => new VariableSymbol(SymbolKind.Variable, v.Name, v),
        GenericParamDecl g => new GenericParamSymbol(g.Name, g),
        FuncDecl f => new FunctionSymbol(f.Name, f),
        ClassDecl c => new ClassSymbol(c.Name, c),
        FieldDecl fld => new FieldSymbol(fld.Name, fld),
        StructDecl s => new StructSymbol(s.Name, s),
        ModuleDecl m => new ModuleSymbol(m.Name, m),
        InterfaceDecl i => new InterfaceSymbol(i.Name, i),
        EnumDecl e => new EnumSymbol(e.Name, e),
        _ => null,
    };
}
