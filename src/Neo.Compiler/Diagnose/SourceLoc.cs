using Neo.Compiler.Syntax;

namespace Neo.Compiler.Diagnose;

public readonly record struct SourceLoc(int Line, int Column, NeoSourceFile? File)
{
    public static SourceLoc Empty => new(0, 0, null);

    public string Path => File?.FullPath ?? "<unknown>";

    public override string ToString() => $"{Path}:{Line}:{Column}";
}
