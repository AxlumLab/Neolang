using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Neo.Compiler.Ast;
using Neo.Compiler.Syntax;
using Neo.Compiler.Diagnose;

namespace Neo.Compiler.Emit;

public enum NullCheckMode { Relaxed, Strict }

internal sealed class BindingError(SourceLoc location, string detail)
    : InvalidOperationException($"{location}: {detail}")
{
    public Diagnostic Diagnostic => new(DiagnosticLevel.Error, location, detail);
}

public static class ClrCompiler
{
    public static bool Compile(IEnumerable<NeoParsedFile> files, IEnumerable<string> references,
        string? output, TextWriter diagnostics, bool executable = false, NullCheckMode nullChecks = NullCheckMode.Relaxed)
        => Compile(files, references, output, diagnostics, executable, nullChecks, embedPdb: false);

    public static bool Compile(IEnumerable<NeoParsedFile> files, IEnumerable<string> references,
        string? output, TextWriter diagnostics, bool executable, NullCheckMode nullChecks, bool embedPdb)
    {
        return CompileCore(files, references, output, diagnostics, executable, nullChecks, embedPdb, null);
    }

    public static IReadOnlyList<Diagnostic> CheckBindings(IEnumerable<NeoParsedFile> files, IEnumerable<string> references,
        NullCheckMode nullChecks = NullCheckMode.Relaxed)
    {
        var collector = new DiagnosticCollector();
        CompileCore(files, references, null, TextWriter.Null, false, nullChecks, false, collector);
        return collector.Diagnostics;
    }

    private static bool CompileCore(IEnumerable<NeoParsedFile> files, IEnumerable<string> references, string? output,
        TextWriter diagnostics, bool executable, NullCheckMode nullChecks, bool embedPdb, DiagnosticCollector? collector)
    {
        string? temporary = null;
        string? configTemp = null;
        try
        {
            var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            var packs = Path.GetFullPath(Path.Combine(runtime, "../../../packs/Microsoft.NETCore.App.Ref"));
            var framework = Directory.EnumerateDirectories(packs)
                .Select(dir => (Directory: dir, Version: Version.TryParse(Path.GetFileName(dir), out var v) ? v : null))
                .Where(pack => pack.Version?.Major == 10 && pack.Version.Minor == 0)
                .OrderByDescending(pack => pack.Version)
                .Select(pack => Path.Combine(pack.Directory, "ref", "net10.0"))
                .FirstOrDefault(Directory.Exists)
                ?? throw new DirectoryNotFoundException("The .NET 10 reference pack is required.");
            var paths = Directory.GetFiles(framework, "*.dll").Concat(references.Select(Path.GetFullPath)).Distinct().ToArray();
            using var context = new MetadataLoadContext(new PathAssemblyResolver(paths), "System.Runtime");
            var name = output == null ? "Check" : Path.GetFileNameWithoutExtension(output);
            var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), context.CoreAssembly!);
            if (embedPdb && output != null)
            {
                var boolean = context.CoreAssembly!.GetType("System.Boolean", true)!;
                var debuggable = context.CoreAssembly.GetType("System.Diagnostics.DebuggableAttribute", true)!;
                // DebuggableAttribute(true, true) enables tracking and disables JIT optimizations.
                assembly.SetCustomAttribute(debuggable.GetConstructor([boolean, boolean])!, [1, 0, 1, 1, 0, 0]);
            }
            var nullDiagnostics = collector ?? new DiagnosticCollector();
            var emitter = new AssemblyEmitter(assembly.DefineDynamicModule(name), context, context.CoreAssembly!,
                paths.Select(context.LoadFromAssemblyPath).ToArray(), nullChecks, nullDiagnostics, embedPdb && output != null, collector != null);
            try { emitter.Emit(files); }
            finally { nullDiagnostics.PrintAll(diagnostics); }
            if (nullDiagnostics.HasError) return false;
            if (output == null) return true;
            var target = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            temporary = target + "." + Guid.NewGuid() + ".tmp";
            if (executable || embedPdb)
            {
                var entry = executable ? emitter.EntryPoint() : null;
                var metadata = assembly.GenerateMetadata(out var il, out var data, out var symbols);
                MethodDefinitionHandle entryHandle = entry == null ? default : (MethodDefinitionHandle)MetadataTokens.Handle(entry.MetadataToken);
                DebugDirectoryBuilder? debug = null;
                if (embedPdb)
                {
                    var portable = new PortablePdbBuilder(symbols, metadata.GetRowCounts(), entryHandle);
                    var pdb = new BlobBuilder();
                    var id = portable.Serialize(pdb);
                    debug = new DebugDirectoryBuilder();
                    debug.AddCodeViewEntry(Path.ChangeExtension(Path.GetFileName(target), ".pdb"), id, portable.FormatVersion);
                    debug.AddEmbeddedPortablePdbEntry(pdb, portable.FormatVersion);
                }
                var header = executable ? PEHeaderBuilder.CreateExecutableHeader() : PEHeaderBuilder.CreateLibraryHeader();
                var pe = new ManagedPEBuilder(header, new MetadataRootBuilder(metadata),
                    il, mappedFieldData: data, entryPoint: entryHandle, debugDirectoryBuilder: debug);
                var image = new BlobBuilder();
                pe.Serialize(image);
                using (var stream = File.Create(temporary)) image.WriteContentTo(stream);
            }
            else assembly.Save(temporary);
            if (executable)
            {
                var config = Path.ChangeExtension(target, ".runtimeconfig.json");
                configTemp = config + "." + Guid.NewGuid() + ".tmp";
                File.WriteAllText(configTemp, """
                    {"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}
                    """);
                File.Move(configTemp, config, true);
            }
            File.Move(temporary, target, true);
            return true;
        }
        catch (Exception e) when (e is NotSupportedException or IOException or UnauthorizedAccessException
            or BadImageFormatException or ArgumentException or TypeLoadException or InvalidOperationException or AmbiguousMatchException)
        {
            if (collector != null)
            {
                if (e is BindingError binding)
                    collector.Report(binding.Diagnostic.Level, binding.Diagnostic.Location, binding.Diagnostic.Message);
                else Console.Error.WriteLine(e.Message);
            }
            diagnostics.WriteLine(e.Message);
            return false;
        }
        finally
        {
            if (temporary != null) File.Delete(temporary);
            if (configTemp != null) File.Delete(configTemp);
        }
    }
}

internal sealed partial class AssemblyEmitter(ModuleBuilder module, MetadataLoadContext metadataContext, Assembly core, Assembly[] references,
    NullCheckMode nullChecks, DiagnosticCollector nullDiagnostics, bool emitSymbols, bool collecting = false)
{
    private bool RecoverBindingError(BindingError error)
    {
        if (!collecting) return false;
        nullDiagnostics.Error(error.Diagnostic.Location, error.Diagnostic.Message);
        return true;
    }

    private void ReportNull(AstNode node, string message)
    {
        var level = nullChecks == NullCheckMode.Strict ? DiagnosticLevel.Error : DiagnosticLevel.Warning;
        var diagnostic = new Diagnostic(level, node.Location, message);
        if (!nullDiagnostics.Diagnostics.Contains(diagnostic)) nullDiagnostics.Report(level, node.Location, message);
    }

    private sealed record Scope(string Namespace, string[] Imports, int FileId, IReadOnlyDictionary<string, Type>? TypeParameters = null);
    private sealed class Definition(TypeBuilder type, Scope scope, ClassDecl? decl)
    {
        public TypeBuilder Type { get; } = type;
        public Scope Scope { get; } = scope;
        public ClassDecl? Class { get; } = decl;
        public InterfaceDecl? Interface { get; init; }
        public StructDecl? Struct { get; init; }
        public bool IsModule => Class == null && Interface == null && Struct == null;
        public List<(FuncDecl Func, Scope Scope)> Functions { get; } = [];
        public List<(VarDecl Field, Scope Scope)> Variables { get; } = [];
        public List<MemberInitializer> Initializers { get; } = [];
        public List<Method> AccessorBodies { get; } = [];
        public int LambdaCount { get; set; }
        public List<Method> Methods { get; } = [];
        public Dictionary<string, PropertyAccess> Properties { get; } = [];
        public Dictionary<string, FieldBuilder> Fields { get; } = [];
        public List<Constructor> Constructors { get; } = [];
        public readonly List<Type> Interfaces = [];
        public Dictionary<MethodInfo, MethodBuilder> InterfaceOverrides { get; } = [];
    }
    private sealed record MemberInitializer(AstNode Declaration, Scope Scope, AstExpr Value, Type Type, byte[]? Flags, bool IsStatic,
        Action<ILGenerator> Store);
    private sealed record PropertyAccess(Type Type, byte[]? Flags, MethodBuilder? Getter, MethodBuilder? Setter, FieldBuilder? ReadOnlyStorage, FieldDecl Declaration);
    private sealed record Constructor(FuncDecl Node, ConstructorBuilder Builder, Type[] Parameters);
    private sealed record Method(FuncDecl Node, Scope Scope, MethodBuilder Builder, Type[] Parameters);
    private readonly Dictionary<string, Definition> types = [];
    private readonly Dictionary<FieldInfo, byte[]?> fieldFlags = [];
    private readonly Dictionary<MethodBase, FuncDecl> signatures = [];
    private readonly Dictionary<string, Type> enumTypes = [];
    private sealed record EnumDefinition(Type Underlying, Dictionary<string, object> Members);
    private readonly List<(EnumDecl Node, Scope Scope, TypeBuilder Builder)> pendingEnums = [];
    private readonly Dictionary<Type, EnumDefinition> enums = [];

    private bool IsIntegral(Type type) => type.Assembly == core && type.Namespace == "System" &&
        type.Name is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64";

    private Type? EnumUnderlying(Type type) => enums.TryGetValue(type, out var definition)
        ? definition.Underlying : DeclarationOf(type) is not TypeBuilder && type.IsEnum ? type.GetEnumUnderlyingType() : null;
    private readonly Dictionary<string, MethodInfo[]> externalModuleMethods = [];

    private MethodInfo[] ExternalModuleMethods(string ns)
    {
        if (externalModuleMethods.TryGetValue(ns, out var methods)) return methods;
        string name = Qualify(ns, "Module");
        methods = references.Select(a => a.GetType(name))
            .OfType<Type>().Where(t => t.IsVisible && t.IsAbstract && t.IsSealed)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .ToArray();
        externalModuleMethods.Add(ns, methods);
        return methods;
    }

    private ILookup<string, Type>? extensionContainers;
    private readonly Dictionary<(string Namespace, string Name), MethodInfo[]> extensionMethods = [];

    private IEnumerable<MethodInfo> ExtensionMethods(IEnumerable<string> namespaces, string name)
    {
        static bool IsExtension(MemberInfo member) => member.GetCustomAttributesData().Any(a =>
            a.AttributeType.FullName == "System.Runtime.CompilerServices.ExtensionAttribute");
        foreach (var ns in namespaces.Distinct())
        {
            if (!extensionMethods.TryGetValue((ns, name), out var methods))
            {
                extensionContainers ??= references.SelectMany(a => a.GetTypes())
                    .Where(t => t.IsPublic && t.IsAbstract && t.IsSealed && !t.IsGenericType && IsExtension(t))
                    .ToLookup(t => t.Namespace ?? "");
                methods = extensionContainers[ns].SelectMany(t => t.GetMember(name, MemberTypes.Method,
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Cast<MethodInfo>())
                    .Where(m => IsExtension(m) && m.GetParameters().Length > 0).ToArray();
                extensionMethods.Add((ns, name), methods);
            }
            foreach (var method in methods) yield return method;
        }
    }

    private void Annotate(AstTypeNode? node, Action<ConstructorInfo, byte[]> setAttribute)
    {
        if (Flags(node) is not { Length: > 0 } flags || flags.All(f => f == 0)) return;
        var attribute = Builtin("Runtime.CompilerServices.NullableAttribute");
        using var blob = new MemoryStream();
        using var writer = new BinaryWriter(blob);
        writer.Write((ushort)1);
        if (flags.Length > 1) writer.Write(flags.Length);
        writer.Write(flags);
        writer.Write((ushort)0);
        var element = Builtin("Byte");
        setAttribute(attribute.GetConstructor([flags.Length == 1 ? element : element.MakeArrayType()])!, blob.ToArray());
    }

    private Type Builtin(string name) => core.GetType("System." + name, true)!;
    private static Exception Error(AstNode node, string message) => new BindingError(node.Location, message);
    private static Exception Unsupported(AstNode node) => Error(node, $"Unsupported CLR emission for {node.GetType().Name}.");
    private static void Check(AstDecl d, AstModifier allowed = default, bool allowAttributes = false)
    {
        if (!allowAttributes && d.Attributes.Count != 0 || d.Modifier != allowed) throw Unsupported(d);
    }

    public MethodBuilder EntryPoint()
    {
        var candidates = types.Values.Where(d => d.IsModule).SelectMany(d => d.Methods)
            .Where(m => m.Node.Name == "main").ToArray();
        if (candidates.Length != 1) throw new InvalidOperationException("An executable requires exactly one top-level main function.");
        var entry = candidates[0];
        if (entry.Builder.ReturnType != Builtin("Void") && entry.Builder.ReturnType != Builtin("Int32") ||
            entry.Parameters.Length != 0 && !(entry.Parameters is [var args] && args == Builtin("String").MakeArrayType()))
            throw Error(entry.Node, "main must accept () or (args : string[]) and return void or i32.");
        return entry.Builder;
    }

    public void Emit(IEnumerable<NeoParsedFile> files)
    {
        int fileId = 0;
        foreach (var file in files)
            Collect(file.Nodes, "", file.Nodes.OfType<ImportDecl>().Select(i => i.ModulePath).ToArray(), fileId++);
        foreach (var (node, scope, builder) in pendingEnums)
        {
            EmitAttributes(node, scope, AttributeTargets.Enum, builder.SetCustomAttribute);
            var type = builder.CreateTypeInfo()!;
            enumTypes[builder.FullName!] = type;
            enums.Remove(builder, out var definition);
            enums[type] = definition!;
        }
        PrepareMethodParameters();
        foreach (var d in types.Values.Where(d => d.Type.IsGenericTypeDefinition))
            foreach (var (p, variable) in (d.Class?.GenericParams ?? d.Struct?.GenericParams ?? d.Interface!.GenericParams).Zip(d.Type.GetGenericArguments().Cast<GenericTypeParameterBuilder>()))
                ConfigureConstraint(d.Scope, p, variable, d.Type.IsPublic);
        foreach (var d in types.Values) DeclareFieldsAndBases(d);
        foreach (var d in types.Values.Where(d => d.Class != null || d.Struct != null)) DeclareConstructors(d);
        var ordered = new List<Definition>();
        var visited = new HashSet<Definition>();
        var visiting = new HashSet<Definition>();
        void Order(Definition d)
        {
            if (visited.Contains(d)) return;
            if (!visiting.Add(d))
            {
                if (d.Struct != null) throw Error(d.Struct, "Recursive struct field layout.");
                throw Error((AstNode?)d.Interface ?? d.Class!, d.Interface == null ? "Cyclic class inheritance." : "Cyclic interface inheritance.");
            }
            if (d.Struct != null)
            {
                void OrderField(Type fieldType)
                {
                    if (DeclarationOf(fieldType) is TypeBuilder child && types.TryGetValue(child.FullName!, out var member) && member.Struct != null)
                    {
                        Order(member);
                        if (fieldType.IsConstructedGenericType)
                        {
                            foreach (var field in member.Fields.Values.Where(f => !f.IsStatic))
                                OrderField(MemberType(field.FieldType, fieldType));
                            foreach (var property in member.Struct.Fields.Where(p => !p.Modifier.IsStatic && p.NeedsStorage && p.Type != null))
                                OrderField(MemberType(Resolve(property.Type!, member.Scope), fieldType));
                        }
                    }
                    else if (fieldType is ProjectedType && fieldType.IsValueType)
                    {
                        var declaration = fieldType.GetGenericTypeDefinition();
                        foreach (var field in declaration.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                            OrderField(MemberType(field.FieldType, fieldType));
                    }
                }
                foreach (var field in d.Fields.Values.Where(f => !f.IsStatic)) OrderField(field.FieldType);
                foreach (var property in d.Struct.Fields.Where(p => !p.Modifier.IsStatic && p.NeedsStorage && p.Type != null))
                    OrderField(Resolve(property.Type!, d.Scope));
            }
            if (d.Type.BaseType is TypeBuilder parent) Order(types[parent.FullName!]);
            foreach (var contract in d.Interfaces.Select(DeclarationOf).OfType<TypeBuilder>()) Order(types[contract.FullName!]);
            visiting.Remove(d);
            visited.Add(d);
            ordered.Add(d);
        }
        foreach (var d in types.Values) Order(d);
        foreach (var d in ordered)
        {
            var inherited = d.Interfaces.SelectMany(InterfaceBases).ToArray();
            d.Interfaces.AddRange(inherited.Except(d.Interfaces).ToArray());
            DeclareMembers(d);
        }
        foreach (var d in ordered)
        {
            if (d.Interface == null) ImplementInterfaces(d);
            foreach (var ctor in d.Constructors) EmitConstructor(d, ctor);
            EmitStaticInitializer(d);
            foreach (var m in d.Methods.Where(m => !m.Builder.IsAbstract)) EmitMethod(d, m);
            foreach (var accessor in d.AccessorBodies) EmitMethod(d, accessor);
            d.Type.CreateType();
        }
        foreach (var d in ordered) CheckStaticInitialization(d);
        CheckConstructedTypes();
    }

    private void Collect(IEnumerable<AstNode> nodes, string enclosing, string[] imports, int fileId)
    {
        var ns = enclosing;
        foreach (var node in nodes)
        {
            if (node is ImportDecl) continue;
            if (node is not AstDecl decl) throw Unsupported(node);
            var access = decl.Modifier;
            if (access.IsInternal && access.IsPrivate) throw Error(decl, "Conflicting access modifiers.");
            Check(decl, new AstModifier
            {
                IsAsync = decl is FuncDecl && access.IsAsync,
                IsFinal = decl is ClassDecl && access.IsFinal,
                IsPrivate = decl is not ModuleDecl && access.IsPrivate,
                IsInternal = decl is not ModuleDecl && access.IsInternal,
            }, allowAttributes: decl is not ModuleDecl);
            if (decl is ModuleDecl mod)
            {
                var path = Qualify(enclosing, mod.Name);
                if (mod.Children == null) ns = path;
                else Collect(mod.Children.Decls, path, imports, fileId);
                continue;
            }
            var scope = new Scope(ns, imports, fileId);
            if (decl is EnumDecl enumeration)
            {
                DeclareEnum(enumeration, scope);
                continue;
            }
            if (decl is InterfaceDecl contract)
            {
                var fullName = MetadataName(ns, contract.GenericParams.Count == 0 ? contract.Name : contract.Name + "`" + contract.GenericParams.Count, fileId, access.IsPrivate);
                if (enumTypes.ContainsKey(fullName) || types.ContainsKey(fullName)) throw Error(node, $"Duplicate type {fullName}.");
                var visibility = access.IsInternal || access.IsPrivate ? TypeAttributes.NotPublic : TypeAttributes.Public;
                var type = module.DefineType(fullName, visibility | TypeAttributes.Abstract | TypeAttributes.Interface);
                scope = TypeScope(scope, contract.GenericParams, type, contract);
                var definition = new Definition(type, scope, null) { Interface = contract };
                definition.Functions.AddRange(contract.Children.Select(f => (f, scope)));
                types.Add(fullName, definition);
                continue;
            }
            if (decl is StructDecl structure)
            {
                var fullName = MetadataName(ns, structure.GenericParams.Count == 0 ? structure.Name : structure.Name + "`" + structure.GenericParams.Count, fileId, access.IsPrivate);
                if (enumTypes.ContainsKey(fullName) || types.ContainsKey(fullName)) throw Error(node, $"Duplicate type {fullName}.");
                var visibility = access.IsInternal || access.IsPrivate ? TypeAttributes.NotPublic : TypeAttributes.Public;
                var type = module.DefineType(fullName, visibility | TypeAttributes.SequentialLayout | TypeAttributes.Sealed, Builtin("ValueType"));
                scope = TypeScope(scope, structure.GenericParams, type, structure);
                var definition = new Definition(type, scope, null) { Struct = structure };
                definition.Functions.AddRange(structure.Functions.Select(f => (f, scope)));
                definition.Variables.AddRange(structure.Variables.Select(v => (v, scope)));
                types.Add(fullName, definition);
                continue;
            }
            var cls = decl as ClassDecl;
            if (cls == null && decl is not (FuncDecl or VarDecl)) throw Unsupported(node);
            var simpleName = cls?.Name ?? "Module";
            if (cls?.GenericParams.Count > 0) simpleName += "`" + cls.GenericParams.Count;
            var name = MetadataName(ns, simpleName, fileId, access.IsPrivate);
            if (enumTypes.ContainsKey(name)) throw Error(node, $"Duplicate type {name}.");
            if (!types.TryGetValue(name, out var d))
            {
                var flags = access.IsPrivate || cls?.Modifier.IsInternal == true ? TypeAttributes.NotPublic : TypeAttributes.Public;
                if (cls == null || cls.Modifier.IsFinal) flags |= TypeAttributes.Sealed;
                if (cls == null) flags |= TypeAttributes.Abstract;
                var builder = module.DefineType(name, flags, Builtin("Object"));
                if (cls != null) scope = TypeScope(scope, cls.GenericParams, builder, cls);
                d = new Definition(builder, scope, cls);
                types.Add(name, d);
            }
            else if (cls != null || !d.IsModule) throw Error(node, $"Duplicate type {name}.");
            if (decl is FuncDecl f) d.Functions.Add((f, scope));
            else if (decl is VarDecl field) d.Variables.Add((field, scope));
            else
            {
                d.Functions.AddRange(cls!.Functions.Select(f => (f, scope)));
                d.Variables.AddRange(cls.Variables.Select(v => (v, scope)));
            }
        }
    }

    private static Scope TypeScope(Scope scope, List<GenericParamDecl> parameters, TypeBuilder builder, AstDecl node)
    {
        if (parameters.Count == 0) return scope;
        var names = parameters.Select(p => p.Name).ToArray();
        if (names.Distinct().Count() != names.Length) throw Error(node, "Duplicate type parameter.");
        return scope with { TypeParameters = names.Zip(builder.DefineGenericParameters(names).Cast<Type>()).ToDictionary() };
    }

    private void DeclareEnum(EnumDecl decl, Scope scope)
    {
        var name = MetadataName(scope.Namespace, decl.Name, scope.FileId, decl.Modifier.IsPrivate);
        if (types.ContainsKey(name) || enumTypes.ContainsKey(name)) throw Error(decl, $"Duplicate type {name}.");
        var underlying = decl.BaseType == null ? Builtin("Int32") : Resolve(decl.BaseType, scope);
        if (!IsIntegral(underlying))
            throw Error(decl, "An enum requires an integral underlying type.");
        var access = decl.Modifier.IsInternal || decl.Modifier.IsPrivate ? TypeAttributes.NotPublic : TypeAttributes.Public;
        var builder = module.DefineType(name, access | TypeAttributes.Sealed, Builtin("Enum"));
        builder.DefineField("value__", underlying, FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName);
        var values = new Dictionary<string, object>();
        decimal next = 0;
        foreach (var member in decl.Children)
        {
            if (member.Name == "value__" || values.ContainsKey(member.Name))
                throw Error(member, $"Reserved or duplicate enum member {member.Name}.");
            decimal Integer(AstExpr? initializer) => initializer switch
            {
                null => next,
                NumberLiteralExpr { Value: byte or sbyte or short or ushort or int or uint or long or ulong } n => Convert.ToDecimal(n.Value),
                UnaryExpr { Op: UnaryOp.Minus } unary => -Integer(unary.Operand),
                AstIdent id when values.TryGetValue(id.Name, out var previous) => Convert.ToDecimal(previous),
                _ => throw Error(member, "Enum initializer requires an integer constant or a previous member.")
            };
            var number = Integer(member.InitExpr);
            object constant;
            try { constant = Convert.ChangeType(number, Type.GetType("System." + underlying.Name, true)!); }
            catch (OverflowException) { throw Error(member, $"Enum value {number} is outside the range of {underlying}."); }
            builder.DefineField(member.Name, builder, FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal).SetConstant(constant);
            values.Add(member.Name, constant);
            next = number + 1;
        }
        enumTypes.Add(name, builder);
        enums.Add(builder, new(underlying, values));
        pendingEnums.Add((decl, scope, builder));
    }

    private static string Qualify(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;

    // Angle brackets keep file-local metadata names outside the source identifier grammar.
    private static string MetadataName(string ns, string name, int fileId, bool filePrivate) =>
        Qualify(ns, filePrivate ? $"<file{fileId}>{name}" : name);

    private Type? FindType(string name, Scope scope, AstNode node)
    {
        var candidates = new[] {scope.Namespace, ""}.Concat(scope.Imports).Distinct();
        var matches = new HashSet<Type>();
        foreach (string ns in candidates)
        {
            string full = Qualify(ns, name.Replace("::", "."));
            int separator = full.LastIndexOf('.');
            var local = MetadataName(separator < 0 ? "" : full[..separator], full[(separator + 1)..], scope.FileId, true);
            if (enumTypes.TryGetValue(local, out var localEnum)) matches.Add(localEnum);
            if (types.TryGetValue(local, out var localType) && !localType.IsModule) matches.Add(localType.Type);
            if (enumTypes.TryGetValue(full, out var enumeration)) matches.Add(enumeration);
            if (types.TryGetValue(full, out var d)) matches.Add(d.Type);
            foreach (var assembly in references)
                if (assembly.GetType(full) is { IsVisible: true } t) matches.Add(t);
        }
        if (matches.Count > 1) throw Error(node, $"Ambiguous type {name}.");
        return matches.SingleOrDefault();
    }

    private void DeclareFieldsAndBases(Definition d)
    {
        if (d.Struct is {} structure) EmitAttributes(structure, d.Scope, AttributeTargets.Struct, d.Type.SetCustomAttribute);
        if (d.Interface is {} contract) EmitAttributes(contract, d.Scope, AttributeTargets.Interface, d.Type.SetCustomAttribute);
        foreach (var node in d.Interface?.BaseInterfaces ?? d.Struct?.BaseInterfaces ?? [])
        {
            var parent = Resolve(node, d.Scope);
            if (!parent.IsInterface) throw Error(node, $"Expected a base interface, found {parent}.");
            AddInterface(d, parent, node);
        }
        if (d.Class is {} c)
        {
            EmitAttributes(c, d.Scope, AttributeTargets.Class, d.Type.SetCustomAttribute);
            if (c.SubDataTypes.Count + c.ErrorMembers.Count != 0 || c.Dtor != null)
                throw Unsupported(c);
            Type? baseClass = null;
            foreach (var parent in c.BaseClasses)
            {
                var t = Resolve(parent, d.Scope);
                if (!t.IsInterface)
                {
                    if (baseClass != null || t.IsSealed || t.IsValueType ||
                        t.Assembly == core && t.FullName is ("System.Enum" or "System.ValueType" or "System.Array" or "System.Delegate" or "System.MulticastDelegate"))
                        throw Error(parent, $"Unsupported class base {t}.");
                    if (d.Type.IsPublic && !t.IsVisible) throw Error(parent, "Public class exposes an internal base.");
                    baseClass = t;
                    d.Type.SetParent(t);
                    continue;
                }
                AddInterface(d, t, parent);
            }

        }
        foreach (var (field, scope) in d.Variables)
        {
            var access = !d.IsModule ? MemberAccess(field) : field.Modifier.IsInternal ? MethodAttributes.Assembly : MethodAttributes.Public;
            if (field.Type == null) throw Error(field, "A field declaration requires an explicit type.");
            var t = Resolve(field.Type, scope);
            if (t == Builtin("Void") || !t.IsGenericParameter && DeclarationOf(t) is not TypeBuilder && t.IsByRefLike) throw Error(field, $"Invalid field type {t}.");
            if (d.Type.IsPublic && (access is MethodAttributes.Public or MethodAttributes.Family) && !t.IsVisible) throw Error(field, "Public field exposes an internal type.");
            var flags = (FieldAttributes)(int)access;
            if (d.IsModule || field.Modifier.IsStatic) flags |= FieldAttributes.Static;
            if (field.IsReadOnly) flags |= FieldAttributes.InitOnly;
            if (d.Fields.ContainsKey(field.Name)) throw Error(field, $"Duplicate field {field.Name}.");
            var storage = d.Type.DefineField(field.Name, t, flags);
            EmitAttributes(field, scope, AttributeTargets.Field, storage.SetCustomAttribute);
            fieldFlags[storage] = Flags(field.Type);
            Annotate(field.Type, storage.SetCustomAttribute);
            d.Fields.Add(field.Name, storage);
            if (field.InitExpr != null)
                d.Initializers.Add(new(field, scope, field.InitExpr, t, Flags(field.Type), storage.IsStatic,
                    il => il.Emit(storage.IsStatic ? OpCodes.Stsfld : OpCodes.Stfld, FieldForEmit(storage))));
        }
    }

    private static void AddInterface(Definition d, Type type, AstNode node)
    {
        if ((d.Interface != null || d.Struct != null) && d.Type.IsPublic && !type.IsVisible) throw Error(node, "Public type exposes an internal base interface.");
        if (d.Interfaces.Contains(type)) throw Error(node, $"Duplicate interface {type}.");
        d.Type.AddInterfaceImplementation(type);
        d.Interfaces.Add(type);
    }

    private readonly Dictionary<MethodBuilder, Type[]> accessorParameters = [];

    private IEnumerable<Type> InterfaceBases(Type type) => DeclarationOf(type) is TypeBuilder builder
        ? types[builder.FullName!].Interfaces.Select(t => MemberType(t, type)) : type.GetInterfaces();

    private readonly Dictionary<Type, MethodInfo[]> contractMethods = [];
    private readonly Dictionary<MethodInfo, MethodBuilder> openContractMethods = [];

    private IEnumerable<MethodInfo> ContractMethods(Type type)
    {
        if (DeclarationOf(type) is not TypeBuilder builder) return type.GetMethods();
        if (contractMethods.TryGetValue(type, out var cached)) return cached;
        var d = types[builder.FullName!];
        var methods = d.Methods.Select(m => m.Builder).Concat(d.Properties.Values.SelectMany(p => new[] { p.Getter, p.Setter }).OfType<MethodBuilder>());
        return contractMethods[type] = methods.Select(m =>
        {
            if (!type.IsConstructedGenericType) return (MethodInfo)m;
            var projected = TypeBuilder.GetMethod(type, m);
            openContractMethods[projected] = m;
            return projected;
        }).ToArray();
    }

    private Type[] ResolveParameterTypes(FuncDecl f, Scope scope) => f.Args.Select(parameter =>
    {
        var type = parameter.Type == null ? throw Unsupported(parameter) : Resolve(parameter.Type, scope);
        if (type == Builtin("Void")) throw Error(parameter, "A parameter cannot have type void.");
        return parameter.ParameterMode == ParameterMode.Value ? type : type.MakeByRefType();
    }).ToArray();

    private Type[] ParameterTypes(FuncDecl f, Scope scope)
    {
        var args = ResolveParameterTypes(f, scope);
        bool optionalSeen = false;
        for (int i = 0; i < args.Length; i++)
        {
            var parameter = f.Args[i];
            if (parameter.InitExpr != null)
            {
                if (parameter.ParameterMode != ParameterMode.Value) throw Error(parameter, "A ref or out parameter cannot have a default value.");
                if (args[i].IsGenericParameter) throw Error(parameter, "A type parameter cannot have a constant default value.");
                optionalSeen = true;
                parameterDefaults[parameter] = DefaultConstant(parameter, args[i], scope);
            }
            else if (optionalSeen) throw Error(parameter, "A required parameter cannot follow an optional parameter.");
            if (parameter.ParameterMode == ParameterMode.Out && f.FuncBody != null) CheckOutParameter(f, parameter.Name);
        }
        if (f.Args.Select(a => a.Name).Distinct().Count() != args.Length) throw Error(f, $"Duplicate parameter in {f.Name}.");
        return args;
    }

    private void DefineParameters(FuncDecl f, Scope scope, Func<int, ParameterAttributes, string, ParameterBuilder> define)
    {
        for (int i = 0; i < f.Args.Count; i++)
        {
            var arg = f.Args[i];
            var attributes = arg.ParameterMode == ParameterMode.Out ? ParameterAttributes.Out : ParameterAttributes.None;
            if (arg.InitExpr != null) attributes |= ParameterAttributes.Optional;
            var parameter = define(i + 1, attributes, arg.Name);
            if (arg.InitExpr != null) SetDefaultConstant(parameter, parameterDefaults[arg]);
            EmitAttributes(arg, scope, AttributeTargets.Parameter, parameter.SetCustomAttribute);
            Annotate(arg.Type, parameter.SetCustomAttribute);
        }
    }

    private void DeclareConstructors(Definition d)
    {
        var declared = d.Class?.Ctors ?? d.Struct!.Ctors;
        var declaration = (AstDecl?)d.Class ?? d.Struct!;
        if (d.Class?.PrimaryConstructor != null && declared.Count > 1)
            throw Error(declaration, "A class with a primary constructor cannot declare an independent secondary constructor.");
        bool synthesized = declared.Count == 0;
        IEnumerable<FuncDecl> constructors = synthesized ? [new FuncDecl("ctor") { Location = declaration.Location }] : declared;
        foreach (var f in constructors)
        {
            var m = f.Modifier;
            Check(f, new AstModifier { IsPrivate = m.IsPrivate, IsInternal = m.IsInternal, IsProtected = m.IsProtected }, allowAttributes: true);
            if (!synthesized && f.FuncBody == null) throw Error(f, "Constructor requires a body.");
            if (d.Struct != null && (f.InitStmt != null || m.IsProtected || f.Args.Count == 0 && (m.IsPrivate || m.IsInternal)))
                throw Error(f, "Struct constructors cannot chain or use protected access, and a parameterless constructor must be public.");
            var access = synthesized ? (d.Type.IsPublic || d.Struct != null ? MethodAttributes.Public : MethodAttributes.Assembly) : MemberAccess(f);
            var args = ParameterTypes(f, d.Scope);
            if (d.Constructors.Any(c => c.Parameters.SequenceEqual(args))) throw Error(f, "Duplicate constructor signature.");
            if (d.Type.IsPublic && access is (MethodAttributes.Public or MethodAttributes.Family) && args.Any(t => !t.IsVisible))
                throw Error(f, "Public constructor exposes an internal type.");
            var builder = d.Type.DefineConstructor(access, CallingConventions.Standard, args);
            EmitAttributes(f, d.Scope, AttributeTargets.Constructor, builder.SetCustomAttribute);
            DefineParameters(f, d.Scope, builder.DefineParameter);
            signatures.Add(builder, f);
            d.Constructors.Add(new(f, builder, args));
        }
    }

    private bool SatisfiesTypeKind(Type type, GenericParameterAttributes required)
    {
        bool reference = required.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint);
        bool value = required.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint);
        if (!reference && !value) return true;
        if (type.IsGenericParameter)
        {
            var flags = type.GenericParameterAttributes;
            if (value) return flags.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint);
            if (flags.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint)) return true;
            return methodConstraints.TryGetValue(type, out var bound) && !bound.IsInterface &&
                bound != Builtin("Object") && bound != Builtin("ValueType") && bound != Builtin("Enum");
        }
        bool isValue = enums.ContainsKey(type) || type.IsValueType;
        if (reference) return !isValue;
        return isValue && !(type.IsGenericType && type.GetGenericTypeDefinition() == Builtin("Nullable`1"));
    }

    private bool HasPublicDefaultConstructor(Type type)
    {
        if (type.IsGenericParameter)
            return type.GenericParameterAttributes.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint);
        if (type.IsValueType) return true;
        if (type.IsAbstract) return false;
        if (DeclarationOf(type) is TypeBuilder declaration && types.TryGetValue(declaration.FullName!, out var definition))
            return definition.Constructors.Any(c => c.Builder.IsPublic && c.Parameters.Length == 0);
        return type.GetConstructor(Type.EmptyTypes) != null;
    }

    private readonly Dictionary<Type, Type> methodConstraints = [];

    private static bool SameSignature(Type[] left, Type[] right) =>
        left.Length == right.Length && left.Zip(right).All(pair => SameParameterType(pair.First, pair.Second));

    private static bool SameParameterType(Type a, Type b)
    {
        if (a == b) return true;
        if (a.IsGenericParameter && b.IsGenericParameter) return a.IsGenericMethodParameter == b.IsGenericMethodParameter && a.GenericParameterPosition == b.GenericParameterPosition;
        if (a.IsConstructedGenericType && b.IsConstructedGenericType && a.GetGenericTypeDefinition() == b.GetGenericTypeDefinition())
            return SameSignature(a.GetGenericArguments(), b.GetGenericArguments());
        if (a.IsByRef && b.IsByRef || a.IsArray && b.IsArray && a.IsSZArray == b.IsSZArray && a.GetArrayRank() == b.GetArrayRank())
            return SameParameterType(a.GetElementType()!, b.GetElementType()!);
        return false;
    }

    private readonly Dictionary<FuncDecl, Type[]> methodParameterSignatures = [];

    // MetadataLoadContext can construct types such as IEnumerable<T> only from parameters in its own universe.
    // Give each source method a metadata-only signature with the same !!n positions. The
    // emitted signature encodes those positions directly, without referencing this assembly.
    private void PrepareMethodParameters()
    {
        var functions = types.Values.SelectMany(d => d.Functions).Select(pair => pair.Func)
            .Where(f => f.GenericParams.Count != 0).ToArray();
        if (functions.Length == 0) return;
        var image = new PersistedAssemblyBuilder(new AssemblyName("NeoSignatures." + Guid.NewGuid().ToString("N")), core);
        var host = image.DefineDynamicModule("Signatures").DefineType("Parameters", TypeAttributes.Interface | TypeAttributes.Abstract);
        for (int i = 0; i < functions.Length; i++)
        {
            var parameters = functions[i].GenericParams;
            var method = host.DefineMethod($"M{i}", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Abstract, Builtin("Void"), []);
            var slots = method.DefineGenericParameters(parameters.Select(p => p.Name).ToArray());
            for (int j = 0; j < slots.Length; j++)
                ConfigureSpecialConstraints(slots[j], parameters[j]);
        }
        host.CreateType();
        using var stream = new MemoryStream();
        image.Save(stream);
        stream.Position = 0;
        var metadata = metadataContext.LoadFromStream(stream).GetType("Parameters")!;
        for (int i = 0; i < functions.Length; i++)
            methodParameterSignatures.Add(functions[i], metadata.GetMethod($"M{i}")!.GetGenericArguments());
    }

    private void ConfigureSpecialConstraints(GenericTypeParameterBuilder variable, GenericParamDecl parameter)
    {
        var special = parameter.TypeKind switch
        {
            GenericTypeKind.Reference => GenericParameterAttributes.ReferenceTypeConstraint,
            GenericTypeKind.Value => GenericParameterAttributes.NotNullableValueTypeConstraint | GenericParameterAttributes.DefaultConstructorConstraint,
            _ => GenericParameterAttributes.None
        };
        if (parameter.RequiresConstructor) special |= GenericParameterAttributes.DefaultConstructorConstraint;
        variable.SetGenericParameterAttributes(special);
        if (parameter.TypeKind == GenericTypeKind.Value) variable.SetBaseTypeConstraint(Builtin("ValueType"));
    }

    private Scope ConfigureGenericParameters(Scope scope, FuncDecl f, GenericTypeParameterBuilder[] variables, bool publicSignature)
    {
        var parameters = f.GenericParams.Select((p, i) => (p.Name, Type: methodParameterSignatures[f][i])).ToDictionary(pair => pair.Name, pair => pair.Type);
        if (scope.TypeParameters != null)
            foreach (var (name, type) in scope.TypeParameters)
                if (!parameters.TryAdd(name, type)) throw Error(f, $"Type parameter {name} shadows a class type parameter.");
        scope = scope with { TypeParameters = parameters };
        foreach (var (parameter, variable) in f.GenericParams.Zip(variables))
            ConfigureConstraint(scope, parameter, variable, publicSignature);
        return scope;
    }

    private void ConfigureConstraint(Scope scope, GenericParamDecl parameter, GenericTypeParameterBuilder variable, bool publicSignature)
    {
        ConfigureSpecialConstraints(variable, parameter);
        if (parameter.Constraint == null) return;
        var constraint = Resolve(parameter.Constraint, scope);
        if (parameter.TypeKind != GenericTypeKind.Any && !constraint.IsInterface)
            throw Error(parameter, "A class or struct constraint can only be combined with an interface type.");
        if (constraint.IsGenericParameter || constraint.IsValueType || constraint.IsSealed)
            throw Error(parameter, $"Invalid generic constraint {constraint}.");
        if (publicSignature && !constraint.IsVisible)
            throw Error(parameter, "Public generic constraint exposes an internal type.");
        if (constraint.IsInterface) variable.SetInterfaceConstraints(constraint);
        else variable.SetBaseTypeConstraint(constraint);
        methodConstraints[variable] = methodConstraints[scope.TypeParameters![parameter.Name]] = constraint;
    }

    private static FieldInfo FieldForEmit(FieldInfo field)
    {
        var owner = field.DeclaringType!;
        return field is FieldBuilder && owner.IsGenericTypeDefinition
            ? TypeBuilder.GetField(owner.MakeGenericType(owner.GetGenericArguments()), field) : field;
    }

    private void DeclareMembers(Definition d)
    {
        var requiredOverrides = d.Type.BaseType is { IsAbstract: true } parent && parent is not TypeBuilder
            ? parent.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(m => m.IsAbstract).ToDictionary(m => (m.DeclaringType!, m.MetadataToken))
            : [];
        foreach (var (f, declarationScope) in d.Functions)
        {
            if (f.FuncBody == null && d.Interface == null || f.InitStmt != null) throw Unsupported(f);
            var scope = declarationScope;
            if (d.Struct != null && (f.Modifier.IsVirtual || f.Modifier.IsProtected)) throw Error(f, "Struct methods cannot be virtual or protected.");
            var access = d.Class != null || d.Struct != null ? MemberAccess(f) : f.Modifier.IsInternal ? MethodAttributes.Assembly : MethodAttributes.Public;
            var names = f.GenericParams.Select(p => p.Name).ToArray();
            if (names.Distinct().Count() != names.Length) throw Error(f, $"Duplicate generic parameter in {f.Name}.");
            // Resolve the signature before choosing the CLR slot, which determines the final method name and attributes.
            if (names.Length != 0)
            {
                var prototype = CreateInferenceMethod(Builtin("Void"), []).DefineGenericParameters(names);
                scope = ConfigureGenericParameters(declarationScope, f, prototype, false);
            }
            var args = ParameterTypes(f, scope);
            if (d.Methods.Any(m => m.Node.Name == f.Name && m.Node.Modifier.IsImpl == f.Modifier.IsImpl && m.Node.GenericParams.Count == f.GenericParams.Count && SameSignature(m.Parameters, args))) throw Error(f, $"Duplicate parameter or method {f.Name}.");
            var ret = f.ReturnType == null ? Builtin("Void") : Resolve(f.ReturnType, scope);
            var flags = access;
            bool visible = flags is MethodAttributes.Public or MethodAttributes.Family;
            if (visible && d.Type.IsPublic && args.Append(ret).Any(t => !t.IsVisible)) throw Error(f, "Public signature exposes an internal type.");
            MethodInfo? contract = null;
            MethodInfo? inherited = null;
            if (d.Interface != null)
            {
                Check(f, default, allowAttributes: true);
                flags = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.NewSlot;
            }
            else if (f.Modifier.IsImpl)
            {
                var candidates = d.Interfaces.Distinct().SelectMany(ContractMethods)
                    .Where(m => m.IsPublic && !m.IsFinal && m.IsVirtual && Matches(m, f.Name, ret, args, names.Length) && ParameterModesMatch(m, f))
                    .Distinct().ToArray();
                if (candidates.Length == 0) throw Error(f, $"No interface member matches impl {f.Name}.");
                if (candidates.Length > 1) throw Error(f, $"Ambiguous interface member for impl {f.Name}.");
                contract = candidates[0];
                flags |= MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
            }
            else if (d.IsModule || f.Modifier.IsStatic) flags |= MethodAttributes.Static;
            else if (f.Modifier.IsOverride)
            {
                inherited = FindBaseMethod(d, f.Name, args, f.GenericParams.Count);
                if (inherited == null || !inherited.IsVirtual || inherited.IsFinal || !SameParameterType(inherited.ReturnType, ret) || !ParameterModesMatch(inherited, f))
                    throw Error(f, $"No overridable base method matches {f.Name}.");
                if (flags != OverrideAccess(inherited)) throw Error(f, $"Override of {f.Name} must preserve accessibility.");
                if (inherited is not MethodBuilder) requiredOverrides.Remove((inherited.DeclaringType!, inherited.MetadataToken));
                flags |= MethodAttributes.Virtual;
                if (f.Modifier.IsFinal) flags |= MethodAttributes.Final;
            }
            else if (f.Modifier.IsVirtual) flags |= MethodAttributes.Virtual | MethodAttributes.NewSlot;
            else if (flags == MethodAttributes.Public && d.Interfaces.SelectMany(ContractMethods).Any(m => Matches(m, f.Name, ret, args, names.Length) && ParameterModesMatch(m, f)))
                flags |= MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
            bool equalityOperator = f.Name is "==" or "!=";
            if (equalityOperator)
            {
                var self = d.Type.IsGenericTypeDefinition ? Construct(d.Type, d.Type.GetGenericArguments()) : d.Type;
                if (d.Class == null && d.Struct == null || !f.Modifier.IsStatic || access != MethodAttributes.Public ||
                    names.Length != 0 || f.Modifier.IsImpl || f.Modifier.IsAsync || args.Length != 2 ||
                    args.Any(a => a.IsByRef) || f.Args.Any(a => a.InitExpr != null) ||
                    !args.Any(a => SameParameterType(a, self)) || ret != Builtin("Boolean"))
                    throw Error(f, "An equality operator requires a public static class or struct member with two required value parameters, including the declaring type, and a bool result.");
                flags |= MethodAttributes.SpecialName;
            }
            var metadataName = equalityOperator ? (f.Name == "==" ? "op_Equality" : "op_Inequality") :
                contract == null ? f.Name : $"{contract.DeclaringType}.{f.Name}";
            if (d.Methods.Any(m => m.Builder.Name == metadataName && (equalityOperator || m.Node.Name is "==" or "!=") && SameSignature(m.Parameters, args)))
                throw Error(f, $"Duplicate CLR operator signature {metadataName}.");
            var method = d.Type.DefineMethod(metadataName, flags | MethodAttributes.HideBySig);
            if (names.Length != 0)
            {
                var variables = method.DefineGenericParameters(names);
                scope = ConfigureGenericParameters(declarationScope, f, variables, d.Type.IsPublic && visible);
                args = ResolveParameterTypes(f, scope);
                ret = f.ReturnType == null ? Builtin("Void") : Resolve(f.ReturnType, scope);
                if (inherited != null) CheckGenericConstraints(method, inherited, f);
            }
            method.SetReturnType(ret);
            method.SetParameters(args);
            EmitAttributes(f, scope, AttributeTargets.Method, method.SetCustomAttribute);
            if (Flags(f.ReturnType) is { Length: > 0 })
                Annotate(f.ReturnType, method.DefineParameter(0, ParameterAttributes.None, null).SetCustomAttribute);
            DefineParameters(f, scope, method.DefineParameter);
            signatures.Add(method, f);
            d.Methods.Add(new Method(f, scope, method, args));
            if (contract != null) d.InterfaceOverrides.Add(contract, method);
        }
        foreach (var m in d.Methods.Where(m => m.Node.Name is "==" or "!="))
        {
            string partner = m.Node.Name == "==" ? "!=" : "==";
            if (!d.Methods.Any(other => other.Node.Name == partner && SameSignature(other.Parameters, m.Parameters)))
                throw Error(m.Node, $"Operator {m.Node.Name} requires a matching {partner} declaration.");
        }
        DeclareProperties(d, requiredOverrides);
        if (requiredOverrides.Count > 0)
            throw Error(d.Class!, $"Missing override for abstract member {requiredOverrides.Values.First()}.");
    }

    private void DeclareProperties(Definition d, Dictionary<(Type, int), MethodInfo> requiredOverrides)
    {
        if (d.IsModule) return;
        foreach (var property in d.Class?.Fields ?? d.Struct?.Fields ?? d.Interface!.Fields)
        {
            if (property.Type == null) throw Unsupported(property);
            var type = Resolve(property.Type, d.Scope);
            if (d.Struct != null && (property.Modifier.IsProtected || property.Modifier.IsVirtual || property.Modifier.IsOverride))
                throw Error(property, "Struct properties cannot be protected, virtual or override.");
            var access = MemberAccess(property);
            if (d.Interface != null)
            {
                Check(property, default, allowAttributes: true);
                if (property.Init != null || property.Getter != null || property.Setter != null || property.PrivateSetter)
                    throw Error(property, "Interface properties declare get and set accessors without an initializer.");
                access = MethodAttributes.Public;
            }
            if (type == Builtin("Void")) throw Error(property, "A property cannot have type void.");
            if (d.Type.IsPublic && access is (MethodAttributes.Public or MethodAttributes.Family) && !type.IsVisible)
                throw Error(property, "Public property exposes an internal type.");
            if (d.Fields.ContainsKey(property.Name) || d.Properties.ContainsKey(property.Name) || d.Methods.Any(m => m.Node.Name == property.Name))
                throw Error(property, $"Duplicate member {property.Name}.");

            bool isStatic = property.Modifier.IsStatic;
            if (property.PrivateSetter && (access == MethodAttributes.Private || property.Modifier.IsOverride))
                throw Error(property, "private set requires a more visible, non-override property.");
            var flags = access | MethodAttributes.HideBySig | MethodAttributes.SpecialName;
            if (isStatic) flags |= MethodAttributes.Static;
            FieldBuilder? backing = null;
            if (property.NeedsStorage && d.Interface == null)
            {
                if (!type.IsGenericParameter && DeclarationOf(type) is not TypeBuilder && type.IsByRefLike) throw Error(property, $"Invalid backing field type {type}.");
                backing = d.Type.DefineField(property.BackingName, type,
                    FieldAttributes.Private | (isStatic ? FieldAttributes.Static : 0) | (!property.HasSetter && !property.UsesField ? FieldAttributes.InitOnly : 0));
                d.Fields.Add(property.BackingName, backing);
                fieldFlags[backing] = Flags(property.Type);
                Annotate(property.Type, backing.SetCustomAttribute);
            }
            MethodBuilder? Accessor(bool getter)
            {
                if (!(getter ? property.HasGetter : property.HasSetter)) return null;
                var visibility = !getter && property.PrivateSetter ? MethodAttributes.Private : access;
                string metadataName = (getter ? "get_" : "set_") + property.Name;
                Type[] parameters = getter ? [] : [type];
                var result = getter ? type : Builtin("Void");
                if (d.Methods.Any(m => m.Node.Name == metadataName && m.Parameters.SequenceEqual(parameters)))
                    throw Error(property, $"Reserved property accessor signature {metadataName}.");
                var contracts = d.Interface == null && visibility == MethodAttributes.Public && !isStatic
                    ? d.Interfaces.Distinct().SelectMany(ContractMethods).Distinct()
                        .Where(m => m.IsSpecialName && m.IsVirtual && !m.IsFinal && !d.InterfaceOverrides.ContainsKey(m) &&
                            Matches(m, metadataName, result, parameters)).ToArray()
                    : [];
                var accessorFlags = (flags & ~MethodAttributes.MemberAccessMask) | visibility;
                if (d.Interface != null) accessorFlags |= MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot;
                else if (property.Modifier.IsOverride)
                {
                    var inherited = FindBaseAccessor(d, property.Name, getter);
                    if (inherited == null || !inherited.IsVirtual || inherited.IsFinal || inherited.ReturnType != result ||
                        !inherited.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters))
                        throw Error(property, $"No overridable base accessor matches {metadataName}.");
                    if (OverrideAccess(inherited) != access)
                        throw Error(property, $"Override of {metadataName} must preserve accessibility.");
                    if (inherited is not MethodBuilder) requiredOverrides.Remove((inherited.DeclaringType!, inherited.MetadataToken));
                    accessorFlags |= MethodAttributes.Virtual;
                    if (property.Modifier.IsFinal) accessorFlags |= MethodAttributes.Final;
                }
                else if (property.Modifier.IsVirtual && visibility != MethodAttributes.Private) accessorFlags |= MethodAttributes.Virtual | MethodAttributes.NewSlot;
                else if (contracts.Length > 0)
                    accessorFlags |= MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
                var method = d.Type.DefineMethod(metadataName, accessorFlags, result, parameters);
                Annotate(property.Type, method.DefineParameter(getter ? 0 : 1, ParameterAttributes.None, getter ? null : "value").SetCustomAttribute);
                accessorParameters.Add(method, parameters);
                if (d.Interface != null) return method;
                foreach (var contract in contracts) d.InterfaceOverrides.Add(contract, method);
                if ((getter ? property.Getter : property.Setter) is {} function)
                {
                    d.AccessorBodies.Add(new Method(function, d.Scope, method, parameters));
                    return method;
                }
                var il = method.GetILGenerator();
                if (!isStatic) il.Emit(OpCodes.Ldarg_0);
                if (!getter) il.Emit(isStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                il.Emit(getter ? (isStatic ? OpCodes.Ldsfld : OpCodes.Ldfld) : (isStatic ? OpCodes.Stsfld : OpCodes.Stfld), FieldForEmit(backing!));
                il.Emit(OpCodes.Ret);
                return method;
            }
            var metadata = d.Type.DefineProperty(property.Name, PropertyAttributes.None, type, Type.EmptyTypes);
            EmitAttributes(property, d.Scope, AttributeTargets.Property, metadata.SetCustomAttribute);
            Annotate(property.Type, metadata.SetCustomAttribute);
            var get = Accessor(true);
            var set = Accessor(false);
            if (get != null) metadata.SetGetMethod(get);
            if (set != null) metadata.SetSetMethod(set);
            d.Properties.Add(property.Name, new(type, Flags(property.Type), get, set, backing?.IsInitOnly == true ? backing : null, property));
            if (property.Init != null)
            {
                if (backing == null) throw Error(property, $"Property initializer requires backing storage for {property.Name}.");
                d.Initializers.Add(new(property, d.Scope, property.Init, type, Flags(property.Type), isStatic,
                    il => il.Emit(isStatic ? OpCodes.Stsfld : OpCodes.Stfld, FieldForEmit(backing))));

            }
        }
    }

    private static MethodAttributes OverrideAccess(MethodInfo method)
    {
        var access = method.Attributes & MethodAttributes.MemberAccessMask;
        return access == MethodAttributes.FamORAssem && method is not MethodBuilder ? MethodAttributes.Family : access;
    }

    private MethodInfo? FindBaseAccessor(Definition d, string name, bool getter)
    {
        for (var type = d.Type.BaseType; type != null; type = type.BaseType)
        {
            if (type is TypeBuilder)
            {
                if (!types[type.FullName!].Properties.TryGetValue(name, out var property)) continue;
                return getter ? property.Getter : property.Setter;
            }
            var inherited = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly, null, null, Type.EmptyTypes, null);
            if (inherited != null) return getter ? inherited.GetMethod : inherited.SetMethod;
        }
        return null;
    }

    private MethodInfo? FindBaseMethod(Definition d, string name, Type[] parameters, int arity)
    {
        for (var type = d.Type.BaseType; type != null; type = type.BaseType)
        {
            if (type is TypeBuilder)
            {
                var match = types[type.FullName!].Methods.FirstOrDefault(m => !m.Builder.IsPrivate && !m.Builder.IsStatic &&
                    m.Node.Name == name && m.Node.GenericParams.Count == arity && SameSignature(m.Parameters, parameters));
                if (match != null) return match.Builder;
            }
            else
            {
                var match = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly) && m.GetGenericArguments().Length == arity &&
                        m.Name == name && SameSignature(m.GetParameters().Select(p => p.ParameterType).ToArray(), parameters));
                if (match != null) return match;
            }
        }
        return null;
    }

    private static MethodAttributes MemberAccess(AstDecl member)
    {
        var m = member.Modifier;
        if (member is FuncDecl && m.IsImpl)
        {
            Check(member, new AstModifier { IsImpl = true, IsAsync = m.IsAsync }, allowAttributes: true);
            return MethodAttributes.Private;
        }
        Check(member, new AstModifier { IsPrivate = m.IsPrivate,
            IsInternal = m.IsInternal, IsProtected = m.IsProtected, IsVirtual = member is (FuncDecl or FieldDecl) && m.IsVirtual,
            IsOverride = member is (FuncDecl or FieldDecl) && m.IsOverride, IsFinal = member is (FuncDecl or FieldDecl) && m.IsFinal,
            IsAsync = member is FuncDecl && m.IsAsync, IsStatic = m.IsStatic }, allowAttributes: true);
        if (m.IsStatic && (m.IsVirtual || m.IsOverride || m.IsFinal))
            throw Error(member, "Static methods cannot be virtual, override or final.");
        if (m.IsFinal && !m.IsOverride || m.IsOverride && m.IsVirtual ||
            (m.IsOverride || m.IsVirtual) && m.IsPrivate)
            throw Error(member, "Invalid virtual method modifiers.");
        if (new[] { m.IsPrivate, m.IsInternal, m.IsProtected }.Count(x => x) > 1)
            throw Error(member, "Conflicting access modifiers.");
        if (m.IsPrivate) return MethodAttributes.Private;
        if (m.IsProtected) return MethodAttributes.Family;
        if (m.IsInternal) return MethodAttributes.Assembly;
        return MethodAttributes.Public;
    }

    private static int GenericArity(MethodBase method) => method.IsGenericMethod ? method.GetGenericArguments().Length : 0;

    private bool Matches(MethodInfo m, string name, Type ret, Type[] args, int arity = 0)
    {
        if (m.Name != name || m.IsStatic || GenericArity(m) != arity ||
            !SameParameterType(openContractMethods.TryGetValue(m, out var open) ? MemberType(open.ReturnType, m.DeclaringType!) : m.ReturnType, ret)) return false;
        return SameSignature(DeclaredParameters(m), args);
    }

    private Type[] DeclaredParameters(MethodInfo method)
    {
        if (openContractMethods.TryGetValue(method, out var open))
            return DeclaredParameters(open).Select(t => MemberType(t, method.DeclaringType!)).ToArray();
        if (method is MethodBuilder builder)
            return accessorParameters.GetValueOrDefault(builder) ?? types[builder.DeclaringType!.FullName!].Methods.Single(m => m.Builder == builder).Parameters;
        var definition = method.IsConstructedGenericMethod ? method.GetGenericMethodDefinition() : method;
        return definition.GetParameters().Select(p => p.ParameterType).ToArray();
    }

    private void CheckGenericConstraints(MethodBuilder implementation, MethodInfo contract, FuncDecl declaration)
    {
        if (!implementation.IsGenericMethod) return;
        if (openContractMethods.TryGetValue(contract, out var open)) contract = open;
        foreach (var (variable, parent) in implementation.GetGenericArguments().Zip(contract.GetGenericArguments()))
        {
            Type[] Bounds(Type parameter)
            {
                var bounds = new List<Type>();
                if (parameter.GenericParameterAttributes.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint))
                    bounds.Add(Builtin("ValueType"));
                if (methodConstraints.TryGetValue(parameter, out var bound)) bounds.Add(bound);
                return bounds.ToArray();
            }
            var expected = contract is MethodBuilder ? Bounds(parent) : parent.GetGenericParameterConstraints();
            var actual = Bounds(variable);
            if (parent.GenericParameterAttributes != variable.GenericParameterAttributes || expected.Length != actual.Length ||
                !expected.All(e => actual.Any(a => SameParameterType(e, a)))) throw Error(declaration, $"{declaration.Name} must preserve generic constraints.");
        }
    }

    private bool ParameterModesMatch(MethodInfo method, FuncDecl declaration)
    {
        if (openContractMethods.TryGetValue(method, out var open)) method = open;
        var modes = declaration.Args.Select(p => p.ParameterMode);
        if (method is MethodBuilder accessor && accessorParameters.ContainsKey(accessor)) return modes.All(m => m == ParameterMode.Value);
        if (method is MethodBuilder builder)
            return modes.SequenceEqual(types[builder.DeclaringType!.FullName!].Methods.Single(m => m.Builder == builder)
                .Node.Args.Select(p => p.ParameterMode));
        var parameters = method.GetParameters();
        return !parameters.Any(p => p.ParameterType.IsByRef && p.IsIn) && modes.SequenceEqual(parameters.Select(p =>
            !p.ParameterType.IsByRef ? ParameterMode.Value : p.IsOut ? ParameterMode.Out : ParameterMode.Ref));
    }

    private void ImplementInterfaces(Definition d)
    {
        foreach (var (contract, impl) in d.InterfaceOverrides)
        {
            if (impl.IsGenericMethod) CheckGenericConstraints(impl, contract, signatures[impl]);
            d.Type.DefineMethodOverride(impl, contract);
        }
        foreach (var member in d.Interfaces.Distinct().SelectMany(ContractMethods)
            .Where(m => m.IsAbstract && !d.InterfaceOverrides.ContainsKey(m)))
        {
            var impl = d.Methods.SingleOrDefault(m => m.Builder.IsPublic && !m.Builder.IsStatic && Matches(member, m.Node.Name, m.Builder.ReturnType, m.Parameters, m.Node.GenericParams.Count) && ParameterModesMatch(member, m.Node));
            if (impl == null) throw Error((AstNode?)d.Struct ?? d.Class!, $"Missing interface implementation {member.DeclaringType!.FullName}.{member.Name}.");
            CheckGenericConstraints(impl.Builder, member, impl.Node);
            d.Type.DefineMethodOverride(impl.Builder, member);
        }
    }
}
