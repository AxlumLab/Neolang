using Neo.Compiler.Syntax;

namespace Neo.LanguageServer;

internal static class Presentation
{
    public static readonly string[] Legend = ["keyword", "type", "class", "function", "method", "parameter", "variable", "property", "enum", "interface", "struct", "namespace"];
    private static readonly HashSet<string> Types = ["i8","u8","i16","u16","i32","u32","i64","u64","f32","f64","void","bool","string","object","char"];

    public static object Highlight(Document document)
    {
        var tokens = document.Tokens;
        var data = new List<int>();
        int lastLine = 0, lastColumn = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var before = i > 0 ? tokens[i - 1].Type : TokenType.Unknown;
            var after = i + 1 < tokens.Count ? tokens[i + 1].Type : TokenType.Unknown;
            int kind;
            if (token.Type == TokenType.Identifier)
                kind = before switch
                {
                    TokenType.Class => 2, TokenType.Enum => 8, TokenType.Interface => 9,
                    TokenType.Struct => 10, TokenType.Import or TokenType.Module => 11,
                    TokenType.Fun => 3, TokenType.Var or TokenType.Val => 6,
                    _ when Types.Contains(token.Value) => 1,
                    TokenType.Dot => after == TokenType.LParen ? 4 : 7,
                    _ when after == TokenType.LParen => 3,
                    _ when after == TokenType.Colon => 5,
                    _ when char.IsUpper(token.Value[0]) => 2,
                    _ => 6
                };
            else if (Token.CheckIdentifier(token.Value) == token.Type && token.Type != TokenType.Unknown) kind = 0;
            else continue;
            int line = token.Line - 1, column = token.Cursor - 1;
            data.AddRange([line - lastLine, line == lastLine ? column - lastColumn : column, token.Value.Length, kind, 0]);
            lastLine = line;
            lastColumn = column;
        }
        return new { data };
    }

    public static List<object> Format(Document doc, int tabSize, bool spaces)
    {
        var edits = new List<object>();
        var lines = doc.Text.ReplaceLineEndings("\n").Split('\n');
        int depth = 0;
        // Only change leading whitespace before a lexed token. Continuation
        // strings and block comments can contain meaningful indentation.
        foreach (var group in doc.Tokens.Where(t => t.Type != TokenType.Eof).GroupBy(t => t.Line))
        {
            int line = group.Key - 1;
            var text = lines[line];
            int leading = text.Length - text.TrimStart(' ', '\t').Length;
            int closing = group.TakeWhile(t => t.Type == TokenType.RBraces).Count();
            int indent = Math.Max(0, depth - closing);
            if (group.First().Cursor == leading + 1)
            {
                string prefix = spaces ? new string(' ', indent * Math.Clamp(tabSize, 1, 16)) : new string('\t', indent);
                if (!text.AsSpan(0, leading).SequenceEqual(prefix))
                    edits.Add(new { range = new { start = new { line, character = 0 }, end = new { line, character = leading } }, newText = prefix });
            }
            foreach (var t in group)
                if (t.Type == TokenType.LBraces) depth++;
                else if (t.Type == TokenType.RBraces) depth = Math.Max(0, depth - 1);
        }
        return edits;
    }
}
