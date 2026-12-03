using Neo.Compiler.Syntax;

namespace Neo.Compiler.Diagnose;

[Flags]
public enum DiagnosticLevel : uint
{
    None = 0,
    Error = 1 << 0,
    Warning = 1 << 1,
    Note = 1 << 2,
    Hint = 1 << 3,
}

public readonly record struct Diagnostic(DiagnosticLevel Level, SourceLoc Location, string Message);

public sealed class DiagnosticCollector
{
    private readonly List<Diagnostic> _diagnostics = [];
    private int _errorCount;

    public bool HasError => _errorCount > 0;
    public int ErrorCount => _errorCount;
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

    public void Report(DiagnosticLevel level, SourceLoc loc, string message)
    {
        _diagnostics.Add(new Diagnostic(level, loc, message));
        if (level == DiagnosticLevel.Error)
        {
            _errorCount++;
        }
    }

    public void Error(SourceLoc loc, string message) => Report(DiagnosticLevel.Error, loc, message);
    public void Warning(SourceLoc loc, string message) => Report(DiagnosticLevel.Warning, loc, message);
    public void Note(SourceLoc loc, string message) => Report(DiagnosticLevel.Note, loc, message);
    public void Hint(SourceLoc loc, string message) => Report(DiagnosticLevel.Hint, loc, message);

    public void Clear(DiagnosticLevel flags = DiagnosticLevel.None)
    {
        if (flags == DiagnosticLevel.None)
        {
            _diagnostics.Clear();
            _errorCount = 0;
            return;
        }

        _diagnostics.RemoveAll(item => (item.Level & flags) != 0);
        _errorCount = _diagnostics.Count(d => d.Level == DiagnosticLevel.Error);
    }

    public void PrintAll(TextWriter? writer = null)
    {
        var output = writer ?? Console.Error;
        foreach (var diagnostic in _diagnostics)
        {
            PrintOne(diagnostic, output);
        }
    }

    private static string LevelName(DiagnosticLevel level) => level switch
    {
        DiagnosticLevel.Error => "error",
        DiagnosticLevel.Warning => "warning",
        DiagnosticLevel.Note => "note",
        DiagnosticLevel.Hint => "hint",
        _ => "diagnostic",
    };

    private static void PrintOne(Diagnostic diagnostic, TextWriter output)
    {
        output.WriteLine($"{diagnostic.Location}: {LevelName(diagnostic.Level)}: {diagnostic.Message}");

        if (diagnostic.Location.File is null || diagnostic.Location.Line <= 0)
        {
            return;
        }

        var sourceLine = diagnostic.Location.File.GetLineText(diagnostic.Location.Line);
        if (string.IsNullOrEmpty(sourceLine))
        {
            return;
        }

        output.WriteLine("  |");
        output.WriteLine($"{diagnostic.Location.Line} | {sourceLine}");
        output.Write("  | ");

        var caretColumn = diagnostic.Location.Column > 0 ? diagnostic.Location.Column : 1;
        for (int i = 1; i < caretColumn; i++)
        {
            char ch = i - 1 < sourceLine.Length ? sourceLine[i - 1] : ' ';
            output.Write(ch == '\t' ? '\t' : ' ');
        }

        output.WriteLine("^");
    }
}

public readonly struct Result
{
    public bool IsOk { get; }
    public bool HasError => !IsOk;
    public string Message { get; }

    private Result(bool isOk, string message)
    {
        IsOk = isOk;
        Message = message;
    }

    public static Result Success() => new(true, string.Empty);

    public static Result Failure(string message) => new(false, message);

    public static Result Failure(string message, DiagnosticCollector collector, Token token, NeoSourceFile? file)
    {
        collector.Error(token.Location(file), message);
        return new(false, message);
    }
}

public readonly struct Expected<T>
{
    private readonly T? _value;
    public Result Result { get; }
    public bool HasError { get; }
    public bool IsOk => !HasError;

    private Expected(T value)
    {
        _value = value;
        Result = Result.Success();
        HasError = false;
    }

    private Expected(Result error)
    {
        _value = default;
        Result = error;
        HasError = error.HasError;
    }

    public T Value => !HasError
        ? _value!
        : throw new InvalidOperationException($"Attempted to access Value of failed Expected<{typeof(T).Name}>: {Result.Message}");

    public static implicit operator Expected<T>(T value) => new(value);
    public static implicit operator Expected<T>(Result error) => new(error);
    public static implicit operator bool(Expected<T> expected) => !expected.HasError;
}

public readonly struct ExpectedVoid
{
    public Result Result { get; }
    public bool HasError { get; }
    public bool IsOk => !HasError;

    private ExpectedVoid(Result result)
    {
        Result = result;
        HasError = result.HasError;
    }

    public static ExpectedVoid Ok => new(Result.Success());

    public static implicit operator ExpectedVoid(Result error) => new(error);
    public static implicit operator bool(ExpectedVoid expected) => !expected.HasError;
}
