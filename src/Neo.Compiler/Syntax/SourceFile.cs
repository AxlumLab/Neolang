using Neo.Compiler.Ast;

namespace Neo.Compiler.Syntax;

public sealed class NeoSourceFile(NeoSourceDir? directory, string relativePath)
{
    public NeoSourceDir? Directory { get; } = directory;
    public string RelativePath { get; } = relativePath;
    public string Content { get; private set; } = string.Empty;

    public static NeoSourceFile FromMemory(string name, string content)
    {
        var file = new NeoSourceFile(null, name)
        {
            Content = NormalizeLineEndings(content),
        };
        return file;
    }

    public string FileName => Path.GetFileName(RelativePath);

    public string FullPath => Directory is null
        ? RelativePath
        : Path.GetFullPath(Path.Combine(Directory.Root, RelativePath));

    public bool ReadAll(TextWriter? errorWriter = null)
    {
        var path = FullPath;
        try
        {
            Content = NormalizeLineEndings(File.ReadAllText(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (errorWriter ?? Console.Error).WriteLine($"{path}:1:1: error: failed to read source file");
            return false;
        }

    }

    public string GetLineText(int line)
    {
        if (line <= 0 || string.IsNullOrEmpty(Content))
        {
            return string.Empty;
        }

        int currentLine = 1;
        int start = 0;

        while (start < Content.Length && currentLine < line)
        {
            if (Content[start] == '\n')
            {
                currentLine++;
            }
            start++;
        }

        if (currentLine != line || start >= Content.Length)
        {
            return string.Empty;
        }

        int end = start;
        while (end < Content.Length && Content[end] != '\n' && Content[end] != '\r')
        {
            end++;
        }

        return Content[start..end];
    }

    private static string NormalizeLineEndings(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}

public sealed class NeoSourceDir(string root)
{
    public string Root { get; } = root;
    private readonly List<NeoSourceFile> _files = [];
    public IReadOnlyList<NeoSourceFile> Files => _files;

    public bool Collect()
    {
        _files.Clear();
        if (!Directory.Exists(Root))
        {
            return false;
        }

        foreach (var filePath in Directory.EnumerateFiles(Root, "*.neo", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(Root, filePath);
            _files.Add(new NeoSourceFile(this, rel));
        }

        return _files.Count > 0;
    }
}

public sealed class NeoParsedFile
{
    public List<AstNode> Nodes { get; } = [];
}
