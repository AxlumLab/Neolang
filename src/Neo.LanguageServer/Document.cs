using Neo.Compiler.Analyzer;
using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

namespace Neo.LanguageServer;

internal sealed class Document
{
    public string Text { get; }
    public IReadOnlyList<Token> Tokens { get; }
    public NeoParsedFile Parsed { get; } = new();
    public int Version { get; }
    public List<object> Diagnostics { get; } = [];
    public List<OutlineSymbol> Symbols { get; } = [];

    public Document(string uri, string text, int version)
    {
        Text = text;
        Version = version;
        var file = NeoSourceFile.FromMemory(uri, text);
        string[] lines = file.Content.Split('\n');
        object Range(SourceLoc loc, int width)
        {
            int line = Math.Clamp(loc.Line - 1, 0, lines.Length - 1);
            int character = Math.Clamp(loc.Column - 1, 0, lines[line].Length);
            return new { start = new { line, character },
                end = new { line, character = Math.Min(character + width, lines[line].Length) } };
        }
        var lexer = new Lexer(file);
        var parsed = Parsed;
        var diagnostics = lexer.Diagnostics.Diagnostics.AsEnumerable();
        if (lexer.Lex())
        {
            var parser = new Parser(new ParserArgs { Lexer = lexer, File = file, Output = parsed });
            bool valid = parser.Parse();
            diagnostics = diagnostics.Concat(parser.Diagnostics.Diagnostics);
            if (valid && !parser.Diagnostics.HasError)
            {
                var semantic = new DiagnosticCollector();
                new SemanticAnalyzer(semantic).Analyze(parsed);
                diagnostics = diagnostics.Concat(semantic.Diagnostics);
            }
        }
        Tokens = lexer.Tokens;
        foreach (var d in diagnostics)
        {
            int severity = d.Level switch { DiagnosticLevel.Error => 1, DiagnosticLevel.Warning => 2,
                DiagnosticLevel.Hint => 4, _ => 3 };
            Diagnostics.Add(new { range = Range(d.Location, 1), severity, source = "neo", message = d.Message });
        }
        var namesByLine = Tokens.Where(t => t.Type == TokenType.Identifier).ToLookup(t => t.Line);
        foreach (var decl in parsed.Nodes.OfType<AstDecl>()) Add(decl, null);

        void Add(AstDecl decl, string? container)
        {
            (string name, int kind) = decl switch
            {
                ModuleDecl d => (d.Name, 2), ClassDecl d => (d.Name, 5), InterfaceDecl d => (d.Name, 11),
                StructDecl d => (d.Name, 23), EnumDecl d => (d.Name, 10), FuncDecl d => (d.Name, 12),
                FieldDecl d => (d.Name, 7), VarDecl d => (d.Name, 13), _ => ("", 0)
            };
            if (name.Length > 0)
            {
                var signature = decl is FuncDecl function
                    ? $"fun {name}({string.Join(", ", function.Args.Select(a => $"{a.Name} : {a.Type?.TypeStr}"))}) {function.ReturnType?.TypeStr}"
                    : $"{decl.DeclKind.ToString().ToLowerInvariant()} {name}";
                var token = namesByLine[decl.Location.Line]
                    .FirstOrDefault(t => t.Cursor >= decl.Location.Column && t.Value == name);
                var range = token.Line > 0 ? Range(token.Location(file), name.Length) : Range(decl.Location, 1);
                Symbols.Add(new OutlineSymbol(name, kind, container, new { uri, range }, signature));
                container = name;
            }
            IEnumerable<AstDecl> children = decl switch
            {
                TopLevelDecls d => d.Decls, ModuleDecl d when d.Children != null => d.Children.Decls,
                ClassDecl d => d.SubDataTypes.Concat(d.Fields).Concat(d.Variables).Concat(d.Functions).Concat(d.Ctors),
                InterfaceDecl d => d.Fields.Cast<AstDecl>().Concat(d.Children),
                StructDecl d => d.Fields.Cast<AstDecl>().Concat(d.Variables).Concat(d.Functions).Concat(d.Ctors), EnumDecl d => d.Children, _ => []
            };
            foreach (var child in children) Add(child, container);
        }
    }
}

internal sealed record OutlineSymbol(string name, int kind, string? containerName, object location,
    [property: System.Text.Json.Serialization.JsonIgnore] string Signature);
