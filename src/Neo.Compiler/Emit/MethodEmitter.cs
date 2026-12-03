using System.Diagnostics.SymbolStore;
using System.Reflection;
using System.Reflection.Emit;
using Neo.Compiler.Ast;
using Neo.Compiler.Syntax;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private bool EmitSymbols => emitSymbols;
    private readonly Dictionary<NeoSourceFile, ISymbolDocumentWriter> documents = [];

    private void MarkSource(ILGenerator il, AstNode node)
    {
        var location = node.Location;
        if (!emitSymbols || location.File == null || location.Line < 1 || location.Column < 1) return;
        if (!documents.TryGetValue(location.File, out var document))
        {
            document = module.DefineDocument(Path.GetFullPath(location.Path), new Guid("94d15edc-3053-46bb-afc2-8b5fb92905db"));
            documents.Add(location.File, document);
        }
        il.MarkSequencePoint(document, location.Line, location.Column, location.Line, location.Column + 1);
        // Give adjacent marks distinct IL offsets even when a statement emits no instructions.
        il.Emit(OpCodes.Nop);
    }

    private FieldInfo? ModuleField(string ns, string name, AstNode node, int fileId)
    {
        var moduleName = Qualify(ns, "Module");
        var fields = references.Select(a => a.GetType(moduleName))
            .Where(t => t is { IsVisible: true, IsAbstract: true, IsSealed: true })
            .Select(t => t!.GetField(name, BindingFlags.Public | BindingFlags.Static)).OfType<FieldInfo>().ToList();
        if (types.TryGetValue(moduleName, out var d) && d.IsModule && d.Fields.TryGetValue(name, out var field))
            fields.Add(field);
        if (types.TryGetValue(MetadataName(ns, "Module", fileId, true), out var local) && local.IsModule && local.Fields.TryGetValue(name, out var privateField))
            fields.Add(privateField);
        if (fields.Count > 1) throw Error(node, $"Ambiguous module field {name}.");
        return fields.SingleOrDefault();
    }

    private MethodInfo ArrayAccessor(Type array, string name, Type result, Type[] parameters) =>
        module.GetArrayMethod(array, name, CallingConventions.Standard | CallingConventions.HasThis, result, parameters);

    private void EmitConstructor(Definition d, Constructor ctor)
    {
        var il = ctor.Builder.GetILGenerator();
        var body = new Body(this, d, d.Scope, new BodyMethod(ctor.Node, ctor.Builder, ctor.Parameters, Builtin("Void")), il);
        MarkSource(il, ctor.Node);
        body.PrepareCaptures();
        if (d.Struct != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Initobj, d.Type.IsGenericTypeDefinition ? Construct(d.Type, d.Type.GetGenericArguments()) : d.Type);
        }
        else body.EmitBaseConstructor(ctor.Node);
        EmitInitializers(d, il, isStatic: false, ctor.Node == d.Class?.PrimaryConstructor
            ? new BodyMethod(ctor.Node, ctor.Builder, ctor.Parameters, Builtin("Void")) : null);
        if (ctor.Node.FuncBody == null || !body.Statement(ctor.Node.FuncBody)) il.Emit(OpCodes.Ret);
        body.FinishReturns();
        CheckConstructorFields(d, ctor.Node);
    }

    private void EmitStaticInitializer(Definition d)
    {
        if (!d.Initializers.Any(init => init.IsStatic)) return;
        var il = d.Type.DefineTypeInitializer().GetILGenerator();
        EmitInitializers(d, il, isStatic: true);
        il.Emit(OpCodes.Ret);
    }

    private void EmitInitializers(Definition d, ILGenerator il, bool isStatic, BodyMethod? primary = null)
    {
        foreach (var init in OrderedInitializers(d, isStatic))
        {
            var body = new Body(this, d, init.Scope, primary, il, staticInitializer: isStatic,
                enclosingName: init.Declaration switch { VarDecl v => v.Name, FieldDecl f => f.Name, _ => null });
            MarkSource(il, init.Declaration);
            if (!isStatic) il.Emit(OpCodes.Ldarg_0);
            body.Value(init.Value, init.Type, init.Flags);
            init.Store(il);
        }
    }

    private static IEnumerable<MemberInitializer> OrderedInitializers(Definition d, bool isStatic) =>
        d.Initializers.Where(init => init.IsStatic == isStatic)
            .OrderBy(init => init.Declaration.Location.Path, StringComparer.Ordinal)
            .ThenBy(init => init.Declaration.Location.Line)
            .ThenBy(init => init.Declaration.Location.Column);

    private void EmitMethod(Definition d, Method m)
    {
        if (m.Node.Modifier.IsAsync) { EmitAsyncMethod(d, m); return; }
        var il = m.Builder.GetILGenerator();
        var body = new Body(this, d, m.Scope, new BodyMethod(m.Node, m.Builder, m.Parameters, m.Builder.ReturnType), il);
        body.PrepareCaptures();
        if (!body.Statement(m.Node.FuncBody!))
        {
            if (m.Builder.ReturnType != Builtin("Void")) throw Error(m.Node, "Missing return.");
            il.Emit(OpCodes.Ret);
        }
        body.FinishReturns();
    }

    private sealed record ValueCode(Type Type, Action Emit, Action? WritableAddress = null, byte[]? Flags = null, byte[]? WriteFlags = null);
    private sealed record Storage(Type Type, Action Address, Action Load, Action Store, bool ReadOnly, bool HasReceiver = false, Action? LoadAddress = null, byte[]? Flags = null, byte[]? WriteFlags = null, Type? ReceiverType = null, LocalBuilder[]? IndexSlots = null);

    private sealed record BodyMethod(FuncDecl Node, MethodBase Builder, Type[] Parameters, Type ReturnType);
    private sealed partial class Body(AssemblyEmitter compiler, Definition owner, Scope scope, BodyMethod? method, ILGenerator il, bool staticInitializer = false, bool speculative = false, string? enclosingName = null)
    {
        private string? CallerName => enclosingName ?? method?.Node.Name;
        private List<Type>? returnCandidates;
        private byte[]? lambdaReturnFlags;
        private byte[]?[]? lambdaParameterFlags;

        private void ReportNull(AstNode node, string message)
        {
            if (!speculative) compiler.ReportNull(node, message);
        }

        private readonly Dictionary<string, (LocalBuilder Local, bool ReadOnly)> locals = [];
        private readonly Dictionary<LocalBuilder, byte[]?> localFlags = [];
        private readonly Dictionary<(AstExpr Test, bool Result), HashSet<string>> branchFacts = [];
        private HashSet<string> knownNonNull = [];
        private readonly HashSet<string> outerVariables = [];
        private Type Void => compiler.Builtin("Void");
        private Type Int => compiler.Builtin("Int32");
        private readonly Stack<(Label Break, Label Continue, int BreakDepth, int ContinueDepth)> loops = new();
        private int protectedDepth;
        private int finallyDepth;
        private int catchDepth;
        private Label? returnTarget;
        private LocalBuilder? returnValue;

        public void FinishReturns()
        {
            if (returnTarget is not {} target) return;
            il.MarkLabel(target);
            if (returnValue != null) il.Emit(OpCodes.Ldloc, returnValue);
            il.Emit(OpCodes.Ret);
        }

        private bool bindingBaseArguments;
        private Type SelfType => owner.Type.IsGenericTypeDefinition ? compiler.Construct(owner.Type, owner.Type.GetGenericArguments()) : owner.Type;
        private bool HasThis => !bindingBaseArguments && !staticInitializer && (owner.Class != null || owner.Struct != null) &&
            (method?.Builder.IsStatic != true || importedCells.ContainsKey("this"));

        private IEnumerable<Definition> Hierarchy(Type type)
        {
            while (DeclarationOf(type) is TypeBuilder definitionType && compiler.types.ContainsKey(definitionType.FullName!))
            {
                var definition = compiler.types[definitionType.FullName!];
                yield return definition;
                if (definitionType.BaseType == null) yield break;
                type = definitionType.BaseType;
            }
        }

        private Type ExternalBase(Type type)
        {
            while (DeclarationOf(type) is TypeBuilder definitionType && compiler.types.ContainsKey(definitionType.FullName!))
                type = definitionType.BaseType ?? compiler.Builtin("Object");
            return type;
        }

        private bool CanAccessExternal(Type receiver, bool isPublic, bool isProtected) =>
            isPublic || isProtected && Hierarchy(receiver).Any(d => d == owner);

        private bool Accessible(MethodAttributes access, Definition declaring, Type receiver) => access switch
        {
            MethodAttributes.Public or MethodAttributes.Assembly => true,
            MethodAttributes.Family => Hierarchy(owner.Type).Contains(declaring) && Hierarchy(receiver).Contains(owner),
            _ => owner == declaring
        };

        private FieldBuilder? LookupField(Type receiver, string name, bool viaBase = false)
        {
            foreach (var d in Hierarchy(receiver))
                if (d.Fields.TryGetValue(name, out var f))
                    return Accessible((MethodAttributes)(f.Attributes & FieldAttributes.FieldAccessMask), d, viaBase ? owner.Type : receiver) ? f : null;
            return null;
        }

        private static MethodInfo ProjectedMethod(MethodInfo method, Type receiver) =>
            receiver is ProjectedType && method.DeclaringType == receiver.GetGenericTypeDefinition() ? new ReferenceMethod(method, declaringInstance: receiver) :
            method is MethodBuilder && receiver.IsConstructedGenericType && method.DeclaringType == receiver.GetGenericTypeDefinition()
                ? TypeBuilder.GetMethod(receiver, method) : ReferenceMethod.ForEmit(method);

        private Storage? DeclaredProperty(Type type, string name, AstNode location, Action? receiver, bool viaBase = false, bool onThis = false, ValueCode? instance = null)
        {
            foreach (var d in Hierarchy(type))
            {
                if (!d.Properties.TryGetValue(name, out var p)) continue;
                var accessor = (p.Getter ?? p.Setter)!;
                if (accessor.IsStatic != (receiver == null) ||
                    !Accessible(accessor.Attributes & MethodAttributes.MemberAccessMask, d, viaBase ? owner.Type : type)) return null;
                if (!speculative && accessor.IsStatic && location is AstExpr occurrence)
                    compiler.staticAccesses[occurrence] = new(d, d.Fields.GetValueOrDefault(p.Declaration.BackingName), p.Declaration);
                if (onThis && method?.Builder is ConstructorBuilder && owner == d && p.ReadOnlyStorage != null)
                    return Field(p.ReadOnlyStorage, receiver!, onThis: true);
                bool writable = p.Setter != null && Accessible(p.Setter.Attributes & MethodAttributes.MemberAccessMask, d, viaBase ? owner.Type : type);
                var receiverType = instance?.Type ?? type;
                if (instance != null && (receiverType.IsValueType || receiverType.IsGenericParameter) && instance.WritableAddress == null)
                    writable = false;
                void CallAccessor(MethodInfo method)
                {
                    if (receiverType.IsGenericParameter) il.Emit(OpCodes.Constrained, receiverType);
                    var op = accessor.IsStatic || viaBase || type.IsValueType ? OpCodes.Call : OpCodes.Callvirt;
                    il.Emit(op, ProjectedMethod(method, type));
                }
                return new(compiler.MemberType(p.Type, type), receiver ?? (() => {}),
                    () => { if (p.Getter == null) throw Error(location, $"Property {name} has no getter."); CallAccessor(p.Getter); },
                    () => CallAccessor(p.Setter!), !writable, receiver != null, Flags: MemberFlags(p.Type, p.Flags, type, instance?.Flags), ReceiverType: receiverType);
            }
            return null;
        }

        private bool Compatible(Type source, Type dest)
        {
            if (source == dest) return true;
            if (source.IsGenericParameter || dest.IsGenericParameter) return false;
            if (compiler.enums.ContainsKey(source) || source.IsValueType) return false;
            if (source.IsSZArray && dest.IsSZArray && source.GetElementType() == dest.GetElementType()) return true;
            if (dest is ProjectedType && compiler.GenericShapes(source, dest.GetGenericTypeDefinition()).Contains(dest)) return true;
            while (DeclarationOf(source) is TypeBuilder sourceDefinition && compiler.types.TryGetValue(sourceDefinition.FullName!, out var definition))
            {
                if (source == dest || compiler.InterfaceBases(source).Contains(dest)) return true;
                source = sourceDefinition.BaseType ?? compiler.Builtin("Object");
            }
            return dest is not TypeBuilder && !source.IsValueType && dest.IsAssignableFrom(source);
        }

        private bool IsReference(Type type) => !type.IsGenericParameter && !type.IsValueType && !compiler.enums.ContainsKey(type) &&
            !type.IsByRef && !type.IsPointer && !type.IsFunctionPointer;

        private Type? NullableElement(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == compiler.Builtin("Nullable`1")
                ? type.GetGenericArguments()[0] : null;

        private bool CanBox(Type value, Type reference)
        {
            if (value.IsGenericParameter)
                return reference == compiler.Builtin("Object") || compiler.methodConstraints.TryGetValue(value, out var bound) && Compatible(bound, reference);
            if (compiler.enums.ContainsKey(value))
                return reference is not TypeBuilder && reference.IsAssignableFrom(compiler.Builtin("Enum"));
            if (DeclarationOf(value) is TypeBuilder declared && compiler.types.TryGetValue(declared.FullName!, out var definition) && definition.Struct != null)
                return reference == compiler.Builtin("Object") || reference == compiler.Builtin("ValueType") || compiler.InterfaceBases(value).Contains(reference);
            if (!value.IsValueType || value == Void || value.IsByRefLike || reference is TypeBuilder ||
                reference.IsValueType || reference.IsByRef || reference.IsPointer) return false;
            return reference.IsAssignableFrom(NullableElement(value) ?? value);
        }

        public void Value(AstExpr e, Type expected, byte[]? flags = null)
        {
            var value = ConvertValue(BindForTarget(e, expected, flags), expected, e, flags is [2, ..]);
            value.Emit();
        }

        private ValueCode ConvertValue(ValueCode value, Type expected, AstNode location, bool acceptsNull = false)
        {
            if (!acceptsNull && !expected.IsValueType && value.Flags is [0 or 2, ..] && !value.Type.IsValueType)
                ReportNull(location, value.Flags[0] == 0 ? $"Unknown reference nullability requires a null check before conversion to {expected}." :
                    $"Possibly null reference assigned to non-nullable {expected}.");
            if (expected != Void && Compatible(value.Type, expected)) return value;
            if (NullableElement(expected) is {} underlying)
            {
                var converted = ConvertValue(value, underlying, location);
                return new(expected, () =>
                {
                    converted.Emit();
                    var ctor = expected is ProjectedType
                        ? new ReferenceMethod.ReferenceConstructor(expected.GetGenericTypeDefinition().GetConstructors().Single(), expected)
                        : expected.GetConstructor([underlying])!;
                    il.Emit(OpCodes.Newobj, ctor);
                });
            }
            if (CanBox(value.Type, expected))
            {
                if (!acceptsNull && NullableElement(value.Type) != null)
                    ReportNull(location, $"Boxing {value.Type} may produce null for {expected}.");
                return new(expected, () => { value.Emit(); il.Emit(OpCodes.Box, value.Type); });
            }
            if (!NumericConversion.TryBind(value.Type, expected, compiler.Builtin("Int32").Assembly, out var conversion))
                throw Error(location, $"Expected {expected}, found {value.Type}.");
            return new(expected, () =>
            {
                value.Emit();
                conversion.Emit(il);
            });
        }

        public bool Statement(AstStmt stmt)
        {
            if (!speculative && stmt is not (CompoundStmt or IfStmt or WhileStmt or ForStmt)) compiler.MarkSource(il, stmt);
            switch (stmt)
            {
                case CompoundStmt block:
                    var outer = locals.Keys.ToHashSet();
                    if (!speculative && compiler.EmitSymbols) il.BeginScope();
                    bool exits = EmitSequence(block.Statements, 0);
                    if (!speculative && compiler.EmitSymbols) il.EndScope();
                    foreach (var key in locals.Keys.Except(outer).ToArray()) locals.Remove(key);
                    return exits;
                case ThrowStmt { Expr: null }:
                    if (activeException != null) { RethrowSaved(activeException); return true; }
                    if (catchDepth <= finallyDepth) throw Error(stmt, "throw; requires an enclosing catch handler.");
                    il.Emit(OpCodes.Rethrow);
                    return true;
                case ThrowStmt { Expr: {} exception }:
                    Value(exception, compiler.Builtin("Exception"));
                    il.Emit(OpCodes.Throw);
                    return true;
                case TryStmt tryStatement:
                    var tryExits = EmitTry(tryStatement);
                    knownNonNull.Clear();
                    return tryExits;
                case WithStmt w:
                    return EmitWith(w, () => w.Body != null && Statement(w.Body));
                case IfStmt conditional:
                    return EmitIf(conditional);
                case WhileStmt { Body: {} whileBody } w:
                    EmitLoop(null, w.Condition, null, whileBody);
                    return false;
                case ForStmt { Body: {} forBody } f:
                    EmitLoop(f.DeclVar, f.Cond, f.Update, forBody);
                    return false;
                case ForeachStmt { Declaration: DeclStmt { Decl: VarDecl variable }, Object: {} source, Body: {} loopBody } loop:
                    EmitForeach(loop, variable, source, loopBody);
                    knownNonNull.Clear();
                    return false;
                case BreakStmt when loops.Count > 0:
                    if (loops.Peek().BreakDepth < finallyDepth || loops.Count <= finallyLoopCount) throw Error(stmt, "break cannot leave finally.");
                    Transfer(loops.Peek().Break, loops.Peek().BreakDepth);
                    return true;
                case ContinueStmt when loops.Count > 0:
                    if (loops.Peek().ContinueDepth < finallyDepth || loops.Count <= finallyLoopCount) throw Error(stmt, "continue cannot leave finally.");
                    Transfer(loops.Peek().Continue, loops.Peek().ContinueDepth);
                    return true;
                case ReturnStmt r:
                    AllowAwaitAtEmptyStack(r.Ret);
                    if (finallyDepth != 0 || finallyLoopCount.HasValue) throw Error(r, "return cannot leave finally.");
                    if (returnCandidates != null)
                    {
                        returnCandidates.Add(r.Ret == null ? Void : r.Ret is NullExpr ? typeof(NullExpr) : Bind(r.Ret).Type);
                        return true;
                    }
                    if (machine != null && method!.ReturnType == Void && r.Ret != null)
                        throw Error(r, "An async function returning a non-generic task cannot return a value.");
                    if (r.Ret != null) Value(r.Ret, method!.ReturnType, lambdaReturnFlags ?? compiler.Flags(method.Node.ReturnType));
                    else if (method!.ReturnType != Void) throw Error(r, "A return value is required.");
                    if (protectedDepth == 0) il.Emit(OpCodes.Ret);
                    else
                    {
                        returnTarget ??= il.DefineLabel();
                        if (r.Ret != null)
                        {
                            returnValue ??= il.DeclareLocal(method!.ReturnType);
                            il.Emit(OpCodes.Stloc, returnValue);
                        }
                        Transfer(returnTarget.Value, 0);
                    }
                    return true;
                case ExprStmt { Expr: {} expr }:
                    AllowAwaitAtEmptyStack(expr);
                    var v = Bind(expr);
                    v.Emit();
                    if (v.Type != Void) il.Emit(OpCodes.Pop);
                    return false;
                case DeclStmt { Decl: VarDecl { InitExpr: {} init } local }:
                    AllowAwaitAtEmptyStack(init);
                    Check(local);
                    if (locals.ContainsKey(local.Name) || method!.Node.Args.Any(a => a.Name == local.Name))
                        throw Error(local, $"Duplicate local {local.Name}.");
                    var inferred = local.Type == null ? Bind(init) : null;
                    var t = inferred?.Type ?? compiler.Resolve(local.Type!, scope);
                    var flags = inferred?.Flags ?? compiler.Flags(local.Type);
                    var initial = inferred ?? ConvertValue(BindForTarget(init, t, flags), t, init, flags is [2, ..]);
                    initial.Emit();
                    var slot = il.DeclareLocal(t);
                    if (!speculative && compiler.EmitSymbols) slot.SetLocalSymInfo(local.Name);
                    il.Emit(OpCodes.Stloc, slot);
                    localFlags[slot] = flags;
                    locals.Add(local.Name, (slot, local.IsReadOnly));
                    LiftLocal(local, local.Name);
                    RecordAssignment(local.Name, initial);
                    return false;
                default: throw Unsupported(stmt);
            }
        }

        private bool EmitSequence(List<AstStmt> statements, int start)
        {
            bool exits = false;
            for (int i = start; i < statements.Count; i++)
            {
                var stmt = statements[i];
                if (exits) throw Error(stmt, "Unreachable statement.");
                if (stmt is WithStmt { Body: null } registration)
                {
                    if (!speculative) compiler.MarkSource(il, registration);
                    return EmitWith(registration, () => EmitSequence(statements, i + 1));
                }
                try { exits = Statement(stmt); }
                catch (BindingError error) when (!speculative && stmt is ExprStmt or DeclStmt && compiler.RecoverBindingError(error))
                {
                    // Independent sibling statements can still be bound in a diagnostic-only compilation.
                }
            }
            return exits;
        }

        private bool EmitTry(TryStmt statement)
        {
            if (statement.Body == null || statement.Handlers.Count == 0 && statement.FinallyBody == null)
                throw Unsupported(statement);
            if (machine != null) return EmitAsyncTry(statement);
            var end = il.BeginExceptionBlock();
            protectedDepth++;
            bool exits = Statement(statement.Body);
            var caught = new List<Type>();
            var exception = compiler.Builtin("Exception");
            foreach (var handler in statement.Handlers)
            {
                var type = handler.ErrorType == null ? exception : compiler.Resolve(handler.ErrorType, scope);
                if (!Compatible(type, exception)) throw Error(handler, "catch requires an exception type.");
                if (caught.Any(previous => Compatible(type, previous))) throw Error(handler, "Unreachable catch clause.");
                caught.Add(type);
                knownNonNull.Clear();
                il.BeginCatchBlock(type);
                if (handler.VarName.Length == 0) il.Emit(OpCodes.Pop);
                else
                {
                    if (locals.ContainsKey(handler.VarName) || method!.Node.Args.Any(a => a.Name == handler.VarName))
                        throw Error(handler, $"Duplicate catch variable {handler.VarName}.");
                    var local = il.DeclareLocal(type);
                    il.Emit(OpCodes.Stloc, local);
                    locals.Add(handler.VarName, (local, true));
                    LiftLocal(handler, handler.VarName);
                }
                if (handler.HandlerBody == null) throw Unsupported(handler);
                int enclosingCatch = catchDepth;
                catchDepth = protectedDepth;
                exits &= Statement(handler.HandlerBody);
                catchDepth = enclosingCatch;
                if (handler.VarName.Length != 0) locals.Remove(handler.VarName);
            }
            if (statement.FinallyBody != null)
            {
                knownNonNull.Clear();
                il.BeginFinallyBlock();
                int enclosingFinally = finallyDepth;
                finallyDepth = protectedDepth;
                exits |= Statement(statement.FinallyBody);
                finallyDepth = enclosingFinally;
            }
            protectedDepth--;
            il.EndExceptionBlock();
            if (exits) il.Emit(OpCodes.Br, end);
            return exits;
        }

        private bool EmitWith(WithStmt w, Func<bool> emitBody)
        {
            if (w.IsAsync && machine == null) throw Error(w, "async with requires an async function.");
            AllowAwaitAtEmptyStack(w.Resource);
            ValueCode resource;
            if (w.Binding?.Type is {} annotation)
            {
                var declared = compiler.Resolve(annotation, scope);
                var flags = compiler.Flags(annotation);
                resource = ConvertValue(BindForTarget(w.Resource, declared, flags), declared, w.Resource, flags is [2, ..]);
            }
            else resource = Bind(w.Resource);
            var underlying = NullableElement(resource.Type);
            var disposeType = underlying ?? resource.Type;
            var disposable = compiler.Builtin(w.IsAsync ? "IAsyncDisposable" : "IDisposable");
            bool implementsDisposable = disposeType.IsGenericParameter || disposeType.IsValueType
                ? CanBox(disposeType, disposable) : Compatible(disposeType, disposable);
            if (!implementsDisposable)
                throw Error(w.Resource, w.IsAsync ? "async with requires an IAsyncDisposable resource." : "with requires an IDisposable resource.");
            var saved = il.DeclareLocal(resource.Type);
            resource.Emit();
            il.Emit(OpCodes.Stloc, saved);
            if (w.Binding is {} binding)
            {
                if (locals.ContainsKey(binding.Name) || method!.Node.Args.Any(a => a.Name == binding.Name))
                    throw Error(binding, $"Duplicate local {binding.Name}.");
                var local = saved;
                if (!binding.IsReadOnly)
                {
                    local = il.DeclareLocal(resource.Type);
                    il.Emit(OpCodes.Ldloc, saved);
                    il.Emit(OpCodes.Stloc, local);
                }
                localFlags[local] = compiler.Flags(binding.Type);
                locals.Add(binding.Name, (local, binding.IsReadOnly));
                LiftLocal(binding, binding.Name);
            }
            bool ProtectedBody()
            {
                machine?.LiveTemporaries.Add(saved);
                try { return emitBody(); }
                finally { machine?.LiveTemporaries.Remove(saved); }
            }
            void Dispose(Label done)
            {
                if (disposeType.IsValueType || disposeType.IsGenericParameter)
                {
                    if (disposeType.IsGenericParameter && !compiler.SatisfiesTypeKind(disposeType, GenericParameterAttributes.NotNullableValueTypeConstraint))
                    {
                        // An interface constraint alone permits a null reference at runtime.
                        il.Emit(OpCodes.Ldloc, saved);
                        il.Emit(OpCodes.Box, disposeType);
                        il.Emit(OpCodes.Brfalse, done);
                    }
                    il.Emit(OpCodes.Ldloca, saved);
                    if (underlying != null)
                    {
                        il.Emit(OpCodes.Call, resource.Type.GetProperty("HasValue")!.GetMethod!);
                        il.Emit(OpCodes.Brfalse, done);
                        il.Emit(OpCodes.Ldloca, saved);
                        il.Emit(OpCodes.Call, resource.Type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                        var value = il.DeclareLocal(underlying);
                        il.Emit(OpCodes.Stloc, value);
                        il.Emit(OpCodes.Ldloca, value);
                    }
                    il.Emit(OpCodes.Constrained, disposeType);
                }
                else
                {
                    il.Emit(OpCodes.Ldloc, saved);
                    il.Emit(OpCodes.Brfalse, done);
                    il.Emit(OpCodes.Ldloc, saved);
                }
                il.Emit(OpCodes.Callvirt, disposable.GetMethod(w.IsAsync ? "DisposeAsync" : "Dispose")!);
            }
            bool exits;
            if (w.IsAsync)
            {
                exits = EmitAsyncFinally(ProtectedBody, () =>
                {
                    var done = il.DefineLabel();
                    var disposal = new ValueCode(compiler.Builtin("Threading.Tasks.ValueTask"), () => Dispose(done));
                    AwaitValue(disposal, w).Emit();
                    il.MarkLabel(done);
                    return false;
                });
            }
            else
            {
                var end = BeginResumableTry(out var region);
                protectedDepth++;
                exits = ProtectedBody();
                EndResumableTryBody(region);
                protectedDepth--;
                il.BeginFinallyBlock();
                var done = il.DefineLabel();
                SkipFinallyOnSuspension(done);
                Dispose(done);
                il.MarkLabel(done);
                il.EndExceptionBlock();
                if (exits) il.Emit(OpCodes.Br, end);
            }
            if (w.Binding != null) locals.Remove(w.Binding.Name);
            return exits;
        }

        private bool ScopedStatement(AstStmt statement)
        {
            if (statement is CompoundStmt) return Statement(statement);
            var outer = locals.Keys.ToHashSet();
            bool exits = Statement(statement);
            foreach (var key in locals.Keys.Except(outer).ToArray()) locals.Remove(key);
            return exits;
        }

        private void Narrow(AstExpr test, bool whenTrue, HashSet<string>? state = null)
        {
            state ??= knownNonNull;
            if (test is UnaryExpr { Op: UnaryOp.Bang } negation)
            {
                Narrow(negation.Operand, !whenTrue, state);
                return;
            }
            if (branchFacts.TryGetValue((test, whenTrue), out var facts)) state.UnionWith(facts);
            if (test is not BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Neq } comparison ||
                (comparison.Op == BinaryOp.Neq) != whenTrue) return;
            var operand = comparison.Left is NullExpr ? comparison.Right : comparison.Right is NullExpr ? comparison.Left : null;
            if (operand is AstIdent id && CanNarrow(id.Name))
                state.Add(id.Name);
        }

        private bool CanNarrow(string name) => CellFor(name) is not { ReadOnly: false } && (locals.ContainsKey(name) ||
            method?.Node.Args.Any(p => p.Name == name && p.ParameterMode == ParameterMode.Value) == true);

        private void RecordAssignment(string name, ValueCode value)
        {
            if (CanNarrow(name) && value.Flags is [1, ..]) knownNonNull.Add(name);
            else knownNonNull.Remove(name);
        }

        private ValueCode Read(AstExpr expression, Storage place)
        {
            var value = ReadStorage(place);
            if (expression is AstIdent id && CanNarrow(id.Name) && knownNonNull.Contains(id.Name) && value.Flags is [0 or 2, ..])
                return value with { Flags = [1, .. value.Flags[1..]] };
            return value;
        }

        private void CheckReceiver(ValueCode value, AstNode location)
        {
            if (value.Flags is [0 or 2, ..] && !value.Type.IsValueType)
                ReportNull(location, value.Flags[0] == 0 ? $"Unknown reference nullability requires a null check before accessing {value.Type}." :
                    $"Possibly null receiver of type {value.Type}.");
        }

        private bool EmitIf(IfStmt conditional)
        {
            var end = il.DefineLabel();
            HashSet<string>? joined = null;
            bool allExit = true;
            foreach (var arm in conditional.ElseIfBranches.Prepend(conditional))
            {
                if (arm is not IfStmt { IfExpr: {} test, DefaultBranch: {} body }) throw Unsupported(arm);
                var next = il.DefineLabel();
                if (!speculative) compiler.MarkSource(il, test);
                AllowAwaitAtEmptyStack(test);
                Value(test, compiler.Builtin("Boolean"));
                il.Emit(OpCodes.Brfalse, next);
                var otherwise = knownNonNull.ToHashSet();
                Narrow(test, true);
                if (!ScopedStatement(body))
                {
                    if (joined == null) joined = knownNonNull.ToHashSet();
                    else joined.IntersectWith(knownNonNull);
                    allExit = false;
                    il.Emit(OpCodes.Br, end);
                }
                knownNonNull = otherwise;
                Narrow(test, false);
                il.MarkLabel(next);
            }
            bool elseExits = conditional.ElseBranch != null && ScopedStatement(conditional.ElseBranch);
            il.MarkLabel(end);
            if (joined != null)
            {
                if (!elseExits) joined.IntersectWith(knownNonNull);
                knownNonNull = joined;
            }
            return allExit && elseExits;
        }

        private void EmitLoop(VarDecl? initializer, AstExpr? condition, AstExpr? update, AstStmt body)
        {
            knownNonNull.Clear();
            bool localScope = initializer != null && !speculative && compiler.EmitSymbols;
            if (localScope) il.BeginScope();
            if (initializer != null) Statement(new DeclStmt(initializer) { Location = initializer.Location });
            var test = il.DefineLabel();
            var next = update == null ? test : il.DefineLabel();
            var end = il.DefineLabel();
            il.MarkLabel(test);
            if (condition != null)
            {
                if (!speculative) compiler.MarkSource(il, condition);
                AllowAwaitAtEmptyStack(condition);
                Value(condition, compiler.Builtin("Boolean"));
                il.Emit(OpCodes.Brfalse, end);
                Narrow(condition, true);
            }
            loops.Push((end, next, protectedDepth, protectedDepth));
            ScopedStatement(body);
            loops.Pop();
            knownNonNull.Clear();
            if (update != null)
            {
                il.MarkLabel(next);
                if (!speculative) compiler.MarkSource(il, update);
                AllowAwaitAtEmptyStack(update);
                var step = Bind(update);
                step.Emit();
                if (step.Type != Void) il.Emit(OpCodes.Pop);
            }
            il.Emit(OpCodes.Br, test);
            il.MarkLabel(end);
            if (initializer != null) locals.Remove(initializer.Name);
            if (localScope) il.EndScope();
        }

        private void EmitForeach(ForeachStmt loop, VarDecl variable, AstExpr source, AstStmt body)
        {
            AllowAwaitAtEmptyStack(source);
            var value = Bind(source);
            CheckReceiver(value, source);
            knownNonNull.Clear();
            if (locals.ContainsKey(variable.Name) || method!.Node.Args.Any(a => a.Name == variable.Name))
                throw Error(variable, $"Duplicate local {variable.Name}.");
            var type = value.Type;
            if (type.IsSZArray || type == compiler.Builtin("String") ||
                type.IsGenericType && (type.GetGenericTypeDefinition() == compiler.Builtin("Span`1") ||
                    type.GetGenericTypeDefinition() == compiler.Builtin("ReadOnlySpan`1")))
            {
                EmitIndexedForeach(variable, value, body);
                return;
            }
            var enumerable = compiler.Builtin("Collections.Generic.IEnumerable`1");
            var candidates = compiler.GenericShapes(type, enumerable).Distinct().ToArray();
            if (candidates.Length != 1) throw Error(source, "foreach requires a unique IEnumerable<T> element type.");

            var getEnumerator = candidates[0].GetMethod("GetEnumerator")!;
            var enumerator = il.DeclareLocal(compiler.MemberType(getEnumerator.ReturnType, candidates[0]));
            var item = il.DeclareLocal(candidates[0].GetGenericArguments()[0]);
            if (ContainerFlags(type, value.Flags, candidates[0]) is {} sequenceFlags) localFlags[item] = sequenceFlags.Skip(1).ToArray();
            else if (type.IsGenericParameter && compiler.methodConstraints.GetValueOrDefault(type) == candidates[0])
            {
                var parameter = method.Node.GenericParams.SingleOrDefault(p => p.Name == type.Name);
                localFlags[item] = compiler.Flags(parameter?.Constraint)?.Skip(1).ToArray();
            }
            var next = il.DefineLabel();
            EmitReceiver(value);
            EmitInstanceCall(type, ProjectedMethod(getEnumerator, candidates[0]));
            il.Emit(OpCodes.Stloc, enumerator);
            var end = BeginResumableTry(out var region);
            il.MarkLabel(next);
            il.Emit(OpCodes.Ldloc, enumerator);
            il.Emit(OpCodes.Callvirt, compiler.Builtin("Collections.IEnumerator").GetMethod("MoveNext")!);
            var done = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldloc, enumerator);
            il.Emit(OpCodes.Callvirt, ProjectedMethod(enumerator.LocalType.GetProperty("Current")!.GetMethod!, enumerator.LocalType));
            il.Emit(OpCodes.Stloc, item);
            locals.Add(variable.Name, (item, variable.IsReadOnly));
            LiftLocal(variable, variable.Name);
            protectedDepth++;
            loops.Push((end, next, protectedDepth - 1, protectedDepth));
            machine?.LiveTemporaries.Add(enumerator);
            if (!Statement(body)) il.Emit(OpCodes.Br, next);
            machine?.LiveTemporaries.Remove(enumerator);
            loops.Pop();
            protectedDepth--;
            locals.Remove(variable.Name);
            il.MarkLabel(done);
            EndResumableTryBody(region);
            il.BeginFinallyBlock();
            var disposed = il.DefineLabel();
            SkipFinallyOnSuspension(disposed);
            il.Emit(OpCodes.Ldloc, enumerator);
            il.Emit(OpCodes.Brfalse, disposed);
            il.Emit(OpCodes.Ldloc, enumerator);
            il.Emit(OpCodes.Callvirt, compiler.Builtin("IDisposable").GetMethod("Dispose")!);
            il.MarkLabel(disposed);
            il.EndExceptionBlock();
        }

        private void EmitIndexedForeach(VarDecl variable, ValueCode value, AstStmt body)
        {
            var type = value.Type;
            var collection = il.DeclareLocal(type);
            var index = il.DeclareLocal(Int);
            var length = il.DeclareLocal(Int);
            var test = il.DefineLabel();
            var next = il.DefineLabel();
            var end = il.DefineLabel();
            bool text = type == compiler.Builtin("String");
            var element = type.IsSZArray ? type.GetElementType()! : text ? compiler.Builtin("Char") : type.GetGenericArguments()[0];
            var item = il.DeclareLocal(element);
            localFlags[item] = value.Flags?.Skip(1).ToArray();
            var loadReceiver = type.IsValueType ? OpCodes.Ldloca : OpCodes.Ldloc;

            value.Emit();
            il.Emit(OpCodes.Stloc, collection);
            il.Emit(loadReceiver, collection);
            if (type.IsSZArray)
            {
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
            }
            else EmitInstanceCall(type, type.GetProperty("Length")!.GetMethod!);
            il.Emit(OpCodes.Stloc, length);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, index);
            il.MarkLabel(test);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, length);
            il.Emit(OpCodes.Bge, end);
            il.Emit(loadReceiver, collection);
            il.Emit(OpCodes.Ldloc, index);
            if (type.IsSZArray) il.Emit(OpCodes.Ldelem, element);
            else
            {
                var get = type.GetProperty(text ? "Chars" : "Item", [Int])!.GetMethod!;
                EmitInstanceCall(type, get);
                if (get.ReturnType.IsByRef) il.Emit(OpCodes.Ldobj, element);
            }
            il.Emit(OpCodes.Stloc, item);
            locals.Add(variable.Name, (item, variable.IsReadOnly));
            LiftLocal(variable, variable.Name);
            loops.Push((end, next, protectedDepth, protectedDepth));
            machine?.LiveTemporaries.UnionWith([collection, index, length]);
            Statement(body);
            machine?.LiveTemporaries.ExceptWith([collection, index, length]);
            loops.Pop();
            locals.Remove(variable.Name);
            il.MarkLabel(next);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, index);
            il.Emit(OpCodes.Br, test);
            il.MarkLabel(end);
        }

        private Type? StaticReceiver(AstExpr obj) =>
            obj is AstIdent id && !locals.ContainsKey(id.Name) && !outerVariables.Contains(id.Name) &&
            method?.Node.Args.Any(a => a.Name == id.Name) != true && (LookupField(owner.Type, id.Name) is not {} field || !field.IsStatic && !HasThis) && FindModuleField(id) == null
                ? compiler.PrimitiveAlias(id.Name) ?? compiler.FindType(id.Name, scope, obj) : null;

        private FieldInfo? FindModuleField(AstIdent id)
        {
            int boundary = id.Name.LastIndexOf("::", StringComparison.Ordinal);
            if (boundary >= 0) return compiler.ModuleField(id.Name[..boundary].Replace("::", "."), id.Name[(boundary + 2)..], id, scope.FileId);
            if (compiler.ModuleField(scope.Namespace, id.Name, id, scope.FileId) is {} current) return current;
            var imported = scope.Imports.Distinct().Select(ns => compiler.ModuleField(ns, id.Name, id, scope.FileId)).OfType<FieldInfo>().ToArray();
            if (imported.Length > 1) throw Error(id, $"Ambiguous imported field {id.Name}.");
            return imported.SingleOrDefault();
        }

        private Storage? StaticMember(Type type, MemberAccessExpr member)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            if (compiler.enums.TryGetValue(type, out var enumeration))
            {
                if (!enumeration.Members.TryGetValue(member.Member, out var value)) throw Error(member, $"Unknown enum member {type}.{member.Member}.");
                return new(type, () => {}, () => EmitConstant(value, member), () => throw Unsupported(member), true);
            }
            if (type is TypeBuilder)
            {
                if (LookupField(type, member.Member) is { IsStatic: true } declared) return StaticField(declared, member);
                if (DeclaredProperty(type, member.Member, member, null) is {} prop) return prop;
                return null;
            }
            var field = type.GetField(member.Member, flags);
            if (field != null) return StaticField(field, member);
            var property = type.GetProperty(member.Member, flags, null, null, Type.EmptyTypes, null);
            if (property?.GetMethod is { IsPublic: true } getter)
            {
                if (getter.ReturnType.IsByRef)
                    return ReturnedReference(getter, () => il.Emit(OpCodes.Call, ReferenceMethod.ForEmit(getter)));
                return WithMemberNullability(new(property.PropertyType, () => {}, () => il.Emit(OpCodes.Call, ReferenceMethod.ForEmit(getter)),
                    () => il.Emit(OpCodes.Call, ReferenceMethod.ForEmit(property.SetMethod!)), property.SetMethod?.IsPublic != true), property);
            }
            return null;
        }

        private void EmitConstant(object? value, AstNode location)
        {
            switch (value)
            {
                case null: il.Emit(OpCodes.Ldnull); break;
                case bool b: il.Emit(OpCodes.Ldc_I4, b ? 1 : 0); break;
                case char or sbyte or byte or short or ushort or int: il.Emit(OpCodes.Ldc_I4, Convert.ToInt32(value)); break;
                case uint u: il.Emit(OpCodes.Ldc_I4, unchecked((int)u)); break;
                case long l: il.Emit(OpCodes.Ldc_I8, l); break;
                case ulong u: il.Emit(OpCodes.Ldc_I8, unchecked((long)u)); break;
                case decimal number:
                    var bits = decimal.GetBits(number);
                    il.Emit(OpCodes.Ldc_I4, bits[0]);
                    il.Emit(OpCodes.Ldc_I4, bits[1]);
                    il.Emit(OpCodes.Ldc_I4, bits[2]);
                    il.Emit(OpCodes.Ldc_I4, bits[3] < 0 ? 1 : 0);
                    il.Emit(OpCodes.Ldc_I4, (bits[3] >> 16) & 0xff);
                    il.Emit(OpCodes.Newobj, compiler.Builtin("Decimal").GetConstructor(
                        [Int, Int, Int, compiler.Builtin("Boolean"), compiler.Builtin("Byte")])!);
                    break;
                case DateTime date:
                    il.Emit(OpCodes.Ldc_I8, date.Ticks);
                    il.Emit(OpCodes.Newobj, compiler.Builtin("DateTime").GetConstructor([compiler.Builtin("Int64")])!);
                    break;
                case float f: il.Emit(OpCodes.Ldc_R4, f); break;
                case double d: il.Emit(OpCodes.Ldc_R8, d); break;
                case string s: il.Emit(OpCodes.Ldstr, s); break;
                default: throw Unsupported(location);
            }
        }

        private Storage? IdentifierStorage(AstIdent id)
        {
            if (CellFor(id.Name) is {} cell) return CellStorage(cell);
            if (locals.TryGetValue(id.Name, out var local))
                return new(local.Local.LocalType, () => {}, () => il.Emit(OpCodes.Ldloc, local.Local),
                    () => il.Emit(OpCodes.Stloc, local.Local), local.ReadOnly, LoadAddress: () => il.Emit(OpCodes.Ldloca, local.Local), Flags: localFlags.GetValueOrDefault(local.Local));
            int index = method?.Node.Args.FindIndex(a => a.Name == id.Name) ?? -1;
            if (index >= 0)
            {
                if (machine != null) return Field(machine.Arguments[index], LoadMachine, instanceType: machine.Self) with { Flags = compiler.Flags(method!.Node.Args[index].Type) };
                short slot = checked((short)(index + ArgumentOffset));
                if (method!.Parameters[index].IsByRef)
                {
                    var element = method.Parameters[index].GetElementType()!;
                    return new(element, () => il.Emit(OpCodes.Ldarg, slot), () => il.Emit(OpCodes.Ldobj, element),
                        () => il.Emit(OpCodes.Stobj, element), false, true, () => {}, lambdaParameterFlags?[index] ?? compiler.Flags(method.Node.Args[index].Type));
                }
                return new(method.Parameters[index], () => {}, () => il.Emit(OpCodes.Ldarg, slot),
                    () => il.Emit(OpCodes.Starg, slot), false, LoadAddress: () => il.Emit(OpCodes.Ldarga, slot), Flags: lambdaParameterFlags?[index] ?? compiler.Flags(method.Node.Args[index].Type));
            }
            if (outerVariables.Contains(id.Name)) throw Error(id, $"Lambda capture of {id.Name} is not supported yet.");
            if (LookupField(owner.Type, id.Name) is {} field)
            {
                if (field.IsStatic) return StaticField(field, id);
                if (HasThis) return Field(field, EmitThis, onThis: true, instanceType: SelfType);
            }
            if (HasThis && DeclaredProperty(SelfType, id.Name, id, EmitThis, onThis: true) is {} instanceProperty)
                return instanceProperty;
            if (DeclaredProperty(owner.Type, id.Name, id, null) is {} staticProperty) return staticProperty;
            if (HasThis && ExternalInstanceMember(new(owner.Type, EmitThis), id.Name, id) is {} inherited)
                return inherited;
            if (FindModuleField(id) is {} global) return StaticField(global, id);
            return null;
        }

        private ValueCode MemberReceiver(AstExpr expr)
        {
            if (expr is not SuperExpr) return Bind(expr);
            if (!HasThis) throw Error(expr, "super requires an instance receiver.");
            return new(owner.Type.BaseType!, EmitThis, Flags: [1]);
        }

        private Storage? InstanceStorage(ValueCode receiver, MemberAccessExpr m, bool checkReceiver = true)
        {
            if (checkReceiver) CheckReceiver(receiver, m.ObjectExpr!);
            var lookup = receiver.Type.IsGenericParameter ? compiler.methodConstraints.GetValueOrDefault(receiver.Type) : receiver.Type;
            if (lookup == null || receiver.Type.IsGenericParameter && !lookup.IsInterface) return null;
            if (m.Member == "Length" && receiver.Type.IsArray && receiver.Type.IsSZArray)
                return new(Int, receiver.Emit, () => { il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4); },
                    () => throw Unsupported(m), true, true);
            if (lookup.IsInterface)
            {
                IEnumerable<Type> bases = compiler.InterfaceBases(lookup);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
                var declarations = bases.Prepend(lookup).Distinct().Where(t => DeclarationOf(t) is TypeBuilder declaration
                    ? compiler.types[declaration.FullName!].Properties.ContainsKey(m.Member)
                    : t.GetProperty(m.Member, flags, null, null, Type.EmptyTypes, null) != null).ToArray();
                var visible = declarations.Where(t => !declarations.Any(other => other != t && Compatible(other, t))).ToArray();
                if (visible.Length > 1) throw Error(m, $"Ambiguous interface property {m.Member}.");
                if (visible.Length == 1)
                    return DeclarationOf(visible[0]) is TypeBuilder ? DeclaredProperty(visible[0], m.Member, m, () => EmitReceiver(receiver), instance: receiver)
                        : ExternalInstanceMember(receiver, m.Member, m, declaringType: visible[0]);
            }
            if (receiver.Type.IsGenericParameter) return null;
            bool viaBase = m.ObjectExpr is SuperExpr;
            if (LookupField(receiver.Type, m.Member, viaBase) is { IsStatic: false } field)
                return Field(field, () => EmitReceiver(receiver), readOnlyReceiver: receiver.Type.IsValueType && receiver.WritableAddress == null, onThis: m.ObjectExpr is ThisExpr, instanceType: receiver.Type, instanceFlags: receiver.Flags);
            if (DeclaredProperty(receiver.Type, m.Member, m, () => EmitReceiver(receiver), viaBase, m.ObjectExpr is ThisExpr, receiver) is {} property) return property;
            if (ExternalInstanceMember(receiver, m.Member, m, viaBase ? m : null) is {} inherited) return inherited;
            return null;
        }

        private Storage Place(AstExpr e)
        {
            if (e is CallExpr callExpr)
            {
                var result = Call(callExpr);
                if (result.WritableAddress == null) throw Error(e, "Assignment requires a writable reference return.");
                return new(result.Type, result.WritableAddress, () => il.Emit(OpCodes.Ldobj, result.Type),
                    () => il.Emit(OpCodes.Stobj, result.Type), false, true, () => {});
            }
            if (e is AstIdent id && IdentifierStorage(id) is {} variable) return variable;
            if (e is MemberAccessExpr { ObjectExpr: {} obj, IsUnsafeAccess: false } m)
            {
                var member = StaticReceiver(obj) is {} type ? StaticMember(type, m) : InstanceStorage(MemberReceiver(obj), m);
                if (member != null) return member;
                throw new BindingError(m.MemberLocation.File == null ? m.Location : m.MemberLocation,
                    $"Unknown or inaccessible member '{m.Member}'.");
            }
            if (e is SubscriptExpr { TargetExpr: {} target } subscript)
            {
                var collection = Bind(target);
                CheckReceiver(collection, target);
                var indices = subscript.Indices.Select(Bind).ToArray();
                var signature = indices.Select(i => i.Type).ToArray();
                Action emitCollection = () => EmitReceiver(collection);
                int last = LastSuspendingInput(subscript.Indices);
                if (last >= 0)
                {
                    bool address = collection.Type.IsValueType || collection.Type.IsGenericParameter;
                    ValueCode[] inputs = [address ? new(collection.Type.MakeByRefType(), emitCollection) : collection, .. indices];
                    var prepare = StageAsyncInputs(inputs, last + 1);
                    emitCollection = () => { prepare(); inputs[0].Emit(); };
                    indices = inputs[1..];
                }
                var indexerType = ExternalBase(collection.Type);
                if (indexerType is TypeBuilder) throw Unsupported(e);
                PropertyInfo? indexer = null;
                Type element;
                MethodInfo? getter = null;
                MethodInfo? setter = null;
                if (collection.Type.IsArray)
                {
                    int rank = collection.Type.GetArrayRank();
                    if (indices.Length != rank) throw Error(e, $"Array of rank {rank} requires {rank} indices.");
                    if (signature.Any(t => t != Int)) throw Error(e, "Array indices must be i32.");
                    element = collection.Type.GetElementType()!;
                    if (!collection.Type.IsSZArray)
                    {
                        getter = compiler.ArrayAccessor(collection.Type, "Get", element, signature);
                        setter = compiler.ArrayAccessor(collection.Type, "Set", Void, [.. signature, element]);
                    }
                }
                else
                {
                    string? name = null;
                    for (var declaring = indexerType; declaring != null && name == null; declaring = declaring.BaseType)
                    {
                        var attr = declaring.GetCustomAttributesData().FirstOrDefault(a =>
                            a.AttributeType.FullName == "System.Reflection.DefaultMemberAttribute");
                        name = attr?.ConstructorArguments[0].Value as string;
                    }
                    var property = indexerType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                        .SingleOrDefault(p => p.Name == name && p.GetIndexParameters().Select(i => indexerType is ProjectedType ? compiler.MemberType(i.ParameterType, indexerType) : i.ParameterType).SequenceEqual(signature));
                    if (property?.GetMethod is not { IsPublic: true } get)
                        throw Error(e, $"No matching readable indexer for {collection.Type}.");
                    if (get.ReturnType.IsByRef)
                        return ReturnedReference(get, () =>
                        {
                            emitCollection();
                            foreach (var index in indices) index.Emit();
                            EmitInstanceCall(collection.Type, get);
                        });
                    indexer = property;
                    element = indexerType is ProjectedType ? compiler.MemberType(property.PropertyType, indexerType) : property.PropertyType;
                    getter = ProjectedMethod(get, indexerType);
                    if (property.SetMethod is { IsPublic: true } set) setter = ProjectedMethod(set, indexerType);
                }
                var slots = signature.Select(t => il.DeclareLocal(t)).ToArray();
                void Address()
                {
                    emitCollection();
                    for (int i = 0; i < indices.Length; i++)
                    {
                        indices[i].Emit();
                        il.Emit(OpCodes.Stloc, slots[i]);
                    }
                }
                var call = collection.Type.IsArray || collection.Type.IsValueType ? OpCodes.Call : OpCodes.Callvirt;
                void Load()
                {
                    foreach (var slot in slots) il.Emit(OpCodes.Ldloc, slot);
                    if (getter == null) il.Emit(OpCodes.Ldelem, element);
                    else il.Emit(call, getter);
                }
                void Store()
                {
                    var value = il.DeclareLocal(element);
                    il.Emit(OpCodes.Stloc, value);
                    foreach (var slot in slots) il.Emit(OpCodes.Ldloc, slot);
                    il.Emit(OpCodes.Ldloc, value);
                    if (setter == null) il.Emit(OpCodes.Stelem, element);
                    else il.Emit(call, setter);
                }
                void LoadElementAddress()
                {
                    foreach (var slot in slots) il.Emit(OpCodes.Ldloc, slot);
                    if (collection.Type.IsSZArray) il.Emit(OpCodes.Ldelema, element);
                    else il.Emit(OpCodes.Call, compiler.ArrayAccessor(collection.Type, "Address", element.MakeByRefType(), signature));
                }
                var storage = new Storage(element, Address, Load, Store, !collection.Type.IsArray && (setter == null || collection.Type.IsValueType && collection.WritableAddress == null), true,
                    collection.Type.IsArray ? LoadElementAddress : null, collection.Type.IsArray && collection.Flags is { Length: > 1 } ? collection.Flags[1..] : null,
                    ReceiverType: collection.Type, IndexSlots: slots);
                return indexer == null ? storage : WithMemberNullability(storage, indexer, collection);
            }
            throw Error(e, "Unknown or inaccessible variable or field.");
        }

        private Storage? ExternalInstanceMember(ValueCode receiver, string name, AstNode location, AstNode? baseAccess = null, Type? declaringType = null)
        {
            var external = declaringType ?? (receiver.Type.IsArray ? compiler.Builtin("Array") : ExternalBase(receiver.Type));
            if (external is TypeBuilder) return null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var accessType = baseAccess == null ? receiver.Type : owner.Type;
            var field = external.GetField(name, flags);
            bool readOnly = (receiver.Type.IsValueType || receiver.Type.IsGenericParameter) && receiver.WritableAddress == null;
            if (field != null && CanAccessExternal(accessType, field.IsPublic, field.IsFamily || field.IsFamilyOrAssembly))
                return WithMemberNullability(Field(field, () => EmitReceiver(receiver), readOnly), field, receiver);
            var property = external.GetProperty(name, flags, null, null, Type.EmptyTypes, null);
            if (property == null) return null;
            var get = property.GetMethod;
            if (get != null && !CanAccessExternal(accessType, get.IsPublic, get.IsFamily || get.IsFamilyOrAssembly)) get = null;
            if (get?.ReturnType.IsByRef == true)
                return ReturnedReference(get, () => { EmitReceiver(receiver); EmitInstanceCall(receiver.Type, get, baseAccess, external); });
            var set = property.SetMethod;
            readOnly |= set == null || !CanAccessExternal(accessType, set.IsPublic, set.IsFamily || set.IsFamilyOrAssembly);
            if (readOnly && get == null) return null;
            return WithMemberNullability(new(external is ProjectedType ? compiler.MemberType(property.PropertyType, external) : property.PropertyType, () => EmitReceiver(receiver), () =>
                {
                    if (get == null) throw Error(location, $"Property {name} has no accessible getter.");
                    EmitInstanceCall(receiver.Type, get, baseAccess, external);
                },
                () => EmitInstanceCall(receiver.Type, set!, baseAccess, external), readOnly, true, ReceiverType: receiver.Type), property, receiver);
        }

        private static ValueCode ReadStorage(Storage storage) => new(storage.Type,
            () => { storage.Address(); storage.Load(); },
            !storage.ReadOnly && storage.LoadAddress != null ? () => { storage.Address(); storage.LoadAddress(); } : null, storage.Flags, storage.WriteFlags);

        private Storage ReturnedReference(MethodInfo getter, Action address, Type? resultType = null)
        {
            var element = (resultType ?? getter.ReturnType).GetElementType()!;
            var result = getter.ReturnParameter;
            bool readOnly = result.IsIn ||
                result.GetRequiredCustomModifiers().Any(t => t.FullName == "System.Runtime.InteropServices.InAttribute") ||
                result.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute");
            return new(element, address, () => il.Emit(OpCodes.Ldobj, element), () => il.Emit(OpCodes.Stobj, element),
                readOnly, true, () => {}, ProjectFlags(result, _ => null));
        }

        private Storage StaticField(FieldInfo field, AstNode node)
        {
            if (!speculative && field is FieldBuilder declared && node is AstExpr occurrence)
                compiler.staticAccesses[occurrence] = new(compiler.types[declared.DeclaringType!.FullName!], declared, null);
            Storage storage = field.IsLiteral
                ? new(field.FieldType, () => {}, () => EmitConstant(field.GetRawConstantValue(), node), () => throw Unsupported(node), true)
                : new(field.FieldType, () => {}, () => il.Emit(OpCodes.Ldsfld, FieldForEmit(field)),
                    () => il.Emit(OpCodes.Stsfld, FieldForEmit(field)), field.IsInitOnly, LoadAddress: () => il.Emit(OpCodes.Ldsflda, FieldForEmit(field)), Flags: compiler.fieldFlags.GetValueOrDefault(field));
            return field is FieldBuilder ? storage : WithMemberNullability(storage, field);
        }

        private Storage Field(FieldInfo f, Action receiver, bool readOnlyReceiver = false, bool onThis = false, Type? instanceType = null, byte[]? instanceFlags = null)
        {
            bool projected = instanceType is { IsConstructedGenericType: true } && f.DeclaringType == instanceType.GetGenericTypeDefinition();
            var operand = projected ? TypeBuilder.GetField(instanceType!, f) : FieldForEmit(f);
            var type = projected ? compiler.MemberType(f.FieldType, instanceType!) : f.FieldType;
            return new(type, receiver, () => il.Emit(OpCodes.Ldfld, operand), () => il.Emit(OpCodes.Stfld, operand),
                readOnlyReceiver || f.IsInitOnly && !(onThis && method?.Builder is ConstructorBuilder && f.DeclaringType == owner.Type),
                true, f.IsInitOnly ? null : () => il.Emit(OpCodes.Ldflda, operand), MemberFlags(f.FieldType, compiler.fieldFlags.GetValueOrDefault(f), instanceType, instanceFlags), ReceiverType: instanceType ?? f.DeclaringType);
        }

        private ValueCode BindNullReference(AstExpr expr, Type target)
        {
            ReportNull(expr, $"Null assigned to non-nullable {target}.");
            return new(target, () => il.Emit(OpCodes.Ldnull));
        }

        private bool LambdaParameterMatches(VarDecl arg, ParameterInfo parameter, Type? target = null)
        {
            var type = target is ProjectedType ? compiler.MemberType(parameter.ParameterType, target) : parameter.ParameterType;
            var mode = !type.IsByRef ? ParameterMode.Value : parameter.IsOut ? ParameterMode.Out : ParameterMode.Ref;
            return !parameter.IsIn && arg.ParameterMode == mode &&
                (arg.Type == null || compiler.Resolve(arg.Type, scope) == (type.IsByRef ? type.GetElementType() : type));
        }

        private TypeBuilder? asyncLambdaHost;
        private FuncDecl? enclosingGenericMethod;
        private FuncDecl? GenericContext => machine != null || asyncLambdaHost != null ? null : enclosingGenericMethod ?? (method?.Node.GenericParams.Count > 0 ? method.Node : null);

        private Body LambdaBody(FuncDecl function, MethodBuilder builder, Type[] parameters, bool probe)
        {
            var nested = new Body(compiler, owner, scope, new BodyMethod(function, builder, parameters, builder.ReturnType),
                builder.GetILGenerator(), speculative: probe, enclosingName: CallerName);
            nested.enclosingGenericMethod = GenericContext;
            nested.asyncLambdaHost = machine?.Type ?? asyncLambdaHost;
            nested.outerVariables.UnionWith(outerVariables);
            nested.outerVariables.UnionWith(locals.Keys);
            if (method != null) nested.outerVariables.UnionWith(method.Node.Args.Select(a => a.Name));
            return nested;
        }

        private Type? InferLambdaResult(LambdaFuncExpr lambda, Type target)
        {
            var invoke = target.GetMethod("Invoke")!;
            var signature = invoke.GetParameters();
            if (lambda.Function is not {} function || function.Args.Count != signature.Length ||
                !function.Args.Select((a, i) => LambdaParameterMatches(a, signature[i], target)).All(match => match)) return null;
            if (function.ReturnType != null) return compiler.Resolve(function.ReturnType, scope);
            var parameters = signature.Select(p => compiler.MemberType(p.ParameterType, target)).ToArray();
            var cells = LambdaCells(lambda);
            var probe = LambdaBody(function, compiler.CreateInferenceMethod(Void, LambdaSignature(parameters, cells)), parameters, probe: true);
            ImportCells(probe, lambda, cells);
            probe.PrepareCaptures();
            try
            {
                if (lambda.ExpressionBody is {} expression) return expression is NullExpr ? null : probe.Bind(expression).Type;
                probe.returnCandidates = [];
                if (function.FuncBody == null || !probe.Statement(function.FuncBody)) return null;
                var results = probe.returnCandidates.Distinct().ToArray();
                var common = results.Where(t => t != Void && t != typeof(NullExpr) && results.All(r => CanPass(r, t))).ToArray();
                return common.Length == 1 ? common[0] : null;
            }
            catch (InvalidOperationException)
            {
                // This candidate's delegate inputs cannot type the lambda body.
                return null;
            }
        }

        private ValueCode BindLambda(LambdaFuncExpr lambda, Type target, byte[]? flags = null, bool probeOnly = false)
        {
            if (target.BaseType != compiler.Builtin("MulticastDelegate") || lambda.Function is not {} function)
                throw Error(lambda, "A lambda requires a concrete delegate target.");
            var invoke = target.GetMethod("Invoke")!;
            var signature = invoke.GetParameters();
            var parameters = signature.Select(p => compiler.MemberType(p.ParameterType, target)).ToArray();
            var result = compiler.MemberType(invoke.ReturnType, target);
            if (function.Args.Count != parameters.Length || function.Args.Select(a => a.Name).Distinct().Count() != parameters.Length)
                throw Error(lambda, "Lambda parameter count or names do not match the delegate.");
            if (result.IsByRef) throw Error(lambda, "Lambda by-reference returns are not supported yet.");
            for (int i = 0; i < parameters.Length; i++)
                if (!LambdaParameterMatches(function.Args[i], signature[i], target))
                    throw Error(function.Args[i], "Lambda parameter mode or type does not match the delegate.");
            foreach (var arg in function.Args.Where(a => a.ParameterMode == ParameterMode.Out)) CheckOutParameter(function, arg.Name, lambda.ExpressionBody);
            if (function.ReturnType is {} ret && compiler.Resolve(ret, scope) != result)
                throw Error(lambda, "Lambda return type does not match the delegate.");
            var cells = LambdaCells(lambda);
            var emittedParameters = LambdaSignature(parameters, cells);
            bool probe = speculative || probeOnly;
            var builder = probe
                ? compiler.CreateInferenceMethod(result, emittedParameters)
                : (machine?.Type ?? asyncLambdaHost ?? owner.Type).DefineMethod($"<lambda_{owner.LambdaCount++}>", MethodAttributes.Private | MethodAttributes.Static,
                    result, emittedParameters);
            Type[] methodArguments = [];
            if (GenericContext is {} genericContext)
            {
                var declarations = genericContext.GenericParams;
                var slots = builder.DefineGenericParameters(declarations.Select(p => p.Name).ToArray());
                foreach (var (declaration, slot) in declarations.Zip(slots))
                    compiler.ConfigureConstraint(scope, declaration, slot, false);
                methodArguments = declarations.Select(p => scope.TypeParameters![p.Name]).ToArray();
            }
            for (int i = 0; i < parameters.Length; i++)
                builder.DefineParameter(i + (cells.Length == 0 ? 1 : 2), signature[i].IsOut ? ParameterAttributes.Out : ParameterAttributes.None, function.Args[i].Name);
            var generator = builder.GetILGenerator();
            var nested = LambdaBody(function, builder, parameters, probe);
            ImportCells(nested, lambda, cells);
            if (flags != null && target.IsConstructedGenericType)
            {
                var openInvoke = target.GetGenericTypeDefinition().GetMethod("Invoke")!;
                var types = target.GetGenericArguments();
                byte[]? DelegateArgument(Type t)
                {
                    if (!t.IsGenericTypeParameter) return null;
                    int index = t.GenericParameterPosition;
                    int offset = 1 + types.Take(index).Sum(AnnotationCount);
                    int length = AnnotationCount(types[index]);
                    return offset + length <= flags.Length ? flags[offset..(offset + length)] : null;
                }
                nested.lambdaParameterFlags = openInvoke.GetParameters().Select(p => ProjectFlags(p, DelegateArgument)).ToArray();
                nested.lambdaReturnFlags = ProjectFlags(openInvoke.ReturnParameter, DelegateArgument);
            }
            nested.PrepareCaptures();
            if (lambda.ExpressionBody is {} expression)
            {
                if (!probe) compiler.MarkSource(generator, expression);
                if (result == Void) nested.Statement(new ExprStmt(expression));
                else nested.Value(expression, result, nested.lambdaReturnFlags);
                generator.Emit(OpCodes.Ret);
            }
            else if (function.FuncBody == null || !nested.Statement(function.FuncBody))
            {
                if (result != Void) throw Error(lambda, "Missing lambda return value.");
                generator.Emit(OpCodes.Ret);
            }
            nested.FinishReturns();
            ConstructorInfo constructor = target.GetConstructor([compiler.Builtin("Object"), compiler.Builtin("IntPtr")])!;
            if (target is ProjectedType) constructor = new ReferenceMethod.ReferenceConstructor(constructor, target);
            return new(target, () =>
            {
                if (cells.Length == 0) il.Emit(OpCodes.Ldnull);
                else if (cells.Length == 1) cells[0].Load();
                else
                {
                    il.Emit(OpCodes.Ldc_I4, cells.Length);
                    il.Emit(OpCodes.Newarr, compiler.Builtin("Object"));
                    for (int i = 0; i < cells.Length; i++)
                    {
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Ldc_I4, i);
                        cells[i].Load();
                        il.Emit(OpCodes.Stelem_Ref);
                    }
                }
                var entry = ReferenceMethod.ForEmit(builder);
                il.Emit(OpCodes.Ldftn, methodArguments.Length == 0 ? entry : entry.MakeGenericMethod(methodArguments));
                il.Emit(OpCodes.Newobj, constructor);
            });
        }

        private byte[]? ContainerFlags(Type source, byte[]? flags, Type target)
        {
            if (flags == null) return null;
            if (SameParameterType(source, target)) return flags;
            if (!target.IsConstructedGenericType || !target.IsInterface) return null;
            var definition = target.GetGenericTypeDefinition();
            if (source.IsArray && source.IsSZArray && target.GetGenericArguments() is [var item] && item == source.GetElementType() &&
                compiler.GenericShapes(source, definition).Contains(target)) return flags;
            if (!source.IsConstructedGenericType) return null;
            var shape = compiler.InterfaceBases(source.GetGenericTypeDefinition()).FirstOrDefault(t => t.IsConstructedGenericType &&
                t.GetGenericTypeDefinition() == definition && SameParameterType(compiler.MemberType(t, source), target));
            return shape == null ? null : MemberFlags(shape, null, source, flags);
        }

        private void CheckContainerAnnotations(ValueCode value, Type target, byte[]? flags, AstNode location)
        {
            if (flags == null || !target.IsArray && !target.IsConstructedGenericType ||
                ContainerFlags(value.Type, value.Flags, target) is not {} sourceFlags) return;
            int index = 0;
            bool Mismatch(Type type, int direction, bool root = false)
            {
                if (NullableElement(type) is {} inner) return Mismatch(inner, direction, root);
                if (AnnotationCount(type) == 0) return false;
                if (index >= sourceFlags.Length || index >= flags.Length) return false;
                byte from = sourceFlags[index];
                byte to = flags[index++];
                if (!root && !type.IsValueType && (direction >= 0 && to == 1 && from != 1 ||
                    direction <= 0 && from == 1 && to != 1)) return true;
                if (type.IsArray) return Mismatch(type.GetElementType()!, 0);
                if (!type.IsConstructedGenericType) return false;
                foreach (var (slot, arg) in type.GetGenericTypeDefinition().GetGenericArguments().Zip(type.GetGenericArguments()))
                {
                    var variance = slot.GenericParameterAttributes & GenericParameterAttributes.VarianceMask;
                    int nested = variance == GenericParameterAttributes.Covariant ? direction :
                        variance == GenericParameterAttributes.Contravariant ? -direction : 0;
                    if (Mismatch(arg, nested)) return true;
                }
                return false;
            }
            if (Mismatch(target, 1, root: true))
                ReportNull(location, target.IsArray ? "Writable array element nullability must match the destination." :
                    "Generic argument nullability is incompatible with the destination.");
        }

        private ValueCode BindForTarget(AstExpr expr, Type target, byte[]? flags = null)
        {
            var result = BindTargetExpression(expr, target, flags);
            CheckContainerAnnotations(result, target, flags, expr);
            return result;
        }

        private ValueCode BindTargetExpression(AstExpr expr, Type target, byte[]? flags) => expr switch
        {
            LambdaFuncExpr lambda => BindLambda(lambda, target, flags),
            NullExpr when target.IsGenericParameter && !compiler.SatisfiesTypeKind(target, GenericParameterAttributes.ReferenceTypeConstraint) => throw Error(expr, "Cannot assign null to a type parameter that may be a value type."),
            NullExpr when NullableElement(target) != null => new(target, () =>
            {
                var empty = il.DeclareLocal(target);
                il.Emit(OpCodes.Ldloca, empty);
                il.Emit(OpCodes.Initobj, target);
                il.Emit(OpCodes.Ldloc, empty);
            }),
            NullExpr when flags is [2, ..] => new(target, () => il.Emit(OpCodes.Ldnull), Flags: flags),
            NullExpr when !target.IsValueType && !target.IsByRef && !target.IsPointer => BindNullReference(expr, target),
            ArrayLiteralExpr array when target.IsSZArray => BindArray(array, target.GetElementType(), flags is { Length: > 1 } ? flags[1..] : null),
            ConditionalExpr conditional => BindConditional(conditional, target, flags),
            _ => Bind(expr)
        };

        private byte[]? InferValueFlags(Type target, IEnumerable<ValueCode> inputs)
        {
            byte[]? result = null;
            foreach (var value in inputs)
            {
                var shape = ContainerFlags(value.Type, value.Flags, target);
                if (shape == null || shape.Length == 0) continue;
                if (result == null) result = (byte[])shape.Clone();
                else
                {
                    int previous = result.Length;
                    if (shape.Length > previous) Array.Resize(ref result, shape.Length);
                    for (int i = 0; i < shape.Length; i++)
                        if (i >= previous || shape[i] == 2 || result[i] == 1) result[i] = shape[i];
                }
            }
            return result;
        }

        private ValueCode BindConditional(ConditionalExpr expr, Type? target, byte[]? flags = null)
        {
            if (expr.CondExpr == null || expr.TrueExpr == null || expr.FalseExpr == null) throw Unsupported(expr);
            var condition = Bind(expr.CondExpr);
            if (condition.Type != compiler.Builtin("Boolean")) throw Error(expr.CondExpr, "Conditional expression requires a bool condition.");
            var otherwise = knownNonNull.ToHashSet();
            Narrow(expr.CondExpr, true);
            var yes = target == null ? Bind(expr.TrueExpr) : BindForTarget(expr.TrueExpr, target, flags);
            var afterYes = knownNonNull;
            knownNonNull = otherwise;
            Narrow(expr.CondExpr, false);
            var no = target == null ? Bind(expr.FalseExpr) : BindForTarget(expr.FalseExpr, target, flags);
            knownNonNull.IntersectWith(afterYes);
            bool inferTarget = target == null;
            if (target == null)
            {
                if (CanPass(yes.Type, no.Type)) target = no.Type;
                else if (CanPass(no.Type, yes.Type)) target = yes.Type;
                else throw Error(expr, $"No common conditional type for {yes.Type} and {no.Type}.");
            }
            if (inferTarget)
            {
                flags = InferValueFlags(target, [yes, no]);
                CheckContainerAnnotations(yes, target, flags, expr.TrueExpr);
                CheckContainerAnnotations(no, target, flags, expr.FalseExpr);
            }
            bool acceptsNull = flags is [0 or 2, ..] || inferTarget;
            yes = ConvertValue(yes, target, expr.TrueExpr, acceptsNull);
            no = ConvertValue(no, target, expr.FalseExpr, acceptsNull);
            return new(target, () =>
            {
                var otherwise = il.DefineLabel();
                var done = il.DefineLabel();
                condition.Emit();
                il.Emit(OpCodes.Brfalse, otherwise);
                yes.Emit();
                il.Emit(OpCodes.Br, done);
                il.MarkLabel(otherwise);
                no.Emit();
                il.MarkLabel(done);
            }, Flags: flags ?? (yes.Flags is [0 or 2, ..] ? yes.Flags : no.Flags is [0 or 2, ..] ? no.Flags : null));
        }

        private ValueCode BindArray(ArrayLiteralExpr literal, Type? element, byte[]? flags = null)
        {
            var values = literal.Elements.Select(e => element == null ? Bind(e) : BindForTarget(e, element, flags)).ToArray();
            if (element == null)
            {
                var candidates = values.Select(v => v.Type).Distinct()
                    .Where(t => values.All(v => CanPass(v.Type, t))).ToArray();
                if (candidates.Length != 1)
                    throw Error(literal, "Array literal requires an explicit element type.");
                element = candidates[0];
                flags = InferValueFlags(element, values);
                for (int i = 0; i < values.Length; i++)
                    CheckContainerAnnotations(values[i], element, flags, literal.Elements[i]);
            }
            if (element == Void || element.IsByRef || (DeclarationOf(element) is not TypeBuilder && element.IsByRefLike))
                throw Error(literal, $"Invalid array element type {element}.");
            for (int i = 0; i < values.Length; i++)
                values[i] = ConvertValue(values[i], element, literal.Elements[i], flags is [0 or 2, ..]);
            return new(element.MakeArrayType(), () =>
            {
                il.Emit(OpCodes.Ldc_I4, values.Length);
                il.Emit(OpCodes.Newarr, element);
                for (int i = 0; i < values.Length; i++)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldc_I4, i);
                    values[i].Emit();
                    il.Emit(OpCodes.Stelem, element);
                }
            }, Flags: [1, .. flags ?? []]);
        }

        private ValueCode AllocateArray(NewExpr allocation, Type element, byte[]? flags)
        {
            var dimensions = allocation.Arguments;
            if (dimensions.Count > 32) throw Error(allocation, "CLR array rank exceeds 32.");
            if (element == Void || element.IsByRef || !element.IsGenericParameter && DeclarationOf(element) is not TypeBuilder && element.IsByRefLike)
                throw Error(allocation, $"Invalid array element type {element}.");
            var lengths = dimensions.Select(e => ConvertValue(Bind(e), Int, e, false)).ToArray();
            if (!dimensions.Any(e => e is NumberLiteralExpr { Value: int and 0 }) && compiler.RequiresInitialization(element, flags))
                ReportNull(allocation, $"Zero-initialized array elements of type {element.Name} require explicit initialization.");
            int last = LastSuspendingInput(dimensions);
            var prepare = last > 0 ? StageAsyncInputs(lengths, last) : null;
            var array = lengths.Length == 1 ? element.MakeArrayType() : element.MakeArrayType(lengths.Length);
            return new(array, () =>
            {
                prepare?.Invoke();
                foreach (var length in lengths) length.Emit();
                if (lengths.Length == 1) il.Emit(OpCodes.Newarr, element);
                else il.Emit(OpCodes.Newobj, compiler.ArrayAccessor(array, ".ctor", Void, Enumerable.Repeat(Int, lengths.Length).ToArray()));
            }, Flags: [1, .. flags ?? []]);
        }

        public void EmitBaseConstructor(FuncDecl ctor)
        {
            var parent = owner.Type.BaseType!;
            IReadOnlyList<AstExpr> arguments = [];
            if (ctor.InitStmt != null)
            {
                var parentName = parent is TypeBuilder && compiler.types.TryGetValue(parent.FullName!, out var definition) ? definition.Class!.Name : parent.Name;
                if (ctor.InitStmt.InitialStmts is not [CallExpr { FuncTag: AstIdent id } call] || id.Name != parentName)
                    throw Error(ctor.InitStmt, $"Expected an initializer for direct base {parentName}.");
                arguments = call.CallArgs;
            }
            bindingBaseArguments = true;
            var initializer = BindConstructor(parent, arguments, ctor.InitStmt ?? (AstNode)ctor, baseCall: true);
            il.Emit(OpCodes.Ldarg_0);
            initializer.Emit();
            bindingBaseArguments = false;
        }

        private ValueCode BindConstructor(Type type, IReadOnlyList<AstExpr> expressions, AstNode location, bool baseCall)
        {
            var args = expressions.Select(CallArgument).ToArray();
            IEnumerable<Candidate> candidates;
            if (DeclarationOf(type) is TypeBuilder declared && compiler.types.TryGetValue(declared.FullName!, out var definition))
            {
                candidates = definition.Constructors.Where(c =>
                    (c.Builder.IsPublic || c.Builder.IsAssembly || owner == definition || baseCall && c.Builder.IsFamily) &&
                    c.Node.Args.Take(expressions.Count).Select(p => p.ParameterMode).SequenceEqual(expressions.Select(ArgumentMode)))
                    .Select(c => new Candidate(c.Builder, c.Parameters.Select(t => compiler.MemberType(t, type)).ToArray()));
            }
            else
            {
                candidates = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Where(c => (c.IsPublic || baseCall && (c.IsFamily || c.IsFamilyOrAssembly)) && ModesMatch(c.GetParameters(), expressions))
                    .Select(c => new Candidate(c, c.GetParameters().Select(p => type is ProjectedType ? compiler.MemberType(p.ParameterType, type) : p.ParameterType).ToArray()));
            }
            var selected = SelectOverload(candidates, args.Select(a => a.Type).ToArray(), location, type.Name, expressions);
            if (selected == null)
            {
                if (!baseCall && type.IsValueType && args.Length == 0 && location is NewExpr allocation)
                {
                    if (compiler.RequiresInitialization(type, compiler.Flags(allocation.Type)))
                        ReportNull(location, $"The zero value of {type.Name} requires explicit initialization.");
                    return BindDefault(type, location, null);
                }
                throw Error(location, $"No matching constructor for {type}.");
            }
            if (!speculative && selected.Method is ConstructorBuilder ctor)
                compiler.sourceConstructors[location] = (compiler.types[ctor.DeclaringType!.FullName!], compiler.signatures[ctor]);
            var instanceFlags = location is NewExpr creation ? compiler.Flags(creation.Type) : null;
            ConvertArguments(args, selected.Parameters, expressions, selected.Method, instance: type, instanceFlags: instanceFlags);
            args = AppendDefaults(args, selected, location, expressions);
            int last = LastSuspendingInput(expressions);
            var prepare = last > 0 ? StageAsyncInputs(args, last) : null;
            return new(type, () =>
            {
                prepare?.Invoke();
                foreach (var argument in args) argument.Emit();
                var constructor = (ConstructorInfo)selected.Method;
                if (type.IsConstructedGenericType && constructor is ConstructorBuilder)
                    constructor = TypeBuilder.GetConstructor(type, constructor);
                if (type is ProjectedType) constructor = new ReferenceMethod.ReferenceConstructor(constructor, type);
                il.Emit(baseCall ? OpCodes.Call : OpCodes.Newobj, constructor);
            }, Flags: instanceFlags);
        }

        private static ParameterMode ArgumentMode(AstExpr expression) => expression is ByRefArgumentExpr r
            ? (r.IsOut ? ParameterMode.Out : ParameterMode.Ref) : ParameterMode.Value;

        private ValueCode Bind(AstExpr e)
        {
            switch (e)
            {
                case DefaultExpr zero:
                    var zeroType = compiler.Resolve(zero.Type, scope);
                    if (zeroType == Void) throw Error(zero, "default requires a type with a value.");
                    if (compiler.RequiresInitialization(zeroType, compiler.Flags(zero.Type)))
                        ReportNull(zero, $"The zero value of {zeroType.Name} requires explicit initialization.");
                    return BindDefault(zeroType, zero, null);
                case TypeOfExpr typeOf:
                    var operandType = compiler.Resolve(typeOf.Type, scope);
                    var typeClass = compiler.Builtin("Type");
                    return new(typeClass, () =>
                    {
                        il.Emit(OpCodes.Ldtoken, operandType);
                        il.Emit(OpCodes.Call, typeClass.GetMethod("GetTypeFromHandle", [compiler.Builtin("RuntimeTypeHandle")])!);
                    }, Flags: [1]);
                case CastExpr { CastTo: {} target, ObjectExpr: {} source } cast:
                    var destination = compiler.Resolve(target, scope);
                    var input = source is NullExpr or ArrayLiteralExpr ? BindForTarget(source, destination, compiler.Flags(target)) : Bind(source);
                    if (input.Type == destination && destination != Void) return new(destination, input.Emit, Flags: input.Flags);
                    if (IsReference(input.Type) && IsReference(destination))
                    {
                        if (Compatible(input.Type, destination)) return new(destination, input.Emit, Flags: input.Flags);
                        if (Compatible(destination, input.Type) || input.Type.IsInterface && !destination.IsSealed ||
                            destination.IsInterface && !input.Type.IsSealed)
                            return new(destination, () => { input.Emit(); il.Emit(OpCodes.Castclass, destination); }, Flags: input.Flags);
                        throw Error(cast, $"Unsupported explicit conversion from {input.Type} to {destination}.");
                    }
                    if (CanBox(input.Type, destination)) return ConvertValue(input, destination, cast, compiler.Flags(target) is [2, ..]);
                    if (CanBox(destination, input.Type))
                        return new(destination, () => { input.Emit(); il.Emit(OpCodes.Unbox_Any, destination); });
                    var sourceNumber = compiler.EnumUnderlying(input.Type) ?? input.Type;
                    var destinationNumber = compiler.EnumUnderlying(destination) ?? destination;
                    bool enumCast = sourceNumber != input.Type || destinationNumber != destination;
                    if (enumCast && !(compiler.IsIntegral(sourceNumber) && compiler.IsIntegral(destinationNumber)) ||
                        !NumericConversion.TryBind(sourceNumber, destinationNumber, Int.Assembly, out var conversion, explicitCast: true))
                        throw Error(cast, $"Unsupported explicit conversion from {input.Type} to {destination}.");
                    return new(destination, () =>
                    {
                        input.Emit();
                        conversion.Emit(il);
                    });
                case ConditionalExpr conditional: return BindConditional(conditional, null);
                case ArrayLiteralExpr array: return BindArray(array, null);
                case NumberLiteralExpr n:
                    return new(compiler.Builtin(n.Value.GetType().Name), () => EmitConstant(n.Value, n));
                case CharLiteralExpr c:
                    return new(compiler.Builtin("Char"), () => EmitConstant(c.Value, c));
                case StringLiteralExpr s: return new(compiler.Builtin("String"), () => il.Emit(OpCodes.Ldstr, s.Value), Flags: [1]);
                case BoolLiteralExpr b: return new(compiler.Builtin("Boolean"), () => il.Emit(OpCodes.Ldc_I4, b.Value ? 1 : 0));
                case SuperExpr: throw Error(e, "super requires a base member name.");
                case ThisExpr when HasThis && owner.Struct != null:
                    return new(SelfType, () => { EmitThis(); il.Emit(OpCodes.Ldobj, SelfType); }, WritableAddress: EmitThis);
                case ThisExpr when HasThis: return new(SelfType, EmitThis);
                case AstIdent or MemberAccessExpr or SubscriptExpr:
                    return Read(e, Place(e));
                case NewExpr { Type: {} node, IsStackAlloc: false } n:
                    var type = compiler.Resolve(node, scope);
                    if (n.IsArrayAllocation) return AllocateArray(n, type, compiler.Flags(node));
                    if (type.IsGenericParameter)
                    {
                        if (!compiler.HasPublicDefaultConstructor(type)) throw Error(n, $"Constructing {type.Name} requires a new() constraint.");
                        if (n.Arguments.Count != 0) throw Error(n, "A new() constraint only permits parameterless construction.");
                        var create = compiler.Builtin("Activator").GetMethods().Single(m => m.Name == "CreateInstance" && m.IsGenericMethodDefinition);
                        return new(type, () => il.Emit(OpCodes.Call, new ReferenceMethod(create, [type])), Flags: [1]);
                    }
                    if (compiler.enums.ContainsKey(type)) throw Error(n, "Use a named enum value.");
                    if (type.IsAbstract) throw Error(n, $"Cannot instantiate abstract type {type}.");
                    return BindConstructor(type, n.Arguments, n, baseCall: false);
                case UnaryExpr { Op: UnaryOp.Await } suspension: return BindAwait(suspension);
                case UnaryExpr { Op: UnaryOp.Minus or UnaryOp.Plus or UnaryOp.Tilde } unary:
                    var number = Bind(unary.Operand);
                    if (!IsUnaryNumericType(number.Type)) throw Error(unary, "Unary arithmetic requires a numeric operand.");
                    if (unary.Op == UnaryOp.Tilde && number.Type.Name is "Single" or "Double")
                        throw Error(unary, "Bitwise complement requires an integer operand.");
                    return new(number.Type, () =>
                    {
                        number.Emit();
                        if (unary.Op == UnaryOp.Plus) return;
                        il.Emit(unary.Op == UnaryOp.Minus ? OpCodes.Neg : OpCodes.Not);
                        EmitNarrowInteger(number.Type);
                    });
                case UnaryExpr { Op: UnaryOp.PrePlus or UnaryOp.PreMinus } prefix:
                    return BindUpdate(prefix, prefix.Operand, prefix.Op == UnaryOp.PrePlus, postfix: false);
                case UnaryExpr { Op: UnaryOp.Bang } negation:
                    var operand = Bind(negation.Operand);
                    if (operand.Type != compiler.Builtin("Boolean")) throw Error(negation, "Logical negation requires bool.");
                    return new(operand.Type, () =>
                    {
                        operand.Emit();
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                    });
                case PostfixExpr { TargetExpr: {} targetExpr, Op: PostPrefixOp.Inc or PostPrefixOp.Dec } postfix:
                    return BindUpdate(postfix, targetExpr, postfix.Op == PostPrefixOp.Inc, postfix: true);
                case BinaryExpr b: return Binary(b);
                case CallExpr c: return Call(c);
                default: throw Unsupported(e);
            }
        }

        private bool IsUnaryNumericType(Type type) => IsArithmeticType(type) ||
            type.Assembly == Int.Assembly && type.Namespace == "System" && type.Name is "SByte" or "Byte" or "Int16" or "UInt16";

        private void EmitNarrowInteger(Type type)
        {
            switch (type.Name)
            {
                case "SByte": il.Emit(OpCodes.Conv_I1); break;
                case "Byte": il.Emit(OpCodes.Conv_U1); break;
                case "Int16": il.Emit(OpCodes.Conv_I2); break;
                case "UInt16": il.Emit(OpCodes.Conv_U2); break;
            }
        }

        private ValueCode BindUpdate(AstExpr expr, AstExpr target, bool increment, bool postfix)
        {
            var place = Place(target);
            if (place.ReadOnly || !IsUnaryNumericType(place.Type))
                throw Error(expr, "Increment and decrement require writable numeric storage.");
            return new(place.Type, () =>
            {
                var result = il.DeclareLocal(place.Type);
                place.Address();
                if (place.HasReceiver) il.Emit(OpCodes.Dup);
                place.Load();
                if (postfix)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, result);
                }
                switch (place.Type.Name)
                {
                    case "Int64": case "UInt64": il.Emit(OpCodes.Ldc_I8, 1L); break;
                    case "Single": il.Emit(OpCodes.Ldc_R4, 1f); break;
                    case "Double": il.Emit(OpCodes.Ldc_R8, 1d); break;
                    default: il.Emit(OpCodes.Ldc_I4_1); break;
                }
                il.Emit(increment ? OpCodes.Add : OpCodes.Sub);
                EmitNarrowInteger(place.Type);
                if (!postfix)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, result);
                }
                place.Store();
                il.Emit(OpCodes.Ldloc, result);
            });
        }

        private ValueCode Binary(BinaryExpr b)
        {
            if (b.Op is BinaryOp.Eq or BinaryOp.Neq && (b.Left is NullExpr || b.Right is NullExpr))
            {
                var operand = b.Left is NullExpr ? b.Right : b.Left;
                if (operand is NullExpr)
                    return new(compiler.Builtin("Boolean"), () => il.Emit(b.Op == BinaryOp.Eq ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                var value = Bind(operand);
                if (NullableElement(value.Type) != null)
                    return new(compiler.Builtin("Boolean"), () =>
                    {
                        var local = il.DeclareLocal(value.Type);
                        value.Emit();
                        il.Emit(OpCodes.Stloc, local);
                        il.Emit(OpCodes.Ldloca, local);
                        il.Emit(OpCodes.Call, value.Type.GetProperty("HasValue")!.GetMethod!);
                        if (b.Op == BinaryOp.Eq)
                        {
                            il.Emit(OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Ceq);
                        }
                    });
                if (value.Type.IsValueType || value.Type.IsByRef) throw Error(b, $"Cannot compare {value.Type} with null.");
                return new(compiler.Builtin("Boolean"), () =>
                {
                    value.Emit();
                    if (value.Type.IsGenericParameter) il.Emit(OpCodes.Box, value.Type);
                    il.Emit(OpCodes.Ldnull);
                    EmitPrimitiveOperator(b);
                });
            }
            if (b.Op is >= BinaryOp.Assign and <= BinaryOp.XorAssign)
            {
                var target = Place(b.Left);
                if (target.ReadOnly) throw Error(b, "Invalid assignment to readonly storage.");
                var operandType = b.Op is BinaryOp.ShlAssign or BinaryOp.ShrAssign ? Int : target.Type;
                var writeFlags = target.WriteFlags ?? target.Flags;
                var assigned = ConvertValue(BindForTarget(b.Right, operandType, writeFlags), operandType, b.Right, writeFlags is [2, ..]);
                if (b.Left is AstIdent variable) RecordAssignment(variable.Name, assigned);
                bool compound = b.Op != BinaryOp.Assign;
                var stringAppend = b.Op == BinaryOp.AddAssign && target.Type == compiler.Builtin("String");
                if (compound && !stringAppend) ValidateNumericOperator(b, target.Type);
                return new(target.Type, () =>
                {
                    if (machine?.SuspendingExpressions.Contains(b.Right) == true)
                        EmitAsyncAssignmentInputs(b, target, assigned, compound);
                    else
                    {
                        target.Address();
                        if (compound)
                        {
                            if (target.HasReceiver) il.Emit(OpCodes.Dup);
                            target.Load();
                        }
                        assigned.Emit();
                    }
                    if (stringAppend) EmitStringOperator(BinaryOp.Add);
                    else if (compound) EmitPrimitiveOperator(b, target.Type);
                    var tmp = il.DeclareLocal(target.Type);
                    il.Emit(OpCodes.Stloc, tmp);
                    il.Emit(OpCodes.Ldloc, tmp);
                    target.Store();
                    il.Emit(OpCodes.Ldloc, tmp);
                }, Flags: compound ? null : assigned.Flags);
            }
            var left = Bind(b.Left);
            if (b.Op is BinaryOp.LAnd or BinaryOp.LOr)
            {
                var skipped = knownNonNull.ToHashSet();
                bool evaluateOn = b.Op == BinaryOp.LAnd;
                Narrow(b.Left, !evaluateOn, skipped);
                Narrow(b.Left, evaluateOn);
                var evaluated = Bind(b.Right);
                var decisive = knownNonNull.ToHashSet();
                Narrow(b.Right, evaluateOn, decisive);
                var alternate = knownNonNull.ToHashSet();
                Narrow(b.Right, !evaluateOn, alternate);
                alternate.IntersectWith(skipped);
                branchFacts[(b, evaluateOn)] = decisive;
                branchFacts[(b, !evaluateOn)] = alternate;
                knownNonNull = decisive.ToHashSet();
                knownNonNull.IntersectWith(alternate);
                return BindBinaryValues(b, left, evaluated);
            }
            var right = Bind(b.Right);
            Action? prepare = null;
            if (machine?.SuspendingExpressions.Contains(b.Right) == true && left.Type != Void && right.Type != Void)
            {
                ValueCode[] operands = [left, right];
                prepare = StageAsyncInputs(operands, 1);
                (left, right) = (operands[0], operands[1]);
            }
            var result = b.Op is BinaryOp.Eq or BinaryOp.Neq && left.Type != Void && right.Type != Void &&
                left.Type.IsValueType && right.Type.IsValueType &&
                (NullableElement(left.Type) != null || NullableElement(right.Type) != null)
                ? BindNullableEquality(b, left, right) : BindBinaryValues(b, left, right);
            return prepare == null ? result : result with { Emit = () => { prepare(); result.Emit(); } };
        }

        private ValueCode BindNullableEquality(BinaryExpr b, ValueCode left, ValueCode right)
        {
            var leftSlot = il.DeclareLocal(left.Type);
            var rightSlot = il.DeclareLocal(right.Type);
            ValueCode ReadValue(LocalBuilder slot)
            {
                var type = slot.LocalType;
                if (NullableElement(type) is not {} element) return new(type, () => il.Emit(OpCodes.Ldloc, slot));
                return new(element, () =>
                {
                    il.Emit(OpCodes.Ldloca, slot);
                    il.Emit(OpCodes.Call, type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                });
            }
            void HasValue(LocalBuilder slot)
            {
                if (NullableElement(slot.LocalType) == null) il.Emit(OpCodes.Ldc_I4_1);
                else
                {
                    il.Emit(OpCodes.Ldloca, slot);
                    il.Emit(OpCodes.Call, slot.LocalType.GetProperty("HasValue")!.GetMethod!);
                }
            }

            var compare = BindBinaryValues(b, ReadValue(leftSlot), ReadValue(rightSlot));
            return new(compare.Type, () =>
            {
                left.Emit();
                il.Emit(OpCodes.Stloc, leftSlot);
                right.Emit();
                il.Emit(OpCodes.Stloc, rightSlot);
                var samePresence = il.DefineLabel();
                var bothPresent = il.DefineLabel();
                var done = il.DefineLabel();
                HasValue(leftSlot);
                HasValue(rightSlot);
                il.Emit(OpCodes.Beq, samePresence);
                il.Emit(b.Op == BinaryOp.Neq ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Br, done);
                il.MarkLabel(samePresence);
                HasValue(leftSlot);
                il.Emit(OpCodes.Brtrue, bothPresent);
                il.Emit(b.Op == BinaryOp.Eq ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Br, done);
                il.MarkLabel(bothPresent);
                compare.Emit();
                il.MarkLabel(done);
            });
        }

        private ValueCode BindBinaryValues(BinaryExpr b, ValueCode left, ValueCode right)
        {
            if (b.Op is BinaryOp.LAnd or BinaryOp.LOr)
            {
                var boolean = compiler.Builtin("Boolean");
                if (left.Type != boolean || right.Type != boolean)
                    throw Error(b, "Logical operators require two bool operands.");
                return new(boolean, () =>
                {
                    var end = il.DefineLabel();
                    left.Emit();
                    il.Emit(OpCodes.Dup);
                    il.Emit(b.Op == BinaryOp.LAnd ? OpCodes.Brfalse : OpCodes.Brtrue, end);
                    il.Emit(OpCodes.Pop);
                    right.Emit();
                    il.MarkLabel(end);
                });
            }
            if (left.Type == compiler.Builtin("String") && right.Type == left.Type &&
                b.Op is BinaryOp.Add or BinaryOp.Eq or BinaryOp.Neq)
            {
                return new(b.Op == BinaryOp.Add ? left.Type : compiler.Builtin("Boolean"), () =>
                {
                    left.Emit();
                    right.Emit();
                    EmitStringOperator(b.Op);
                });
            }
            if (b.Op is BinaryOp.Eq or BinaryOp.Neq)
            {
                bool promoteLeft = NumericConversion.TryBind(left.Type, Int, Int.Assembly, out _);
                bool promoteRight = NumericConversion.TryBind(right.Type, Int, Int.Assembly, out _);
                if (promoteLeft && (promoteRight || IsArithmeticType(right.Type))) left = ConvertValue(left, Int, b.Left);
                if (promoteRight && IsArithmeticType(left.Type)) right = ConvertValue(right, Int, b.Right);
            }
            if (IsArithmeticType(left.Type) && IsArithmeticType(right.Type))
            {
                bool shift = b.Op is BinaryOp.Shl or BinaryOp.Shr;
                var operandType = left.Type;
                if (!shift && !CanPass(right.Type, operandType))
                {
                    if (CanPass(left.Type, right.Type)) operandType = right.Type;
                    else if (left.Type == Int && right.Type == compiler.Builtin("UInt32") ||
                        right.Type == Int && left.Type == compiler.Builtin("UInt32")) operandType = compiler.Builtin("Int64");
                    else throw Error(b, $"No common numeric operand type for {left.Type} and {right.Type}.");
                }
                ValidateNumericOperator(b, operandType);
                left = ConvertValue(left, operandType, b.Left);
                right = ConvertValue(right, shift ? Int : operandType, b.Right);
                var result = b.Op is >= BinaryOp.Eq and <= BinaryOp.Ge ? compiler.Builtin("Boolean") : operandType;
                return new(result, () => { left.Emit(); right.Emit(); EmitPrimitiveOperator(b, operandType); });
            }
            if (b.Op is BinaryOp.Eq or BinaryOp.Neq && (left.Type != Int || right.Type != Int))
            {
                string name = b.Op == BinaryOp.Eq ? "op_Equality" : "op_Inequality";
                var boolean = compiler.Builtin("Boolean");
                IEnumerable<Candidate> Operators(Type operand)
                {
                    while (DeclarationOf(operand) is TypeBuilder declared && compiler.types.TryGetValue(declared.FullName!, out var definition))
                    {
                        foreach (var m in definition.Methods.Where(m => m.Builder.IsSpecialName && m.Builder.Name == name))
                        {
                            var constructed = operand.IsConstructedGenericType ? operand : null;
                            var parameters = constructed == null ? m.Parameters : m.Parameters.Select(t => compiler.MemberType(t, operand)).ToArray();
                            yield return new(m.Builder, parameters, ConstructedOwner: constructed);
                        }
                        if (declared.BaseType == null) yield break;
                        operand = compiler.MemberType(declared.BaseType, operand);
                    }
                    if (DeclarationOf(operand) is TypeBuilder || operand.IsGenericParameter) yield break;
                    foreach (var m in operand.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy))
                        if (m.IsSpecialName && m.Name == name && m.ReturnType == boolean && !m.ContainsGenericParameters)
                            yield return new(m, m.GetParameters().Select(p => p.ParameterType).ToArray());
                }
                var candidates = new[] { left.Type, right.Type }.Distinct().SelectMany(Operators)
                    .DistinctBy(m => (m.Method, m.ConstructedOwner));
                var selected = SelectOverload(candidates, [left.Type, right.Type], b, name);
                if (selected != null)
                {
                    ValueCode[] operands = [left, right];
                    ConvertArguments(operands, selected.Parameters, [b.Left, b.Right], selected.Method);
                    return new(boolean, () =>
                    {
                        operands[0].Emit();
                        operands[1].Emit();
                        var target = (MethodInfo)selected.Method;
                        il.Emit(OpCodes.Call, selected.ConstructedOwner == null ? ReferenceMethod.ForEmit(target) : ProjectedMethod(target, selected.ConstructedOwner));
                    });
                }
                bool comparable = IsReference(left.Type) && IsReference(right.Type) &&
                    (Compatible(left.Type, right.Type) || Compatible(right.Type, left.Type));
                if (comparable || left.Type == right.Type && (left.Type == boolean || compiler.enums.ContainsKey(left.Type) || left.Type.IsEnum))
                    return new(boolean, () => { left.Emit(); right.Emit(); EmitPrimitiveOperator(b); });
            }
            throw Unsupported(b);
        }

        private bool IsArithmeticType(Type type) => type.Assembly == Int.Assembly && type.Namespace == "System" &&
            type.Name is "Int32" or "UInt32" or "Int64" or "UInt64" or "Single" or "Double";

        private void ValidateNumericOperator(BinaryExpr b, Type type)
        {
            if (!IsArithmeticType(type)) throw Unsupported(b);
            if (type.Name is "Single" or "Double" && b.Op is
                (>= BinaryOp.BitAnd and <= BinaryOp.Shr) or BinaryOp.AndAssign or BinaryOp.OrAssign or
                BinaryOp.XorAssign or BinaryOp.ShlAssign or BinaryOp.ShrAssign)
                throw Error(b, "Bitwise and shift operators require integer operands.");
        }

        private void EmitStringOperator(BinaryOp op)
        {
            var text = compiler.Builtin("String");
            string name = op switch
            {
                BinaryOp.Add => "Concat",
                BinaryOp.Eq => "op_Equality",
                BinaryOp.Neq => "op_Inequality",
                _ => throw new ArgumentOutOfRangeException(nameof(op))
            };
            il.Emit(OpCodes.Call, text.GetMethod(name, [text, text])!);
        }

        private void EmitPrimitiveOperator(BinaryExpr b, Type? type = null)
        {
            bool unsigned = type?.Name is "UInt32" or "UInt64";
            bool floating = type?.Name is "Single" or "Double";
            var op = b.Op switch
            {
                BinaryOp.Add or BinaryOp.AddAssign => OpCodes.Add,
                BinaryOp.Sub or BinaryOp.SubAssign => OpCodes.Sub,
                BinaryOp.Mul or BinaryOp.MulAssign => OpCodes.Mul,
                BinaryOp.Div or BinaryOp.DivAssign => unsigned ? OpCodes.Div_Un : OpCodes.Div,
                BinaryOp.Mod or BinaryOp.ModAssign => unsigned ? OpCodes.Rem_Un : OpCodes.Rem,
                BinaryOp.BitAnd or BinaryOp.AndAssign => OpCodes.And,
                BinaryOp.BitOr or BinaryOp.OrAssign => OpCodes.Or,
                BinaryOp.BitXor or BinaryOp.XorAssign => OpCodes.Xor,
                BinaryOp.Shl or BinaryOp.ShlAssign => OpCodes.Shl,
                BinaryOp.Shr or BinaryOp.ShrAssign => unsigned ? OpCodes.Shr_Un : OpCodes.Shr,
                BinaryOp.Eq or BinaryOp.Neq => OpCodes.Ceq,
                BinaryOp.Lt or BinaryOp.Ge => unsigned || floating && b.Op == BinaryOp.Ge ? OpCodes.Clt_Un : OpCodes.Clt,
                BinaryOp.Gt or BinaryOp.Le => unsigned || floating && b.Op == BinaryOp.Le ? OpCodes.Cgt_Un : OpCodes.Cgt,
                _ => throw Unsupported(b)
            };
            if (op == OpCodes.Shl || op == OpCodes.Shr || op == OpCodes.Shr_Un)
            {
                il.Emit(OpCodes.Ldc_I4, type?.Name is "Int64" or "UInt64" ? 63 : 31);
                il.Emit(OpCodes.And);
            }
            il.Emit(op);
            if (b.Op is BinaryOp.Neq or BinaryOp.Le or BinaryOp.Ge)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
            }
        }

        private ValueCode CallArgument(AstExpr expr)
        {
            if (expr is LambdaFuncExpr) return new(typeof(LambdaFuncExpr), () => throw Unsupported(expr));
            if (expr is NullExpr) return new(typeof(NullExpr), () => il.Emit(OpCodes.Ldnull));
            if (expr is not ByRefArgumentExpr argument) return Bind(expr);
            // A writable alias can change again before the call. Check its declared contract.
            if (argument.Target is AstIdent variable) knownNonNull.Remove(variable.Name);
            var value = Bind(argument.Target);
            if (value.WritableAddress == null)
                throw Error(argument, "A ref or out argument requires a writable storage location.");
            return new(value.Type.MakeByRefType(), value.WritableAddress, Flags: value.Flags, WriteFlags: value.WriteFlags);
        }

        private sealed record Candidate(MethodBase Method, Type[] Parameters, Type[]? TypeArguments = null, Type? Result = null, Type? ConstructedOwner = null);

        private bool MatchesArity(Candidate candidate, int supplied)
        {
            if (candidate.Parameters.Length == supplied) return true;
            if (candidate.Parameters.Length < supplied) return false;
            if (candidate.Method is MethodBuilder or ConstructorBuilder)
                return compiler.signatures.TryGetValue(candidate.Method, out var function) && function.Args[supplied].InitExpr != null;
            return candidate.Method.GetParameters().Skip(supplied).All(p => p.IsOptional && !p.ParameterType.IsByRef && p.HasDefaultValue);
        }

        private ValueCode[] AppendDefaults(ValueCode[] supplied, Candidate candidate, AstNode location, IReadOnlyList<AstExpr> arguments)
        {
            if (supplied.Length == candidate.Parameters.Length) return supplied;
            if (candidate.Method is MethodBuilder or ConstructorBuilder)
            {
                var function = compiler.signatures[candidate.Method];
                return [.. supplied, .. function.Args.Skip(supplied.Length).Select((p, i) =>
                {
                    var type = candidate.Parameters[i + supplied.Length];
                    var attrs = p.Attributes.Select(a => (compiler.attributeTypes[a].FullName, (a.Arguments.FirstOrDefault() as StringLiteralExpr)?.Value));
                    var value = CallerInfo(type, attrs, name => function.Args.FindIndex(arg => arg.Name == name), arguments, location);
                    return BindDefault(type, location, value ?? compiler.parameterDefaults[p]);
                })];
            }
            var parameters = candidate.Method.GetParameters();
            return [.. supplied, .. parameters.Skip(supplied.Length).Select(p =>
            {
                var attrs = p.GetCustomAttributesData().Select(a => (a.AttributeType.FullName, a.ConstructorArguments.FirstOrDefault().Value as string));
                var value = CallerInfo(p.ParameterType, attrs, name => Array.FindIndex(parameters, arg => arg.Name == name), arguments, location);
                return BindDefault(p.ParameterType, location, value ?? p.RawDefaultValue);
            })];
        }

        private object? CallerInfo(Type type, IEnumerable<(string? Name, string? Argument)> attributes,
            Func<string, int> parameterIndex, IReadOnlyList<AstExpr> arguments, AstNode call)
        {
            var loc = call.Location;
            var attrs = attributes.ToArray();
            bool Has(string name) => attrs.Any(a => a.Name == "System.Runtime.CompilerServices." + name);
            if (Has("CallerLineNumberAttribute") && CanPass(Int, type)) return loc.Line;
            if (!CanPass(compiler.Builtin("String"), type)) return null;
            if (Has("CallerFilePathAttribute") && loc.File != null) return Path.GetFullPath(loc.Path);
            if (Has("CallerMemberNameAttribute")) return CallerName;
            var capture = attrs.FirstOrDefault(a => a.Name == "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute");
            if (capture.Argument == null) return null;
            int index = parameterIndex(capture.Argument);
            if (index < 0 || index >= arguments.Count) return null;
            var argument = arguments[index];
            return argument.SourceRange is {} range && argument.Location.File is {} file ? file.Content[range] : null;
        }

        private ValueCode BindDefault(Type target, AstNode location, object? raw)
        {
            if (raw == null)
            {
                if (!target.IsValueType && !target.IsGenericParameter) return new(target, () => il.Emit(OpCodes.Ldnull), Flags: [2]);
                return new(target, () =>
                {
                    var local = il.DeclareLocal(target);
                    il.Emit(OpCodes.Ldloca, local);
                    il.Emit(OpCodes.Initobj, target);
                    il.Emit(OpCodes.Ldloc, local);
                });
            }
            var type = NullableElement(target) ?? target;
            if (compiler.EnumUnderlying(type) != null) return ConvertValue(new(type, () => EmitConstant(raw, location)), target, location);
            var source = compiler.Builtin(raw.GetType().Name);
            var constant = new ValueCode(source, () => EmitConstant(raw, location), Flags: raw is string ? [1] : null);
            return ConvertValue(constant, target, location);
        }

        private Dictionary<int, byte[]> InferredMethodFlags(Type[] formal, ValueCode[] args, Type[] parameters)
        {
            var inferred = new Dictionary<int, byte[]>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Type == typeof(LambdaFuncExpr) || args[i].Type == typeof(NullExpr)) continue;
                var shape = parameters[i];
                var flags = ContainerFlags(args[i].Type, args[i].Flags, shape);
                if (flags != null || AnnotationCount(shape) == 0) Visit(formal[i], shape, flags ?? []);
            }
            return inferred;

            void Visit(Type pattern, Type actual, byte[] flags)
            {
                if (pattern.IsGenericMethodParameter)
                {
                    int slot = pattern.GenericParameterPosition;
                    if (!inferred.TryGetValue(slot, out var existing)) inferred[slot] = (byte[])flags.Clone();
                    else for (int i = 0; i < Math.Min(existing.Length, flags.Length); i++)
                        if (flags[i] != 1) existing[i] = flags[i];
                }
                else if (pattern.IsArray && actual.IsArray)
                    Visit(pattern.GetElementType()!, actual.GetElementType()!, flags.Skip(1).ToArray());
                else if (pattern.IsConstructedGenericType && actual.IsConstructedGenericType)
                {
                    int offset = NullableElement(actual) == null ? 1 : 0;
                    foreach (var (p, t) in pattern.GetGenericArguments().Zip(actual.GetGenericArguments()))
                    {
                        int count = AnnotationCount(t);
                        if (offset + count > flags.Length) break;
                        Visit(p, t, flags[offset..(offset + count)]);
                        offset += count;
                    }
                }
            }
        }

        private void ConvertArguments(ValueCode[] args, Type[] parameters, IReadOnlyList<AstExpr> expressions, MethodBase? target = null, IReadOnlyList<AstTypeNode>? explicitTypes = null, Type? instance = null, byte[]? instanceFlags = null, Dictionary<int, byte[]>? inferredFlags = null, Type[]? openTypes = null)
        {
            var declaration = target == null ? null : compiler.signatures.GetValueOrDefault(target);
            var external = target is null or MethodBuilder or ConstructorBuilder ? null : target.GetParameters();
            var openParameters = external != null && explicitTypes is { Count: > 0 } && target is MethodInfo { IsGenericMethod: true } generic
                ? generic.GetGenericMethodDefinition().GetParameters() : null;
            Type[]? formalTypes = null;
            if (target != null && (instance?.IsConstructedGenericType == true && instanceFlags != null ||
                target.IsGenericMethod && parameters.Any(t => t.IsByRef)))
            {
                if (declaration != null)
                {
                    var owner = compiler.types[target.DeclaringType!.FullName!];
                    formalTypes = target is ConstructorBuilder ? owner.Constructors.First(c => c.Builder == target).Parameters
                        : owner.Methods.First(m => m.Builder == target).Parameters;
                }
                else if (external != null && target.DeclaringType?.IsConstructedGenericType == true)
                {
                    var open = (MethodBase)target.DeclaringType.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(target);
                    formalTypes = open.GetParameters().Select(p => p.ParameterType).ToArray();
                }
                else if (target is MethodInfo { IsGenericMethod: true } externalMethod)
                    formalTypes = externalMethod.GetGenericMethodDefinition().GetParameters().Select(p => p.ParameterType).ToArray();
            }
            for (int i = 0; i < args.Length; i++)
            {
                var flags = openParameters == null ? null : MethodArgumentFlags(openParameters[i], explicitTypes!);
                if (inferredFlags != null && target is MethodInfo inferredMethod && target is not MethodBuilder)
                    flags = ProjectFlags(inferredMethod.GetGenericMethodDefinition().GetParameters()[i],
                        t => t.IsGenericMethodParameter ? inferredFlags.GetValueOrDefault(t.GenericParameterPosition) : null);
                if (declaration != null)
                {
                    flags = compiler.Flags(declaration.Args[i].Type);
                    if (openTypes != null && !openTypes[i].IsByRef)
                        flags = DeclaredMethodFlags(openTypes[i], flags, explicitTypes, inferredFlags, instance, instanceFlags);
                }
                if (formalTypes != null && !target!.IsStatic && (declaration == null || openTypes == null || openTypes[i].IsByRef)) flags = MemberFlags(formalTypes[i], flags, instance, instanceFlags);
                if (expressions[i] is ByRefArgumentExpr { Target: AstIdent variable }) knownNonNull.Remove(variable.Name);
                if (expressions[i] is LambdaFuncExpr lambda)
                {
                    args[i] = BindLambda(lambda, parameters[i], flags);
                    continue;
                }
                if (parameters[i].IsByRef && expressions[i] is ByRefArgumentExpr reference)
                {
                    var parameter = external?[i];
                    flags ??= parameter == null ? null : ProjectFlags(parameter, _ => null);
                    if (formalTypes?[i].GetElementType() is {} element && target?.IsGenericMethod == true)
                    {
                        flags = ProjectFlags(element, flags, variable =>
                        {
                            if (!variable.IsGenericMethodParameter) return null;
                            if (explicitTypes is { Count: > 0 }) return compiler.Flags(explicitTypes[variable.GenericParameterPosition]);
                            // Direct occurrences of the same inferred parameter share a contract.
                            for (int k = 0; k < args.Length; k++)
                                if ((formalTypes[k].IsByRef ? formalTypes[k].GetElementType() : formalTypes[k]) == variable && args[k].Flags != null)
                                    return args[k].Flags;
                            return null;
                        });
                    }
                    CheckReferenceArgument(reference, args[i], flags, parameters[i].GetElementType()!, parameter);
                    continue;
                }
                if (parameters[i].IsArray || parameters[i].IsConstructedGenericType)
                {
                    var containerFlags = flags ??
                        (external == null ? null : ProjectFlags(external[i], _ => null));
                    CheckContainerAnnotations(args[i], parameters[i], containerFlags, expressions[i]);
                }
                if (args[i].Type == parameters[i] && args[i].Flags is not [0 or 2, ..]) continue;
                bool nullArgument = expressions[i] is NullExpr;
                bool acceptsNull = declaration != null ? flags is [2, ..] : external != null && !parameters[i].IsValueType &&
                    (nullArgument || args[i].Flags is [0 or 2, ..] || NullableElement(args[i].Type) != null) && AcceptsNull(external[i], flags?.FirstOrDefault());
                if (nullArgument)
                    args[i] = BindForTarget(expressions[i], parameters[i], acceptsNull ? [2] : null);
                else args[i] = ConvertValue(args[i], parameters[i], expressions[i], acceptsNull);
            }
        }

        private void CheckReferenceArgument(ByRefArgumentExpr argument, ValueCode address, byte[]? contract, Type element, ParameterInfo? parameter)
        {
            var storage = address.Flags;
            if (storage is not { Length: > 0 }) return;
            bool nestedMismatch = contract != null && storage.Skip(1).Zip(contract.Skip(1))
                .Any(pair => (pair.First == 1) != (pair.Second == 1));
            byte output = contract?.FirstOrDefault() ?? 0;
            bool inputRequiresValue = output == 1;
            if (parameter != null)
            {
                inputRequiresValue = !AcceptsNull(parameter, output);
                foreach (var attribute in parameter.GetCustomAttributesData())
                {
                    switch (attribute.AttributeType.FullName)
                    {
                        case "System.Diagnostics.CodeAnalysis.NotNullAttribute": output = 1; break;
                        case "System.Diagnostics.CodeAnalysis.MaybeNullAttribute":
                        case "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute": output = 2; break;
                    }
                }
            }
            bool rootMismatch = !element.IsValueType &&
                ((address.WriteFlags ?? storage)[0] == 1 && output != 1 || !argument.IsOut && storage[0] != 1 && inputRequiresValue);
            if (nestedMismatch || rootMismatch)
                ReportNull(argument, $"Nullability of {(argument.IsOut ? "out" : "ref")} argument is incompatible with the parameter contract.");
        }

        private void ApplyParameterPostconditions(CallExpr call, MethodInfo target, IReadOnlyList<AstExpr> arguments)
        {
            var parameters = target.GetParameters();
            for (int i = 0; i < arguments.Count; i++)
            {
                var argument = arguments[i];
                var identifier = argument is ByRefArgumentExpr reference ? reference.Target as AstIdent : argument as AstIdent;
                if (identifier == null || !CanNarrow(identifier.Name)) continue;

                var postconditions = parameters[i].GetCustomAttributesData().Where(a => a.AttributeType.FullName is
                    "System.Diagnostics.CodeAnalysis.NotNullAttribute" or "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute").ToArray();
                if (postconditions.Length == 0) continue;
                // A by-value contract concerns the value at argument evaluation time.
                // Later argument evaluation or a writable alias can replace the caller's variable.
                bool unstable = false;
                for (int j = 0; j < arguments.Count; j++)
                {
                    if (j == i) continue;
                    var other = arguments[j];
                    if (other is ByRefArgumentExpr { Target: AstIdent alias })
                        unstable |= alias.Name == identifier.Name;
                    else if (argument is AstIdent && j > i && other is not
                        (AstIdent or StringLiteralExpr or NumberLiteralExpr or CharLiteralExpr or BoolLiteralExpr or NullExpr))
                        unstable = true;
                }
                if (unstable) continue;
                foreach (var attribute in postconditions)
                {
                    if (attribute.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.NotNullAttribute")
                        knownNonNull.Add(identifier.Name);
                    if (attribute.AttributeType.FullName != "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute" ||
                        attribute.ConstructorArguments is not [{ Value: bool result }]) continue;
                    if (!branchFacts.TryGetValue((call, result), out var facts))
                        branchFacts[(call, result)] = facts = [];
                    facts.Add(identifier.Name);
                }
            }
        }

        internal static byte[]? AttributeFlags(IEnumerable<CustomAttributeData> attributes, string name)
        {
            var attr = attributes.FirstOrDefault(a => a.AttributeType.FullName == "System.Runtime.CompilerServices." + name);
            return attr?.ConstructorArguments[0].Value switch
            {
                byte flag => [flag],
                IList<CustomAttributeTypedArgument> flags => flags.Select(a => (byte)a.Value!).ToArray(),
                _ => null
            };
        }

        internal static byte[]? ContextFlags(MemberInfo member)
        {
            var flags = AttributeFlags(member.GetCustomAttributesData(), "NullableContextAttribute");
            for (var type = member.DeclaringType; type != null && flags == null; type = type.DeclaringType)
                flags = AttributeFlags(type.GetCustomAttributesData(), "NullableContextAttribute");
            return flags;
        }

        private static byte? NullableFlag(ParameterInfo parameter) =>
            (AttributeFlags(parameter.GetCustomAttributesData(), "NullableAttribute") ?? ContextFlags(parameter.Member))?.FirstOrDefault();

        private byte[]? DeclaredMethodFlags(Type signature, byte[]? flags, IReadOnlyList<AstTypeNode>? arguments, Dictionary<int, byte[]>? inferred, Type? receiver, byte[]? receiverFlags) =>
            MemberFlags(signature, flags, receiver, receiverFlags, variable =>
                arguments is { Count: > 0 } ? compiler.Flags(arguments[variable.GenericParameterPosition]) :
                inferred?.GetValueOrDefault(variable.GenericParameterPosition));

        private byte[] MethodArgumentFlags(ParameterInfo openParameter, IReadOnlyList<AstTypeNode> arguments) =>
            ProjectFlags(openParameter, t => t.IsGenericMethodParameter ? compiler.Flags(arguments[t.GenericParameterPosition]) : null);

        private byte[] ProjectFlags(ParameterInfo parameter, Func<Type, byte[]?> substitution)
        {
            var metadata = AttributeFlags(parameter.GetCustomAttributesData(), "NullableAttribute") ?? ContextFlags(parameter.Member);
            return ProjectFlags(parameter.ParameterType, metadata, substitution);
        }

        internal static byte[] ProjectFlags(Type signature, byte[]? metadata, Func<Type, byte[]?> substitution)
        {
            var flags = new List<byte>();
            int cursor = 0;
            void Visit(Type type)
            {
                if (type.IsByRef) { Visit(type.GetElementType()!); return; }
                if (type.IsGenericType && type.GetGenericTypeDefinition().FullName == "System.Nullable`1") { Visit(type.GetGenericArguments()[0]); return; }
                if (type.IsValueType && !type.IsGenericType && !type.IsGenericParameter) return;
                byte annotation = metadata is [var scalar] ? scalar : metadata?.ElementAtOrDefault(cursor) ?? 0;
                cursor++;
                if (type.IsGenericParameter && substitution(type) is {} replacement)
                {
                    if (replacement.Length > 0)
                    {
                        flags.Add(annotation == 2 && replacement[0] != 0 ? (byte)2 : replacement[0]);
                        flags.AddRange(replacement.Skip(1));
                    }
                    return;
                }
                flags.Add(type.IsValueType ? (byte)0 : annotation);
                if (type.IsArray) Visit(type.GetElementType()!);
                else if (type.IsGenericType)
                    foreach (var argument in type.GetGenericArguments()) Visit(argument);
            }
            Visit(signature);
            return flags.ToArray();
        }

        private Storage WithMemberNullability(Storage storage, MemberInfo member, ValueCode? receiver = null)
        {
            if (storage.Type.IsValueType) return storage;
            var attributes = member.GetCustomAttributesData();
            var property = member as PropertyInfo;
            var flags = AttributeFlags(attributes, "NullableAttribute");
            Type? signature = null;
            if (receiver?.Flags != null && receiver.Type == member.DeclaringType && receiver.Type.IsConstructedGenericType)
            {
                var definition = receiver.Type.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(member);
                signature = definition is PropertyInfo p ? p.PropertyType : ((FieldInfo)definition).FieldType;
            }

            byte[] DirectionFlags(ParameterInfo? accessor, bool write)
            {
                var annotations = accessor?.GetCustomAttributesData() ?? [];
                var declared = AttributeFlags(annotations, "NullableAttribute") ?? flags ?? ContextFlags(accessor?.Member ?? member);
                var result = signature == null ? null : MemberFlags(signature, declared, receiver!.Type, receiver.Flags);
                if (result == declared || result == null) result = ProjectFlags(storage.Type, declared, _ => null);
                byte root = result.FirstOrDefault();
                foreach (var attribute in attributes.Concat(annotations))
                {
                    switch (attribute.AttributeType.FullName)
                    {
                        case "System.Diagnostics.CodeAnalysis.AllowNullAttribute" when write:
                        case "System.Diagnostics.CodeAnalysis.MaybeNullAttribute" when !write: root = 2; break;
                        case "System.Diagnostics.CodeAnalysis.DisallowNullAttribute" when write:
                        case "System.Diagnostics.CodeAnalysis.NotNullAttribute" when !write: root = 1; break;
                    }
                }
                if (write && root == 0) root = 2;
                return [root, .. result.Skip(1)];
            }
            return storage with { Flags = DirectionFlags(property?.GetMethod?.ReturnParameter, false),
                WriteFlags = DirectionFlags(property?.SetMethod?.GetParameters().LastOrDefault(), true) };
        }

        private static bool AcceptsNull(ParameterInfo parameter, byte? flag = null)
        {
            var attrs = parameter.GetCustomAttributesData();
            if (attrs.Any(a => a.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.AllowNullAttribute")) return true;
            if (attrs.Any(a => a.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.DisallowNullAttribute")) return false;
            return (flag ?? NullableFlag(parameter)) != 1;
        }

        private static bool ModesMatch(ParameterInfo[] parameters, IReadOnlyList<AstExpr> args)
        {
            if (parameters.Length < args.Count) return false;
            for (int i = 0; i < args.Count; i++)
                if (args[i] is ByRefArgumentExpr a && (parameters[i].IsIn || parameters[i].IsOut != a.IsOut))
                    return false;
            return true;
        }

        private bool CanPass(Type from, Type to)
        {
            if (from == typeof(LambdaFuncExpr)) return to.BaseType == compiler.Builtin("MulticastDelegate");
            if (from == typeof(NullExpr)) return !to.IsByRef && !to.IsPointer && (!to.IsValueType || NullableElement(to) != null);
            if (from.IsByRef || to.IsByRef) return from.IsByRef && to.IsByRef && from.GetElementType() == to.GetElementType();
            if (Compatible(from, to) || CanBox(from, to)) return true;
            return NumericConversion.TryBind(from, NullableElement(to) ?? to, Int.Assembly, out _) ||
                NullableElement(to) == from;
        }

        private Candidate? SelectOverload(IEnumerable<Candidate> methods, Type[] actual, AstNode call, string name, IReadOnlyList<AstExpr>? expressions = null)
        {
            expressions ??= call switch { CallExpr c => c.CallArgs, NewExpr n => n.Arguments, _ => null };
            bool AcceptsArgument(Type from, Type to, int index)
            {
                if (!CanPass(from, to)) return false;
                if (from != typeof(LambdaFuncExpr) || expressions?[index] is not LambdaFuncExpr { Function: {} f }) return true;
                var parameters = to.GetMethod("Invoke")!.GetParameters();
                return parameters.Length == f.Args.Count && parameters.Select((p, i) =>
                    LambdaParameterMatches(f.Args[i], p, to)).All(ok => ok);
            }
            var applicable = methods.Where(m => MatchesArity(m, actual.Length) &&
                actual.Select((t, i) => AcceptsArgument(t, m.Parameters[i], i)).All(ok => ok)).ToArray();
            if (applicable.Length < 2) return applicable.SingleOrDefault();
            for (int i = 0; i < actual.Length; i++)
            {
                if (expressions?[i] is not LambdaFuncExpr lambda) continue;
                var targets = applicable.Select(m => m.Parameters[i]).Distinct().ToArray();
                if (targets.Length < 2) continue;
                var valid = targets.Where(target =>
                {
                    try { BindLambda(lambda, target, probeOnly: true); return true; }
                    catch (BindingError) { return false; }
                }).ToHashSet();
                applicable = applicable.Where(m => valid.Contains(m.Parameters[i])).ToArray();
            }
            if (applicable.Length < 2) return applicable.SingleOrDefault();
            bool Better(Candidate first, Candidate second)
            {
                bool strict = false;
                for (int i = 0; i < actual.Length; i++)
                {
                    var a = first.Parameters[i];
                    var b = second.Parameters[i];
                    if (a == b) continue;
                    if (expressions?[i] is LambdaFuncExpr lambda && ExactLambdaResult(lambda, a, b) is {} preferFirst)
                    {
                        if (!preferFirst) return false;
                        strict = true;
                        continue;
                    }
                    if (a != actual[i] && (b == actual[i] || !CanPass(a, b) || CanPass(b, a))) return false;
                    strict = true;
                }
                if (strict) return true;
                if (first.Parameters.Length == actual.Length && second.Parameters.Length != actual.Length) return true;
                return !first.Method.IsGenericMethod && second.Method.IsGenericMethod &&
                    first.Parameters.SequenceEqual(second.Parameters);
            }
            var winner = applicable.FirstOrDefault(m => applicable.All(other => ReferenceEquals(m, other) || Better(m, other)));
            if (winner != null) return winner;
            var descriptions = applicable.Select(m => $"{m.Method.DeclaringType}.{name}({string.Join(", ", m.Parameters.Select(t => t.ToString()))})");
            throw Error(call, $"Ambiguous call to {name}: {string.Join("; ", descriptions)}.");
        }

        private bool? ExactLambdaResult(LambdaFuncExpr lambda, Type first, Type second)
        {
            var a = first.GetMethod("Invoke")!;
            var b = second.GetMethod("Invoke")!;
            var firstResult = compiler.MemberType(a.ReturnType, first);
            var secondResult = compiler.MemberType(b.ReturnType, second);
            if (firstResult == secondResult || !a.GetParameters().Select(p => compiler.MemberType(p.ParameterType, first))
                .SequenceEqual(b.GetParameters().Select(p => compiler.MemberType(p.ParameterType, second)))) return null;
            var inferred = InferLambdaResult(lambda, first);
            if (inferred == firstResult) return true;
            if (inferred == secondResult) return false;
            return null;
        }

        private void EmitReceiver(ValueCode receiver)
        {
            if (!receiver.Type.IsValueType && !receiver.Type.IsGenericParameter) receiver.Emit();
            else if (receiver.WritableAddress != null) receiver.WritableAddress();
            else
            {
                var temporary = il.DeclareLocal(receiver.Type);
                receiver.Emit();
                il.Emit(OpCodes.Stloc, temporary);
                il.Emit(OpCodes.Ldloca, temporary);
            }
        }

        private void EmitInstanceCall(Type receiver, MethodInfo method, AstNode? baseAccess = null, Type? declaringType = null)
        {
            if (baseAccess != null && method.IsAbstract) throw Error(baseAccess, $"Abstract base member {method.Name} has no implementation.");
            var operand = ProjectedMethod(method, declaringType ?? receiver);
            if (baseAccess != null || receiver.IsValueType && method.DeclaringType == receiver)
                il.Emit(OpCodes.Call, operand);
            else
            {
                if (receiver.IsValueType || receiver.IsGenericParameter) il.Emit(OpCodes.Constrained, receiver);
                il.Emit(OpCodes.Callvirt, operand);
            }
        }

        private Candidate? BindDeclaredMethod(Method m, Type[] explicitTypes, Type[] signature, IReadOnlyList<AstExpr> arguments, out string? constraintFailure)
        {
            constraintFailure = null;
            if (m.Parameters.Length < signature.Length || !m.Node.Args.Take(signature.Length).Select(a => a.ParameterMode)
                .SequenceEqual(arguments.Select(ArgumentMode))) return null;
            if (m.Node.GenericParams.Count == 0) return explicitTypes.Length == 0 ? new(m.Builder, m.Parameters) : null;
            var variables = m.Builder.GetGenericArguments();
            var inferred = explicitTypes.Length == 0 ? new Type[variables.Length] : explicitTypes;
            if (inferred.Length != variables.Length) return null;
            bool Infer(Type pattern, Type actual)
            {
                if (pattern.IsGenericMethodParameter)
                {
                    int index = pattern.GenericParameterPosition;
                    if (inferred[index] != null) return inferred[index] == actual;
                    inferred[index] = actual;
                    return true;
                }
                if (NullableElement(pattern) is {} underlying)
                    return Infer(underlying, NullableElement(actual) ?? actual);
                if (pattern.IsConstructedGenericType && pattern.ContainsGenericParameters)
                {
                    var matches = compiler.GenericShapes(actual, pattern.GetGenericTypeDefinition()).Distinct().ToArray();
                    return matches.Length == 1 && pattern.GetGenericArguments().Zip(matches[0].GetGenericArguments())
                        .All(pair => Infer(pair.First, pair.Second));
                }
                return !pattern.HasElementType || actual.HasElementType && Infer(pattern.GetElementType()!, actual.GetElementType()!);
            }
            for (int i = 0; explicitTypes.Length == 0 && i < signature.Length; i++)
                if (signature[i] != typeof(NullExpr) && signature[i] != typeof(LambdaFuncExpr) && !Infer(m.Parameters[i], signature[i])) return null;
            if (inferred.Any(t => t == null)) return null;
            for (int i = 0; i < variables.Length; i++)
            {
                var arg = inferred[i];
                if (arg == null || arg == Void || arg.IsByRef || arg.IsPointer ||
                    DeclarationOf(arg) is not TypeBuilder && !arg.IsGenericParameter && arg.IsByRefLike) return null;
                if (!compiler.SatisfiesTypeKind(arg, variables[i].GenericParameterAttributes))
                {
                    string kind = variables[i].GenericParameterAttributes.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint) ? "class" : "struct";
                    constraintFailure = $"Type argument {arg.Name} for {m.Node.Name} must satisfy {kind}.";
                    return null;
                }
                if (variables[i].GenericParameterAttributes.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint) &&
                    !compiler.HasPublicDefaultConstructor(arg))
                {
                    constraintFailure = $"Type argument {arg.Name} for {m.Node.Name} must satisfy new(): a non-abstract type with a public parameterless constructor.";
                    return null;
                }
                if (compiler.methodConstraints.TryGetValue(variables[i], out var bound))
                {
                    bound = SubstituteParameter(bound, inferred);
                    if (!Compatible(arg, bound) && !CanBox(arg, bound)) return null;
                }
            }
            return new(m.Builder, m.Parameters.Select(t => SubstituteParameter(t, inferred)).ToArray(), inferred, SubstituteParameter(m.Builder.ReturnType, inferred));
        }

        private Type SubstituteParameter(Type type, Type[] arguments)
        {
            if (type.IsGenericMethodParameter) return arguments[type.GenericParameterPosition];
            if (type.IsConstructedGenericType && type.ContainsGenericParameters)
                return compiler.Construct(type.GetGenericTypeDefinition(), type.GetGenericArguments().Select(t => SubstituteParameter(t, arguments)).ToArray());
            if (!type.HasElementType) return type;
            var element = SubstituteParameter(type.GetElementType()!, arguments);
            if (element == type.GetElementType()) return type;
            return type.IsByRef ? element.MakeByRefType() : type.IsSZArray ? element.MakeArrayType() : element.MakeArrayType(type.GetArrayRank());
        }

        private ValueCode Call(CallExpr c)
        {
            Type type;
            string name;
            string? qualifiedModule = null;
            Action? receiver = null;
            ValueCode? callable = null;
            ValueCode? memberReceiver = null;
            AstExpr? receiverExpression = null;
            if (c.FuncTag is MemberAccessExpr { ObjectExpr: {} obj, IsUnsafeAccess: false } member)
            {
                var named = StaticReceiver(obj);
                if (named != null)
                {
                    type = named;
                    if (StaticMember(type, member) is {} storage) callable = ReadStorage(storage);
                }
                else
                {
                    var value = MemberReceiver(obj);
                    memberReceiver = value;
                    receiverExpression = obj;
                    receiver = () => EmitReceiver(value);
                    type = value.Type.IsGenericParameter ? compiler.methodConstraints.GetValueOrDefault(value.Type) ?? compiler.Builtin("Object") : value.Type;
                    if (InstanceStorage(value, member, checkReceiver: false) is {} storage) callable = ReadStorage(storage);
                }
                name = member.Member;
            }
            else if (c.FuncTag is AstIdent f)
            {
                type = owner.Type;
                if (IdentifierStorage(f) is {} storage) callable = Read(f, storage);
                name = f.Name;
                int boundary = name.LastIndexOf("::", StringComparison.Ordinal);
                if (boundary >= 0)
                {
                    qualifiedModule = name[..boundary].Replace("::", ".");
                    name = name[(boundary + 2)..];
                }
                else if (HasThis) receiver = EmitThis;
            }
            else if (c.FuncTag != null)
            {
                callable = Bind(c.FuncTag);
                type = callable.Type;
                name = "Invoke";
            }
            else throw Unsupported(c);
            if (callable != null)
            {
                CheckReceiver(callable, c.FuncTag!);
                type = callable.Type;
                if (type.BaseType != compiler.Builtin("MulticastDelegate")) throw Error(c, $"Value of type {type} is not callable.");
                name = "Invoke";
                receiver = callable.Emit;
                qualifiedModule = null;
            }
            var explicitTypes = c.TypeArguments.Select(t => compiler.Resolve(t, scope)).ToArray();
            IReadOnlyList<AstExpr> arguments = c.CallArgs;
            var args = arguments.Select(CallArgument).ToArray();
            var signature = args.Select(a => a.Type).ToArray();
            string? constraintFailure = null;
            IEnumerable<Candidate> External(IEnumerable<MethodInfo> methods, bool extension = false)
            {
                foreach (var declaration in methods.Where(m => m.Name == name))
                {
                    bool byRefReceiver = extension && declaration.GetParameters()[0].ParameterType.IsByRef;
                    Type[] input = byRefReceiver ? [signature[0].MakeByRefType(), .. signature.Skip(1)] : signature;
                    var m = compiler.BindGenericMethod(declaration, input, explicitTypes, (i, delegateType) => InferLambdaResult((LambdaFuncExpr)arguments[i], delegateType), out var openArguments, out var failure);
                    if (m == null)
                    {
                        constraintFailure ??= failure;
                        continue;
                    }
                    var ps = m.GetParameters();
                    if (!ModesMatch(ps, arguments)) continue;
                    var parameters = ps.Select(p => openArguments == null ? p.ParameterType : SubstituteParameter(p.ParameterType, openArguments)).ToArray();
                    bool projected = type is ProjectedType && type.GetGenericTypeDefinition() == m.DeclaringType;
                    if (projected) parameters = parameters.Select(t => compiler.MemberType(t, type)).ToArray();
                    if (byRefReceiver)
                    {
                        if (ps[0].IsOut || !ps[0].IsIn && memberReceiver?.WritableAddress == null ||
                            parameters[0].GetElementType() != signature[0]) continue;
                        parameters[0] = signature[0];
                    }
                    else if (extension && !Compatible(signature[0], parameters[0]) && !CanBox(signature[0], parameters[0]))
                        continue;
                    var result = openArguments == null ? m.ReturnType : SubstituteParameter(m.ReturnType, openArguments);
                    yield return new(m, parameters, openArguments, projected ? compiler.MemberType(result, type) : result, projected ? type : null);
                }
            }
            Candidate? DeclaredCandidate(Method m) => BindMember(m, type);
            Candidate? BindMember(Method m, Type declaringType)
            {
                if (declaringType.IsConstructedGenericType && m.Builder.DeclaringType == declaringType.GetGenericTypeDefinition())
                    m = m with { Parameters = m.Parameters.Select(t => compiler.MemberType(t, declaringType)).ToArray() };
                var candidate = BindDeclaredMethod(m, explicitTypes, signature, arguments, out var failure);
                if (candidate != null && declaringType.IsConstructedGenericType && m.Builder.DeclaringType == declaringType.GetGenericTypeDefinition())
                    candidate = candidate with { Result = compiler.MemberType(candidate.Result ?? m.Builder.ReturnType, declaringType), ConstructedOwner = declaringType };
                constraintFailure ??= failure;
                return candidate;
            }
            IEnumerable<Candidate> FromModule(string ns)
            {
                foreach (var moduleName in new[] { Qualify(ns, "Module"), MetadataName(ns, "Module", scope.FileId, true) })
                    if (compiler.types.TryGetValue(moduleName, out var module) && module.IsModule)
                        foreach (var m in module.Methods.Where(m => m.Node.Name == name))
                            if (DeclaredCandidate(m) is {} candidate) yield return candidate;
                foreach (var m in External(compiler.ExternalModuleMethods(ns))) yield return m;
            }
            bool viaBase = receiverExpression is SuperExpr && callable == null;
            var accessType = viaBase ? owner.Type : type;
            Candidate? selected = null;
            if (qualifiedModule == null && callable == null && c.FuncTag is AstIdent && owner.IsModule)
                selected = SelectOverload(FromModule(scope.Namespace), signature, c, name);
            else if (qualifiedModule == null && type is TypeBuilder && compiler.types[type.FullName!].IsModule)
                selected = SelectOverload(compiler.types[type.FullName!].Methods.Where(m => m.Node.Name == name)
                    .Select(DeclaredCandidate).OfType<Candidate>(), signature, c, name);
            else if (qualifiedModule == null && type.IsInterface && receiver != null)
            {
                IEnumerable<Type> bases = compiler.InterfaceBases(type);
                var contracts = new List<Candidate>();
                foreach (var contract in bases.Prepend(type).Distinct())
                {
                    if (DeclarationOf(contract) is TypeBuilder declaration)
                    {
                        contracts.AddRange(compiler.types[declaration.FullName!].Methods.Where(m => m.Node.Name == name)
                            .Select(m => BindMember(m, contract)).OfType<Candidate>());
                    }
                    else contracts.AddRange(External(contract.GetMethods().Where(m => m.IsPublic && !m.IsStatic)));
                }
                // A redeclaration hides its ancestor's matching slot. Unrelated slots can still be ambiguous.
                static Type OwnerOf(Candidate member) => member.ConstructedOwner ?? member.Method.DeclaringType!;
                var visible = contracts.Where(m => !contracts.Any(other => OwnerOf(other) != OwnerOf(m) &&
                    Compatible(OwnerOf(other), OwnerOf(m)) && GenericArity(other.Method) == GenericArity(m.Method) &&
                    SameSignature(other.Parameters, m.Parameters)));
                selected = SelectOverload(visible, signature, c, name);
            }
            else if (qualifiedModule == null && DeclarationOf(type) is TypeBuilder receiverDefinition)
            {
                bool implicitReceiver = c.FuncTag is AstIdent && HasThis;
                var members = new List<Candidate>();
                var declarations = new List<Method>();
                foreach (var d in Hierarchy(type))
                {
                    foreach (var m in d.Methods.Where(m => m.Node.Name == name && !m.Node.Modifier.IsImpl &&
                        (implicitReceiver || m.Builder.IsStatic == (receiver == null)) && Accessible(m.Builder.Attributes & MethodAttributes.MemberAccessMask, d, accessType)))
                    {
                        if (declarations.Any(old => old.Builder.IsStatic == m.Builder.IsStatic &&
                            old.Node.GenericParams.Count == m.Node.GenericParams.Count && SameSignature(old.Parameters, m.Parameters))) continue;
                        declarations.Add(m);
                        if (DeclaredCandidate(m) is {} candidate) members.Add(candidate);
                    }
                }
                var external = ExternalBase(type);
                if (external != type && !compiler.types[receiverDefinition.FullName!].IsModule)
                {
                    var inherited = external.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy |
                        BindingFlags.Public | BindingFlags.NonPublic).Where(m =>
                            (implicitReceiver || m.IsStatic == (receiver == null)) &&
                            CanAccessExternal(accessType, m.IsPublic, m.IsFamily || m.IsFamilyOrAssembly));
                    foreach (var declaration in inherited.Where(m => m.Name == name))
                    {
                        var parameters = declaration.GetParameters().Select(p => p.ParameterType).ToArray();
                        if (!declarations.Any(m => m.Builder.IsStatic == declaration.IsStatic &&
                            m.Node.GenericParams.Count == declaration.GetGenericArguments().Length && SameSignature(m.Parameters, parameters)))
                            members.AddRange(External([declaration]));
                    }
                }
                selected = implicitReceiver
                    ? SelectOverload(members.Where(m => !m.Method.IsStatic), signature, c, name)
                        ?? SelectOverload(members.Where(m => m.Method.IsStatic), signature, c, name)
                    : SelectOverload(members, signature, c, name);
                if (selected?.Method.IsStatic == true) receiver = null;
            }
            else if (qualifiedModule == null)
            {
                var binding = receiver == null ? BindingFlags.Static : BindingFlags.Instance;
                if (viaBase) binding |= BindingFlags.NonPublic;
                var methods = (type.IsArray ? compiler.Builtin("Array") : type).GetMethods(BindingFlags.Public | binding)
                    .Where(m => m.IsPublic || viaBase && (m.IsFamily || m.IsFamilyOrAssembly));
                selected = SelectOverload(External(methods), signature, c, name);
            }
            if (selected == null && callable == null && c.FuncTag is AstIdent)
            {
                selected = SelectOverload(FromModule(qualifiedModule ?? scope.Namespace), signature, c, name);
                if (qualifiedModule == null && selected == null)
                    selected = SelectOverload(scope.Imports.Distinct().SelectMany(FromModule), signature, c, name);
                receiver = null;
            }
            if (memberReceiver != null && receiverExpression != null)
            {
                if (selected != null || callable != null) CheckReceiver(memberReceiver, receiverExpression);
                else if (!viaBase)
                {
                    arguments = [receiverExpression, .. c.CallArgs];
                    args = [memberReceiver, .. args];
                    signature = [memberReceiver.Type, .. signature];
                    var extensions = compiler.ExtensionMethods(scope.Imports.Append(scope.Namespace), name);
                    selected = SelectOverload(External(extensions, extension: true), signature, c, name, arguments);
                    if (selected?.Method.GetParameters()[0].ParameterType is { IsByRef: true } byRef)
                    {
                        selected.Parameters[0] = byRef;
                        if (receiverExpression is AstIdent variable) knownNonNull.Remove(variable.Name);
                        args[0] = new(byRef, memberReceiver.WritableAddress ?? (() =>
                        {
                            var temporary = il.DeclareLocal(memberReceiver.Type);
                            memberReceiver.Emit();
                            il.Emit(OpCodes.Stloc, temporary);
                            il.Emit(OpCodes.Ldloca, temporary);
                        }));
                    }
                    receiver = null;
                }
            }
            var target = (MethodInfo?)selected?.Method;
            if (target == null && constraintFailure != null) throw Error(c, constraintFailure);
            if (target == null && qualifiedModule != null) throw Error(c, $"No matching function {qualifiedModule}::{name}.");
            if (target == null) throw Error(c, $"Unsupported call to {type}.{name}.");
            if (!speculative && target is MethodBuilder { IsStatic: true } invoked && compiler.signatures.TryGetValue(invoked, out var declaredCall))
                compiler.staticCalls[c] = (compiler.types[invoked.DeclaringType!.FullName!], declaredCall);
            if ((method?.Builder is ConstructorBuilder || method == null && HasThis) &&
                callable == null && receiver != null && (receiverExpression is ThisExpr || c.FuncTag is AstIdent) &&
                target.IsVirtual && !target.IsFinal && !owner.Type.IsSealed)
                throw Error(c, $"Cannot dispatch to overridable method {name} on this during construction.");
            if (!speculative && (method?.Builder is ConstructorBuilder || method == null && HasThis) &&
                callable == null && (receiverExpression is ThisExpr or SuperExpr || receiver != null && c.FuncTag is AstIdent))
                compiler.constructorReceiverCalls.Add(c);
            Type[]? openTypes = null;
            if (target.IsGenericMethod)
                openTypes = target is MethodBuilder builder
                    ? compiler.types[builder.DeclaringType!.FullName!].Methods.First(m => m.Builder == builder).Parameters
                    : target.GetGenericMethodDefinition().GetParameters().Select(p => p.ParameterType).ToArray();
            var inferredFlags = openTypes != null && c.TypeArguments.Count == 0
                ? InferredMethodFlags(openTypes, args, selected!.Parameters) : null;
            ConvertArguments(args, selected!.Parameters, arguments, selected.Method, c.TypeArguments, memberReceiver?.Type, memberReceiver?.Flags, inferredFlags, openTypes);
            args = AppendDefaults(args, selected, c, arguments);
            if (target is not MethodBuilder) ApplyParameterPostconditions(c, target, arguments);
            Action? prepare = null;
            int last = LastSuspendingInput(arguments);
            if (receiver != null && last >= 0)
            {
                var receiverType = callable?.Type ?? memberReceiver?.Type ?? owner.Type;
                bool addressReceiver = receiverType.IsValueType || receiverType.IsGenericParameter;
                bool copyReceiver = addressReceiver && memberReceiver is { WritableAddress: null };
                var firstInput = copyReceiver ? memberReceiver! :
                    new ValueCode(addressReceiver ? receiverType.MakeByRefType() : receiverType, receiver);
                ValueCode[] inputs = [firstInput, .. args];
                prepare = StageAsyncInputs(inputs, last + 1);
                receiver = copyReceiver ? () => EmitReceiver(inputs[0]) : inputs[0].Emit;
                args = inputs[1..];
            }
            else if (last > 0) prepare = StageAsyncInputs(args, last);
            void EmitCall()
            {
                prepare?.Invoke();
                receiver?.Invoke();
                foreach (var a in args) a.Emit();
                if (selected.TypeArguments != null)
                {
                    if (receiver != null && memberReceiver?.Type.IsGenericParameter == true) il.Emit(OpCodes.Constrained, memberReceiver.Type);
                    il.Emit(receiver == null || viaBase || type.IsValueType && target.DeclaringType == DeclarationOf(type) ? OpCodes.Call : OpCodes.Callvirt, target is MethodBuilder ? ProjectedMethod(target, selected.ConstructedOwner ?? type).MakeGenericMethod(selected.TypeArguments) : new ReferenceMethod(target, selected.TypeArguments));
                }
                else if (selected.ConstructedOwner != null)
                {
                    if (memberReceiver?.Type.IsGenericParameter == true) il.Emit(OpCodes.Constrained, memberReceiver.Type);
                    il.Emit(receiver == null || viaBase || type.IsValueType && target.DeclaringType == DeclarationOf(type) ? OpCodes.Call : OpCodes.Callvirt, ProjectedMethod(target, selected.ConstructedOwner));
                }
                else if (receiver == null) il.Emit(OpCodes.Call, ReferenceMethod.ForEmit(target));
                else EmitInstanceCall(memberReceiver?.Type.IsGenericParameter == true && callable == null ? memberReceiver.Type : type, target, viaBase ? c : null);
            }
            if (target.ReturnType.IsByRef) return ReadStorage(ReturnedReference(target, EmitCall, selected.Result));
            byte[]? resultFlags = null;
            if (target is MethodBuilder emittedMethod && compiler.signatures.TryGetValue(emittedMethod, out var signatureNode))
                resultFlags = DeclaredMethodFlags(target.ReturnType, compiler.Flags(signatureNode.ReturnType),
                    c.TypeArguments, inferredFlags, memberReceiver?.Type, memberReceiver?.Flags);
            if (target is not MethodBuilder && (!target.ReturnType.IsValueType || target.ReturnType.IsConstructedGenericType))
            {
                var result = target.ReturnParameter;
                if (c.TypeArguments.Count > 0)
                    resultFlags = MethodArgumentFlags(target.GetGenericMethodDefinition().ReturnParameter, c.TypeArguments);
                if (memberReceiver?.Flags != null && target.DeclaringType?.IsConstructedGenericType == true)
                {
                    var open = (MethodInfo)target.DeclaringType.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(target);
                    resultFlags = MemberFlags(open.ReturnType, resultFlags ?? AttributeFlags(result.GetCustomAttributesData(), "NullableAttribute") ??
                        ContextFlags(target), memberReceiver.Type, memberReceiver.Flags);
                }
                if (inferredFlags != null)
                    resultFlags = ProjectFlags(target.GetGenericMethodDefinition().ReturnParameter,
                        t => t.IsGenericMethodParameter ? inferredFlags.GetValueOrDefault(t.GenericParameterPosition) : null);
                var attributes = result.GetCustomAttributesData();
                byte? flag = attributes.Any(a => a.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.NotNullAttribute") ? (byte)1 :
                    attributes.Any(a => a.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.MaybeNullAttribute") ? (byte)2 : resultFlags?.FirstOrDefault() ?? NullableFlag(result);
                foreach (var attribute in attributes.Where(a => a.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute"))
                {
                    if (attribute.ConstructorArguments is not [{ Value: string parameterName }]) continue;
                    int index = Array.FindIndex(target.GetParameters(), p => p.Name == parameterName);
                    if (index >= 0 && args[index].Flags is [1, ..]) flag = 1;
                }
                resultFlags ??= ProjectFlags(result, _ => null);
                if (flag.HasValue) resultFlags = [flag.Value, .. resultFlags.Skip(1)];
            }
            return new(selected.Result ?? target.ReturnType, EmitCall, Flags: resultFlags);
        }
    }
}
