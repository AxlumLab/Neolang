using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Analyzer;

public sealed class BuiltinTypeSet
{
    public BuiltinType TypeVoid { get; } = new(SemanticTypeKind.Void, "void");
    public BuiltinType TypeBool { get; } = new(SemanticTypeKind.Bool, "bool");
    public BuiltinType TypeInt { get; } = new(SemanticTypeKind.Int, "i32");
    public BuiltinType TypeFloat { get; } = new(SemanticTypeKind.Float, "f64");
    public BuiltinType TypeString { get; } = new(SemanticTypeKind.String, "string");
    public BuiltinType TypeNull { get; } = new(SemanticTypeKind.Null, "null");
    public ErrorType TypeError { get; } = new();
}

public sealed class SemanticContext
{
    private readonly Dictionary<AstDecl, Symbol> _declSymbols = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AstExpr, SemanticType> _exprTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AstExpr, Symbol> _exprSymbols = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AstTypeNode, SemanticType> _resolvedTypes = new(ReferenceEqualityComparer.Instance);

    public DiagnosticCollector Diagnostics { get; }
    public Scope GlobalScope { get; }
    public Scope CurrentScope { get; private set; }
    public FunctionSymbol? CurrentFunction { get; set; }
    public TypeSymbol? CurrentType { get; set; }
    public BuiltinTypeSet Builtins { get; } = new();

    public SemanticContext(DiagnosticCollector diagnostics)
    {
        Diagnostics = diagnostics;
        GlobalScope = new Scope(ScopeKind.Global);
        CurrentScope = GlobalScope;
    }

    public Scope CreateScope(ScopeKind kind, AstNode? owner = null, Scope? parent = null)
        => new(kind, owner, parent ?? CurrentScope);

    public void PushScope(Scope scope) => CurrentScope = scope;

    public void PopScope()
    {
        if (CurrentScope.Parent is not null)
        {
            CurrentScope = CurrentScope.Parent;
        }
    }

    public void BindDeclSymbol(AstDecl decl, Symbol symbol) => _declSymbols[decl] = symbol;
    public void BindExprType(AstExpr expr, SemanticType type) => _exprTypes[expr] = type;
    public void BindResolvedSymbol(AstExpr expr, Symbol symbol) => _exprSymbols[expr] = symbol;
    public void BindResolvedType(AstTypeNode node, SemanticType type) => _resolvedTypes[node] = type;

    public Symbol? GetDeclSymbol(AstDecl decl) => _declSymbols.GetValueOrDefault(decl);
    public SemanticType? GetExprType(AstExpr expr) => _exprTypes.GetValueOrDefault(expr);
    public Symbol? GetResolvedSymbol(AstExpr expr) => _exprSymbols.GetValueOrDefault(expr);
    public SemanticType? GetResolvedType(AstTypeNode node) => _resolvedTypes.GetValueOrDefault(node);
}
