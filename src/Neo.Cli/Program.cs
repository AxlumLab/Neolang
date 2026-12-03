using System.Diagnostics;
using Neo.Compiler.Emit;
using Neo.Compiler.Analyzer;
using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

string? output = null;
NullCheckMode? nullChecks = null;
var references = new List<string>();
var parsedFiles = new List<NeoParsedFile>();
bool executable = false;
bool embedPdb = false;
bool dumpTokens = false;
bool dumpAst = false;
var targets = new List<string>();

if (args is ["--args-file", var argumentFile])
{
    try { args = File.ReadAllLines(argumentFile); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Cannot read compiler arguments: {error.Message}");
        return 1;
    }
}

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-o" or "--output" when i + 1 < args.Length:
            output = args[++i];
            break;
        case var option when option.StartsWith("--reference=", StringComparison.Ordinal):
            references.Add(option["--reference=".Length..]);
            break;
        case "-r" or "--reference" when i + 1 < args.Length:
            references.Add(args[++i]);
            break;
        case "--null-check":
            if (++i >= args.Length || args[i] is not ("strict" or "relaxed"))
            {
                Console.Error.WriteLine("--null-check expects relaxed or strict.");
                return 1;
            }
            nullChecks = args[i] == "strict" ? NullCheckMode.Strict : NullCheckMode.Relaxed;
            break;
        case "--embed-pdb":
            embedPdb = true;
            break;
        case "--exe":
            executable = true;
            break;
        case "--dump-tokens":
            dumpTokens = true;
            break;
        case "--dump-ast":
            dumpAst = true;
            break;
        case "--srcDir" or "-d" when i + 1 < args.Length:
            targets.AddRange(args[++i].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            break;
        case "--help" or "-h":
            Console.WriteLine("Usage: neo-cli [--srcDir <dir1;dir2> | <file.neo>...] [--dump-tokens] [--dump-ast] [--exe] [--embed-pdb] [--null-check relaxed|strict] [-o <output.dll>] [-r <reference.dll> ...]");
            return 0;
        default:
            targets.Add(args[i]);
            break;
    }
}

if ((executable || embedPdb) && output == null)
{
    Console.Error.WriteLine("An executable or embedded PDB requires -o <output.dll>.");
    return 1;
}

if (targets.Count == 0)
{
    Console.Error.WriteLine("No source files or directories provided. Use --help for usage.");
    return 1;
}

var sw = Stopwatch.StartNew();
var files = new List<NeoSourceFile>();

foreach (var target in targets)
{
    if (Directory.Exists(target))
    {
        var dir = new NeoSourceDir(target);
        if (dir.Collect())
        {
            files.AddRange(dir.Files);
        }
    }
    else if (File.Exists(target))
    {
        files.Add(new NeoSourceFile(null, target));
    }
    else
    {
        Console.Error.WriteLine($"Path not found: {target}");
        return 1;
    }
}

if (files.Count == 0)
{
    Console.Error.WriteLine("No .neo source files found.");
    return 1;
}

bool allOk = true;
foreach (var file in files)
{
    if (!file.ReadAll())
    {
        allOk = false;
        continue;
    }

    var lexer = new Lexer(file);
    if (!lexer.Lex())
    {
        lexer.PrintDiagnostics();
        allOk = false;
        continue;
    }

    if (dumpTokens)
    {
        var lexOut = new ConsoleDebugOutput();
        lexer.DebugPrint(lexOut);
        lexOut.Print();
    }

    var parsed = new NeoParsedFile();
    var parser = new Parser(new ParserArgs
    {
        Lexer = lexer,
        File = file,
        Output = parsed,
        LangVersion = 1,
    });

    if (!parser.Parse(printDiagnostics: true) || parser.Diagnostics.HasError)
    {
        allOk = false;
    }

    parsedFiles.Add(parsed);
    var semaDiag = new DiagnosticCollector();
    var analyzer = new SemanticAnalyzer(semaDiag);
    var semaResult = analyzer.Analyze(parsed);
    if (semaResult.HasError || semaDiag.HasError)
    {
        semaDiag.PrintAll();
        allOk = false;
    }

    if (dumpAst)
    {
        var astOut = new ConsoleDebugOutput();
        astOut.BeginRoot("ParserResult");
        astOut.PrintItem("source", file.RelativePath);
        astOut.PrintChildren("nodes", parsed.Nodes);
        astOut.EndRoot();
        astOut.Print();
    }
}

if (allOk && (output != null || nullChecks != null))
    allOk = ClrCompiler.Compile(parsedFiles, references, output, Console.Error, executable, nullChecks ?? NullCheckMode.Relaxed, embedPdb);

sw.Stop();
Console.WriteLine(allOk
    ? $"Compiled {files.Count} file(s) successfully in {sw.ElapsedMilliseconds} ms."
    : $"Compilation finished with errors in {sw.ElapsedMilliseconds} ms.");

return allOk ? 0 : 1;
