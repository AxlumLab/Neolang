using Neo.Compiler.Analyzer;
using Neo.Compiler.Ast;
using Neo.Compiler.Diagnose;
using Neo.Compiler.Syntax;

namespace Neo.Compiler.Tests;

public delegate int UpdateNumber(ref int value);
public delegate bool ParseNumber(string text, out int value);

public interface IGenericMapper
{
    T Echo<T>(T value);
    void Close<T>(ref T item) where T : IDisposable;
}

public abstract class GenericMemberBase
{
    public abstract T Keep<T>(T value) where T : IDisposable;
}

public sealed class NullableMemberFixture
{
    public string? Optional;
    public static string? Global { get; set; }

    [System.Diagnostics.CodeAnalysis.DisallowNull]
    public string? Restricted { get; set; }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public string Text = "";
}

public static class NullContracts
{
    public static bool HasValue([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? first, string? second) =>
        first != null;
}

public sealed class CompilerMigrationTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Neolang.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Neolang repository root.");
    }

    private static (Lexer Lexer, Parser Parser, NeoParsedFile Parsed, SemanticAnalyzer Analyzer) CompileFixture(string name)
    {
        var file = new NeoSourceFile(new NeoSourceDir(Path.Combine(FindRepoRoot(), "tests", "fixtures", "compiler")), name);
        Assert.True(file.ReadAll(), $"Could not read {file.FullPath}");
        var lexer = new Lexer(file);
        Assert.True(lexer.Lex(), $"Lexer failed for {name}");

        var parsed = new NeoParsedFile();
        var parser = new Parser(new ParserArgs
        {
            Lexer = lexer,
            File = file,
            Output = parsed,
            LangVersion = 1,
        });
        parser.Parse();

        var semaDiag = new DiagnosticCollector();
        var analyzer = new SemanticAnalyzer(semaDiag);
        analyzer.Analyze(parsed);

        return (lexer, parser, parsed, analyzer);
    }

    [Fact]
    public void DirectEmissionExecutesBranchesAndPreservesDllOnDiagnostics()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Logic.dll");
            var (_, parser, file, _) = CompileFixture("branches.neo");
            Assert.False(parser.Diagnostics.HasError);
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var image = File.ReadAllBytes(path);
            var assembly = System.Reflection.Assembly.Load(image);
            var score = assembly.GetType("Logic.Module")!.GetMethod("Score")!.CreateDelegate<Func<int, int>>();
            Assert.Equal(5, score(3));
            Assert.Equal(0, score(1));

            var (_, invalidParser, invalid, _) = CompileFixture("branches-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Public signature exposes an internal type", errors.ToString());
            Assert.Equal(image, File.ReadAllBytes(path));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void BclGenericCollectionsRetainClrIdentity()
    {
        var (_, parser, parsed, _) = CompileFixture("genericCollections.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Collections.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var build = module.GetMethod("Build")!.CreateDelegate<Func<Dictionary<string, List<int>>>>();
            Assert.Equal(new[] { 40, 42 }, build()["values"]);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmbeddedSymbolsMapExceptionsToNeoSource(bool executable)
    {
        var (_, parser, file, _) = CompileFixture("sourceLocations.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("source locations", isCollectible: true);
        try
        {
            var path = Path.Combine(directory.FullName, "SourceLocations.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, executable, Emit.NullCheckMode.Relaxed, embedPdb: true), errors.ToString());
            using var stream = File.OpenRead(path);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
            var embedded = Assert.Single(pe.ReadDebugDirectory(), entry =>
                entry.Type == System.Reflection.PortableExecutable.DebugDirectoryEntryType.EmbeddedPortablePdb);
            using var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(embedded);
            var reader = provider.GetMetadataReader();
            Assert.Contains(reader.LocalVariables, h => reader.GetString(reader.GetLocalVariable(h).Name) == "numerator");
            var assembly = context.LoadFromAssemblyPath(path);
            var invoke = assembly.GetType("Module")!.GetMethod("fail")!.CreateDelegate<Func<int, int>>();
            var error = Assert.Throws<DivideByZeroException>(() => invoke(0));
            var frame = new System.Diagnostics.StackTrace(error, true).GetFrames().First(f => f.GetMethod()?.DeclaringType?.Assembly == assembly);
            Assert.Equal(Path.Combine(FindRepoRoot(), "tests", "fixtures", "compiler", "sourceLocations.neo"), frame.GetFileName());
            Assert.Equal(5, frame.GetFileLineNumber());
            Assert.Equal(executable, assembly.EntryPoint != null);
        }
        finally { context.Unload(); directory.Delete(true); }
    }

    [Fact]
    public void GenericMembersPreserveVirtualDispatchAndStaticOverloadsAcrossAssemblies()
    {
        var (_, parser, file, _) = CompileFixture("genericMembers.neo");
        var (_, clientParser, client, _) = CompileFixture("genericMembers-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("generic members", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "GenericMembers.dll");
            var clientPath = Path.Combine(dir.FullName, "MemberConsumer.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var library = context.LoadFromAssemblyPath(path);
            var type = library.GetType("Members.DoubleCounter")!;
            var instance = Activator.CreateInstance(type);
            Assert.Equal(13, library.GetType("Members.Module")!.GetMethod("run")!.Invoke(null, [instance, new[] { 10 }]));
            Assert.Equal(8, type.GetMethod("viaThis")!.Invoke(instance, [8]));
            Assert.Equal("client", context.LoadFromAssemblyPath(clientPath).GetType("Client.Module")!.GetMethod("call")!.Invoke(null, [instance]));
            Assert.Equal(6, type.GetField("calls")!.GetValue(instance));
            Assert.True(type.GetMethod("record")!.IsFinal);
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    public struct ConstructedValue
    {
        public int Value { get; }
        public ConstructedValue() => Value = 19;
    }

    [Fact]
    public void FrameworkCollectionsAcceptGenericClassesDeclaredInTheSameAssembly()
    {
        var (_, parser, boxes, _) = CompileFixture("genericClasses.neo");
        var (_, consumerParser, consumer, _) = CompileFixture("nestedLocalCollections.neo");
        var (_, badParser, invalid, _) = CompileFixture("nestedLocalCollections-invalid.neo");
        Assert.False(parser.Diagnostics.HasError || consumerParser.Diagnostics.HasError || badParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "NestedCollections.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([consumer, boxes], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var api = assembly.GetType("Collections.Module")!;
            Assert.Equal(42, api.GetMethod("run")!.CreateDelegate<Func<int>>()());
            Assert.Equal(42, api.GetMethod("roundTrip")!.CreateDelegate<Func<int>>()());
            Assert.Equal(7, api.GetMethod("lookup")!.CreateDelegate<Func<int>>()());
            var factory = api.GetMethod("boxes")!.MakeGenericMethod(typeof(string));
            var element = assembly.GetType("Containers.Box`1")!.MakeGenericType(typeof(string));
            Assert.Equal(typeof(List<>).MakeGenericType(element), factory.ReturnType);
            var items = (System.Collections.IList)factory.Invoke(null, ["neo"])!;
            Assert.Equal("neo", element.GetProperty("value")!.GetValue(items[0]));
            Assert.False(Emit.ClrCompiler.Compile([boxes, invalid], [], null, errors));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void GenericInterfacePropertiesAndMethodsDispatchLocallyAndAcrossAssemblies()
    {
        var (_, parser, library, _) = CompileFixture("genericContracts.neo");
        var (_, consumerParser, client, _) = CompileFixture("genericContracts-client.neo");
        var (_, invalidParser, invalid, _) = CompileFixture("genericContracts-missing.neo");
        Assert.False(parser.Diagnostics.HasError || consumerParser.Diagnostics.HasError || invalidParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("generic contracts", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "Contracts.dll");
            var clientPath = Path.Combine(dir.FullName, "Client.dll");
            using var messages = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([library], [], path, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            var api = context.LoadFromAssemblyPath(path).GetType("Contracts.Module")!;
            Assert.Equal(14, api.GetMethod("local")!.CreateDelegate<Func<int>>()());
            Assert.Equal("ok", api.GetMethod("text")!.CreateDelegate<Func<string>>()());
            Assert.Equal("generic", api.GetMethod("picked")!.CreateDelegate<Func<string>>()());
            var imported = context.LoadFromAssemblyPath(clientPath).GetType("Module")!;
            Assert.Equal(42, imported.GetMethod("run")!.CreateDelegate<Func<int>>()());
            Assert.False(Emit.ClrCompiler.Compile([invalid, library], [], null, messages));
            Assert.Contains("Missing interface implementation", messages.ToString());
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void GenericClassMembersBindToTheClosedTypeInTheSameCompilation()
    {
        var (_, parser, library, _) = CompileFixture("genericClasses.neo");
        var (_, localParser, local, _) = CompileFixture("genericClasses-local.neo");
        var (_, clientParser, client, _) = CompileFixture("genericClasses-client.neo");
        var (_, invalidParser, invalid, _) = CompileFixture("genericClasses-invalid.neo");
        Assert.False(parser.Diagnostics.HasError || localParser.Diagnostics.HasError || clientParser.Diagnostics.HasError || invalidParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "LocalBoxes.dll");
            using var messages = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([local, client, library], [], path, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            var api = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal(9, api.GetMethod("total")!.CreateDelegate<Func<int>>()());
            Assert.Equal(5, api.GetMethod("fieldValue")!.CreateDelegate<Func<int>>()());
            Assert.Equal(9, api.GetMethod("run")!.CreateDelegate<Func<int>>()());
            Assert.False(Emit.ClrCompiler.Compile([library, invalid], [], null, messages));
            Assert.Contains("does not satisfy the constraints", messages.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void GenericClassesExportConstructorsPropertiesMethodsAndConstraints()
    {
        var (_, parser, file, _) = CompileFixture("genericClasses.neo");
        var (_, clientParser, client, _) = CompileFixture("genericClasses-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("generic classes", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "Containers.dll");
            var imported = Path.Combine(dir.FullName, "Consumer.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], imported, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var library = context.LoadFromAssemblyPath(path);
            var box = library.GetType("Containers.Box`1")!.MakeGenericType(typeof(string));
            var instance = Activator.CreateInstance(box, "initial");
            Assert.Equal("initial", box.GetProperty("value")!.GetValue(instance));
            box.GetProperty("value")!.SetValue(instance, "updated");
            Assert.Equal("updated", box.GetMethod("read")!.Invoke(instance, null));
            Assert.Equal(42, box.GetMethod("choose")!.MakeGenericMethod(typeof(int)).Invoke(instance, [42]));
            var factory = library.GetType("Containers.Factory`1")!;
            Assert.Throws<ArgumentException>(() => factory.MakeGenericType(typeof(int)));
            Assert.Throws<ArgumentException>(() => factory.MakeGenericType(typeof(string)));
            var closed = factory.MakeGenericType(typeof(System.Text.StringBuilder));
            Assert.IsType<System.Text.StringBuilder>(closed.GetMethod("create")!.Invoke(Activator.CreateInstance(closed), null));
            var run = context.LoadFromAssemblyPath(imported).GetType("Module")!.GetMethod("run")!;
            Assert.Equal(9, run.CreateDelegate<Func<int>>()());
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void NullableValueTypeParametersRoundTripThroughClrSignatures()
    {
        var (_, parser, file, _) = CompileFixture("nullableGenericValue.neo");
        var (_, clientParser, client, _) = CompileFixture("nullableGenericValue-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("nullable value", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "ValueLibrary.dll");
            var clientPath = Path.Combine(dir.FullName, "ValueClient.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var library = context.LoadFromAssemblyPath(path);
            var consumer = context.LoadFromAssemblyPath(clientPath);
            foreach (var assembly in new[] { library, consumer })
                Assert.DoesNotContain(assembly.GetReferencedAssemblies(), name => name.Name!.StartsWith("NeoSignatures.", StringComparison.Ordinal));
            var api = library.GetType("OptionalValues.Module")!;
            Assert.True(api.GetMethod("run")!.CreateDelegate<Func<bool>>()());
            var forward = api.GetMethod("forward")!.MakeGenericMethod(typeof(int)).CreateDelegate<Func<int?, int?>>();
            Assert.Equal((int?)0, forward(null));
            Assert.Equal((int?)42, forward(42));
            var second = api.GetMethod("second")!.MakeGenericMethod(typeof(string), typeof(long)).CreateDelegate<Func<long, long?>>();
            Assert.Equal((long?)123, second(123));
            var instance = Activator.CreateInstance(library.GetType("OptionalValues.Maybe")!);
            var read = library.GetType("OptionalValues.IMaybe")!.GetMethod("read")!.MakeGenericMethod(typeof(int))
                .CreateDelegate<Func<int?, int?>>(instance);
            Assert.Null(read(null));
            Assert.Equal((int?)0, read(0));
            var clientModule = consumer.GetType("Module")!;
            Assert.True(clientModule.GetMethod("run")!.CreateDelegate<Func<bool>>()());
            var pass = clientModule.GetMethod("pass")!.MakeGenericMethod(typeof(Guid)).CreateDelegate<Func<Guid, Guid?>>();
            var value = Guid.NewGuid();
            Assert.Equal((Guid?)value, pass(value));
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void NullableReferenceTypeParametersCarryTheirContractAcrossAssemblies()
    {
        var (_, parser, file, _) = CompileFixture("nullableGenericReference.neo");
        var (_, clientParser, client, _) = CompileFixture("nullableGenericReference-client.neo");
        var (_, unsafeParser, unsafeClient, _) = CompileFixture("nullableGenericReference-unsafe.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError || unsafeParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("optional reference", isCollectible: true);
        try
        {
            string libraryPath = Path.Combine(dir.FullName, "OptionalLibrary.dll");
            string clientPath = Path.Combine(dir.FullName, "OptionalClient.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], libraryPath, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [libraryPath], clientPath, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var library = context.LoadFromAssemblyPath(libraryPath).GetType("Optional.Module")!;
            var choose = library.GetMethod("choose")!;
            var annotations = new System.Reflection.NullabilityInfoContext();
            Assert.Equal(System.Reflection.NullabilityState.Nullable, annotations.Create(choose.GetParameters()[0]).ReadState);
            Assert.Equal(System.Reflection.NullabilityState.NotNull, annotations.Create(choose.ReturnParameter).ReadState);
            var maybe = library.GetMethod("maybe")!;
            Assert.Equal(maybe.GetGenericArguments()[0], maybe.ReturnType);
            Assert.Equal(System.Reflection.NullabilityState.Nullable, annotations.Create(maybe.ReturnParameter).ReadState);
            Assert.Equal(System.Reflection.NullabilityState.Nullable, annotations.Create(maybe.GetParameters()[0]).ReadState);
            var pick = library.GetMethod("fallbackValue")!;
            Assert.Equal(7, pick.MakeGenericMethod(typeof(int?)).Invoke(null, [null, 7]));
            Assert.Equal(0, pick.MakeGenericMethod(typeof(int)).Invoke(null, [0, 7]));
            var call = choose.MakeGenericMethod(typeof(string)).CreateDelegate<Func<string?, string, string>>();
            Assert.Equal("fallback", call(null, "fallback"));
            Assert.Equal("value", call("value", "fallback"));
            var consumer = context.LoadFromAssemblyPath(clientPath).GetType("Module")!;
            Assert.Null(consumer.GetMethod("text")!.Invoke(null, null));
            Assert.Equal(42, consumer.GetMethod("number")!.Invoke(null, null));
            Assert.Equal("client", consumer.GetMethod("fallback")!.CreateDelegate<Func<string>>()());
            foreach (bool imported in new[] { false, true })
            {
                foreach (var mode in new[] { Emit.NullCheckMode.Relaxed, Emit.NullCheckMode.Strict })
                {
                    using var messages = new StringWriter();
                    bool ok = Emit.ClrCompiler.Compile(imported ? [unsafeClient] : [file, unsafeClient],
                        imported ? [libraryPath] : [], null, messages, nullChecks: mode);
                    Assert.Equal(mode == Emit.NullCheckMode.Relaxed, ok);
                    Assert.Equal(4, messages.ToString().Split("Possibly null reference assigned").Length - 1);
                }
            }
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void GenericTypeKindConstraintsSurviveAssemblyBoundaries()
    {
        var (_, parser, library, _) = CompileFixture("genericKinds.neo");
        var (_, clientParser, client, _) = CompileFixture("genericKinds-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("type kinds", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "Kinds.dll");
            var clientPath = Path.Combine(dir.FullName, "KindClient.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([library], [], path, diagnostics), diagnostics.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, diagnostics), diagnostics.ToString());
            var module = context.LoadFromAssemblyPath(path).GetType("Kinds.Module")!;
            Assert.Equal(0, module.GetMethod("number")!.CreateDelegate<Func<int>>()());
            Assert.Equal("neo", module.GetMethod("text")!.CreateDelegate<Func<string>>()());
            Assert.Throws<ArgumentException>(() => module.GetMethod("reference")!.MakeGenericMethod(typeof(int)));
            Assert.Throws<ArgumentException>(() => module.GetMethod("zero")!.MakeGenericMethod(typeof(int?)));
            using var stream = module.GetMethod("stream")!.MakeGenericMethod(typeof(MemoryStream)).CreateDelegate<Func<MemoryStream>>()();
            Assert.True(stream.CanWrite);
            var consumer = context.LoadFromAssemblyPath(clientPath).GetType("Module")!;
            Assert.Equal(0, consumer.GetMethod("forwardValue")!.MakeGenericMethod(typeof(int)).CreateDelegate<Func<int>>()());
            Assert.Equal("ok", consumer.GetMethod("forwardRef")!.MakeGenericMethod(typeof(string)).CreateDelegate<Func<string, string>>()("ok"));
            foreach (var (fixture, reason) in new[] { ("genericKinds-unproven.neo", "must satisfy class"), ("genericKinds-nullable.neo", "must satisfy struct") })
            {
                var (_, invalidParser, invalid, _) = CompileFixture(fixture);
                Assert.False(invalidParser.Diagnostics.HasError);
                using var errors = new StringWriter();
                Assert.False(Emit.ClrCompiler.Compile([library, invalid], [], null, errors));
                Assert.Contains(reason, errors.ToString());
            }
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void GenericConstructionCallsTheClrConstructorForReferencesAndValues()
    {
        var (_, parser, file, _) = CompileFixture("genericConstruction.neo");
        var (_, clientParser, client, _) = CompileFixture("genericConstruction-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("generic construction", isCollectible: true);
        try
        {
            var libraryPath = Path.Combine(dir.FullName, "FactoryLibrary.dll");
            var clientPath = Path.Combine(dir.FullName, "FactoryClient.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], libraryPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [libraryPath], clientPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var library = context.LoadFromAssemblyPath(libraryPath);
            var module = library.GetType("Factories.Module")!;
            var make = module.GetMethod("make")!;
            Assert.True(make.GetGenericArguments()[0].GenericParameterAttributes.HasFlag(System.Reflection.GenericParameterAttributes.DefaultConstructorConstraint));
            Assert.Equal(19, make.MakeGenericMethod(typeof(ConstructedValue)).CreateDelegate<Func<ConstructedValue>>()().Value);
            Assert.Equal(31, module.GetMethod("read")!.CreateDelegate<Func<int>>()());
            Assert.Equal(0, module.GetMethod("number")!.CreateDelegate<Func<int>>()());
            using var stream = (MemoryStream)module.GetMethod("stream")!.Invoke(null, [Activator.CreateInstance(library.GetType("Factories.Factory")!)])!;
            Assert.True(stream.CanRead);
            var create = context.LoadFromAssemblyPath(clientPath).GetType("Module")!.GetMethod("create")!;
            using var imported = create.CreateDelegate<Func<MemoryStream>>()();
            Assert.True(imported.CanWrite);
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void GenericInterfaceMethodsDispatchAndMatchExternalContracts()
    {
        var (_, parser, file, _) = CompileFixture("genericInterfaces.neo");
        var (_, externalParser, external, _) = CompileFixture("genericInterfaces-external.neo");
        Assert.False(parser.Diagnostics.HasError || externalParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "GenericContracts.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file, external], [typeof(IGenericMapper).Assembly.Location], path, errors,
                nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var mapperType = assembly.GetType("Contracts.Mapper")!;
            var mapper = Activator.CreateInstance(mapperType);
            var contract = assembly.GetType("Contracts.IMapper")!;
            var close = contract.GetMethod("close")!;
            Assert.Equal(typeof(IDisposable), Assert.Single(close.GetGenericArguments()[0].GetGenericParameterConstraints()));
            Assert.Null(mapperType.GetMethod("close"));
            using var stream = new MemoryStream();
            close.MakeGenericMethod(typeof(MemoryStream)).Invoke(mapper, [stream]);
            Assert.False(stream.CanRead);
            var module = assembly.GetType("Contracts.Module")!;
            Assert.Equal("ok", module.GetMethod("call")!.Invoke(null, [mapper]));
            Assert.Equal(42, module.GetMethod("infer")!.Invoke(null, [mapper]));
            Assert.Equal(4, mapperType.GetField("called")!.GetValue(mapper));
            var choice = Activator.CreateInstance(assembly.GetType("Contracts.Choice")!);
            Assert.Equal(12, module.GetMethod("choices")!.Invoke(null, [choice]));

            var fromClr = (IGenericMapper)Activator.CreateInstance(assembly.GetType("ExternalMapper")!)!;
            Assert.Equal(13, fromClr.Echo(13));
            var resource = new MemoryStream();
            fromClr.Close(ref resource);
            Assert.False(resource.CanRead);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void GenericOverrideImplementsAnExternalAbstractSlot()
    {
        var (_, parser, file, _) = CompileFixture("genericMembers-external.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ExternalOverride.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [typeof(GenericMemberBase).Assembly.Location], path, errors), errors.ToString());
            var type = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("ExternalChild")!;
            var implementation = (GenericMemberBase)Activator.CreateInstance(type)!;
            using var stream = new MemoryStream();
            Assert.Same(stream, implementation.Keep(stream));
            Assert.False(stream.CanRead);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DeclaredGenericFunctionsRetainClrParametersAndDispatchAcrossReferences()
    {
        var (_, parser, file, _) = CompileFixture("declaredGenerics.neo");
        var (_, clientParser, client, _) = CompileFixture("declaredGenerics-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("declared generics", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "GenericLibrary.dll");
            var clientPath = Path.Combine(dir.FullName, "GenericClient.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var module = context.LoadFromAssemblyPath(path).GetType("GenericTools.Module")!;
            Assert.Equal(11, module.GetMethod("readInt")!.CreateDelegate<Func<int[], int>>()([11]));
            Assert.Equal("key", module.GetMethod("readString")!.CreateDelegate<Func<string, string>>()("key"));
            Assert.Equal(23, module.GetMethod("viaGeneric")!.MakeGenericMethod(typeof(int)).CreateDelegate<Func<int, int>>()(23));
            Assert.Equal("17", module.GetMethod("show")!.MakeGenericMethod(typeof(int)).CreateDelegate<Func<int, string>>()(17));
            var close = module.GetMethod("close")!;
            Assert.Equal(typeof(IDisposable), Assert.Single(close.GetGenericArguments()[0].GetGenericParameterConstraints()));
            var stream = new MemoryStream();
            close.MakeGenericMethod(typeof(MemoryStream)).Invoke(null, [stream]);
            Assert.False(stream.CanRead);
            Assert.Equal(31, context.LoadFromAssemblyPath(clientPath).GetType("Module")!.GetMethod("run")!.Invoke(null, null));
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Theory]
    [InlineData("nullableGenericReference-unbound.neo", "may be a value type")]
    [InlineData("closureCells-byref.neo", "Cannot capture variable")]
    [InlineData("closureCells-readonly.neo", "readonly")]
    [InlineData("genericForeach-unbound.neo", "unique IEnumerable<T>")]
    [InlineData("genericResources-unbound.neo", "requires an IDisposable resource")]
    [InlineData("genericResources-notDisposable.neo", "requires an IDisposable resource")]
    [InlineData("genericConstruction-private.neo", "must satisfy new()")]
    [InlineData("genericConstruction-optional.neo", "must satisfy new()")]
    [InlineData("genericConstruction-unbound.neo", "requires a new() constraint")]
    [InlineData("genericConstruction-args.neo", "only permits parameterless construction")]
    [InlineData("genericConstruction-contract.neo", "preserve generic constraints")]
    [InlineData("genericInterfaces-constraint.neo", "preserve generic constraints")]
    [InlineData("genericInterfaces-arity.neo", "Missing interface implementation")]
    [InlineData("genericMembers-constraints.neo", "preserve generic constraints")]
    [InlineData("genericMembers-access.neo", "hidden")]
    [InlineData("declaredGenerics-constraint.neo", "Unsupported call")]
    [InlineData("declaredGenerics-duplicate.neo", "Duplicate parameter or method")]
    public void InvalidGenericFunctionCallsAndSignaturesAreDiagnosed(string fixture, string expected)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, diagnostics));
        Assert.Contains(expected, diagnostics.ToString());
    }

    [Fact]
    public void LoopHeaderSequencePointsCoverTheTestAndUpdateAndScopeTheCounter()
    {
        var (_, parser, file, _) = CompileFixture("debugLoop.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "DebugLoop.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, true, Emit.NullCheckMode.Strict, true), errors.ToString());
            using var stream = File.OpenRead(path);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
            var entry = Assert.Single(pe.ReadDebugDirectory(), e =>
                e.Type == System.Reflection.PortableExecutable.DebugDirectoryEntryType.EmbeddedPortablePdb);
            using var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
            var symbols = provider.GetMetadataReader();
            var points = symbols.GetMethodDebugInformation(symbols.DebugMetadataHeader!.EntryPoint).GetSequencePoints().ToArray();
            foreach (int line in new[] { 3, 4, 5, 6, 8 }) Assert.Contains(points, point => point.StartLine == line);
            var counterScope = Assert.Single(symbols.LocalScopes.Select(symbols.GetLocalScope), scope =>
                scope.GetLocalVariables().Any(v => symbols.GetString(symbols.GetLocalVariable(v).Name) == "i"));
            int test = points.Single(p => p.StartLine == 4).Offset;
            int after = points.Single(p => p.StartLine == 12).Offset;
            Assert.InRange(test, counterScope.StartOffset, counterScope.EndOffset - 1);
            Assert.True(after >= counterScope.EndOffset);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ExecutableReceivesArgumentsAndReturnsExitCode()
    {
        var (_, parser, parsed, _) = CompileFixture("entryPoint.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Args.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors, executable: true), errors.ToString());
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                ArgumentList = { path, "two words", "second" },
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            using var process = System.Diagnostics.Process.Start(start)!;
            Assert.True(process.WaitForExit(15000));
            Assert.Equal(2, process.ExitCode);
            Assert.Equal("two words", process.StandardOutput.ReadToEnd().TrimEnd());

            var (_, _, invalid, _) = CompileFixture("entryPoint-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors, executable: true));
            Assert.Contains("main must accept", errors.ToString());
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("outArguments-out-var.neo", true)]
    [InlineData("outArguments-ref-var.neo", false)]
    [InlineData("outArguments-out-val.neo", false)]
    public void BclOutArgumentsWriteBackToWritableLocals(string fixture, bool valid)
    {
        var (_, parser, parsed, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Lookup.dll");
            using var errors = new StringWriter();
            Assert.Equal(valid, Emit.ClrCompiler.Compile([parsed], [], path, errors));
            if (!valid)
            {
                Assert.False(File.Exists(path));
                Assert.Contains(fixture, errors.ToString());
                return;
            }
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var lookup = module.GetMethod("Lookup")!.CreateDelegate<Func<string, int>>();
            Assert.Equal(42, lookup("known"));
            Assert.Equal(0, lookup("unknown"));
        }
        finally { directory.Delete(true); }
    }

    private readonly record struct ValueItems(IEnumerable<int> Items) : IEnumerable<int>
    {
        IEnumerator<int> IEnumerable<int>.GetEnumerator() => Items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => throw new NotSupportedException();
    }

    [Fact]
    public void ForeachUsesSequenceConstraintsAndDisposesStructSequenceEnumerators()
    {
        var (_, parser, file, _) = CompileFixture("genericForeach.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("generic foreach", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "GenericForeach.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var api = context.LoadFromAssemblyPath(path).GetType("Module")!;
            var (_, clientParser, client, _) = CompileFixture("genericForeach-client.neo");
            Assert.False(clientParser.Diagnostics.HasError);
            var clientPath = Path.Combine(dir.FullName, "GenericForeachClient.dll");
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, errors), errors.ToString());
            var run = context.LoadFromAssemblyPath(clientPath).GetType("Module")!.GetMethod("run")!.CreateDelegate<Func<string[], string>>();
            Assert.Equal("imported", run(["imported"]));
            var visit = api.GetMethod("visit")!.MakeGenericMethod(typeof(ValueItems)).CreateDelegate<Func<ValueItems, int, int>>();
            int disposals = 0;
            IEnumerable<int> Items()
            {
                try { yield return 42; }
                finally { disposals++; }
            }
            Assert.Equal(21, visit(new(Items()), 2));
            Assert.Throws<DivideByZeroException>(() => visit(new(Items()), 0));
            Assert.Equal(2, disposals);
            Assert.Equal(5, api.GetMethod("sum")!.CreateDelegate<Func<ArraySegment<int>, int>>()(new([1, 2, 3], 1, 2)));
            Assert.Equal(2, api.GetMethod("arrayCount")!.CreateDelegate<Func<string[], int>>()(new[] { "a", "b" }));
            var first = api.GetMethod("fromStrings")!.CreateDelegate<Func<string[], string>>();
            Assert.Equal("a", first(["a"]));
            Assert.Equal("empty", first([]));
            var (_, nullableParser, nullable, _) = CompileFixture("genericForeach-nullable.neo");
            Assert.False(nullableParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([nullable], [], null, errors, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Contains("Possibly null receiver", errors.ToString());
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void ForeachDisposesOnReturnBreakAndException()
    {
        var (_, parser, parsed, _) = CompileFixture("foreachDisposal.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Enumeration.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var visit = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Visit")!.CreateDelegate<Func<IEnumerable<int>, int, int>>();
            int disposals = 0;
            IEnumerable<int> Items()
            {
                try { yield return 42; }
                finally { disposals++; }
            }
            Assert.Equal(0, visit(Items(), 0));
            Assert.Equal(42, visit(Items(), 1));
            Assert.Equal(0, visit(Items(), 2));
            Assert.Throws<DivideByZeroException>(() => visit(Items(), 3));
            Assert.Equal(4, disposals);
        }
        finally { directory.Delete(true); }
    }

    private sealed class GenericOnlyItems : IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator() => Enumerable.Range(1, 3).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
            throw new InvalidOperationException("The non-generic enumeration path was selected.");
    }

    [Fact]
    public void ForeachUsesGenericContractAndConstructedCollectionProperties()
    {
        var (_, parser, parsed, _) = CompileFixture("foreachContracts.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Sum.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var sum = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Sum")!.CreateDelegate<Func<IEnumerable<int>, int>>();
            Assert.Equal(6, sum(new GenericOnlyItems()));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void LogicalOperatorsShortCircuitAndPreserveSideEffects()
    {
        var (_, parser, parsed, _) = CompileFixture("shortCircuit.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Logic.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var evaluate = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Evaluate")!.CreateDelegate<Func<bool, bool, int>>();
            Assert.Equal(10, evaluate(false, true));
            Assert.Equal(10, evaluate(false, false));
            Assert.Equal(0, evaluate(true, false));
            Assert.Equal(11, evaluate(true, true));

            var (_, _, invalid, _) = CompileFixture("shortCircuit-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("two bool operands", errors.ToString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void CountedLoopsHandleNestedBreakContinueAndPostfixValues()
    {
        var (_, parser, parsed, _) = CompileFixture("countedLoops.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Loops.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var run = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Run")!.CreateDelegate<Func<int[], int>>();
            Assert.Equal(10, run([8, 3]));
            Assert.Equal(3, run([]));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ConditionalChainKeepsBranchLocalsScopedAndReturnsFromEachArm()
    {
        var (_, parser, parsed, _) = CompileFixture("conditionalChain.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Branches.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var classify = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Classify")!.CreateDelegate<Func<int, int>>();
            Assert.Equal(10, classify(-1));
            Assert.Equal(20, classify(0));
            Assert.Equal(30, classify(2));
            Assert.Equal(40, classify(3));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void SignedIntegerOperatorsMatchClrArithmetic()
    {
        var (_, parser, parsed, _) = CompileFixture("signedArithmetic.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Arithmetic.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var calculate = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Calculate")!.CreateDelegate<Func<int, int, int>>();
            foreach (var (a, b) in new[] { (int.MinValue, 33), (int.MaxValue, -1), (-17, 2), (5, 5), (0, 32) })
            {
                int expected = ((-a % 7 ^ ~b) << b) | (a >> b);
                if (a < b) expected &= 255;
                if (a >= b) expected *= 3;
                Assert.Equal(expected, calculate(a, b));
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void StringOperatorsUseBclValueSemantics()
    {
        var (_, parser, parsed, _) = CompileFixture("stringOperators.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Text.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var format = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Format")!.CreateDelegate<Func<string?, string?, string>>();
            Assert.Equal("abc:abc=", format(new string("abc".ToCharArray()), new string("abc".ToCharArray())));
            Assert.Equal("abc:ABC!", format("abc", "ABC"));
            Assert.Equal(":=", format(null, null));
            Assert.Equal(":!", format(null, ""));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModuleCallsBindAcrossFilesRegardlessOfInputOrder(bool reverse)
    {
        var (_, _, helper, _) = CompileFixture("moduleCalls-helper.neo");
        var (_, _, worker, _) = CompileFixture("moduleCalls-worker.neo");
        var (_, _, api, _) = CompileFixture("moduleCalls-api.neo");
        NeoParsedFile[] files = [api, worker, helper];
        if (reverse) Array.Reverse(files);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "CrossFile.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile(files, [], path, errors), errors.ToString());
            var run = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("App.Module")!
                .GetMethod("Run")!.CreateDelegate<Func<int, int>>();
            Assert.Equal(43, run(21));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ImportedDllExposesTopLevelDeclarationsByDefault()
    {
        var (_, parser, library, _) = CompileFixture("importedDll-library.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("ModuleImport", isCollectible: true);
        try
        {
            var libPath = Path.Combine(directory.FullName, "Arithmetic.dll");
            var appPath = Path.Combine(directory.FullName, "Consumer.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([library], [], libPath, errors), errors.ToString());
            var (_, _, app, _) = CompileFixture("importedDll-app.neo");
            Assert.True(Emit.ClrCompiler.Compile([app], [libPath], appPath, errors), errors.ToString());
            using var libImage = File.OpenRead(libPath);
            var assembly = context.LoadFromStream(libImage);
            Assert.True(assembly.GetType("Arithmetic.PublicType")!.IsPublic);
            Assert.True(assembly.GetType("Arithmetic.AssemblyOnly")!.IsNotPublic);
            var module = assembly.GetType("Arithmetic.Module")!;
            Assert.Equal(42, module.GetMethod("export")!.CreateDelegate<Func<int>>()());
            using (var appImage = File.OpenRead(appPath))
            {
                var run = context.LoadFromStream(appImage).GetType("Module")!.GetMethod("Run")!.CreateDelegate<Func<int>>();
                Assert.Equal(42, run());
            }
            var (_, _, invalid, _) = CompileFixture("importedDll-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [libPath], appPath, errors));
            Assert.Contains("Hidden", errors.ToString());
        }
        finally
        {
            context.Unload();
            directory.Delete(true);
        }
    }

    [Fact]
    public void BclStaticMembersBindToFieldConstantAndPropertyMetadata()
    {
        var (_, parser, parsed, _) = CompileFixture("staticMembers.neo");
        Assert.False(parser.Diagnostics.HasError);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "StaticMembers.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var check = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("Check")!.CreateDelegate<Func<int, string>>();
            Assert.Equal(string.Empty, check(int.MaxValue));
            Assert.Equal(Environment.NewLine, check(0));
            var (_, _, invalid, _) = CompileFixture("staticMembers-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Invalid assignment", errors.ToString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void NumericAndCharacterLiteralsUseExactClrTypes()
    {
        var (_, parser, parsed, _) = CompileFixture("literals.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Literals.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            T Run<T>(string name) => module.GetMethod(name)!.CreateDelegate<Func<T>>()();
            Assert.Equal(1.5, Run<double>("Root"));
            Assert.Equal(2.5f, Run<float>("SingleRoot"));
            Assert.True(Run<bool>("Digit"));
            Assert.Equal(1UL, Run<ulong>("Wide"));
            Assert.Equal(ulong.MaxValue, Run<ulong>("AllBits"));
            Assert.Equal(123456789.012345678901m, Run<decimal>("Money"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NumericUnaryOperatorsPreserveWidthAndUpdateStorageOnce()
    {
        var (_, parser, file, _) = CompileFixture("unaryNumbers.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Unary.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            byte[] values = [255];
            int[] index = [0];
            Assert.Equal(0, module.GetMethod("next")!.CreateDelegate<Func<byte[], int[], int>>()(values, index));
            Assert.Equal((byte)0, values[0]);
            Assert.Equal(1, index[0]);
            double[] numbers = [3.5];
            Assert.Equal(3.5, module.GetMethod("previous")!.CreateDelegate<Func<double[], double>>()(numbers));
            Assert.Equal(2.5, numbers[0]);
            Assert.Equal(-128, module.GetMethod("negate")!.CreateDelegate<Func<sbyte, int>>()(sbyte.MinValue));
            Assert.Equal(ulong.MaxValue, module.GetMethod("invert")!.CreateDelegate<Func<ulong, ulong>>()(0));
            Assert.Equal(long.MaxValue, module.GetMethod("step")!.CreateDelegate<Func<long, long>>()(long.MinValue));

            var (_, _, invalid, _) = CompileFixture("unaryNumbers-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Bitwise complement requires an integer", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void BoxingUsesClrValueIdentityAndPrefersNumericWidening()
    {
        var (_, parser, file, _) = CompileFixture("boxing.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Boxing.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var box = module.GetMethod("boxInt")!.CreateDelegate<Func<int, object>>();
            var boxed = box(42);
            Assert.Equal(42, Assert.IsType<int>(boxed));
            Assert.NotSame(boxed, box(42));
            var comparable = module.GetMethod("comparable")!.CreateDelegate<Func<int, IComparable>>();
            Assert.Equal(0, comparable(42).CompareTo(42));
            Assert.True(module.GetMethod("sameValue")!.CreateDelegate<Func<int, bool>>()(42));
            var unwrap = module.GetMethod("unwrap")!.CreateDelegate<Func<object, int>>();
            Assert.Equal(42, unwrap(boxed));
            Assert.Throws<InvalidCastException>(() => unwrap(42L));
            Assert.Equal(2, module.GetMethod("choose")!.CreateDelegate<Func<int, int>>()(42));
            var boxOptional = module.GetMethod("boxOptional")!.CreateDelegate<Func<int?, object?>>();
            Assert.Null(boxOptional(null));
            Assert.Equal(42, Assert.IsType<int>(boxOptional(42)));
            var unwrapOptional = module.GetMethod("unwrapOptional")!.CreateDelegate<Func<object?, int?>>();
            Assert.Null(unwrapOptional(null));
            Assert.Equal(42, unwrapOptional(boxed));
            var (_, _, invalid, _) = CompileFixture("boxing-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Expected System.Object", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NullableEqualityUsesUnderlyingOperatorsAndEvaluatesBothOperands()
    {
        var (_, parser, file, _) = CompileFixture("nullableEquality.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "NullableEquality.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var equal = module.GetMethod("equal")!.CreateDelegate<Func<int?, long?, bool>>();
            var different = module.GetMethod("different")!.CreateDelegate<Func<int?, long?, bool>>();
            foreach (int? a in new int?[] { null, -1, 0 })
                foreach (long? b in new long?[] { null, -1, 0, long.MaxValue })
                {
                    Assert.Equal(a == b, equal(a, b));
                    Assert.Equal(a != b, different(a, b));
                }
            var plain = module.GetMethod("plain")!.CreateDelegate<Func<int, int?, bool>>();
            Assert.False(plain(0, null));
            Assert.True(plain(0, 0));
            var floats = module.GetMethod("floats")!.CreateDelegate<Func<double?, double?, bool>>();
            Assert.False(floats(double.NaN, double.NaN));
            var dates = module.GetMethod("dates")!.CreateDelegate<Func<DateTime?, DateTime?, bool>>();
            Assert.True(dates(DateTime.MinValue, DateTime.MaxValue));
            Assert.False(dates(DateTime.MaxValue, DateTime.MaxValue));
            var ordered = module.GetMethod("ordered")!.CreateDelegate<Func<int?[], int[], bool>>();
            int[] trace = [0];
            Assert.False(ordered([null, 0], trace));
            Assert.Equal(12, trace[0]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RefAndOutArgumentsWriteBackToFieldsAndArrayElements()
    {
        var (_, parser, file, _) = CompileFixture("refStorage.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "RefStorage.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var counter = assembly.GetType("Counter")!;
            var advance = counter.GetMethod("advance")!.CreateDelegate<Func<int>>(Activator.CreateInstance(counter));
            Assert.Equal(1, advance());
            Assert.Equal(2, advance());
            var module = assembly.GetType("Module")!;
            int[] values = [2, 3], indices = [1];
            var add = module.GetMethod("arrayValue")!.CreateDelegate<Func<int[], int[], int>>();
            Assert.Equal(8, add(values, indices));
            Assert.Equal(new[] { 2, 8 }, values);
            Assert.Equal(2, indices[0]);
            var matrix = new int[2, 1];
            var parse = module.GetMethod("matrixValue")!.CreateDelegate<Func<int[,], string, bool>>();
            Assert.True(parse(matrix, "42"));
            Assert.Equal(42, matrix[1, 0]);
            Assert.False(parse(matrix, "abc"));
            Assert.Equal(0, matrix[1, 0]);
            (int, int)[] pairs = [(4, 5)];
            var increment = module.GetMethod("pairValue")!.CreateDelegate<Func<(int, int)[], int>>();
            Assert.Equal(6, increment(pairs));
            Assert.Equal((4, 6), pairs[0]);

            var (_, _, invalid, _) = CompileFixture("refStorage-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("requires a writable storage location", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SpanIndexersPreserveWritableAndReadonlyReferences()
    {
        var (_, parser, file, _) = CompileFixture("spanElements.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "SpanElements.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var edit = module.GetMethod("edit")!.CreateDelegate<Func<Span<int>, int[], int>>();
            var read = module.GetMethod("read")!.CreateDelegate<Func<ReadOnlySpan<int>, int>>();
            Span<int> values = stackalloc int[] { 9 };
            int[] index = [0];
            Assert.Equal(13, edit(values, index));
            Assert.Equal(1, index[0]);
            Assert.Equal(13, read(values));
            Assert.Equal(21, module.GetMethod("editFirst")!.CreateDelegate<Func<Span<int>, int>>()(values));
            Assert.Equal(21, values[0]);
            var (_, _, invalid, _) = CompileFixture("spanElements-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("readonly storage", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void IndexedForeachEvaluatesSourceOnceAndReadsElementsAsItAdvances()
    {
        var (_, parser, file, _) = CompileFixture("indexedForeach.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "IndexedForeach.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var sum = module.GetMethod("sum")!.CreateDelegate<Func<ReadOnlySpan<int>, int>>();
            Assert.Equal(0, sum([]));
            Assert.Equal(5, sum([2, -1, 3, 0, 9]));
            Span<int> items = stackalloc int[] { 2, 3 };
            Assert.Equal(14, module.GetMethod("changed")!.CreateDelegate<Func<Span<int>, int>>()(items));
            Assert.Equal(2, items[0]);
            Assert.Equal(10, items[1]);
            var arraySum = module.GetMethod("arraySum")!.CreateDelegate<Func<int[], int[], int>>();
            int[] calls = [0];
            int[] primes = [2, 3, 5];
            Assert.Equal(10, arraySum(primes, calls));
            Assert.Equal(1, calls[0]);
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) arraySum(primes, calls);
            long loopBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.Equal(0L, loopBytes);
            Assert.Equal(101, calls[0]);
            var length = module.GetMethod("textLength")!.CreateDelegate<Func<string, int>>();
            Assert.Equal(3, length("A🐈"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StaticMethodsUseClrStaticDispatchAndCannotSupplyInstanceContracts()
    {
        var (_, parser, file, _) = CompileFixture("staticMethods.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "StaticMethods.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var type = assembly.GetType("Arithmetic")!;
            var sum = type.GetMethod("sum")!;
            Assert.True(sum.IsStatic);
            Assert.Equal(42, sum.CreateDelegate<Func<int, int, int>>()(19, 4));
            var instance = Activator.CreateInstance(type);
            Assert.Equal(41, type.GetMethod("instanceCall")!.CreateDelegate<Func<int, int>>(instance)(20));
            Assert.Equal(42, assembly.GetType("Module")!.GetMethod("invoke")!.CreateDelegate<Func<int>>()());
            var (_, _, invalid, _) = CompileFixture("staticMethods-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Missing interface implementation", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StaticFieldInitializationIsOrderedAndSharedByInstances()
    {
        var (_, parser, file, _) = CompileFixture("staticFields.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "StaticFields.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var type = assembly.GetType("Counter")!;
            var first = type.GetField("first")!;
            Assert.True(first.IsStatic && first.IsInitOnly);
            Assert.Equal(41, first.GetValue(null));
            var a = Activator.CreateInstance(type);
            Assert.Equal(42, type.GetField("snapshot")!.GetValue(a));
            Assert.Equal(43, type.GetMethod("increment")!.Invoke(a, null));
            var b = Activator.CreateInstance(type);
            Assert.Equal(43, type.GetField("snapshot")!.GetValue(b));
            Assert.Equal(44, type.GetMethod("increment")!.Invoke(b, null));
            Assert.Equal(44, assembly.GetType("Module")!.GetMethod("read")!.CreateDelegate<Func<int>>()());
            var (_, _, invalid, _) = CompileFixture("staticFields-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("readonly storage", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ModuleFieldsAreSharedAcrossFilesAndReferencedAssemblies()
    {
        var (_, stateParser, state, _) = CompileFixture("moduleFields-state.neo");
        var (_, clientParser, client, _) = CompileFixture("moduleFields-client.neo");
        Assert.False(stateParser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("module-fields", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "State.dll");
            var app = Path.Combine(dir.FullName, "App.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([client, state], [], app, errors), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([state], [], path, errors), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], app, errors), errors.ToString());
            var module = context.LoadFromAssemblyPath(path).GetType("counters.Module")!;
            Assert.Null(module.GetField("seed"));
            Assert.True(module.GetField("start")!.IsInitOnly);
            var consumer = context.LoadFromAssemblyPath(app);
            Assert.Equal(42, consumer.GetType("client.Module")!.GetMethod("advance")!.CreateDelegate<Func<int>>()());
            var reader = consumer.GetType("client.Reader")!;
            Assert.Equal(42, reader.GetMethod("current")!.Invoke(Activator.CreateInstance(reader), null));
            Assert.Equal(42, module.GetField("count")!.GetValue(null));
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void ReferenceCastsUseClrIdentityAndRuntimeTypeChecks()
    {
        var (_, parser, file, _) = CompileFixture("referenceCasts.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ReferenceCasts.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var derived = module.GetMethod("create")!.Invoke(null, null);
            Assert.Equal(assembly.GetType("Derived"), derived!.GetType());
            var score = module.GetMethod("score")!;
            Assert.Equal(42, score.Invoke(null, [derived]));
            var wrong = Activator.CreateInstance(assembly.GetType("Base")!);
            var failure = Assert.Throws<System.Reflection.TargetInvocationException>(() => score.Invoke(null, [wrong]));
            Assert.IsType<InvalidCastException>(failure.InnerException);
            var text = module.GetMethod("text")!.CreateDelegate<Func<object, string>>();
            Assert.Same(string.Empty, text(string.Empty));
            Assert.Null(text(null!));
            Assert.Throws<InvalidCastException>(() => text(1));
            var compare = module.GetMethod("compare")!.CreateDelegate<Func<IComparable, IConvertible>>();
            Assert.Same(string.Empty, compare(string.Empty));
            var (_, _, invalid, _) = CompileFixture("referenceCasts-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Unsupported explicit conversion", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AbstractBaseRequiresOverridesAndDispatchesFromBcl()
    {
        var (_, parser, file, _) = CompileFixture("abstractBase.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AbstractBase.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var comparer = (Comparer<int>)Activator.CreateInstance(assembly.GetType("AlsoReverse")!)!;
            int[] numbers = [0, int.MinValue, int.MaxValue, 1];
            Array.Sort(numbers, comparer);
            Assert.Equal(new[] { int.MaxValue, 1, 0, int.MinValue }, numbers);
            var order = assembly.GetType("Module")!.GetMethod("order")!.CreateDelegate<Func<int, int, int>>();
            Assert.True(order(3, 2) < 0);
            var (_, _, invalid, _) = CompileFixture("abstractBase-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Missing override for abstract member", errors.ToString());
            Assert.Contains("Compare", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PrimaryConstructorsAndInlinePropertyAccessorsEmitClrMembers()
    {
        var (_, parser, file, _) = CompileFixture("primaryProperties.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Primary.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var player = assembly.GetType("Primary.Player")!;
            var instance = Activator.CreateInstance(player, 42);
            Assert.Equal(42, player.GetProperty("id")!.GetValue(instance));
            Assert.Equal("", player.GetProperty("name")!.GetValue(instance));
            Assert.True(player.GetProperty("health")!.SetMethod!.IsPrivate);
            Assert.Equal(true, player.GetProperty("isAlive")!.GetValue(instance));
            Assert.Null(player.GetProperty("isAlive")!.SetMethod);
            var playerLevel = player.GetProperty("level")!;
            foreach (var (input, expected) in new[] { (0, 1), (30, 30), (101, 100) })
            {
                playerLevel.SetValue(instance, input);
                Assert.Equal(expected, playerLevel.GetValue(instance));
            }
            var item = assembly.GetType("Primary.Module")!.GetMethod("create")!.Invoke(null, null)!;
            var type = item.GetType();
            Assert.Equal("a", type.GetProperty("key")!.GetValue(item));
            Assert.Null(type.GetProperty("key")!.SetMethod);
            Assert.Null(type.GetProperty("seed"));
            Assert.Equal(3, type.GetProperty("id")!.GetValue(item));
            type.GetProperty("count")!.SetValue(item, 6);
            Assert.Equal(12, type.GetProperty("doubled")!.GetValue(item));
            type.GetMethod("grow")!.Invoke(item, null);
            Assert.Equal(4, type.GetProperty("size")!.GetValue(item));
            Assert.True(type.GetProperty("size")!.SetMethod!.IsPrivate);
            var level = type.GetProperty("level")!;
            Assert.Equal(1, level.GetValue(item));
            level.SetValue(item, 4);
            Assert.Equal(40, level.GetValue(item));
            var manual = assembly.GetType("Primary.Manual")!;
            Assert.Equal(9, manual.GetProperty("id")!.GetValue(Activator.CreateInstance(manual, 9)));
            var (_, deniedParser, denied, _) = CompileFixture("primaryProperties-denied.neo");
            Assert.False(deniedParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([file, denied], [], path, errors));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PropertyInitializersRunInterleavedWithFieldsAndBypassSetters()
    {
        var (_, parser, file, _) = CompileFixture("propertyInitializers.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Initializers.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var meter = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Meter")!;
            Assert.Equal(2, meter.GetProperty("seed")!.GetValue(null));
            Assert.Equal(3, meter.GetField("afterSeed")!.GetValue(null));
            foreach (int serial in new[] { 2, 3 })
            {
                var instance = Activator.CreateInstance(meter);
                Assert.Equal(4, meter.GetProperty("adjusted")!.GetValue(instance));
                Assert.Equal(4, meter.GetField("snapshot")!.GetValue(instance));
                Assert.Equal(serial, meter.GetProperty("serial")!.GetValue(instance));
            }
            var derived = Activator.CreateInstance(meter.Assembly.GetType("Derived")!);
            Assert.Equal(4, meter.GetField("snapshot")!.GetValue(derived));
            meter.GetProperty("adjusted")!.SetValue(derived, 7);
            Assert.Equal(70, meter.GetProperty("adjusted")!.GetValue(derived));
            var (_, _, invalid, _) = CompileFixture("propertyInitializers-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("initializer requires backing storage", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PropertyAccessorsImplementExternalInterfaceSlots()
    {
        var (_, parser, file, _) = CompileFixture("interfaceProperties.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "InterfaceProperties.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var box = (System.Runtime.CompilerServices.IStrongBox)Activator.CreateInstance(assembly.GetType("Box")!)!;
            Assert.Equal("initial", box.Value);
            var original = new object();
            box.Value = original;
            Assert.Same(original, box.GetType().GetProperty("Value")!.GetValue(box));
            var replace = assembly.GetType("Module")!.GetMethod("replace")!
                .CreateDelegate<Func<System.Runtime.CompilerServices.IStrongBox, object, object>>();
            var replacement = new object();
            Assert.Same(replacement, replace(box, replacement));
            Assert.Same(replacement, box.Value);
            var change = (System.ComponentModel.IChangeTracking)Activator.CreateInstance(assembly.GetType("Change")!)!;
            Assert.True(change.IsChanged);
            change.AcceptChanges();
            Assert.False(change.IsChanged);

            var (_, _, invalid, _) = CompileFixture("interfaceProperties-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("set_Value", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PropertyOverridesReuseBaseSlotsAndSatisfyAbstractBclAccessors()
    {
        var (_, parser, file, _) = CompileFixture("virtualProperties.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "VirtualProperties.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var child = assembly.GetType("Child")!;
            var instance = Activator.CreateInstance(child);
            var baseProperty = assembly.GetType("Base")!.GetProperty("value")!;
            var property = child.GetProperty("value")!;
            Assert.Equal(baseProperty.GetMethod, property.GetMethod!.GetBaseDefinition());
            Assert.True(property.SetMethod!.IsFinal);
            Assert.Equal(42, baseProperty.GetValue(instance));
            baseProperty.SetValue(instance, 7);
            Assert.Equal(7, assembly.GetType("Module")!.GetMethod("read")!.Invoke(null, [instance]));
            using var writer = (TextWriter)Activator.CreateInstance(assembly.GetType("Writer")!)!;
            Assert.Same(System.Text.Encoding.UTF8, writer.Encoding);
            var (_, _, invalid, _) = CompileFixture("virtualProperties-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("No overridable base accessor matches", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DeclaredByRefMethodsPreserveModesAcrossVirtualAndModuleCalls()
    {
        var (_, parser, file, _) = CompileFixture("byRefFunctions.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ByRefFunctions.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var method = module.GetMethod("update")!;
            Assert.False(method.GetParameters()[0].IsOut);
            int value = 40;
            Assert.Equal(42, method.CreateDelegate<UpdateNumber>()(ref value));
            Assert.Equal(42, value);
            var forward = module.GetMethod("forward")!;
            Assert.True(forward.GetParameters()[1].IsOut);
            var parse = forward.CreateDelegate<ParseNumber>();
            Assert.True(parse("-12", out value));
            Assert.Equal(-12, value);
            Assert.False(parse("invalid", out value));
            Assert.Equal(0, value);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("byRefFunctions-wrongMode.neo", "Unsupported call")]
    [InlineData("byRefFunctions-overrideMode.neo", "No overridable base method matches")]
    [InlineData("byRefFunctions-unassigned.neo", "Out parameter value must be assigned")]
    public void ByRefMethodsRejectInvalidPrograms(string fixture, string diagnostic)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var errors = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, errors));
        Assert.Contains(diagnostic, errors.ToString());
    }

    [Fact]
    public void ByRefLambdaParametersMatchDelegateModesAndWriteBack()
    {
        var (_, parser, file, _) = CompileFixture("byRefLambdas.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string[] references = [typeof(UpdateNumber).Assembly.Location];
            var path = Path.Combine(dir.FullName, "ByRefLambdas.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], references, path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var update = module.GetMethod("update")!.CreateDelegate<Func<UpdateNumber>>()();
            int value = 41;
            Assert.Equal(42, update(ref value));
            Assert.Equal(42, value);
            var parse = module.GetMethod("parse")!.CreateDelegate<Func<ParseNumber>>()();
            Assert.True(parse("-12", out value));
            Assert.Equal(-12, value);
            Assert.True(parse.Method.GetParameters()[1].IsOut);
            var choose = module.GetMethod("choose")!.CreateDelegate<Func<ParseNumber>>()();
            Assert.True(choose("yes", out value));
            Assert.Equal(1, value);
            Assert.False(choose("no", out value));
            Assert.Equal(0, value);
            var (_, _, invalid, _) = CompileFixture("byRefLambdas-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], references, path, errors));
            Assert.Contains("Out parameter value must be assigned", errors.ToString());
            foreach (var (fixture, diagnostic) in new[] {
                ("byRefLambdas-earlyRead.neo", "Out parameter value must be assigned"),
                ("byRefLambdas-wrongMode.neo", "Lambda parameter mode or type does not match")
            })
            {
                var (_, _, rejected, _) = CompileFixture(fixture);
                using var message = new StringWriter();
                Assert.False(Emit.ClrCompiler.Compile([rejected], references, path, message));
                Assert.Contains(diagnostic, message.ToString());
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EscapingLambdasShareLexicalBindingsAndSeparateLoopIterations()
    {
        var (_, parser, file, _) = CompileFixture("closureCells.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Closures.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var api = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Closures.Module")!;
            void CheckGeneric<T>(T initial, T next)
            {
                var box = api.Assembly.GetType("Closures.CellBox`1")!.MakeGenericType(typeof(T));
                var instance = Activator.CreateInstance(box, initial)!;
                var reader = (Func<T>)box.GetMethod("reader")!.Invoke(instance, null)!;
                var exchange = (Func<T, T>)box.GetMethod("exchange")!.Invoke(instance, null)!;
                Assert.Equal(initial, exchange(next));
                Assert.Equal(next, reader());
                var remember = api.GetMethod("remember")!.MakeGenericMethod(typeof(T)).CreateDelegate<Func<T, Func<T, T>>>();
                var repeat = api.GetMethod("repeatForEach")!.MakeGenericMethod(typeof(T)).CreateDelegate<Func<T[], T, T[]>>();
                Assert.Equal(new[] { next, next }, repeat([initial, initial], next));
                var swap = remember(initial);
                Assert.Equal(initial, swap(next));
                Assert.Equal(next, swap(initial));
            }
            CheckGeneric(11, 25);
            CheckGeneric("first", "second");
            var deferred = api.GetMethod("deferredNew")!.MakeGenericMethod(typeof(List<int>))
                .CreateDelegate<Func<Func<Func<List<int>>>>>()();
            Assert.NotSame(deferred()(), deferred()());
            var counter = api.Assembly.GetType("Closures.Counter")!;
            var firstCounter = Activator.CreateInstance(counter, 2)!;
            var secondCounter = Activator.CreateInstance(counter, 10)!;
            var read = (Func<int>)counter.GetMethod("read")!.Invoke(firstCounter, null)!;
            var step = (Func<int>)counter.GetMethod("step")!.Invoke(firstCounter, [3])!;
            var nestedRead = (Func<Func<int>>)counter.GetMethod("nestedReader")!.Invoke(secondCounter, null)!;
            var shadow = (Func<int, int>)counter.GetMethod("shadow")!.Invoke(secondCounter, null)!;
            Assert.Same(firstCounter, read.Target);
            Assert.Equal(5, step());
            Assert.Equal(5, read());
            Assert.Equal(10, nestedRead()());
            Assert.Null(shadow.Target);
            Assert.Equal(4, shadow(3));
            var counters = api.GetMethod("counters")!.CreateDelegate<Func<int, Func<int>[]>>();
            var first = counters(10);
            var second = counters(100);
            Assert.Equal(12, first[1]());
            Assert.Equal(13, first[0]());
            Assert.Equal(13, first[1]());
            Assert.Equal(102, second[1]());
            var steps = api.GetMethod("steps")!.CreateDelegate<Func<int, Func<int, int>>>()(2);
            Assert.Equal(5, steps(3));
            Assert.Equal(9, steps(4));
            var nested = api.GetMethod("nested")!.CreateDelegate<Func<int, Func<int, Func<int>>>>()(0);
            var one = nested(1);
            var ten = nested(10);
            Assert.Equal(1, one());
            Assert.Equal(11, ten());
            Assert.Equal(12, one());
            var items = api.GetMethod("items")!.CreateDelegate<Func<int[], List<Func<int>>>>();
            Assert.Equal(new[] { 2, 4, 6 }, items([2, 4, 6]).Select(f => f()).ToArray());
            var shifted = api.GetMethod("shifted")!.CreateDelegate<Func<int[], int, int[]>>();
            Assert.Equal(new[] { 8, 9 }, shifted([2, 3], 5));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ArrowLambdasCompileToTypedClrDelegates()
    {
        var (_, parser, file, _) = CompileFixture("arrowLambdas.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ArrowLambdas.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var adder = module.GetMethod("adder")!.CreateDelegate<Func<Func<int, int, long>>>()();
            Assert.Equal(3L, adder(-2, 5));
            Assert.Null(adder.Target);
            var mutate = module.GetMethod("mutate")!.CreateDelegate<Func<Action<List<int>>>>()();
            var numbers = new List<int> { 4 };
            mutate(numbers);
            Assert.Equal(5, numbers[0]);
            Assert.Equal(42, module.GetMethod("answer")!.CreateDelegate<Func<Func<int>>>()()());
            Assert.Equal(42, module.GetMethod("run")!.CreateDelegate<Func<int>>()());
            var (_, _, invalid, _) = CompileFixture("arrowLambdas-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Lambda parameter count", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DelegateCallsPreserveCapturedStateConversionsAndExceptionIdentity()
    {
        var (_, parser, file, _) = CompileFixture("delegateCalls.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Callbacks.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var apply = module.GetMethod("apply")!.CreateDelegate<Func<Func<long, long>, int, long>>();
            Assert.Equal(4294967294L, apply(n => n * 2, int.MaxValue));
            var visit = module.GetMethod("visit")!.CreateDelegate<Action<Action<int>, int>>();
            var log = new List<int>();
            Action<int> record = log.Add;
            record += n => log.Add(-n);
            visit(record, 3);
            Assert.Equal(new[] { 3, -3 }, log);
            var error = new InvalidOperationException();
            Assert.Same(error, Assert.Throws<InvalidOperationException>(() => visit(n => throw error, 0)));
            var type = assembly.GetType("Holder")!;
            var holder = Activator.CreateInstance(type);
            type.GetProperty("callback")!.SetValue(holder, (Func<int, int>)(n => n + log.Count));
            Assert.Equal(6, module.GetMethod("fromProperty")!.Invoke(null, [holder, 4]));
            var fromFactory = module.GetMethod("fromFactory")!.CreateDelegate<Func<Func<Func<int, int>>, int, int>>();
            int calls = 0;
            Assert.Equal(7, fromFactory(() => { calls++; return n => n + 1; }, 6));
            Assert.Equal(1, calls);
            var (_, _, invalid, _) = CompileFixture("delegateCalls-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("not callable", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void PropertiesExposeStandardClrAccessorsAndUseNeoImplementations()
    {
        var (_, parser, file, _) = CompileFixture("properties.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Properties.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var type = assembly.GetType("Meter")!;
            var meter = Activator.CreateInstance(type);
            var doubled = type.GetProperty("doubled")!;
            Assert.Equal("get_doubled", doubled.GetMethod!.Name);
            Assert.True(doubled.SetMethod!.IsSpecialName);
            doubled.SetValue(meter, 10);
            Assert.Equal(5, type.GetProperty("count")!.GetValue(meter));
            Assert.Equal(14, assembly.GetType("Module")!.GetMethod("edit")!.Invoke(null, [meter]));
            Assert.Equal(14, doubled.GetValue(meter));
            Assert.Null(type.GetProperty("snapshot")!.SetMethod);
            Assert.Equal(1, type.GetProperty("instances")!.GetValue(null));
            Assert.Empty(type.GetFields());
            var (_, _, invalid, _) = CompileFixture("properties-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Expected System.Int32, found System.Boolean", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExternalBaseMembersBindThroughNeoInheritance()
    {
        var (_, parser, file, _) = CompileFixture("externalBase.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ExternalBase.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var type = assembly.GetType("MoreNumbers")!;
            var items = (System.Collections.ObjectModel.Collection<int>)Activator.CreateInstance(type)!;
            Assert.Equal(1, type.GetMethod("append")!.Invoke(items, [10]));
            var module = assembly.GetType("Module")!;
            Assert.Equal(11, module.GetMethod("first")!.Invoke(null, [items]));
            Assert.Equal(11, items[0]);
            type.GetMethod("reset")!.Invoke(items, null);
            Assert.Empty(items);
            using var cursor = (MemoryStream)Activator.CreateInstance(assembly.GetType("Cursor")!)!;
            Assert.Equal(42, module.GetMethod("read")!.CreateDelegate<Func<MemoryStream, int>>()(cursor));
            var (_, _, invalid, _) = CompileFixture("externalBase-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("ClearItems", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EnumCastsPreserveUnderlyingIntegerSemantics()
    {
        var (_, parser, file, _) = CompileFixture("enumCasts.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "EnumCasts.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var narrow = module.GetMethod("narrow")!.CreateDelegate<Func<long, uint>>();
            Assert.Equal(255U, narrow(-1));
            Assert.Equal(1U, narrow(257));
            Assert.Equal(ulong.MaxValue, module.GetMethod("maximum")!.CreateDelegate<Func<ulong>>()());
            Assert.Equal((DayOfWeek)77, module.GetMethod("external")!.CreateDelegate<Func<int, DayOfWeek>>()(77));
            Assert.Equal(-2L, module.GetMethod("decode")!.CreateDelegate<Func<DayOfWeek, long>>()((DayOfWeek)(-2)));
            Assert.Equal((byte)254, Convert.ToByte(module.GetMethod("convert")!.Invoke(null, [(DayOfWeek)(-2)])));
            var (_, _, invalid, _) = CompileFixture("enumCasts-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Expected System.Byte", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EnumConstantsAndSignaturesRoundTripThroughClrMetadata()
    {
        var (_, parser, file, _) = CompileFixture("enums.neo");
        var (_, clientParser, client, _) = CompileFixture("enums-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("enum-test", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "Choices.dll");
            var app = Path.Combine(dir.FullName, "Client.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], app, errors), errors.ToString());
            var assembly = context.LoadFromAssemblyPath(path);
            var status = assembly.GetType("choices.Status")!;
            Assert.Equal(typeof(short), Enum.GetUnderlyingType(status));
            Assert.Equal((short)-1, status.GetField("next")!.GetRawConstantValue());
            var current = assembly.GetType("choices.Module")!.GetMethod("current")!.Invoke(null, null);
            Assert.Equal(Enum.Parse(status, "ready"), current);
            Assert.Equal(current, assembly.GetType("choices.Module")!.GetMethod("boxed")!.Invoke(null, null));
            Assert.True(context.LoadFromAssemblyPath(app).GetType("Module")!.GetMethod("verify")!.CreateDelegate<Func<bool>>()());
            var (_, _, invalid, _) = CompileFixture("enums-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("outside the range", errors.ToString());
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void SourceStructsPreserveValuesAndWritableAddresses()
    {
        var (_, parser, file, _) = CompileFixture("structValues.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "StructValues.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var position = assembly.GetType("Position")!;
            Assert.True(position.IsValueType && position.IsLayoutSequential);
            var x = position.GetField("x")!;
            var original = module.GetMethod("create")!.Invoke(null, null)!;
            Assert.Equal(4, position.GetField("y")!.GetValue(original));
            var copy = module.GetMethod("copy")!.Invoke(null, [original]);
            Assert.Equal(8, x.GetValue(copy));
            Assert.Equal(3, x.GetValue(original));
            object?[] arguments = [original];
            module.GetMethod("advance")!.Invoke(null, arguments);
            Assert.Equal(4, x.GetValue(arguments[0]));
            Assert.Equal(original, module.GetMethod("box")!.Invoke(null, [original]));
            var particle = assembly.GetType("Particle")!;
            var array = Array.CreateInstance(particle, 1);
            module.GetMethod("move")!.Invoke(null, [array]);
            Assert.Equal(7, x.GetValue(particle.GetField("position")!.GetValue(array.GetValue(0))));
            var (_, invalidParser, invalid, _) = CompileFixture("structLayout-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Recursive struct field layout", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task StructMethodsUpdateTheCorrectReceiver()
    {
        var (_, parser, file, _) = CompileFixture("structMethods.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "StructMethods.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var counter = assembly.GetType("Counter")!;
            var field = counter.GetField("n")!;
            var step = assembly.GetType("IStep")!.GetMethod("step")!;
            object?[] argument = [Activator.CreateInstance(counter)];
            Assert.Equal(1, module.GetMethod("advance")!.Invoke(null, argument));
            Assert.Equal(2, module.GetMethod("runConstrained")!.Invoke(null, argument));
            Assert.Equal(2, field.GetValue(argument[0]));
            var boxed = module.GetMethod("boxed")!.Invoke(null, argument);
            Assert.Equal(3, step.Invoke(boxed, null));
            Assert.IsAssignableFrom<IDisposable>(boxed).Dispose();
            module.GetMethod("release")!.Invoke(null, argument);
            Assert.Equal(2, counter.GetField("disposalCount")!.GetValue(null));
            Assert.Equal(1, step.Invoke(boxed, null));
            Assert.Equal(2, field.GetValue(argument[0]));
            Assert.Equal(17, module.GetMethod("generic")!.Invoke(null, argument));
            var items = Array.CreateInstance(counter, 1);
            Assert.Equal(1, module.GetMethod("element")!.Invoke(null, [items]));
            Assert.Equal(1, field.GetValue(items.GetValue(0)));
            var gate = new TaskCompletionSource();
            var pending = Assert.IsAssignableFrom<Task<int>>(counter.GetMethod("delayed")!.Invoke(argument[0], [gate.Task]));
            Assert.False(pending.IsCompleted);
            gate.SetResult();
            Assert.Equal(3, await pending);
            Assert.Equal(2, field.GetValue(argument[0]));
            var (_, invalidParser, invalid, _) = CompileFixture("structInterface-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Missing interface implementation", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ZeroInitializationChecksStructFieldsAndArrayElements()
    {
        var (_, parser, safe, _) = CompileFixture("zeroInitialization.neo");
        var (_, invalidParser, invalid, _) = CompileFixture("zeroInitialization-invalid.neo");
        var (_, clientParser, client, _) = CompileFixture("zeroInitialization-client.neo");
        Assert.False(parser.Diagnostics.HasError || invalidParser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ZeroValues.dll");
            using var messages = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([safe], [], path, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var entry = module.GetMethod("create")!.Invoke(null, null)!;
            var label = entry.GetType().GetField("label")!.GetValue(entry)!;
            Assert.Equal("ready", label.GetType().GetField("text")!.GetValue(label));
            Assert.Single((Array)module.GetMethod("entries")!.Invoke(null, null)!);
            Assert.Empty((Array)module.GetMethod("empty")!.Invoke(null, null)!);
            Assert.Equal(3, ((Array)module.GetMethod("optional")!.Invoke(null, [3])!).Length);
            var matrix = module.GetMethod("numbers")!.CreateDelegate<Func<int, int, int[,]>>()(2, 3);
            Assert.Equal(2, matrix.GetLength(0));
            Assert.Equal(3, matrix.GetLength(1));
            Assert.Equal(0, module.GetMethod("zero")!.Invoke(null, null));
            Assert.Null(module.GetMethod("emptyText")!.Invoke(null, null));
            var maybes = (Array)module.GetMethod("maybe")!.Invoke(null, [1])!;
            Assert.Equal(label.GetType(), Nullable.GetUnderlyingType(maybes.GetType().GetElementType()!));
            Assert.Null(maybes.GetValue(0));
            foreach (var mode in new[] { Emit.NullCheckMode.Strict, Emit.NullCheckMode.Relaxed })
            {
                messages.GetStringBuilder().Clear();
                Assert.Equal(mode == Emit.NullCheckMode.Relaxed, Emit.ClrCompiler.Compile([safe, invalid], [], null, messages, nullChecks: mode));
                foreach (var diagnostic in new[] { "member text is initialized", "member label is initialized", "member entry is initialized",
                    "member label is read before initialization", "elements of type Entry", "elements of type String", "elements of type T",
                    "zero value of Entry", "zero value of T", "Writable array element nullability" })
                    Assert.Contains(diagnostic, messages.ToString());
                messages.GetStringBuilder().Clear();
                Assert.Equal(mode == Emit.NullCheckMode.Relaxed, Emit.ClrCompiler.Compile([client], [path], null, messages, nullChecks: mode));
                Assert.Contains("elements of type Entry", messages.ToString());
                Assert.DoesNotContain("elements of type Optional", messages.ToString());
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StructPropertiesPreserveStorageAndInterfaceContracts()
    {
        var (_, parser, library, _) = CompileFixture("structProperties.neo");
        var (_, clientParser, client, _) = CompileFixture("structProperties-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("StructProperties", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "Properties.dll");
            var clientPath = Path.Combine(dir.FullName, "Client.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([library], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var asm = context.LoadFromAssemblyPath(path);
            var consumer = context.LoadFromAssemblyPath(clientPath).GetType("Module")!;
            var module = asm.GetType("Module")!;
            var gauge = asm.GetType("Gauge")!;
            var level = gauge.GetProperty("level")!;
            var ticks = gauge.GetProperty("ticks")!;
            Assert.True(ticks.SetMethod!.IsPrivate);
            Assert.Null(gauge.GetProperty("doubled")!.SetMethod);
            object?[] args = [Activator.CreateInstance(gauge)];
            Assert.Equal(2, level.GetValue(args[0]));
            module.GetMethod("update")!.Invoke(null, args);
            Assert.Equal(10, level.GetValue(args[0]));
            module.GetMethod("advance")!.Invoke(null, args);
            Assert.Equal(22, level.GetValue(args[0]));
            consumer.GetMethod("advance")!.Invoke(null, args);
            Assert.Equal(46, level.GetValue(args[0]));
            Assert.Equal(188, consumer.GetMethod("write")!.Invoke(null, args));
            Assert.Equal(2, ticks.GetValue(args[0]));
            var box = module.GetMethod("boxed")!.Invoke(null, args);
            var contract = asm.GetType("ILevel")!.GetProperty("level")!;
            contract.SetValue(box, 4);
            Assert.Equal(8, contract.GetValue(box));
            Assert.Equal(94, level.GetValue(args[0]));
            var array = (Array)consumer.GetMethod("empty")!.Invoke(null, [1])!;
            module.GetMethod("element")!.Invoke(null, [array]);
            Assert.Equal(12, level.GetValue(array.GetValue(0)));

            foreach (var (fixture, message) in new[] {
                ("readonly", "readonly storage"), ("private", "readonly storage"),
                ("cycle", "Recursive struct field layout"), ("required", "member name is initialized") })
            {
                var (_, badParser, invalid, _) = CompileFixture($"structProperties-{fixture}.neo");
                Assert.False(badParser.Diagnostics.HasError);
                diagnostics.GetStringBuilder().Clear();
                Assert.False(Emit.ClrCompiler.Compile([library, invalid], [], null, diagnostics, nullChecks: Emit.NullCheckMode.Strict));
                Assert.Contains(message, diagnostics.ToString());
            }
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public async Task GenericStructsPreserveFieldsCopiesAndClosedTypeContracts()
    {
        var (_, parser, library, _) = CompileFixture("genericStructs.neo");
        var (_, clientParser, client, _) = CompileFixture("genericStructs-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("GenericStructs", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "Pairs.dll");
            var clientPath = Path.Combine(dir.FullName, "Client.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([library], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var assembly = context.LoadFromAssemblyPath(path);
            var consumer = context.LoadFromAssemblyPath(clientPath).GetType("Module")!;
            var api = assembly.GetType("Pairs.Module")!;
            var pair = assembly.GetType("Pairs.Pair`1")!;
            Assert.True(pair.IsValueType && pair.IsGenericTypeDefinition);
            var ints = pair.MakeGenericType(typeof(int));
            var texts = pair.MakeGenericType(typeof(string));
            var original = Activator.CreateInstance(ints, 1, 4)!;
            object?[] args = [original];
            Assert.Equal(4, api.GetMethod("update")!.Invoke(null, args));
            Assert.Equal(4, ints.GetProperty("second")!.GetValue(original));
            Assert.Equal(9, consumer.GetMethod("update")!.Invoke(null, args));
            Assert.Equal(3, ints.GetField("first")!.GetValue(args[0]));
            Assert.Equal(12, ints.GetProperty("second")!.GetValue(args[0]));
            Assert.Equal(13, api.GetMethod("choose")!.Invoke(null, args));
            foreach (var module in new[] { api, consumer })
            {
                var words = module.GetMethod("create")!.Invoke(null, null)!;
                Assert.IsType(texts, words);
                Assert.Null(texts.GetField("first")!.GetValue(module.GetMethod("blanks")!.Invoke(null, null)));
                var array = (Array)module.GetMethod("empty")!.Invoke(null, [1])!;
                Assert.Equal(0, ints.GetProperty("second")!.GetValue(array.GetValue(0)));
            }
            var gate = new TaskCompletionSource();
            var later = Assert.IsAssignableFrom<Task<int>>(ints.GetMethod("later")!.Invoke(args[0], [gate.Task]));
            Assert.False(later.IsCompleted);
            gate.SetResult();
            Assert.Equal(12, await later);
            foreach (var imported in new[] { true, false })
            {
                foreach (var fixture in new[] { "invalid", "constraint" })
                {
                    var (_, invalidParser, invalid, _) = CompileFixture($"genericStructs-{fixture}.neo");
                    Assert.False(invalidParser.Diagnostics.HasError);
                    diagnostics.GetStringBuilder().Clear();
                    Assert.False(Emit.ClrCompiler.Compile(imported ? [invalid] : [library, invalid], imported ? [path] : [], null,
                        diagnostics, nullChecks: Emit.NullCheckMode.Strict));
                    if (fixture == "constraint") Assert.Contains("constraints", diagnostics.ToString());
                    else
                    {
                        Assert.Contains("Zero-initialized array", diagnostics.ToString());
                        Assert.Contains("zero value", diagnostics.ToString());
                        Assert.Contains("Possibly null reference", diagnostics.ToString());
                    }
                }
            }
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void WritableReferenceContractsCheckInputOutputAndElementNullability()
    {
        var (_, parser, library, _) = CompileFixture("byRefNullability.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "RefContracts.dll");
            using var messages = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([library], [], path, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            var api = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("RefContracts.Module")!;
            Assert.Equal(5, api.GetMethod("length")!.Invoke(null, null));

            var (_, safeParser, safeExternal, _) = CompileFixture("byRefNullability-external.neo");
            Assert.False(safeParser.Diagnostics.HasError);
            string fixture = typeof(ReferenceContractFixtures).Assembly.Location;
            Assert.True(Emit.ClrCompiler.Compile([safeExternal], [fixture], null, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            var (_, badParser, invalid, _) = CompileFixture("byRefNullability-invalid.neo");
            var (_, externalParser, badExternal, _) = CompileFixture("byRefNullability-external-invalid.neo");
            Assert.False(badParser.Diagnostics.HasError || externalParser.Diagnostics.HasError);
            void Check(NeoParsedFile[] files, string[] references, int expected)
            {
                foreach (var mode in new[] { Emit.NullCheckMode.Strict, Emit.NullCheckMode.Relaxed })
                {
                    messages.GetStringBuilder().Clear();
                    Assert.Equal(mode == Emit.NullCheckMode.Relaxed, Emit.ClrCompiler.Compile(files, references, null, messages, nullChecks: mode));
                    var severity = mode == Emit.NullCheckMode.Strict ? "error" : "warning";
                    Assert.Equal(expected, messages.ToString().Split($" {severity}: Nullability of ").Length - 1);
                }
            }
            Check([library, invalid], [], 5);
            Check([invalid], [path], 5);
            Check([badExternal], [fixture], 2);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StaticInitializationChecksTheClrExecutionOrder()
    {
        NeoParsedFile Source(string suffix)
        {
            var (_, parser, file, _) = CompileFixture($"staticInitialization-{suffix}.neo");
            Assert.False(parser.Diagnostics.HasError);
            return file;
        }

        var a = Source("a");
        var b = Source("b");
        var early = Source("0-invalid");
        var invalid = Source("invalid");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var messages = new StringWriter();
            foreach (var files in new[] { new[] { a, b }, [b, a] })
            {
                var path = Path.Combine(dir.FullName, files[0] == a ? "Forward.dll" : "Reverse.dll");
                Assert.True(Emit.ClrCompiler.Compile(files, [], path, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
                var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
                var module = assembly.GetType("Startup.Module")!;
                Assert.Equal("ready", module.GetField("assigned")!.GetValue(null));
                Assert.Equal("ready", module.GetField("after")!.GetValue(null));
                Assert.Equal("ok", module.GetField("answer")!.GetValue(null));
                Assert.Equal("filled", assembly.GetType("Startup.Conditional")!.GetField("selected")!.GetValue(null));
                messages.GetStringBuilder().Clear();
                Assert.False(Emit.ClrCompiler.Compile([.. files, early], [], null, messages, nullChecks: Emit.NullCheckMode.Strict));
                Assert.Contains("member seed is read before initialization", messages.ToString());
            }

            foreach (var mode in new[] { Emit.NullCheckMode.Strict, Emit.NullCheckMode.Relaxed })
            {
                messages.GetStringBuilder().Clear();
                var path = Path.Combine(dir.FullName, mode + ".dll");
                var ok = Emit.ClrCompiler.Compile([invalid], [], path, messages, nullChecks: mode);
                Assert.Equal(mode == Emit.NullCheckMode.Relaxed, ok);
                Assert.Equal(ok, File.Exists(path));
                string diagnostics = messages.ToString();
                var severity = mode == Emit.NullCheckMode.Strict ? "error" : "warning";
                Assert.Equal(7, diagnostics.Split($" {severity}: Non-nullable ").Length - 1);
                foreach (var member in new[] { "second", "text", "title", "name" })
                    Assert.Contains($"member {member} is read before initialization", diagnostics);
                foreach (var member in new[] { "record", "name" })
                    Assert.Contains($"static member {member} may be uninitialized", diagnostics);
                if (ok)
                {
                    var asm = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
                    Assert.Null(asm.GetType("StaticState.Module")!.GetField("first")!.GetValue(null));
                }
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ImportedUnknownReferencesAndMutableContainersPreserveNullability()
    {
        NeoParsedFile Source(string name)
        {
            var (_, parser, file, _) = CompileFixture(name + ".neo");
            Assert.False(parser.Diagnostics.HasError);
            return file;
        }
        var safe = Source("unknownExternal");
        var legacy = Source("unknownExternal-invalid");
        var containers = Source("containerNullability-invalid");
        var inferred = Source("inferredContainerNullability-invalid");
        var dir = Directory.CreateTempSubdirectory();
        string[] references = [typeof(LegacyReferenceFixture).Assembly.Location];
        try
        {
            using var messages = new StringWriter();
            var path = Path.Combine(dir.FullName, "Checked.dll");
            Assert.True(Emit.ClrCompiler.Compile([safe], references, path, messages, nullChecks: Emit.NullCheckMode.Strict), messages.ToString());
            var api = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal(0, api.GetMethod("guarded")!.Invoke(null, null));
            Assert.Null(api.GetMethod("optional")!.Invoke(null, null));
            Assert.Equal("missing", api.GetMethod("guardedItems")!.Invoke(null, null));
            var strings = new List<string> { "ok" };
            Assert.Same(strings, api.GetMethod("widen")!.Invoke(null, [strings]));
            foreach (var mode in new[] { Emit.NullCheckMode.Strict, Emit.NullCheckMode.Relaxed })
            {
                messages.GetStringBuilder().Clear();
                path = Path.Combine(dir.FullName, mode + ".dll");
                var ok = Emit.ClrCompiler.Compile([legacy, containers, inferred], references, path, messages, nullChecks: mode);
                Assert.Equal(mode == Emit.NullCheckMode.Relaxed, ok);
                Assert.Equal(ok, File.Exists(path));
                var severity = mode == Emit.NullCheckMode.Strict ? "error" : "warning";
                string diagnostics = messages.ToString();
                Assert.Equal(6, diagnostics.Split($" {severity}: Unknown reference nullability").Length - 1);
                Assert.Equal(8, diagnostics.Split($" {severity}: Generic argument nullability").Length - 1);
                Assert.Contains($" {severity}: Possibly null receiver", diagnostics);
                if (ok)
                {
                    var relaxed = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
                    Assert.Null(relaxed.GetMethod("uncheckedText")!.Invoke(null, null));
                }
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void BclValueReceiversPreserveAddressableStorage()
    {
        var (_, parser, file, _) = CompileFixture("valueReceivers.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ValueReceivers.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var present = module.GetMethod("present")!.CreateDelegate<Func<int?, bool>>();
            Assert.False(present(null));
            Assert.True(present(0));
            var fallback = module.GetMethod("fallback")!.CreateDelegate<Func<int?, int>>();
            Assert.Equal(-1, fallback(null));
            Assert.Equal(42, fallback(42));
            var items = new SpinWait[1];
            int[] index = [0];
            var advance = module.GetMethod("advance")!.CreateDelegate<Func<SpinWait[], int[], int>>();
            Assert.Equal(1, advance(items, index));
            Assert.Equal(1, index[0]);
            Assert.Equal(1, items[0].Count);
            var matrix = new SpinWait[1, 1];
            module.GetMethod("advanceMatrix")!.CreateDelegate<Action<SpinWait[,]>>()(matrix);
            Assert.Equal(1, matrix[0, 0].Count);
            System.Drawing.Point[] points = [new(2, 3)];
            index[0] = 0;
            module.GetMethod("move")!.CreateDelegate<Action<System.Drawing.Point[], int[]>>()(points, index);
            Assert.Equal(new System.Drawing.Point(6, 3), points[0]);
            Assert.Equal(1, index[0]);
            Assert.Equal(0, module.GetMethod("readOnlyCount")!.CreateDelegate<Func<SpinWait, int>>()(default));
            Assert.Equal("Int32", module.GetMethod("typeName")!.CreateDelegate<Func<int, string>>()(42));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NullableValueSyntaxSupportsClrSignaturesAndTargetTypedNull()
    {
        var (_, parser, file, _) = CompileFixture("nullableValues.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "NullableValues.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var maybe = module.GetMethod("maybe")!.CreateDelegate<Func<bool, int, long?>>();
            Assert.Null(maybe(false, -3));
            Assert.Equal(-3L, maybe(true, -3));
            var present = module.GetMethod("present")!.CreateDelegate<Func<int?, bool>>();
            var missing = module.GetMethod("missing")!.CreateDelegate<Func<int?, bool>>();
            Assert.False(present(null));
            Assert.True(present(0));
            Assert.True(missing(null));
            Assert.False(missing(0));
            Assert.Equal(new int?[] { 1, null }, module.GetMethod("values")!.CreateDelegate<Func<int?[]>>()());
            var items = new List<int?> { null };
            Assert.Same(items, module.GetMethod("items")!.CreateDelegate<Func<List<int?>, List<int?>>>()(items));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AttributeArraysAndTypeOperandsRoundTripThroughClrMetadata()
    {
        var (_, parser, file, _) = CompileFixture("attributeTypes.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AttributeTypes.dll");
            using var diagnostics = new StringWriter();
            string[] references = [typeof(SchemaAttribute).Assembly.Location];
            Assert.True(Emit.ClrCompiler.Compile([file], references, path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var payload = assembly.GetType("Payload")!;
            var kind = assembly.GetType("Kind")!;
            var tag = Assert.IsType<SchemaAttribute>(Attribute.GetCustomAttribute(kind, typeof(SchemaAttribute)));
            Assert.Same(payload, tag.Model);
            Assert.Equal(new string?[] { "名字", null }, tag.Names);
            Assert.Equal(new Type?[] { typeof(int[,]), typeof(List<string>), null }, tag.Types);
            Assert.Equal(new object?[] { 42, "value", payload, DayOfWeek.Wednesday, null }, tag.Values);
            Assert.Equal(new[] { DayOfWeek.Friday }, tag.Days);
            var empty = Assert.IsType<SchemaAttribute>(Attribute.GetCustomAttribute(payload, typeof(SchemaAttribute)));
            Assert.Same(kind, empty.Model);
            Assert.Empty(empty.Names);
            Assert.Empty(empty.Types!);
            Assert.Null(empty.Days);
            var module = assembly.GetType("Module")!;
            Assert.Same(payload, module.GetMethod("elementType")!.CreateDelegate<Func<Type>>()());
            Assert.Same(typeof(int?[,]), module.GetMethod("matrixType")!.CreateDelegate<Func<Type>>()());
            var (_, invalidParser, invalid, _) = CompileFixture("attributeArray-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([invalid], references, null, diagnostics));
            Assert.Contains("constructor", diagnostics.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExportedAttributesRetainTargetsArgumentsAndCallerContracts()
    {
        var (_, parser, api, _) = CompileFixture("clrAttributes.neo");
        var (_, tagParser, tags, _) = CompileFixture("attributeTags.neo");
        Assert.False(parser.Diagnostics.HasError || tagParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Attributes.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([api, tags], [typeof(MetadataTagAttribute).Assembly.Location], path, diagnostics), diagnostics.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var obsolete = Assert.IsType<ObsoleteAttribute>(Assert.Single(module.GetMethod("legacy")!.GetCustomAttributes(typeof(ObsoleteAttribute), false)));
            Assert.Equal("use ready", obsolete.Message);
            Assert.Equal("NEO1001", obsolete.DiagnosticId);
            Assert.True(assembly.GetType("Old")!.IsDefined(typeof(ObsoleteAttribute), false));
            Assert.True(assembly.GetType("Old")!.GetProperty("score")!.IsDefined(typeof(ObsoleteAttribute), false));
            Assert.True(assembly.GetType("Options")!.IsDefined(typeof(FlagsAttribute), false));
            Assert.True(module.GetField("oldValue")!.IsDefined(typeof(ObsoleteAttribute), false));
            Assert.True(module.GetMethod("source")!.GetParameters()[1].IsDefined(typeof(System.Runtime.CompilerServices.CallerArgumentExpressionAttribute), false));
            Assert.Equal("3 + 4", module.GetMethod("use")!.CreateDelegate<Func<string>>()());
            var applied = assembly.GetType("Tagged")!.GetCustomAttributes(typeof(MetadataTagAttribute), false).Cast<MetadataTagAttribute>().ToArray();
            Assert.Equal(2, applied.Length);
            var tag = Assert.Single(applied, a => a.Name == "测试");
            Assert.Equal(DayOfWeek.Friday, tag.Day);
            Assert.True(tag.Enabled);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("clrAttributes-target.neo", "cannot be applied")]
    [InlineData("clrAttributes-duplicate.neo", "Duplicate attribute")]
    [InlineData("clrAttributes-name.neo", "Invalid named argument")]
    public void InvalidAttributesAreRejected(string fixture, string expected)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, diagnostics));
        Assert.Contains(expected, diagnostics.ToString());
    }

    [Fact]
    public void DeclaredOptionalParametersRoundTripThroughClrMetadata()
    {
        var (_, parser, file, _) = CompileFixture("declaredDefaults.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "DeclaredDefaults.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var amount = module.GetMethod("amount")!;
            Assert.All(amount.GetParameters(), p => Assert.True(p.IsOptional && p.HasDefaultValue));
            Assert.Equal(-7L, amount.GetParameters()[0].RawDefaultValue);
            Assert.Equal(10, amount.GetParameters()[1].RawDefaultValue);
            Assert.Equal(14L, module.GetMethod("run")!.CreateDelegate<Func<long>>()());
            Assert.Equal(42, module.GetMethod("count")!.CreateDelegate<Func<int>>()());
            Assert.Equal(-12.50m, module.GetMethod("priceFromNeo")!.CreateDelegate<Func<decimal>>()());
            Assert.Equal(-12.50m, module.GetMethod("price")!.GetParameters()[0].DefaultValue);
            Assert.Equal(9, module.GetMethod("number")!.GetParameters()[0].DefaultValue);
            Assert.Equal("neo", module.GetMethod("label")!.GetParameters()[0].DefaultValue);
            Assert.Null(module.GetMethod("absent")!.GetParameters()[0].DefaultValue);
            Assert.Equal(DayOfWeek.Friday, module.GetMethod("day")!.GetParameters()[0].DefaultValue);
            Assert.True(module.GetMethod("localEnum")!.CreateDelegate<Func<bool>>()());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("declaredDefaults-required.neo", "required parameter cannot follow")]
    [InlineData("declaredDefaults-byref.neo", "ref or out parameter cannot")]
    [InlineData("declaredDefaults-expression.neo", "literal or an enum member")]
    [InlineData("declaredDefaults-null.neo", "Null assigned to non-nullable")]
    public void InvalidParameterDefaultsAreDiagnosedAtTheDeclaration(string fixture, string message)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, diagnostics, nullChecks: Emit.NullCheckMode.Strict));
        Assert.Contains(message, diagnostics.ToString());
    }

    [Fact]
    public void CallerInfoUsesSourceNamesLocationsAndOriginalExpressions()
    {
        var (_, parser, file, _) = CompileFixture("callerInfo.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "CallerInfo.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [typeof(CallerDetails).Assembly.Location], path, diagnostics,
                nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var source = Path.Combine(FindRepoRoot(), "tests", "fixtures", "compiler", "callerInfo.neo");
            Assert.Equal(new CallerDetails("origin", source, 3), module.GetField("origin")!.GetValue(null));
            Assert.Equal(new CallerDetails("details", source, 5), module.GetMethod("details")!.CreateDelegate<Func<CallerDetails>>()());
            var lambda = module.GetMethod("fromLambda")!.CreateDelegate<Func<Func<CallerDetails>>>()();
            Assert.Equal(new CallerDetails("fromLambda", source, 7), lambda());
            Assert.Equal(new CallerDetails("given", "file", 77), module.GetMethod("explicitDetails")!.CreateDelegate<Func<CallerDetails>>()());
            Assert.Equal("(value /* keep */ +\n        0x10)", module.GetMethod("text")!.CreateDelegate<Func<int, string>>()(1));
            Assert.Equal("(\"a\" + \"b\")", module.GetMethod("receiver")!.CreateDelegate<Func<string>>()());
            var require = module.GetMethod("require")!.CreateDelegate<Action<string?>>();
            Assert.Equal("value", Assert.Throws<ArgumentNullException>(() => require(null)).ParamName);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ImportedOptionalParametersEmitClrDefaultsAtTheCallSite()
    {
        var (_, parser, file, _) = CompileFixture("optionalArguments.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Defaults.dll");
            using var diagnostics = new StringWriter();
            string[] references = [typeof(OptionalFixture).Assembly.Location];
            Assert.True(Emit.ClrCompiler.Compile([file], references, path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var input = Path.Combine(dir.FullName, "input.txt");
            await File.WriteAllLinesAsync(input, ["one", "two"]);
            var read = module.GetMethod("lines")!.CreateDelegate<Func<string, Task<string[]>>>();
            Assert.Equal(new[] { "one", "two" }, await read(input));
            Assert.Equal(42, module.GetMethod("instance")!.CreateDelegate<Func<int>>()());
            Assert.Equal("value/Friday", module.GetMethod("label")!.CreateDelegate<Func<string>>()());
            Assert.Equal("new/Friday", module.GetMethod("overridden")!.CreateDelegate<Func<string>>()());
            Assert.Equal(12.50m, module.GetMethod("price")!.CreateDelegate<Func<decimal>>()());
            Assert.Equal(1234, module.GetMethod("ticks")!.CreateDelegate<Func<long>>()());
            Assert.Equal(0, module.GetMethod("zero")!.CreateDelegate<Func<int>>()());
            Assert.Null(module.GetMethod("absent")!.CreateDelegate<Func<string?>>()());
            Assert.Equal(1, module.GetMethod("exact")!.CreateDelegate<Func<int>>()());
            Assert.Equal(8, module.GetMethod("extended")!.CreateDelegate<Func<int, int>>()(5));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("optionalArguments-ambiguous.neo", "Ambiguous call")]
    [InlineData("optionalArguments-required.neo", "Unsupported call")]
    public void OptionalParameterBindingRejectsInvalidCalls(string fixture, string diagnostic)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [typeof(OptionalFixture).Assembly.Location], null, diagnostics));
        Assert.Contains(diagnostic, diagnostics.ToString());
    }

    [Fact]
    public void ExplicitMethodArgumentsHandleNestedTypesConversionsAndNullableProjections()
    {
        var (_, parser, file, _) = CompileFixture("explicitGenericCalls.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ExplicitCalls.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Empty(module.GetMethod("empty")!.CreateDelegate<Func<int[]>>()());
            Assert.Empty(module.GetMethod("nested")!.CreateDelegate<Func<List<int>[]>>()());
            Assert.Equal(new long[] { 7, 7 }, module.GetMethod("wide")!.CreateDelegate<Func<long[]>>()());
            Assert.Equal(new[] { 2, 1 }, module.GetMethod("select")!.CreateDelegate<Func<string[], int[]>>()(["ab", "c"]));
            Assert.True(module.GetMethod("shift")!.CreateDelegate<Func<int, int, bool>>()(2, 8));
            Assert.Equal(new string?[] { null, null }, module.GetMethod("optional")!.CreateDelegate<Func<int[], string?[]>>()([2, 3]));
            Assert.Equal(new string?[] { null, null }, module.GetMethod("repeatNull")!.CreateDelegate<Func<string?[]>>()());
            var (_, invalidParser, invalid, _) = CompileFixture("explicitGenerics-nullability.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            using var warnings = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([invalid], [], null, warnings), warnings.ToString());
            Assert.Equal(3, warnings.ToString().Split(": warning:").Length - 1);
            using var errors = new StringWriter();
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], null, errors, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Equal(warnings.ToString().Replace(": warning:", ": error:"), errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LinqProjectionInfersExpressionBlockAndDependentLambdaResults()
    {
        var (_, parser, linq, _) = CompileFixture("linqProjection.neo");
        var (_, second, dependent, _) = CompileFixture("projectionDependencies.neo");
        Assert.False(parser.Diagnostics.HasError || second.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Projection.dll");
            using var diagnostics = new StringWriter();
            string[] references = [typeof(ExtensionFixtures.Receiver).Assembly.Location];
            Assert.True(Emit.ClrCompiler.Compile([linq, dependent], references, path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            Assert.Single(assembly.GetTypes());
            Assert.Equal(7, module.GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                .Count(m => m.Name.StartsWith("<lambda_", StringComparison.Ordinal)));
            string[] words = ["abc", "", "z"];
            Assert.Equal(new[] { 3, 0, 1 }, module.GetMethod("lengths")!.CreateDelegate<Func<string[], int[]>>()(words));
            Assert.Equal(new[] { 3, 1, 3 }, module.GetMethod("indexed")!.CreateDelegate<Func<string[], int[]>>()(words));
            Assert.Equal(new long[] { 3, 0, 1 }, module.GetMethod("block")!.CreateDelegate<Func<string[], long[]>>()(words));
            Assert.Equal(new[] { 7, 9 }, module.GetMethod("flatten")!.CreateDelegate<Func<int[][], int[]>>()([[], [7, 9]]));
            var query = module.GetMethod("lazyLengths")!.CreateDelegate<Func<string[], IEnumerable<int>>>()(words);
            var calls = module.GetField("calls")!;
            Assert.Equal(0, calls.GetValue(null));
            Assert.Equal(new[] { 3, 0, 1 }, query.ToArray());
            Assert.Equal(3, calls.GetValue(null));
            var nonempty = module.GetMethod("nonempty")!.CreateDelegate<Func<string, bool>>();
            Assert.True(nonempty("a"));
            Assert.False(nonempty(""));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ImportedExtensionsRespectMembersFlowAndEvaluationOrder()
    {
        var (_, parser, linq, _) = CompileFixture("linqExtensions.neo");
        var (_, otherParser, custom, _) = CompileFixture("customExtensions.neo");
        Assert.False(parser.Diagnostics.HasError || otherParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Extensions.dll");
            using var diagnostics = new StringWriter();
            string[] references = [typeof(ExtensionFixtures.Receiver).Assembly.Location];
            Assert.True(Emit.ClrCompiler.Compile([linq, custom], references, path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var positive = module.GetMethod("positive")!.CreateDelegate<Func<int[], int[]>>();
            Assert.Equal(new[] { 3, 5 }, positive([3, -1, 5]));
            Assert.Equal(9, module.GetMethod("choose")!.CreateDelegate<Func<int>>()());
            var guarded = module.GetMethod("guarded")!.CreateDelegate<Func<string?, int>>();
            Assert.Equal(0, guarded(null));
            Assert.Equal(4, guarded("text"));
            int value = 3;
            Assert.Equal(10, module.GetMethod("bump")!.CreateDelegate<UpdateNumber>()(ref value));
            Assert.Equal(4, value);
            Assert.Equal(122, module.GetMethod("run")!.CreateDelegate<Func<int>>()());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("extensions-ambiguous.neo", "FirstExtensions.Shared", "SecondExtensions.Shared")]
    [InlineData("extensions-missingImport.neo", "Unsupported call", "Where")]
    [InlineData("extensions-ordinary.neo", "Unsupported call", "Ordinary")]
    public void ExtensionLookupDiagnosesUnavailableAndAmbiguousMethods(string fixture, string first, string second)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [typeof(ExtensionFixtures.Receiver).Assembly.Location], null, diagnostics));
        Assert.Contains(first, diagnostics.ToString());
        Assert.Contains(second, diagnostics.ToString());
    }

    [Fact]
    public void InferredGenericMethodsExecuteLinqOverArraysAndLists()
    {
        var (_, parser, file, _) = CompileFixture("linqInference.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "LinqInference.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var item = module.Assembly.GetType("Item")!;
            var items = Array.CreateInstance(item, 3);
            Assert.Equal(2, module.GetMethod("chooseByResult")!.Invoke(null, null));
            Assert.Equal(32, module.GetMethod("exactScore")!.Invoke(null, null));
            foreach (var (index, score) in new[] { (0, 4), (1, -2), (2, 4) })
                items.SetValue(Activator.CreateInstance(item, score), index);
            var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(item))!;
            list.Add(items.GetValue(0));
            var selectedItems = (Array)module.GetMethod("selectedItems")!.Invoke(null, [list])!;
            Assert.Same(items.GetValue(0), selectedItems.GetValue(0));
            Assert.Equal(new[] { 4, 4 }, (int[])module.GetMethod("scores")!.Invoke(null, [items])!);
            Assert.Equal(new[] { 8, 8, -4, 8, 8 }, (int[])module.GetMethod("paired")!.Invoke(null, [items])!);
            var filter = module.GetMethod("positive")!.CreateDelegate<Func<int[], int[]>>();
            Assert.Equal(new[] { 2, 3 }, filter([-1, 2, 0, 3]));
            Assert.Empty(filter([]));
            var first = module.GetMethod("first")!.CreateDelegate<Func<List<string>, string>>();
            Assert.Equal("hello", first(["hello", "bye"]));
            Assert.Throws<InvalidOperationException>(() => first([]));
            var repeat = module.GetMethod("repeat")!.CreateDelegate<Func<int, int[]>>();
            Assert.Equal(new[] { 7, 7, 7 }, repeat(7));
            var project = module.GetMethod("project")!.CreateDelegate<Func<int[], Func<int, string>, string[]>>();
            Assert.Equal(new[] { "n2", "n3" }, project([2, 3], n => $"n{n}"));
            var convert = module.GetMethod("convert")!.CreateDelegate<Func<List<int>, Converter<int, string>, List<string>>>();
            Assert.Equal(new[] { "v4", "v5" }, convert([4, 5], n => $"v{n}"));
            var enumName = module.GetMethod("enumName")!.CreateDelegate<Func<DayOfWeek, string?>>();
            Assert.Equal("Monday", enumName(DayOfWeek.Monday));
            Assert.Null(enumName((DayOfWeek)8));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("explicitGenerics-wrongArity.neo", "Empty")]
    [InlineData("explicitGenerics-constraint.neo", "GetName")]
    [InlineData("explicitGenerics-nongeneric.neo", "plain")]
    [InlineData("linqProjection-invalid.neo", "Select")]
    [InlineData("linqInference-unbound.neo", "System.Linq.Enumerable.Empty")]
    [InlineData("linqInference-constraint.neo", "System.Enum.GetName")]
    public void InferenceRejectsUnboundOrInvalidGenericArguments(string fixture, string methodName)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, diagnostics));
        Assert.Contains(methodName, diagnostics.ToString());
    }

    [Theory]
    [InlineData("linqProjection-invalid.neo", 3, "Cannot infer", "selector", "System.Linq.Enumerable.Select")]
    [InlineData("lambda-overload-ambiguous.neo", 5, "Ambiguous call to pick", "System.Int32", "System.String")]
    [InlineData("linqInference-constraint.neo", 2, "System.Enum.GetName", "satisfy System.Enum", "System.Int32")]
    [InlineData("explicitGenerics-constraint.neo", 2, "System.Enum.GetName", "satisfy System.Enum", "System.Int32")]
    [InlineData("linqInference-unbound.neo", 2, "Cannot infer", "TResult", "System.Linq.Enumerable.Empty")]
    public void GenericCallDiagnosticsIdentifyFailureAtCallSite(string fixture, int line, string reason, string first, string second)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, diagnostics));
        var message = diagnostics.ToString();
        Assert.Contains($"{fixture}:{line}:", message);
        Assert.Contains(reason, message);
        Assert.Contains(first, message);
        Assert.Contains(second, message);
    }

    [Fact]
    public void GenericArrayArgumentsPreserveRankElementTypeAndNullability()
    {
        var (_, parser, file, _) = CompileFixture("genericArrayTypes.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "GenericArrays.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var values = new Dictionary<int, string?[]> { [0] = ["old"] };
            var clear = module.GetMethod("clear")!.CreateDelegate<Func<Dictionary<int, string?[]>, string?>>();
            Assert.Null(clear(values));
            Assert.Null(values[0][0]);

            var shapes = module.GetMethod("shapes")!;
            var nested = new List<string?[][,]>();
            Assert.Same(nested, shapes.CreateDelegate<Func<List<string?[][,]>, List<string?[][,]>>>()(nested));
            var info = new System.Reflection.NullabilityInfoContext();
            foreach (var parameter in new[] { shapes.GetParameters()[0], shapes.ReturnParameter })
            {
                var outer = info.Create(parameter).GenericTypeArguments.Single();
                Assert.True(outer.Type.IsSZArray);
                Assert.Equal(System.Reflection.NullabilityState.Nullable, outer.ReadState);
                var inner = outer.ElementType!;
                Assert.Equal(2, inner.Type.GetArrayRank());
                Assert.Equal(System.Reflection.NullabilityState.NotNull, inner.ReadState);
                Assert.Equal(System.Reflection.NullabilityState.Nullable, inner.ElementType!.ReadState);
            }
            var numbers = new List<int?[,]> { new int?[,] { { 1, null } } };
            Assert.Same(numbers, module.GetMethod("numbers")!.CreateDelegate<Func<List<int?[,]>, List<int?[,]>>>()(numbers));
            var (_, invalidParser, invalid, _) = CompileFixture("genericArrayTypes-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], null, diagnostics));
            Assert.Contains("Invalid array element type System.Void", diagnostics.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NullableReferenceContractsSurviveEmissionAndReflection()
    {
        var (_, parser, file, _) = CompileFixture("nullableReferences.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "NullableApi.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var info = new System.Reflection.NullabilityInfoContext();
            var optional = System.Reflection.NullabilityState.Nullable;
            var required = System.Reflection.NullabilityState.NotNull;
            Assert.Equal(optional, info.Create(module.GetField("label")!).WriteState);
            var property = info.Create(assembly.GetType("Entry")!.GetProperty("title")!);
            Assert.Equal(optional, property.ReadState);
            Assert.Equal(optional, property.WriteState);
            Assert.Equal(required, info.Create(module.GetMethod("required")!.ReturnParameter).ReadState);
            Assert.Equal(optional, info.Create(module.GetMethod("choose")!.GetParameters()[1]).WriteState);
            var nested = info.Create(module.GetMethod("nested")!.ReturnParameter);
            Assert.Equal(required, nested.GenericTypeArguments[1].ReadState);
            Assert.Equal(optional, nested.GenericTypeArguments[1].GenericTypeArguments[0].ReadState);
            var entries = info.Create(module.GetMethod("entries")!.ReturnParameter);
            Assert.Equal(required, entries.ReadState);
            Assert.Equal(optional, entries.ElementType!.ReadState);
            Assert.Equal(optional, info.Create(module.GetMethod("clear")!.ReturnParameter).ReadState);
            Assert.Null(module.GetMethod("empty")!.CreateDelegate<Func<string?>>()());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NullableReferencesNarrowOnGuardsAndWarnOnUnsafeUses()
    {
        var (_, parser, safe, _) = CompileFixture("nullFlow.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "NullFlow.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([safe], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var length = module.GetMethod("length")!.CreateDelegate<Func<string?, int>>();
            Assert.Equal(0, length(null));
            Assert.Equal(4, length("test"));
            Assert.Equal("", module.GetMethod("select")!.CreateDelegate<Func<string?, string>>()(null));
            Assert.False(module.GetMethod("hasText")!.CreateDelegate<Func<string?, bool>>()(null));

            var (_, invalidParser, invalid, _) = CompileFixture("nullFlow-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            using var warnings = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([invalid], [], null, warnings), warnings.ToString());
            Assert.Equal(7, warnings.ToString().Split(": warning:").Length - 1);
            using var errors = new StringWriter();
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], null, errors, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Equal(warnings.ToString().Replace(": warning:", ": error:"), errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ImportedPostconditionsTrackTheCorrectBranchAndArgument()
    {
        var (_, parser, file, _) = CompileFixture("bclNullGuards.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Guards.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var length = module.GetMethod("length")!.CreateDelegate<Func<string?, int>>();
            Assert.Equal(0, length(null));
            Assert.Equal(3, length("abc"));
            foreach (var method in new[] { "both", "either" })
            {
                var sum = module.GetMethod(method)!.CreateDelegate<Func<string?, string?, int>>();
                Assert.Equal(0, sum(null, "b"));
                Assert.Equal(0, sum("a", null));
                Assert.Equal(3, sum("ab", "c"));
            }
            var major = module.GetMethod("major")!.CreateDelegate<Func<string?, int>>();
            Assert.Equal(17, major("17.2"));
            Assert.Equal(-1, major("bad"));
            var require = module.GetMethod("require")!.CreateDelegate<Func<string?, int>>();
            Assert.Equal(2, require("ab"));
            Assert.Throws<ArgumentNullException>(() => require(null));
            var fileName = module.GetMethod("fileName")!.CreateDelegate<Func<string?, string>>();
            Assert.Equal("b", fileName("a/b"));
            Assert.Equal("", fileName(null));

            var (_, invalidParser, invalid, _) = CompileFixture("bclNullGuards-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            string[] references = [typeof(NullContracts).Assembly.Location];
            using var warnings = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([invalid], references, null, warnings), warnings.ToString());
            Assert.Equal(6, warnings.ToString().Split(": warning:").Length - 1);
            using var errors = new StringWriter();
            Assert.False(Emit.ClrCompiler.Compile([invalid], references, null, errors, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Equal(warnings.ToString().Replace(": warning:", ": error:"), errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ImportedFieldsPropertiesAndIndexersRespectReadAndWriteNullability()
    {
        var (_, parser, file, _) = CompileFixture("memberNullability.neo");
        Assert.False(parser.Diagnostics.HasError);
        string[] references = [typeof(NullableMemberFixture).Assembly.Location];
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "MemberNullability.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], references, path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            Assert.Empty(diagnostics.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            using var writer = new StringWriter { NewLine = ":" };
            Assert.Equal(Environment.NewLine, module.GetMethod("reset")!.CreateDelegate<Func<StringWriter, string>>()(writer));
            var items = new List<string?> { "text" };
            Assert.Null(module.GetMethod("clear")!.CreateDelegate<Func<List<string?>, string?>>()(items));
            Assert.Null(items[0]);
            var nested = new Dictionary<int, List<string?>> { [0] = ["old"] };
            Assert.Null(module.GetMethod("clearNested")!.CreateDelegate<Func<Dictionary<int, List<string?>>, string?>>()(nested));
            Assert.Null(nested[0][0]);
            var fixture = new NullableMemberFixture { Optional = "old" };
            module.GetMethod("setFields")!.CreateDelegate<Action<NullableMemberFixture>>()(fixture);
            Assert.Null(fixture.Optional);
            Assert.Null(fixture.Text);

            var (_, invalidParser, invalid, _) = CompileFixture("memberNullability-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            using var warnings = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([invalid], references, null, warnings), warnings.ToString());
            Assert.Equal(7, warnings.ToString().Split(": warning:").Length - 1);
            using var errors = new StringWriter();
            Assert.False(Emit.ClrCompiler.Compile([invalid], references, null, errors, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Equal(warnings.ToString().Replace(": warning:", ": error:"), errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NullChecksChangeDiagnosticSeverityAndPrimitiveAliasesUseClrMembers()
    {
        var (_, parser, file, _) = CompileFixture("nullModes.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "NullModes.dll");
            using var relaxed = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, relaxed), relaxed.ToString());
            var warnings = relaxed.ToString();
            Assert.Equal(3, warnings.Split(": warning:").Length - 1);
            var image = File.ReadAllBytes(path);
            var module = System.Reflection.Assembly.Load(image).GetType("Module")!;
            foreach (var name in new[] { "empty", "fullName" })
                Assert.Same(string.Empty, module.GetMethod(name)!.CreateDelegate<Func<string>>()());
            Assert.Null(module.GetMethod("maybe")!.CreateDelegate<Func<bool, string?>>()(false));
            Assert.True(module.GetMethod("allowedByBcl")!.CreateDelegate<Func<bool>>()());
            using var strict = new StringWriter();
            Assert.False(Emit.ClrCompiler.Compile([file], [], path, strict, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Equal(warnings.Replace(": warning:", ": error:"), strict.ToString());
            Assert.Equal(image, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExplicitNumericCastsHandleNarrowingSignednessAndDecimal()
    {
        var (_, parser, file, _) = CompileFixture("numericCasts.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Casts.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal((byte)254, module.GetMethod("low")!.CreateDelegate<Func<long, byte>>()(-258));
            Assert.Equal(ulong.MaxValue, module.GetMethod("extend")!.CreateDelegate<Func<int, ulong>>()(-1));
            var truncate = module.GetMethod("truncate")!.CreateDelegate<Func<double, int>>();
            Assert.Equal(-3, truncate(-3.75));
            Assert.Throws<OverflowException>(() => truncate(double.NaN));
            Assert.Throws<OverflowException>(() => truncate(double.MaxValue));
            Assert.Equal((decimal)ulong.MaxValue, module.GetMethod("toMoney")!.CreateDelegate<Func<ulong, decimal>>()(ulong.MaxValue));
            Assert.Equal(-7L, module.GetMethod("fromMoney")!.CreateDelegate<Func<decimal, long>>()(-7.9m));
            var (_, _, invalid, _) = CompileFixture("numericCasts-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Unsupported explicit conversion", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NumericOperatorsRespectWidthSignednessAndUnorderedComparisons()
    {
        var (_, parser, file, _) = CompileFixture("numericOperators.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Arithmetic.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal(ulong.MaxValue / 3, module.GetMethod("divide")!.CreateDelegate<Func<ulong, ulong, ulong>>()(ulong.MaxValue, 3));
            Assert.Equal(1UL, module.GetMethod("shift")!.CreateDelegate<Func<ulong, int, ulong>>()(ulong.MaxValue, 127));
            Assert.Equal(4294967294L, module.GetMethod("sum")!.CreateDelegate<Func<uint, int, long>>()(uint.MaxValue, -1));
            foreach (var name in new[] { "atMost", "atLeast" })
            {
                var compare = module.GetMethod(name)!.CreateDelegate<Func<double, double, bool>>();
                Assert.True(compare(1, 1));
                Assert.False(compare(double.NaN, 1));
                Assert.False(compare(1, double.NaN));
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NumericWideningPreservesSignedAndUnsignedValues()
    {
        var (_, parser, parsed, _) = CompileFixture("numericWidening.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Conversions.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([parsed], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal(-42L, module.GetMethod("Signed")!.CreateDelegate<Func<int, long>>()(-42));
            Assert.Equal(4294967295L, module.GetMethod("Unsigned")!.CreateDelegate<Func<uint, long>>()(uint.MaxValue));
            Assert.Equal((double)ulong.MaxValue, module.GetMethod("Float")!.CreateDelegate<Func<ulong, double>>()(ulong.MaxValue));
            var (_, _, invalid, _) = CompileFixture("numericWidening-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Expected System.Int32, found System.Int64", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DerivedClassInheritsProtectedMembersAndKeepsStoragePrivate()
    {
        var (_, parser, file, _) = CompileFixture("inheritance.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Access.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var derived = assembly.GetType("Derived")!;
            var parent = assembly.GetType("Parent")!;
            Assert.Equal(parent, derived.BaseType);
            Assert.True(derived.IsSealed);
            Assert.False(parent.IsSealed);
            Assert.Null(parent.GetField("value"));
            Assert.Null(parent.GetMethod("secret"));
            Assert.Equal(42, derived.GetMethod("read")!.Invoke(Activator.CreateInstance(derived), null));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void VirtualCallsReuseTheBaseSlotAndFinalOverrideClosesIt()
    {
        var (_, parser, file, _) = CompileFixture("virtualCalls.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Dispatch.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var leaf = assembly.GetType("Leaf")!;
            var method = leaf.GetMethod("score")!;
            Assert.True(method.IsFinal);
            Assert.Equal(assembly.GetType("Base"), method.GetBaseDefinition().DeclaringType);
            Assert.Equal(7, assembly.GetType("Module")!.GetMethod("evaluate")!.Invoke(null, [Activator.CreateInstance(leaf)]));
            var (_, _, invalid, _) = CompileFixture("virtualCalls-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([file, invalid], [], path, errors));
            Assert.Contains("No overridable base method", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExplicitInterfaceSlotIsIndependentOfPublicMethod()
    {
        var (_, parser, file, _) = CompileFixture("explicitInterface.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Resource.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var type = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Resource")!;
            var obj = (IDisposable)Activator.CreateInstance(type)!;
            obj.Dispose();
            Assert.Equal(1, type.GetField("count")!.GetValue(obj));
            type.GetMethod("Dispose")!.Invoke(obj, null);
            Assert.Equal(11, type.GetField("count")!.GetValue(obj));
            Assert.True(type.GetInterfaceMap(typeof(IDisposable)).TargetMethods.Single().IsPrivate);

            var (_, _, invalid, _) = CompileFixture("explicitInterface-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Unsupported call", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    private sealed class DisposalProbe(Action record) : IDisposable
    {
        public void Dispose() => record();
    }

    [Fact]
    public void DeclaredInterfacesDispatchLocallyAndAcrossAssemblyReferences()
    {
        var (_, parser, file, _) = CompileFixture("interfaceDeclarations.neo");
        var (_, clientParser, client, _) = CompileFixture("interfaceDeclarations-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("interface test", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "MeterContracts.dll");
            var clientPath = Path.Combine(dir.FullName, "MeterClient.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var contracts = context.LoadFromAssemblyPath(path);
            var consumer = context.LoadFromAssemblyPath(clientPath);
            var contract = contracts.GetType("IMeter")!;
            Assert.True(contract.IsInterface && contract.IsPublic);
            Assert.Contains(typeof(IDisposable), contract.GetInterfaces());
            var meter = Activator.CreateInstance(contracts.GetType("Meter")!);
            Assert.Equal(16, contracts.GetType("Module")!.GetMethod("run")!.Invoke(null, null));
            Assert.Equal(20, consumer.GetType("Consumer.Module")!.GetMethod("call")!.Invoke(null, [meter]));
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Fact]
    public void DeclaredInterfacePropertiesExposeAccessorsAndDispatchAcrossAssemblies()
    {
        var (_, parser, file, _) = CompileFixture("declaredInterfaceProperties.neo");
        var (_, clientParser, client, _) = CompileFixture("declaredInterfaceProperties-client.neo");
        Assert.False(parser.Diagnostics.HasError || clientParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        var context = new System.Runtime.Loader.AssemblyLoadContext("interface properties", isCollectible: true);
        try
        {
            var path = Path.Combine(dir.FullName, "CounterContracts.dll");
            var clientPath = Path.Combine(dir.FullName, "CounterClient.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            Assert.True(Emit.ClrCompiler.Compile([client], [path], clientPath, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var assembly = context.LoadFromAssemblyPath(path);
            var contract = assembly.GetType("ICounter")!;
            Assert.Null(contract.GetProperty("input")!.GetMethod);
            Assert.Null(contract.GetProperty("label")!.SetMethod);
            Assert.True(contract.GetProperty("count")!.GetMethod!.IsAbstract);
            var counter = Activator.CreateInstance(assembly.GetType("Counter")!);
            Assert.Equal(10, assembly.GetType("Module")!.GetMethod("update")!.Invoke(null, [counter]));
            var consumer = context.LoadFromAssemblyPath(clientPath);
            Assert.Equal(11, consumer.GetType("Client.Module")!.GetMethod("run")!.Invoke(null, [counter]));
            Assert.Equal(11, contract.GetProperty("count")!.GetValue(counter));
        }
        finally { context.Unload(); dir.Delete(true); }
    }

    [Theory]
    [InlineData("declaredInterfaceProperties-missing.neo", "Missing interface implementation IValue.set_value")]
    [InlineData("declaredInterfaceProperties-ambiguous.neo", "Ambiguous interface property count")]
    [InlineData("interfaceDeclarations-missing.neo", "Missing interface implementation Contract.read")]
    [InlineData("interfaceDeclarations-cycle.neo", "Cyclic interface inheritance")]
    [InlineData("interfaceDeclarations-ambiguous.neo", "Ambiguous call to read")]
    public void InvalidInterfaceContractsAreDiagnosed(string fixture, string message)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var errors = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, errors));
        Assert.Contains(message, errors.ToString());
    }

    [Fact]
    public void SuperSelectsTheInheritedImplementationOnTheCurrentInstance()
    {
        var (_, parser, file, _) = CompileFixture("baseMembers.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "BaseMembers.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var child = assembly.GetType("Child")!;
            Assert.Equal(148, child.GetMethod("run")!.Invoke(Activator.CreateInstance(child), null));
            var type = assembly.GetType("DetailedError")!;
            var error = (Exception)Activator.CreateInstance(type)!;
            Assert.Equal("base!", error.Message);
            Assert.Contains("base!", error.ToString());
            var clone = Assert.IsAssignableFrom<Exception>(type.GetMethod("copy")!.Invoke(error, null));
            Assert.NotSame(error, clone);
            Assert.Equal(error.GetType(), clone.GetType());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("baseMembers-abstract.neo", "has no implementation")]
    [InlineData("baseMembers-static.neo", "requires an instance receiver")]
    [InlineData("baseMembers-private.neo", "secret")]
    public void InvalidSuperAccessProducesADiagnostic(string fixture, string message)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var errors = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, errors));
        Assert.Contains(message, errors.ToString());
    }

    [Fact]
    public void ConstructorsCheckNonNullFieldsOnNormalExitsAndBeforeUse()
    {
        var (_, parser, valid, _) = CompileFixture("constructorFlow.neo");
        var (_, invalidParser, invalid, _) = CompileFixture("constructorFlow-invalid.neo");
        Assert.False(parser.Diagnostics.HasError || invalidParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ConstructorFlow.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([valid], [], path, diagnostics, nullChecks: Emit.NullCheckMode.Strict), diagnostics.ToString());
            var type = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Record")!;
            var record = Activator.CreateInstance(type, [true]);
            Assert.Equal("ok", type.GetField("name")!.GetValue(record));
            Assert.Equal("a", type.GetProperty("label")!.GetValue(record));
            Assert.Throws<System.Reflection.TargetInvocationException>(() => Activator.CreateInstance(type, [false]));

            using var warnings = new StringWriter();
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([invalid], [], null, warnings));
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], null, errors, nullChecks: Emit.NullCheckMode.Strict));
            Assert.Equal(warnings.ToString().Replace(": warning:", ": error:"), errors.ToString());
            Assert.Equal(5, errors.ToString().Split(": error:").Length - 1);
            Assert.Contains("member required is initialized", errors.ToString());
            Assert.Contains("member value is initialized", errors.ToString());
            Assert.Contains("member later is read before initialization", errors.ToString());
            Assert.Contains("Instance may escape", errors.ToString());
            Assert.Contains("Instance call may expose this", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DeclaredConstructorsExposeClrOverloadsAndInitializeBaseFirst()
    {
        var (_, parser, file, _) = CompileFixture("declaredConstructors.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "DeclaredConstructors.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var type = assembly.GetType("Child")!;
            var child = module.GetMethod("make")!.Invoke(null, null);
            Assert.Equal(1234, module.GetField("order")!.GetValue(null));
            Assert.Equal(5, type.GetField("value")!.GetValue(child));
            Assert.Equal(7, type.GetField("extra")!.GetValue(child));
            Assert.True(type.GetField("extra")!.IsInitOnly);
            Assert.Null(type.GetConstructor(Type.EmptyTypes));
            Assert.Equal(7, type.GetConstructor([typeof(int), typeof(int)])!.GetParameters()[1].DefaultValue);
            var fromText = type.GetConstructor([typeof(string)])!.Invoke(["abc"]);
            Assert.Equal(3, type.GetField("value")!.GetValue(fromText));
            var error = (Exception)Activator.CreateInstance(assembly.GetType("ScriptError")!, "message")!;
            Assert.Equal("message", error.Message);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("ctor-missingBase.neo", "No matching constructor")]
    [InlineData("ctor-private.neo", "No matching constructor")]
    [InlineData("ctor-otherReadonly.neo", "readonly storage")]
    [InlineData("ctor-virtualCall.neo", "overridable method")]
    public void InvalidConstructorOperationsAreDiagnosed(string fixture, string message)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var errors = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, errors));
        Assert.Contains(message, errors.ToString());
    }

    private readonly record struct ValueDisposalProbe(Action Record) : IDisposable
    {
        void IDisposable.Dispose() => Record();
    }

    [Fact]
    public void WithDisposesGenericResourcesThroughTheirInterfaceConstraint()
    {
        var (_, parser, file, _) = CompileFixture("genericResources.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "GenericResources.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var release = module.GetMethod("release")!;
            var log = new List<int>();
            var releaseClass = release.MakeGenericMethod(typeof(DisposalProbe)).CreateDelegate<Func<DisposalProbe?, DisposalProbe?, int, int>>();
            Assert.Equal(4, releaseClass(null, null, 2));
            Assert.Equal(4, releaseClass(new(() => log.Add(1)), new(() => log.Add(2)), 2));
            var releaseValue = release.MakeGenericMethod(typeof(ValueDisposalProbe)).CreateDelegate<Func<ValueDisposalProbe, ValueDisposalProbe, int, int>>();
            Assert.Throws<DivideByZeroException>(() => releaseValue(new(() => log.Add(3)), new(() => log.Add(4)), 0));
            var optional = module.GetMethod("optional")!.MakeGenericMethod(typeof(ValueDisposalProbe)).CreateDelegate<Action<ValueDisposalProbe?>>();
            optional(null);
            optional(new ValueDisposalProbe(() => log.Add(5)));
            var reference = module.GetMethod("reference")!.MakeGenericMethod(typeof(DisposalProbe)).CreateDelegate<Action<DisposalProbe?>>();
            reference(null);
            reference(new(() => log.Add(6)));
            Assert.Equal(new[] { 2, 1, 4, 3, 5, 6 }, log);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void WithDisposesPresentValueResourcesOnEveryExit()
    {
        var (_, parser, file, _) = CompileFixture("valueResources.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ValueResources.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors, nullChecks: Emit.NullCheckMode.Strict), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var normal = module.GetMethod("normal")!.CreateDelegate<Action<CancellationTokenRegistration>>();
            var optional = module.GetMethod("optional")!.CreateDelegate<Func<CancellationTokenRegistration?, int, int>>();
            using var source = new CancellationTokenSource();
            var calls = new List<int>();
            source.Token.Register(() => calls.Add(0));
            normal(source.Token.Register(() => calls.Add(1)));
            Assert.Equal(21, optional(source.Token.Register(() => calls.Add(2)), 2));
            Assert.Throws<DivideByZeroException>(() => optional(source.Token.Register(() => calls.Add(3)), 0));
            Assert.Equal(21, optional(null, 2));
            Assert.Equal(1, module.GetMethod("empty")!.CreateDelegate<Func<int>>()());
            source.Cancel();
            Assert.Equal(new[] { 0 }, calls);

            var (_, _, invalid, _) = CompileFixture("valueResources-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("requires an IDisposable resource", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void WithReleasesCapturedResourcesInReverseOrder()
    {
        var (_, parser, file, _) = CompileFixture("resourceRelease.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Resources.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var run = module.GetMethod("run")!.CreateDelegate<Func<IDisposable, IDisposable, int, int>>();
            var log = new List<int>();
            var first = new DisposalProbe(() => log.Add(1));
            var second = new DisposalProbe(() => log.Add(2));
            Assert.Equal(4, run(first, second, 2));
            Assert.Throws<DivideByZeroException>(() => run(first, second, 0));
            module.GetMethod("loop")!.CreateDelegate<Action<IDisposable>>()(first);
            Assert.Equal(new[] { 2, 1, 2, 1, 1, 1 }, log);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ThrowPreservesClrExceptionIdentityAndUnwindsWith()
    {
        var (_, parser, file, _) = CompileFixture("throw.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Throwing.dll");
            using var diagnostics = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, diagnostics), diagnostics.ToString());
            var fail = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("fail")!.CreateDelegate<Func<IDisposable, ArgumentException, int>>();
            var expected = new ArgumentException("from caller");
            int disposals = 0;
            Assert.Same(expected, Assert.Throws<ArgumentException>(() => fail(new DisposalProbe(() => disposals++), expected)));
            Assert.Equal(1, disposals);
            var (_, _, invalid, _) = CompileFixture("throw-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, diagnostics));
            Assert.Contains("Expected System.Exception", diagnostics.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CatchSelectsByTypeAndFinallyRunsBeforeReturningOrPropagating()
    {
        var (_, parser, file, _) = CompileFixture("catch.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Handlers.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var handle = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("handle")!.CreateDelegate<Func<int, int[], int>>();
            int[] state = [42];
            Assert.Equal(42, handle(0, state));
            Assert.Equal(8, handle(1, state));
            Assert.Equal("operation", Assert.Throws<InvalidOperationException>(() => handle(2, state)).Message);
            Assert.Equal(45, state[0]);
            var (_, _, invalid, _) = CompileFixture("catch-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("return cannot leave finally", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RethrowKeepsOriginalStackAndRequiresCatch()
    {
        var (_, parser, file, _) = CompileFixture("rethrow.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Rethrow.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var relay = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("relay")!.CreateDelegate<Action<Exception, int[]>>();
            int[] state = [0];
            var original = new InvalidOperationException();
            var thrown = Assert.Throws<InvalidOperationException>(() => relay(original, state));
            Assert.Same(original, thrown);
            Assert.Contains("Module.origin", thrown.StackTrace);
            Assert.Equal(2, state[0]);
            var (_, _, invalid, _) = CompileFixture("rethrow-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("requires an enclosing catch", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DefaultVisibilityAndFilePrivateDeclarationsRoundTripThroughClr()
    {
        var (_, parser, file, _) = CompileFixture("visibilityDefaults.neo");
        var (_, otherParser, other, _) = CompileFixture("visibilityDefaults-other.neo");
        Assert.False(parser.Diagnostics.HasError);
        Assert.False(otherParser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Visibility.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file, other], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var type = assembly.GetType("Visibility.Sample")!;
            Assert.True(type.IsPublic);
            Assert.NotNull(type.GetField("count"));
            Assert.NotNull(type.GetProperty("label"));
            Assert.NotNull(type.GetMethod("public"));
            Assert.NotNull(type.GetConstructor([typeof(int)]));
            Assert.Null(type.GetConstructor(Type.EmptyTypes));
            Assert.Null(type.GetField("hidden"));
            var module = assembly.GetType("Visibility.Module")!;
            Assert.Null(module.GetMethod("secret"));
            Assert.Equal(7, module.GetMethod("read")!.CreateDelegate<Func<int>>()());
            Assert.Equal(8, module.GetMethod("other")!.CreateDelegate<Func<int>>()());
            var (_, _, denied, _) = CompileFixture("visibilityDefaults-denied.neo");
            Assert.False(Emit.ClrCompiler.Compile([file, denied], [], path, errors));
            Assert.Contains("secret", errors.ToString());
            var (_, oldParser, _, _) = CompileFixture("visibilityDefaults-oldModifier.neo");
            Assert.True(oldParser.Diagnostics.HasError);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void QualifiedModuleCallsResolveFromRootWithoutImportFallback()
    {
        var (_, _, left, _) = CompileFixture("qualifiedCalls-left.neo");
        var (_, _, right, _) = CompileFixture("qualifiedCalls-right.neo");
        var (_, parser, app, _) = CompileFixture("qualifiedCalls-app.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Qualified.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([app, right, left], [], path, errors), errors.ToString());
            var run = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("app.Module")!
                .GetMethod("run")!.CreateDelegate<Func<int>>();
            Assert.Equal(12, run());
            var (_, _, invalid, _) = CompileFixture("qualifiedCalls-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([left, invalid], [], path, errors));
            Assert.Contains("missing::parse", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CallsPreferMoreSpecificNumericConversionAndDiagnoseTies()
    {
        var (_, parser, file, _) = CompileFixture("overloads.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Overloads.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal(2, module.GetMethod("choose")!.CreateDelegate<Func<int>>()());
            Assert.Equal(3.0, module.GetMethod("root")!.CreateDelegate<Func<double>>()());
            var (_, _, ambiguous, _) = CompileFixture("overloads-ambiguous.neo");
            Assert.False(Emit.ClrCompiler.Compile([ambiguous], [], path, errors));
            Assert.Contains("Ambiguous call to f", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ConstructorsApplyImplicitConversionsAndRejectNarrowing()
    {
        var (_, parser, file, _) = CompileFixture("constructors.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Constructors.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var duration = module.GetMethod("duration")!.CreateDelegate<Func<int, TimeSpan>>();
            Assert.Equal(-123L, duration(-123).Ticks);
            Assert.Equal(new DateTime(2026, 2, 1), module.GetMethod("date")!.CreateDelegate<Func<int, DateTime>>()(2026));
            var (_, _, invalid, _) = CompileFixture("constructors-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("No matching constructor", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("await-outside.neo", "await requires an async function")]
    [InlineData("asyncWith-nonAsync.neo", "async with requires an async function")]
    [InlineData("asyncWith-invalidResource.neo", "IAsyncDisposable resource")]
    [InlineData("async-return-type.neo", "must return Task or Task<T>")]
    [InlineData("async-return-value.neo", "cannot return a value")]
    [InlineData("async-finally-return.neo", "return cannot leave finally")]
    [InlineData("async-struct-target.neo", "managed reference to this assignment target")]
    [InlineData("async-ref-argument.neo", "Cannot preserve")]
    public void InvalidAsyncFormsReportBindingDiagnostics(string fixture, string expected)
    {
        var (_, parser, file, _) = CompileFixture(fixture);
        Assert.False(parser.Diagnostics.HasError);
        using var diagnostics = new StringWriter();
        Assert.False(Emit.ClrCompiler.Compile([file], [], null, diagnostics));
        Assert.Contains(expected, diagnostics.ToString());
    }

    [Fact]
    public async Task AsyncControlFlowResumesAtTheSelectedIterationAndBranch()
    {
        var (_, parser, file, _) = CompileFixture("asyncLoops.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncLoops.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var collect = module.GetMethod("collect")!.CreateDelegate<Func<int, Func<int, Task<int>>, Task<int>>>();
            var nested = module.GetMethod("nested")!.CreateDelegate<Func<int[][], Func<int, Task<int>>, Task<int>>>();
            async Task CheckLoop(Func<Func<int, Task<int>>, Task<int>> run, int[] expectedArgs, int[] values, int expectedTotal)
            {
                var calls = System.Threading.Channels.Channel.CreateUnbounded<(int Argument, TaskCompletionSource<int> Gate)>();
                var task = run(arg =>
                {
                    var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    calls.Writer.TryWrite((arg, gate));
                    return gate.Task;
                });
                for (int i = 0; i < values.Length; i++)
                {
                    var (argument, gate) = await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(expectedArgs[i], argument);
                    Assert.False(task.IsCompleted);
                    gate.SetResult(values[i]);
                }
                Assert.Equal(expectedTotal, await task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(calls.Reader.TryRead(out _));
            }
            await CheckLoop(next => collect(9, next), [0, 1, 2, 3], [5, -1, 8, 0], 13);
            await CheckLoop(next => nested([[1, 2], [], [3]], next), [1, 2, 3], [7, 11, 4], 22);

            var choose = module.GetMethod("choose")!.CreateDelegate<Func<Task<bool>, Task<int>, Task<int>, Task<int>>>();
            foreach (bool takeFirst in new[] { true, false })
            {
                var condition = new TaskCompletionSource<bool>();
                var first = new TaskCompletionSource<int>();
                var second = new TaskCompletionSource<int>();
                var result = choose(condition.Task, first.Task, second.Task);
                (takeFirst ? second : first).SetResult(-1);
                condition.SetResult(takeFirst);
                Assert.False(result.IsCompleted);
                (takeFirst ? first : second).SetResult(42);
                Assert.Equal(42, await result.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            var guarded = module.GetMethod("guarded")!.CreateDelegate<Func<bool, Func<Task<bool>>, Func<Task<int>>, Task<int>>>();
            Assert.Equal(-1, await guarded(false, () => throw new InvalidOperationException(), () => throw new InvalidOperationException()));
            var guard = new TaskCompletionSource<bool>();
            var read = new TaskCompletionSource<int>();
            var guardedResult = guarded(true, () => guard.Task, () => read.Task);
            guard.SetResult(false);
            Assert.False(guardedResult.IsCompleted);
            read.SetResult(17);
            Assert.Equal(17, await guardedResult.WaitAsync(TimeSpan.FromSeconds(5)));

            var countWhile = module.GetMethod("countWhile")!.CreateDelegate<Func<Func<Task<bool>>, Task<int>>>();
            var checks = new Queue<TaskCompletionSource<bool>>(Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource<bool>()));
            var gates = checks.ToArray();
            var count = countWhile(() => checks.Dequeue().Task);
            gates[0].SetResult(true);
            gates[1].SetResult(true);
            gates[2].SetResult(false);
            Assert.Equal(2, await count.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AsyncClosuresShareVariablesAcrossSuspension()
    {
        var (_, parser, file, _) = CompileFixture("asyncCaptures.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncCaptures.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var counter = module.GetMethod("counter")!.CreateDelegate<Func<int, Action<Func<int>>, Task<int>, Task<Func<int>>>>();
            var timeout = TimeSpan.FromSeconds(5);
            var gate = new TaskCompletionSource<int>();
            var published = new List<Func<int>>();
            var pending = counter(4, published.Add, gate.Task);
            Assert.Equal(5, Assert.Single(published)());
            gate.SetResult(10);
            var afterReturn = await pending.WaitAsync(timeout);
            Assert.Equal(19, afterReturn());
            Assert.Equal(20, published[0]());

            var capturedArgument = module.GetMethod("capturedArgument")!.CreateDelegate<Func<int, Action<Func<int>>, Task<int>, Task<int>>>();
            gate = new();
            published.Clear();
            var argument = capturedArgument(3, published.Add, gate.Task);
            Assert.Equal(4, Assert.Single(published)());
            gate.SetResult(10);
            // Compound assignment read seed before waiting for gate.
            Assert.Equal(13, await argument.WaitAsync(timeout));
            Assert.Equal(14, published[0]());

            var callbacks = module.GetMethod("callbacks")!.CreateDelegate<Func<int[], Action<Func<int>>, Func<int, Task>, Task>>();
            published.Clear();
            var steps = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
            var iterating = callbacks([0, 1], published.Add, i => steps[i].Task);
            Assert.Equal(0, Assert.Single(published)());
            steps[0].SetResult();
            steps[1].SetResult();
            await iterating.WaitAsync(timeout);
            Assert.Equal(new[] { 0, 1 }, published.Select(get => get()));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task GenericAsyncFramesPreserveSlotsConstraintsAndReceiver()
    {
        var (_, parser, file, _) = CompileFixture("asyncGenerics.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "GenericAsync.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var module = assembly.GetType("Module")!;
            var timeout = TimeSpan.FromSeconds(5);
            async Task RoundTrip<T>(T value)
            {
                var load = module.GetMethod("load")!.MakeGenericMethod(typeof(T)).CreateDelegate<Func<Task<T>, Task, Task<T>>>();
                var source = new TaskCompletionSource<T>();
                var gate = new TaskCompletionSource();
                var pending = load(source.Task, gate.Task);
                source.SetResult(value);
                Assert.False(pending.IsCompleted);
                gate.SetResult();
                Assert.Equal(value, await pending.WaitAsync(timeout));
                var remember = module.GetMethod("remember")!.MakeGenericMethod(typeof(T)).CreateDelegate<Func<T, Task, Task<Func<T>>>>();
                gate = new();
                var captured = remember(value, gate.Task);
                gate.SetResult();
                Assert.Equal(value, (await captured.WaitAsync(timeout))());
            }
            await RoundTrip(31);
            await RoundTrip("first");
            var holder = assembly.GetType("Holder`1")!.MakeGenericType(typeof(int));
            var attribute = (System.Runtime.CompilerServices.AsyncStateMachineAttribute)Assert.Single(
                holder.GetMethod("replace")!.GetCustomAttributes(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false));
            Assert.Equal(2, attribute.StateMachineType.GetGenericArguments().Length);
            var instance = Activator.CreateInstance(holder, 7)!;
            var read = holder.GetMethod("read")!.CreateDelegate<Func<Task, Task<int>>>(instance);
            var replace = holder.GetMethod("replace")!.MakeGenericMethod(typeof(string))
                .CreateDelegate<Func<ValueTask<string>, int, Task<string>>>(instance);
            var gate = new TaskCompletionSource();
            var reading = read(gate.Task);
            var replacement = new TaskCompletionSource<string>();
            var writing = replace(new ValueTask<string>(replacement.Task), 19);
            Assert.False(writing.IsCompleted);
            replacement.SetResult("okay");
            Assert.Equal("okay", await writing.WaitAsync(timeout));
            gate.SetResult();
            Assert.Equal(19, await reading.WaitAsync(timeout));

            gate = new();
            var self = (Task)holder.GetMethod("self")!.Invoke(instance, [gate.Task])!;
            gate.SetResult();
            await self.WaitAsync(timeout);
            Assert.Same(instance, self.GetType().GetProperty("Result")!.GetValue(self));
            var assign = holder.GetMethod("assign")!.CreateDelegate<Func<Task<int>, Task<int>>>(instance);
            var number = new TaskCompletionSource<int>();
            var assigning = assign(number.Task);
            number.SetResult(29);
            Assert.Equal(29, await assigning.WaitAsync(timeout));
            Assert.Equal(29, await read(Task.CompletedTask));

            var create = module.GetMethod("create")!;
            Assert.Throws<ArgumentException>(() => create.MakeGenericMethod(typeof(string)));
            var factory = create.MakeGenericMethod(typeof(List<int>)).CreateDelegate<Func<Task, ValueTask<List<int>>>>();
            gate = new();
            var creating = factory(gate.Task).AsTask();
            gate.SetResult();
            Assert.Empty(await creating.WaitAsync(timeout));
            int disposals = 0;
            var close = module.GetMethod("close")!.MakeGenericMethod(typeof(ValueDisposalProbe))
                .CreateDelegate<Func<ValueDisposalProbe, Task, Task>>();
            gate = new();
            var closing = close(new ValueDisposalProbe(() => disposals++), gate.Task);
            Assert.Equal(0, disposals);
            gate.SetResult();
            await closing.WaitAsync(timeout);
            Assert.Equal(1, disposals);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AsyncResultsUseTypesFromTheEmittedAssembly()
    {
        var (_, parser, file, _) = CompileFixture("asyncLocalTypes.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "PlayerModel.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var assembly = System.Reflection.Assembly.Load(File.ReadAllBytes(path));
            var status = assembly.GetType("Status")!;
            var ready = Enum.Parse(status, "Ready");
            var input = Activator.CreateInstance(typeof(ValueTask<>).MakeGenericType(status), ready)!;
            var returned = (Task)assembly.GetType("Module")!.GetMethod("status")!.Invoke(null, [input])!;
            await returned.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ready, returned.GetType().GetProperty("Result")!.GetValue(returned));
            var verify = typeof(CompilerMigrationTests).GetMethod(nameof(CheckAsyncPlayer),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            await (Task)verify.MakeGenericMethod(assembly.GetType("Player")!).Invoke(null, [assembly.GetType("Module")!])!;
        }
        finally { dir.Delete(true); }
    }

    private static async Task CheckAsyncPlayer<T>(Type module) where T : class
    {
        var timeout = TimeSpan.FromSeconds(5);
        var fromTask = module.GetMethod("player")!.CreateDelegate<Func<Task<T>, Task<T>>>();
        var fromValue = module.GetMethod("playerValue")!.CreateDelegate<Func<ValueTask<T>, ValueTask<T>>>();
        var create = module.GetMethod("create")!.CreateDelegate<Func<Task<int>, ValueTask<T>>>();
        var id = new TaskCompletionSource<int>();
        var creating = create(id.Task).AsTask();
        Assert.False(creating.IsCompleted);
        id.SetResult(17);
        var player = await creating.WaitAsync(timeout);
        Assert.Equal(17, typeof(T).GetProperty("id")!.GetValue(player));

        var source = new TaskCompletionSource<T>();
        var pending = fromTask(source.Task);
        var pendingValue = fromValue(new ValueTask<T>(source.Task)).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.False(pendingValue.IsCompleted);
        source.SetResult(player);
        Assert.Same(player, await pending.WaitAsync(timeout));
        Assert.Same(player, await pendingValue.WaitAsync(timeout));
        Assert.Same(player, await fromValue(ValueTask.FromResult(player)));

        var roster = module.GetMethod("roster")!.CreateDelegate<Func<ValueTask<List<T>>, Task, Task<List<T>>>>();
        var gate = new TaskCompletionSource();
        var list = new List<T> { player };
        var preserving = roster(ValueTask.FromResult(list), gate.Task);
        Assert.False(preserving.IsCompleted);
        gate.SetResult();
        Assert.Same(list, await preserving.WaitAsync(timeout));
    }

    private sealed class AsyncDisposalProbe(Func<ValueTask> dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => dispose();
    }

    [Fact]
    public async Task AsyncWithAwaitsEachRegisteredResourceInReverseOrder()
    {
        var (_, parser, file, _) = CompileFixture("asyncWith.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncWith.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var run = module.GetMethod("run")!.CreateDelegate<Func<IAsyncDisposable?, IAsyncDisposable, Task<int>, ValueTask<int>>>();
            var timeout = TimeSpan.FromSeconds(5);
            var calls = System.Threading.Channels.Channel.CreateUnbounded<int>();
            var gates = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
            AsyncDisposalProbe Resource(int id) => new(() =>
            {
                calls.Writer.TryWrite(id);
                return new ValueTask(gates[id].Task);
            });
            var body = new TaskCompletionSource<int>();
            var pending = run(Resource(0), Resource(1), body.Task).AsTask();
            Assert.False(calls.Reader.TryRead(out _));
            body.SetResult(17);
            foreach (int expected in new[] { 1, 0 })
            {
                Assert.Equal(expected, await calls.Reader.ReadAsync().AsTask().WaitAsync(timeout));
                Assert.False(pending.IsCompleted);
                Assert.False(calls.Reader.TryRead(out _));
                gates[expected].SetResult();
            }
            Assert.Equal(17, await pending.WaitAsync(timeout));
            Assert.False(calls.Reader.TryRead(out _));

            var trace = new List<int>();
            var outer = new AsyncDisposalProbe(() => { trace.Add(0); return ValueTask.CompletedTask; });
            var failure = new ApplicationException("inner cleanup");
            var inner = new AsyncDisposalProbe(() => { trace.Add(1); return ValueTask.FromException(failure); });
            var token = new CancellationToken(true);
            pending = run(outer, inner, Task.FromCanceled<int>(token)).AsTask();
            Assert.Same(failure, await Assert.ThrowsAsync<ApplicationException>(() => pending.WaitAsync(timeout)));
            Assert.Equal(new[] { 1, 0 }, trace);
            trace.Clear();
            pending = run(null, outer, Task.FromCanceled<int>(token)).AsTask();
            Assert.Equal(token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout))).CancellationToken);
            Assert.Equal(new[] { 0 }, trace);

            var acquire = module.GetMethod("acquire")!.CreateDelegate<Func<Task<IAsyncDisposable>, ValueTask>>();
            var acquisition = new TaskCompletionSource<IAsyncDisposable>();
            var released = acquire(acquisition.Task).AsTask();
            Assert.False(released.IsCompleted);
            acquisition.SetResult(outer);
            await released.WaitAsync(timeout);
            Assert.Equal(new[] { 0, 0 }, trace);
            var acquisitionError = new InvalidOperationException("open failed");
            var notAcquired = acquire(Task.FromException<IAsyncDisposable>(acquisitionError)).AsTask();
            Assert.Same(acquisitionError, await Assert.ThrowsAsync<InvalidOperationException>(() => notAcquired.WaitAsync(timeout)));
            Assert.Equal(new[] { 0, 0 }, trace);
            var readValue = module.GetMethod("readValue")!.CreateDelegate<Func<ValueTask<int>, Task<int>>>();
            Assert.Equal(5, await readValue(ValueTask.FromResult(4)));
            body = new();
            pending = readValue(new ValueTask<int>(body.Task));
            Assert.False(pending.IsCompleted);
            body.SetResult(8);
            Assert.Equal(9, await pending.WaitAsync(timeout));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AsyncHandlersPreserveExceptionsAndPendingTransfers()
    {
        var (_, parser, file, _) = CompileFixture("asyncHandlers.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncHandlers.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var finish = module.GetMethod("finish")!.CreateDelegate<Func<Task<int>, Task, Task<int>>>();
            var recover = module.GetMethod("recover")!.CreateDelegate<Func<Task<int>, Task, Task, bool, Task<int>>>();
            var timeout = TimeSpan.FromSeconds(5);
            var cleanup = new TaskCompletionSource();
            var pending = finish(Task.FromResult(21), cleanup.Task);
            Assert.False(pending.IsCompleted);
            cleanup.SetResult();
            Assert.Equal(21, await pending.WaitAsync(timeout));

            static async Task<int> FailAtSource(InvalidOperationException error)
            {
                await Task.Yield();
                throw error;
            }
            foreach (bool rethrow in new[] { false, true })
            {
                var error = new InvalidOperationException("original");
                var fault = FailAtSource(error);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fault);
                var recovery = new TaskCompletionSource();
                cleanup = new();
                pending = recover(fault, recovery.Task, cleanup.Task, rethrow);
                Assert.False(pending.IsCompleted);
                recovery.SetResult();
                Assert.False(pending.IsCompleted);
                cleanup.SetResult();
                if (rethrow)
                {
                    var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(timeout));
                    Assert.Same(error, actual);
                    Assert.Contains(nameof(FailAtSource), actual.StackTrace);
                }
                else Assert.Equal(error.Message.Length, await pending.WaitAsync(timeout));
            }
            cleanup = new();
            var token = new CancellationToken(true);
            pending = finish(Task.FromCanceled<int>(token), cleanup.Task);
            Assert.False(pending.IsCompleted);
            cleanup.SetResult();
            Assert.Equal(token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout))).CancellationToken);
            var replacement = new ApplicationException("cleanup failed");
            cleanup = new();
            pending = finish(Task.FromException<int>(new ArgumentException()), cleanup.Task);
            cleanup.SetException(replacement);
            Assert.Same(replacement, await Assert.ThrowsAsync<ApplicationException>(() => pending.WaitAsync(timeout)));

            var loop = module.GetMethod("loop")!.CreateDelegate<Func<Func<int, Task>, Action<int>, Task<int>>>();
            var trace = new List<int>();
            var calls = System.Threading.Channels.Channel.CreateUnbounded<(int Index, TaskCompletionSource Gate)>();
            pending = loop(i =>
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                calls.Writer.TryWrite((i, gate));
                return gate.Task;
            }, trace.Add);
            for (int i = 0; i < 2; i++)
            {
                var call = await calls.Reader.ReadAsync().AsTask().WaitAsync(timeout);
                Assert.Equal(i, call.Index);
                Assert.Equal(i, trace.Count);
                Assert.False(pending.IsCompleted);
                call.Gate.SetResult();
            }
            Assert.Equal(17, await pending.WaitAsync(timeout));
            Assert.Equal(new[] { 0, 1 }, trace);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AwaitInProtectedRegionsPreservesHandlersAndResourceLifetime()
    {
        var (_, parser, file, _) = CompileFixture("asyncRegions.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncRegions.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var guarded = module.GetMethod("guarded")!.CreateDelegate<Func<Task<int>, Action<int>, bool, Task<int>>>();
            var trace = new List<int>();
            var timeout = TimeSpan.FromSeconds(5);
            var gate = new TaskCompletionSource<int>();
            var normal = guarded(gate.Task, trace.Add, false);
            Assert.False(normal.IsCompleted);
            Assert.Empty(trace);
            gate.SetResult(19);
            Assert.Equal(19, await normal.WaitAsync(timeout));
            Assert.Equal(new[] { 1, 3 }, trace);
            foreach (bool handle in new[] { false, true })
            {
                trace.Clear();
                gate = new();
                var faulted = guarded(gate.Task, trace.Add, handle);
                Assert.Empty(trace);
                var failure = new InvalidOperationException("after suspension");
                gate.SetException(failure);
                if (handle) Assert.Equal(42, await faulted.WaitAsync(timeout));
                else Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => faulted.WaitAsync(timeout)));
                Assert.Equal(new[] { 1, 2, 3 }, trace);
            }
            trace.Clear();
            gate = new();
            var canceled = guarded(gate.Task, trace.Add, false);
            var token = new CancellationToken(true);
            gate.SetCanceled(token);
            Assert.Equal(token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(timeout))).CancellationToken);
            Assert.Equal(new[] { 1, 3 }, trace);

            var usingBoth = module.GetMethod("usingBoth")!.CreateDelegate<Func<IDisposable, IDisposable, Task<int>, Task<int>>>();
            trace.Clear();
            gate = new();
            var used = usingBoth(new DisposalProbe(() => trace.Add(1)), new DisposalProbe(() => trace.Add(2)), gate.Task);
            Assert.Empty(trace);
            gate.SetResult(9);
            Assert.Equal(9, await used.WaitAsync(timeout));
            Assert.Equal(new[] { 2, 1 }, trace);

            var acquire = module.GetMethod("acquire")!.CreateDelegate<Func<Task<IDisposable>, Task<int>, Task<int>>>();
            var resource = new TaskCompletionSource<IDisposable>();
            gate = new();
            int releases = 0;
            var acquired = acquire(resource.Task, gate.Task);
            resource.SetResult(new DisposalProbe(() => releases++));
            Assert.Equal(0, releases);
            gate.SetCanceled(token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquired.WaitAsync(timeout));
            Assert.Equal(1, releases);

            trace.Clear();
            var cleanupError = new ApplicationException("cleanup failed");
            gate = new();
            var cleanup = guarded(gate.Task, i =>
            {
                trace.Add(i);
                if (i == 1) throw cleanupError;
            }, true);
            Assert.Empty(trace);
            gate.SetResult(99);
            Assert.Same(cleanupError, await Assert.ThrowsAsync<ApplicationException>(() => cleanup.WaitAsync(timeout)));
            Assert.Equal(new[] { 1, 3 }, trace);

            int disposed = 0;
            IEnumerable<Task<int>> Items(Task<int> item)
            {
                try { yield return item; }
                finally { disposed++; }
            }
            var visit = module.GetMethod("visit")!.CreateDelegate<Func<IEnumerable<Task<int>>, Task<int>>>();
            gate = new();
            var visited = visit(Items(gate.Task));
            Assert.Equal(0, disposed);
            gate.SetResult(7);
            Assert.Equal(7, await visited.WaitAsync(timeout));
            Assert.Equal(1, disposed);

            var collect = module.GetMethod("collect")!.CreateDelegate<Func<IEnumerable<Task<int>>, Task<int>, Task<int>, Task<int>>>();
            var initial = new TaskCompletionSource<int>();
            var last = new TaskCompletionSource<int>();
            TaskCompletionSource<int>[] gates = [new(), new(), new()];
            var advanced = new List<int>();
            IEnumerable<Task<int>> Stream()
            {
                try
                {
                    for (int i = 0; i < gates.Length; i++)
                    {
                        advanced.Add(i);
                        yield return gates[i].Task;
                    }
                }
                finally { disposed++; }
            }
            var sum = collect(Stream(), initial.Task, last.Task);
            Assert.Empty(advanced);
            initial.SetResult(4);
            gates[0].SetResult(3);
            gates[1].SetResult(-1);
            Assert.False(sum.IsCompleted);
            last.SetResult(8);
            Assert.Equal(15, await sum.WaitAsync(timeout));
            Assert.Equal(new[] { 0, 1 }, advanced);
            Assert.Equal(2, disposed);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AsyncAssignmentsPreserveReceiverIndicesAndOriginalValue()
    {
        var (_, parser, file, _) = CompileFixture("asyncAssignments.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncAssignments.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var update = module.GetMethod("update")!.CreateDelegate<Func<Func<int[]>, Func<int>, Func<Task<int>>, Task<int>>>();
            int[] original = [3, 5];
            var current = original;
            var sequence = new List<string>();
            var delta = new TaskCompletionSource<int>();
            var updated = update(() => { sequence.Add("items"); return current; }, () => { sequence.Add("index"); return 1; },
                () => { sequence.Add("next"); return delta.Task; });
            Assert.Equal(new[] { "items", "index", "next" }, sequence);
            original[1] = 99;
            current = [0, 1];
            delta.SetResult(7);
            Assert.Equal(12, await updated.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(new[] { 3, 12 }, original);
            Assert.Equal(new[] { 0, 1 }, current);
            Assert.Equal(3, sequence.Count);

            var matrix = module.GetMethod("matrix")!.CreateDelegate<Func<int[,], Task<int>, Task<int>, Task<int>, Task<int>>>();
            var grid = new int[2, 2];
            var row = new TaskCompletionSource<int>();
            var col = new TaskCompletionSource<int>();
            var val = new TaskCompletionSource<int>();
            var written = matrix(grid, row.Task, col.Task, val.Task);
            row.SetResult(1);
            col.SetResult(0);
            Assert.Equal(0, grid[1, 0]);
            val.SetResult(21);
            Assert.Equal(21, await written.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(21, grid[1, 0]);

            var replace = module.GetMethod("replace")!.CreateDelegate<Func<List<int>, Task<int>, Task<int>, Task<int>>>();
            var list = new List<int> { 11 };
            var rhs = new TaskCompletionSource<int>();
            var sum = replace(list, Task.FromResult(0), rhs.Task);
            list[0] = 91;
            rhs.SetResult(3);
            Assert.Equal(14, await sum.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(14, list[0]);

            var read = module.GetMethod("read")!.CreateDelegate<Func<Task<int>, int[], Task<int>>>();
            var position = new TaskCompletionSource<int>();
            var reading = read(position.Task, original);
            original[0] = 41;
            position.SetResult(0);
            Assert.Equal(41, await reading.WaitAsync(TimeSpan.FromSeconds(5)));

            var truncate = module.GetMethod("truncate")!.CreateDelegate<Func<System.Text.StringBuilder, Task<int>, Task<int>>>();
            var buffer = new System.Text.StringBuilder("123456");
            var amount = new TaskCompletionSource<int>();
            var length = truncate(buffer, amount.Task);
            buffer.Append("789");
            amount.SetResult(2);
            Assert.Equal(4, await length.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("1234", buffer.ToString());

            bool requested = false;
            var invalidIndex = update(() => original, () => original.Length, () => { requested = true; return Task.FromResult(1); });
            await Assert.ThrowsAsync<IndexOutOfRangeException>(() => invalidIndex);
            Assert.False(requested);
            var rejected = new TaskCompletionSource<int>();
            var unchanged = update(() => original, () => 0, () => rejected.Task);
            rejected.SetException(new InvalidOperationException());
            await Assert.ThrowsAsync<InvalidOperationException>(() => unchanged);
            Assert.Equal(41, original[0]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task AwaitedOperandsAndArgumentsPreserveEvaluationOrder()
    {
        var (_, parser, file, _) = CompileFixture("asyncExpressions.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncExpressions.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var ordered = module.GetMethod("ordered")!.CreateDelegate<Func<Func<int>, Func<Task<int>>, Func<int>, Func<int, int, int, int>, Task<int>>>();
            var trace = new List<string>();
            var number = new TaskCompletionSource<int>();
            var orderedResult = ordered(() => { trace.Add("left"); return trace.Count; },
                () => { trace.Add("next"); return number.Task; }, () => { trace.Add("last"); return 3; },
                (a, b, c) => { trace.Add("combine"); return a * 100 + b * 10 + c; });
            Assert.Equal(new[] { "left", "left", "next" }, trace);
            number.SetResult(5);
            Assert.Equal(173, await orderedResult.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(new[] { "left", "left", "next", "last", "combine" }, trace);

            var failure = new InvalidOperationException("argument fault");
            var fault = ordered(() => 1, () => Task.FromException<int>(failure),
                () => throw new InvalidOperationException("last ran"), (_, _, _) => throw new InvalidOperationException("combine ran"));
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => fault));
            var construct = module.GetMethod("construct")!.CreateDelegate<Func<Func<int>, Task<int>, Task<int>>>();
            var operand = 12;
            var constructorGate = new TaskCompletionSource<int>();
            var pair = construct(() => operand, constructorGate.Task);
            operand = 44;
            constructorGate.SetResult(5);
            Assert.Equal(7, await pair.WaitAsync(TimeSpan.FromSeconds(5)));

            var text = module.GetMethod("text")!.CreateDelegate<Func<Func<string>, Task<int>, Task<string>>>();
            var index = new TaskCompletionSource<int>();
            string receiver = "first";
            var slice = text(() => receiver, index.Task);
            receiver = "changed";
            index.SetResult(2);
            Assert.Equal("rst", await slice.WaitAsync(TimeSpan.FromSeconds(5)));

            var prefix = module.GetMethod("prefix")!.CreateDelegate<Func<Task<int>, Func<Task<int>>, Task<int>>>();
            var before = new TaskCompletionSource<int>();
            var after = new TaskCompletionSource<int>();
            var started = new TaskCompletionSource();
            var both = prefix(before.Task, () => { started.SetResult(); return after.Task; });
            Assert.False(started.Task.IsCompleted);
            before.SetResult(3);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(both.IsCompleted);
            after.SetResult(4);
            Assert.Equal(34, await both.WaitAsync(TimeSpan.FromSeconds(5)));

            var shift = module.GetMethod("shift")!.CreateDelegate<Func<Func<DateTime>, Task<double>, Task<DateTime>>>();
            var start = new DateTime(2025, 1, 1);
            var days = new TaskCompletionSource<double>();
            var date = shift(() => start, days.Task);
            start = start.AddYears(1);
            days.SetResult(1);
            Assert.Equal(new DateTime(2025, 1, 2), await date.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task TaskInteropPreservesCompletionAndCancellation()
    {
        var (_, parser, file, _) = CompileFixture("tasks.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "AsyncInterop.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var sum = module.GetMethod("sum")!.CreateDelegate<Func<Task<int>, Task<int>, Task<int>>>();
            var offset = module.Assembly.GetType("Offset")!;
            var add = offset.GetMethod("add")!.CreateDelegate<Func<Task<int>, Task<int>>>(Activator.CreateInstance(offset, 3));
            var deferred = new TaskCompletionSource<int>();
            var offsetResult = add(deferred.Task);
            deferred.SetResult(6);
            Assert.Equal(9, await offsetResult.WaitAsync(TimeSpan.FromSeconds(5)));
            var failImmediately = module.GetMethod("failImmediately")!.CreateDelegate<Func<Task<int>>>();
            var failed = failImmediately();
            Assert.Equal("before await", (await Assert.ThrowsAsync<InvalidOperationException>(() => failed)).Message);
            var attribute = Assert.Single(module.GetMethod("sum")!.GetCustomAttributes(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false));
            Assert.True(typeof(System.Runtime.CompilerServices.IAsyncStateMachine).IsAssignableFrom(
                ((System.Runtime.CompilerServices.AsyncStateMachineAttribute)attribute).StateMachineType));
            var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var total = sum(first.Task, second.Task);
            Assert.False(total.IsCompleted);
            first.SetResult(9);
            Assert.False(total.IsCompleted);
            second.SetResult(4);
            Assert.Equal(13, await total.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(7, await sum(Task.FromResult(5), Task.FromResult(2)));
            var finish = module.GetMethod("finish")!.CreateDelegate<Func<Task, Task>>();
            var failure = new InvalidOperationException("from await");
            var gate = new TaskCompletionSource();
            var faulted = finish(gate.Task);
            gate.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => faulted));
            var cancellation = new CancellationToken(true);
            var stopped = finish(Task.FromCanceled(cancellation));
            Assert.Equal(cancellation, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped)).CancellationToken);
            Assert.True(stopped.IsCanceled);
            var pending = module.GetMethod("pending")!.CreateDelegate<Func<TaskCompletionSource<string>, Task<string>>>();
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = pending(source);
            Assert.Same(source.Task, task);
            Assert.False(task.IsCompleted);
            source.SetResult("complete");
            Assert.Equal("complete", await task);

            var read = module.GetMethod("readText")!.CreateDelegate<Func<string, CancellationToken, Task<string>>>();
            var input = Path.Combine(dir.FullName, "input.txt");
            await File.WriteAllTextAsync(input, "Neolang");
            Assert.Equal("Neolang", await read(input, CancellationToken.None));
            var token = new CancellationToken(canceled: true);
            var canceled = read(input, token);
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            Assert.True(canceled.IsCanceled);
            Assert.Equal(token, exception.CancellationToken);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EqualityUsesStaticTypeAndTestsNullDirectly()
    {
        var (_, parser, file, _) = CompileFixture("equality.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Equality.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var a = new string('x', 2);
            var b = new string('x', 2);
            var identity = module.GetMethod("identity")!.CreateDelegate<Func<object, object, bool>>();
            Assert.False(identity(a, b));
            Assert.True(identity(a, a));
            Assert.True(module.GetMethod("content")!.CreateDelegate<Func<string, string, bool>>()(a, b));
            var present = module.GetMethod("present")!.CreateDelegate<Func<string?, bool>>();
            Assert.False(present(null));
            Assert.True(present(""));
            var sameDate = module.GetMethod("sameDate")!.CreateDelegate<Func<DateTime, DateTime, bool>>();
            Assert.True(sameDate(DateTime.UnixEpoch, DateTime.UnixEpoch));
            Assert.False(sameDate(DateTime.MinValue, DateTime.MaxValue));
            var taggedEqual = module.GetMethod("taggedEqual")!.CreateDelegate<Func<int, int, bool>>();
            Assert.True(taggedEqual(7, 7));
            Assert.False(taggedEqual(7, 9));

            var (_, invalidParser, invalid, _) = CompileFixture("unpairedEquality-invalid.neo");
            Assert.False(invalidParser.Diagnostics.HasError);
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], Path.Combine(dir.FullName, "Unpaired.dll"), errors));
            Assert.Contains("requires a matching !=", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ArrayLiteralsUseTargetTypeAndEvaluateElementsInOrder()
    {
        var (_, parser, file, _) = CompileFixture("arrayLiterals.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Literals.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            Assert.Equal(new long[] { 4, 5, 6 }, module.GetMethod("values")!.CreateDelegate<Func<int, long[]>>()(4));
            Assert.Equal(new[] { "alpha", "beta" }, module.GetMethod("names")!.CreateDelegate<Func<string[]>>()());
            Assert.Empty(module.GetMethod("empty")!.CreateDelegate<Func<string[]>>()());
            var roster = (Array)module.GetMethod("roster")!.Invoke(null, null)!;
            Assert.Equal(module.Assembly.GetType("Player"), roster.GetValue(0)!.GetType());
            var (_, _, bad, _) = CompileFixture("arrayLiterals-bad.neo");
            Assert.False(Emit.ClrCompiler.Compile([bad], [], path, errors));
            Assert.Contains("Expected System.Int32", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void JaggedAndRectangularArraysExposeDistinctClrSignatures()
    {
        var (_, parser, file, _) = CompileFixture("arrayShapes.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "ArrayRanks.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var rows = module.GetMethod("rows")!.CreateDelegate<Func<int[][]>>()();
            Assert.Equal(new[] { 1, 2 }, rows[0]);
            Assert.Empty(rows[1]);
            Assert.Equal(new[] { 3 }, rows[2]);
            var matrix = new int[2, 3];
            Assert.Same(matrix, module.GetMethod("matrix")!.CreateDelegate<Func<int[,], int[,]>>()(matrix));
            var mixed = new int[1][,];
            Assert.Same(mixed, module.GetMethod("mixed")!.CreateDelegate<Func<int[][,], int[][,]>>()(mixed));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MatrixCompoundAssignmentEvaluatesEachIndexOnce()
    {
        var (_, parser, file, _) = CompileFixture("matrixAssignment.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Matrix.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var update = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!
                .GetMethod("update")!.CreateDelegate<Func<int[,], int>>();
            var matrix = new int[,] { { 0, 3 } };
            Assert.Equal(20, update(matrix));
            Assert.Equal(8, matrix[0, 1]);
            var (_, _, invalid, _) = CompileFixture("matrixAssignment-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("requires 2 indices", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ConditionalExpressionsEvaluateOneArmAndConvertItsResult()
    {
        var (_, parser, file, _) = CompileFixture("conditionalExpressions.neo");
        Assert.False(parser.Diagnostics.HasError);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Conditionals.dll");
            using var errors = new StringWriter();
            Assert.True(Emit.ClrCompiler.Compile([file], [], path, errors), errors.ToString());
            var module = System.Reflection.Assembly.Load(File.ReadAllBytes(path)).GetType("Module")!;
            var choose = module.GetMethod("choose")!.CreateDelegate<Func<bool, int[], long>>();
            int[] counts = [-4];
            Assert.Equal(12L, choose(false, counts));
            Assert.Equal(-4L, choose(true, counts));
            Assert.Equal(-3, counts[0]);
            var rows = module.GetMethod("rows")!.CreateDelegate<Func<bool, long[]>>();
            Assert.Empty(rows(true));
            Assert.Equal(new long[] { 1, 2 }, rows(false));
            var (_, _, invalid, _) = CompileFixture("conditionalExpressions-invalid.neo");
            Assert.False(Emit.ClrCompiler.Compile([invalid], [], path, errors));
            Assert.Contains("Expected System.Int32", errors.ToString());
        }
        finally { dir.Delete(true); }
    }

    public static IEnumerable<object[]> ValidParserTestedFiles()
    {
        var root = FindRepoRoot();
        var dir = Path.Combine(root, "tests", "fixtures", "parser", "valid");
        foreach (var path in Directory.EnumerateFiles(dir, "*.neo", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.Ordinal))
        {
            yield return [Path.GetRelativePath(root, path)];
        }
    }

    public static IEnumerable<object[]> ErrorRecoveryTestFiles()
    {
        var root = FindRepoRoot();
        var dir = Path.Combine(root, "tests", "fixtures", "parser", "invalid");
        foreach (var path in Directory.EnumerateFiles(dir, "*.neo").OrderBy(p => p, StringComparer.Ordinal))
            yield return [Path.GetRelativePath(root, path)];
    }

    [Theory]
    [MemberData(nameof(ValidParserTestedFiles))]
    public void ValidParserTestedFiles_ShouldLexParseAndAnalyzeWithoutErrors(string relativePath)
    {
        var root = FindRepoRoot();
        var sourceDir = new NeoSourceDir(root);
        var file = new NeoSourceFile(sourceDir, relativePath);
        Assert.True(file.ReadAll());

        var lexer = new Lexer(file);
        Assert.True(lexer.Lex(), $"Lexer errors in {relativePath}");
        Assert.False(lexer.Diagnostics.HasError);

        var parsed = new NeoParsedFile();
        var parser = new Parser(new ParserArgs
        {
            Lexer = lexer,
            File = file,
            Output = parsed,
            LangVersion = 1,
        });

        Assert.True(parser.Parse());
        Assert.False(parser.Diagnostics.HasError,
            $"Unexpected parse errors in {relativePath}: {string.Join("; ", parser.Diagnostics.Diagnostics.Select(d => $"{d.Location}: {d.Message}"))}");
        Assert.NotEmpty(parsed.Nodes);

        var semaDiag = new DiagnosticCollector();
        var analyzer = new SemanticAnalyzer(semaDiag);
        var semaRes = analyzer.Analyze(parsed);
        Assert.False(semaRes.HasError);
        Assert.False(semaDiag.HasError);
    }

    [Theory]
    [MemberData(nameof(ErrorRecoveryTestFiles))]
    public void ErrorRecoveryFiles_ShouldReportDiagnosticsAndRecoverCleanly(string relativePath)
    {
        var root = FindRepoRoot();
        var sourceDir = new NeoSourceDir(root);
        var file = new NeoSourceFile(sourceDir, relativePath);
        Assert.True(file.ReadAll());

        var lexer = new Lexer(file);
        Assert.True(lexer.Lex());

        var parsed = new NeoParsedFile();
        var parser = new Parser(new ParserArgs
        {
            Lexer = lexer,
            File = file,
            Output = parsed,
            LangVersion = 1,
        });

        parser.Parse();
        Assert.True(parser.Diagnostics.HasError, $"Expected parser diagnostics for error test file {relativePath}");
    }

    [Fact]
    public void Lexer_HandlesOperatorsCommentsAndLiterals()
    {
        var (_, parser, parsed, _) = CompileFixture("lexerOperators.neo");
        Assert.False(parser.Diagnostics.HasError);
        var fn = Assert.IsType<FuncDecl>(Assert.Single(parsed.Nodes));
        Assert.Equal(8, fn.FuncBody!.Statements.Count);
    }

    [Fact]
    public void Parser_PreservesMultipleInheritanceAndMembers()
    {
        var (_, parser, parsed, analyzer) = CompileFixture("parserInheritance.neo");
        Assert.False(parser.Diagnostics.HasError);

        var cls = Assert.IsType<ClassDecl>(Assert.Single(parsed.Nodes));
        Assert.Equal("Child", cls.Name);
        Assert.Single(cls.Attributes);
        Assert.Equal("Serializable", cls.Attributes[0].Name);
        Assert.Equal(3, cls.BaseClasses.Count);
        Assert.Equal(["BaseA", "BaseB", "IRunnable"], cls.BaseClasses.Select(b => b.TypeStr).ToArray());
        Assert.Single(cls.Fields);
        Assert.NotNull(cls.Fields[0].Getter?.FuncBody);
        Assert.NotNull(cls.Fields[0].Setter?.FuncBody);
        Assert.Single(cls.Ctors);
        Assert.NotNull(cls.Dtor);
        Assert.Single(cls.Functions);
        Assert.Equal("run", cls.Functions[0].Name);
        Assert.Single(cls.Functions[0].GenericParams);
        Assert.Equal("BaseA", cls.Functions[0].GenericParams[0].Constraint?.TypeStr);

        var sym = Assert.IsType<ClassSymbol>(analyzer.Context.GlobalScope.LookupLocal("Child"));
        Assert.NotNull(sym.MemberScope?.LookupLocal("run"));
    }

    [Fact]
    public void Parser_HandlesTryCatchFinallyAndSubscript()
    {
        var (_, parser, parsed, _) = CompileFixture("parserExceptions.neo");
        Assert.False(parser.Diagnostics.HasError);
        var fn = Assert.IsType<FuncDecl>(Assert.Single(parsed.Nodes));
        var tryStmt = Assert.IsType<TryStmt>(Assert.Single(fn.FuncBody!.Statements));
        Assert.Single(tryStmt.Handlers);
        Assert.Equal("e", tryStmt.Handlers[0].VarName);
        Assert.NotNull(tryStmt.FinallyBody);
    }

    [Fact]
    public void DebugOutput_RendersAstTree()
    {
        var (_, _, parsed, _) = CompileFixture("debugTree.neo");
        var output = new StringDebugOutput();
        output.BeginRoot("ParserResult");
        output.PrintChildren("nodes", parsed.Nodes);
        output.EndRoot();
        output.Print();

        Assert.Contains("ParserResult", output.Result);
        Assert.Contains("FuncDecl", output.Result);
        Assert.Contains("BinaryExpr", output.Result);
    }
}
