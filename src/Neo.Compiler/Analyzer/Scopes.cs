using Neo.Compiler.Ast;

namespace Neo.Compiler.Analyzer;

public enum ScopeKind
{
    Unknown,
    Global,
    Module,
    Type,
    Function,
    Local,
    Loop,
    Generic,
}

public sealed class Scope
{
    private readonly Dictionary<string, List<Symbol>> _symbols = new(StringComparer.Ordinal);

    public ScopeKind Kind { get; }
    public Scope? Parent { get; }
    public AstNode? OwnerNode { get; }

    public Scope(ScopeKind kind, AstNode? owner = null, Scope? parent = null)
    {
        Kind = kind;
        OwnerNode = owner;
        Parent = parent;
    }

    public bool Declare(Symbol symbol)
    {
        if (string.IsNullOrEmpty(symbol.Name))
        {
            return false;
        }

        if (!_symbols.TryGetValue(symbol.Name, out var list))
        {
            list = [];
            _symbols[symbol.Name] = list;
        }

        symbol.OwnerScope = this;
        list.Add(symbol);
        return true;
    }

    public Symbol? LookupLocal(string name)
        => _symbols.TryGetValue(name, out var list) && list.Count > 0 ? list[0] : null;

    public Symbol? Lookup(string name)
    {
        for (var scope = this; scope is not null; scope = scope.Parent)
        {
            var found = scope.LookupLocal(name);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    public IReadOnlyList<Symbol>? LookupOverloadsLocal(string name)
        => _symbols.TryGetValue(name, out var list) ? list : null;
}
