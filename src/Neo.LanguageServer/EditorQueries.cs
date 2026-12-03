using System.Reflection;
using Neo.Compiler.Syntax;

namespace Neo.LanguageServer;

internal sealed class EditorQueries(ProjectWorkspace workspace) : IDisposable
{
    private static readonly string[] Keywords = Enum.GetNames<TokenType>()
        .Select(name => name.ToLowerInvariant()).Where(word => Token.CheckIdentifier(word) != TokenType.Unknown).ToArray();
    private readonly Dictionary<ProjectInputs, MetadataLoadContext> contexts = [];

    public void Dispose()
    {
        foreach (var context in contexts.Values) context.Dispose();
        contexts.Clear();
    }

    public object? Query(string method, string uri, int line, int column, Dictionary<string, Document> opened)
    {
        bool complete = method == "textDocument/completion";
        if (!opened.TryGetValue(uri, out var doc)) return complete ? Array.Empty<object>() : null;
        var tokens = doc.Tokens;
        int i = 0;
        while (i < tokens.Count && (tokens[i].Line < line + 1 ||
               tokens[i].Line == line + 1 && tokens[i].Cursor <= column + 1)) i++;
        i--;
        while (i >= 0 && tokens[i].Type == TokenType.Eof) i--;
        // At an insertion point immediately before punctuation, complete the preceding identifier.
        if (i >= 0 && tokens[i].Cursor == column + 1 && tokens[i].Line == line + 1 &&
            tokens[i].Type != TokenType.Identifier && complete) i--;
        string name = "";
        if (i >= 0 && tokens[i].Type == TokenType.Identifier && tokens[i].Line == line + 1)
        {
            int offset = column + 1 - tokens[i].Cursor;
            if (offset >= 0 && offset <= tokens[i].Value.Length)
                name = complete ? tokens[i].Value[..offset] : tokens[i].Value;
        }
        int dot = i;
        if (i >= 0 && tokens[i].Type == TokenType.Identifier) dot--;
        if (dot > 0 && tokens[dot].Type == TokenType.Dot)
        {
            if (method == "textDocument/definition") return null;
            var members = Members(uri, tokens, dot).Where(m => complete
                ? m.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase) : m.Name == name).ToArray();
            if (complete) return members.DistinctBy(m => m.Name).Select(m => new { label = m.Name, detail = m.ToString() }).ToArray();
            if (members.Length == 0) return null;
            return Hover(string.Join("\n", members.Select(m => m.ToString()).Distinct()));
        }
        var symbols = workspace.Documents(opened, uri).SelectMany(d => d.Symbols)
            .Where(s => s.containerName == null);
        if (complete) return symbols.Where(s => s.name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            .Select(s => new { label = s.name, detail = s.Signature })
            .Concat(Keywords.Where(k => k.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                .Select(k => new { label = k, detail = "Neolang keyword" })).ToArray();
        var matches = symbols.Where(s => s.name == name).Take(2).ToArray();
        if (matches.Length != 1) return null;
        return method == "textDocument/definition" ? matches[0].location : Hover(matches[0].Signature);
    }

    private static object Hover(string text) => new { contents = new { kind = "plaintext", value = text } };

    private IEnumerable<MemberInfo> Members(string uri, IReadOnlyList<Token> tokens, int dot)
    {
        var project = workspace.ProjectFor(uri);
        if (project == null || project.References.Length == 0) return [];
        if (!contexts.TryGetValue(project, out var context))
        {
            var paths = project.References.Where(File.Exists).ToArray();
            context = new MetadataLoadContext(new PathAssemblyResolver(paths), "System.Runtime");
            contexts[project] = context;
        }
        var receiver = tokens[dot - 1].Value;
        var typeName = receiver;
        bool instance = false;
        int closedBlocks = 0;
        for (int i = dot - 2; i >= 0; i--)
        {
            if (tokens[i].Type == TokenType.RBraces) { closedBlocks++; continue; }
            if (tokens[i].Type == TokenType.LBraces && closedBlocks > 0) { closedBlocks--; continue; }
            if (closedBlocks > 0) continue;
            if (tokens[i].Value != receiver || i == 0 || tokens[i - 1].Type is not (TokenType.Val or TokenType.Var)) continue;
            int t = i + 1;
            if (tokens[t].Type == TokenType.Colon) t++;
            else if (t + 2 < dot && tokens[t].Type == TokenType.Assign && tokens[t + 1].Type == TokenType.New) t += 2;
            else return [];
            typeName = tokens[t].Value;
            if (t + 1 < dot && tokens[t + 1].Type == TokenType.Lt)
            {
                int depth = 1, arity = 1;
                for (int j = t + 2; j < dot && depth > 0; j++)
                    switch (tokens[j].Type)
                    {
                        case TokenType.Lt: depth++; break;
                        case TokenType.Gt: depth--; break;
                        case TokenType.Comma when depth == 1: arity++; break;
                    }
                typeName += "`" + arity;
            }
            instance = true;
            break;
        }
        var names = new HashSet<string> { typeName };
        for (int i = 0; i < dot; i++)
        {
            if (tokens[i].Type != TokenType.Import) continue;
            int start = ++i;
            while (i < dot && tokens[i].Type is TokenType.Identifier or TokenType.Dot) i++;
            names.Add(string.Concat(tokens.Skip(start).Take(i - start).Select(t => t.Value)) + "." + typeName);
        }
        var flags = BindingFlags.Public | (instance ? BindingFlags.Instance : BindingFlags.Static | BindingFlags.FlattenHierarchy);
        foreach (var path in project.References.Where(File.Exists))
        {
            var assembly = context.LoadFromAssemblyPath(path);
            foreach (var name in names)
            {
                var type = assembly.GetType(name);
                if (type is not { IsPublic: true }) continue;
                return type.GetMembers(flags).Where(m => m is PropertyInfo or FieldInfo or EventInfo || m is MethodInfo { IsSpecialName: false });
            }
        }
        return [];
    }
}
