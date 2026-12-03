using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private sealed record AsyncMachine(TypeBuilder Type, Type Self, FieldBuilder State, FieldBuilder Builder,
        FieldBuilder[] Arguments, FieldBuilder? Receiver)
    {
        public List<Label> ResumePoints { get; } = [];
        public HashSet<AstExpr> SuspendingExpressions { get; } = [];
        public HashSet<LocalBuilder> LiveTemporaries { get; } = [];
        public Dictionary<LocalBuilder, FieldBuilder> Spilled { get; } = [];
    }

    private int asyncMethodCount;

    private bool IsTaskType(Type type)
    {
        var definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
        return definition == Builtin("Threading.Tasks.Task") || definition == Builtin("Threading.Tasks.Task`1") ||
            definition == Builtin("Threading.Tasks.ValueTask") || definition == Builtin("Threading.Tasks.ValueTask`1");
    }

    private static MethodInfo AsyncMember(Type receiver, string name, params Type[] methodArguments)
    {
        var method = receiver.GetMethod(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        if (receiver is ProjectedType || methodArguments.Length > 0)
            return new ReferenceMethod(method, methodArguments.Length == 0 ? null : methodArguments, receiver);
        return ReferenceMethod.ForEmit(method);
    }

    private void EmitAsyncMethod(Definition owner, Method method)
    {
        var node = method.Node;
        var task = method.Builder.ReturnType;
        bool hasResult = task.IsConstructedGenericType;
        if (!IsTaskType(task))
            throw Error(node, "An async function must return Task or Task<T>, ValueTask or ValueTask<T>.");
        if (method.Parameters.Any(t => t.IsByRef || t.IsPointer || !t.IsGenericParameter && DeclarationOf(t) is not TypeBuilder && !t.IsArray && t.IsByRefLike))
            throw Error(node, "Async parameters cannot be ref, out, pointer or stack-only types.");

        var builderName = task.IsValueType ? "Runtime.CompilerServices.AsyncValueTaskMethodBuilder" : "Runtime.CompilerServices.AsyncTaskMethodBuilder";
        Type BuilderFor(Type resultType) => hasResult ? Construct(Builtin(builderName + "`1"), [resultType]) : Builtin(builderName);
        var contract = Builtin("Runtime.CompilerServices.IAsyncStateMachine");
        var declarations = (owner.Class?.GenericParams ?? owner.Struct?.GenericParams ?? []).Concat(node.GenericParams).ToList();
        var name = $"<{node.Name}>d__{asyncMethodCount++}";
        if (node.GenericParams.Count > 0) name += $"`{node.GenericParams.Count}";
        var machine = owner.Type.DefineNestedType(name,
            TypeAttributes.NestedPrivate | TypeAttributes.Sealed, Builtin("Object"), [contract]);
        var frameScope = method.Scope;
        Type callerFrame = machine, self = machine, receiverType = owner.Type;
        var bodyParameters = method.Parameters;
        var callerResult = hasResult ? task.GetGenericArguments()[0] : Builtin("Void");
        var result = callerResult;
        if (declarations.Count > 0)
        {
            var slots = machine.DefineGenericParameters(declarations.Select(p => p.Name).ToArray());
            var callerArguments = declarations.Select(p => method.Scope.TypeParameters![p.Name]).ToArray();
            callerFrame = Construct(machine, callerArguments);
            self = Construct(machine, slots.Cast<Type>().ToArray());
            // Enclosing class slots keep their positions. Method slots become type slots on MoveNext's frame.
            var names = new Dictionary<string, Type>(method.Scope.TypeParameters!);
            int classArity = declarations.Count - node.GenericParams.Count;
            for (int i = classArity; i < slots.Length; i++) names[declarations[i].Name] = slots[i];
            frameScope = frameScope with { TypeParameters = names };
            for (int i = 0; i < slots.Length; i++) ConfigureConstraint(frameScope, declarations[i], slots[i], false);
            if (classArity > 0) receiverType = Construct(owner.Type, callerArguments[..classArity]);
            bodyParameters = ResolveParameterTypes(node, frameScope);
            if (hasResult) result = Resolve(node.ReturnType!, frameScope).GetGenericArguments()[0];
        }
        var builderType = BuilderFor(result);
        var state = machine.DefineField("state", Builtin("Int32"), FieldAttributes.Assembly);
        var builder = machine.DefineField("builder", builderType, FieldAttributes.Assembly);
        var parameters = bodyParameters.Select((t, i) => machine.DefineField($"arg{i}", t, FieldAttributes.Assembly)).ToArray();
        var receiver = method.Builder.IsStatic ? null : machine.DefineField("receiver", receiverType, FieldAttributes.Assembly);
        var ctor = machine.DefineDefaultConstructor(MethodAttributes.Assembly);
        const MethodAttributes implementation = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
        var move = machine.DefineMethod("MoveNext", implementation, Builtin("Void"), []);
        var associate = machine.DefineMethod("SetStateMachine", implementation, Builtin("Void"), [contract]);
        associate.GetILGenerator().Emit(OpCodes.Ret); // A class state machine already has stable object identity.

        var body = new Body(this, owner, frameScope, new(node, method.Builder, bodyParameters, result), move.GetILGenerator());
        body.EmitAsyncBody(new(machine, self, state, builder, parameters, receiver));
        var il = method.Builder.GetILGenerator();
        var frame = il.DeclareLocal(callerFrame);
        FieldInfo CallerField(FieldBuilder field) => callerFrame == machine ? field : TypeBuilder.GetField(callerFrame, field);
        var callerBuilder = BuilderFor(callerResult);
        il.Emit(OpCodes.Newobj, callerFrame == machine ? ctor : TypeBuilder.GetConstructor(callerFrame, ctor));
        il.Emit(OpCodes.Stloc, frame);
        il.Emit(OpCodes.Ldloc, frame);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stfld, CallerField(state));
        il.Emit(OpCodes.Ldloc, frame);
        il.Emit(OpCodes.Call, AsyncMember(callerBuilder, "Create"));
        il.Emit(OpCodes.Stfld, CallerField(builder));
        if (receiver != null)
        {
            il.Emit(OpCodes.Ldloc, frame);
            il.Emit(OpCodes.Ldarg_0);
            if (owner.Struct != null) il.Emit(OpCodes.Ldobj, receiverType);
            il.Emit(OpCodes.Stfld, CallerField(receiver));
        }
        for (int i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldloc, frame);
            il.Emit(OpCodes.Ldarg, checked((short)(i + (receiver == null ? 0 : 1))));
            il.Emit(OpCodes.Stfld, CallerField(parameters[i]));
        }
        il.Emit(OpCodes.Ldloc, frame);
        il.Emit(OpCodes.Ldflda, CallerField(builder));
        il.Emit(OpCodes.Ldloca, frame);
        il.Emit(OpCodes.Call, AsyncMember(callerBuilder, "Start", callerFrame));
        il.Emit(OpCodes.Ldloc, frame);
        il.Emit(OpCodes.Ldflda, CallerField(builder));
        il.Emit(OpCodes.Call, AsyncMember(callerBuilder, "get_Task"));
        il.Emit(OpCodes.Ret);
        machine.CreateType();
        var attribute = Builtin("Runtime.CompilerServices.AsyncStateMachineAttribute");
        var blob = new BlobBuilder();
        blob.WriteUInt16(1);
        blob.WriteSerializedString(machine.FullName!);
        blob.WriteUInt16(0);
        method.Builder.SetCustomAttribute(attribute.GetConstructor([Builtin("Type")])!, blob.ToArray());
    }

    private sealed partial class Body
    {
        private AsyncMachine? machine;
        private Label suspended;
        private LocalBuilder? suspending;

        private sealed record ResumeRegion(Label Entry, Label Dispatch, Label Start, int FirstState);

        private Label BeginResumableTry(out ResumeRegion? region)
        {
            region = machine == null ? null : new(il.DefineLabel(), il.DefineLabel(), il.DefineLabel(), machine.ResumePoints.Count);
            if (region != null)
            {
                // The parent dispatch lands outside the protected region, then falls into its try.
                il.MarkLabel(region.Entry);
                il.Emit(OpCodes.Nop);
            }
            var end = il.BeginExceptionBlock();
            if (region != null)
            {
                il.Emit(OpCodes.Br, region.Dispatch);
                il.MarkLabel(region.Start);
            }
            return end;
        }

        private void EndResumableTryBody(ResumeRegion? region)
        {
            if (region == null) return;
            var done = il.DefineLabel();
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(region.Dispatch);
            var points = machine!.ResumePoints;
            int count = points.Count - region.FirstState;
            if (count > 0)
            {
                LoadMachine();
                il.Emit(OpCodes.Ldfld, FieldForEmit(machine.State));
                il.Emit(OpCodes.Ldc_I4, region.FirstState);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Switch, points.GetRange(region.FirstState, count).ToArray());
                for (int i = region.FirstState; i < points.Count; i++) points[i] = region.Entry;
            }
            il.Emit(OpCodes.Br, region.Start);
            il.MarkLabel(done);
            il.Emit(OpCodes.Nop);
        }

        private void SkipFinallyOnSuspension(Label done)
        {
            if (suspending == null) return;
            il.Emit(OpCodes.Ldloc, suspending);
            il.Emit(OpCodes.Brtrue, done);
        }

        private void LoadMachine() => il.Emit(OpCodes.Ldarg_0);

        public void EmitAsyncBody(AsyncMachine frame)
        {
            machine = frame;
            suspending = il.DeclareLocal(compiler.Builtin("Boolean"));
            var node = method!.Node;
            var block = node.FuncBody!;
            lambdaReturnFlags = compiler.Flags(node.ReturnType)?.Skip(1).ToArray();
            if (method.ReturnType != Void) returnValue = il.DeclareLocal(method.ReturnType);
            suspended = il.DefineLabel();
            returnTarget = il.DefineLabel();
            var dispatch = il.DefineLabel();
            var start = il.DefineLabel();
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Br, dispatch);
            il.MarkLabel(start);
            PrepareCaptures();
            protectedDepth++;
            if (!Statement(block))
            {
                if (method.ReturnType != Void) throw Error(node, "Missing async return value.");
                il.Emit(OpCodes.Leave, returnTarget.Value);
            }
            protectedDepth--;
            il.MarkLabel(dispatch);
            if (frame.ResumePoints.Count != 0)
            {
                LoadMachine();
                il.Emit(OpCodes.Ldfld, FieldForEmit(frame.State));
                il.Emit(OpCodes.Switch, frame.ResumePoints.ToArray());
            }
            il.Emit(OpCodes.Br, start);
            il.BeginCatchBlock(compiler.Builtin("Exception"));
            var error = il.DeclareLocal(compiler.Builtin("Exception"));
            il.Emit(OpCodes.Stloc, error);
            SetState(-2);
            LoadBuilder();
            il.Emit(OpCodes.Ldloc, error);
            il.Emit(OpCodes.Call, AsyncMember(frame.Builder.FieldType, "SetException"));
            il.Emit(OpCodes.Leave, suspended);
            il.EndExceptionBlock();
            il.MarkLabel(returnTarget.Value);
            SetState(-2);
            LoadBuilder();
            if (returnValue != null) il.Emit(OpCodes.Ldloc, returnValue);
            il.Emit(OpCodes.Call, AsyncMember(frame.Builder.FieldType, "SetResult"));
            il.MarkLabel(suspended);
            il.Emit(OpCodes.Ret);
        }

        private void SetState(int state)
        {
            LoadMachine();
            il.Emit(OpCodes.Ldc_I4, state);
            il.Emit(OpCodes.Stfld, FieldForEmit(machine!.State));
        }

        private void LoadBuilder()
        {
            LoadMachine();
            il.Emit(OpCodes.Ldflda, FieldForEmit(machine!.Builder));
        }

        // The continuation can re-enter at these expressions with an empty IL evaluation stack.
        private bool AllowAwaitAtEmptyStack(AstExpr? expression)
        {
            if (machine == null || expression == null) return false;
            bool suspends;
            switch (expression)
            {
                case UnaryExpr { Op: UnaryOp.Await } wait:
                    AllowAwaitAtEmptyStack(wait.Operand);
                    suspends = true;
                    break;
                case UnaryExpr { Op: UnaryOp.Bang or UnaryOp.Plus or UnaryOp.Minus or UnaryOp.Tilde } unary:
                    suspends = AllowAwaitAtEmptyStack(unary.Operand);
                    break;
                case BinaryExpr { Op: >= BinaryOp.Add and <= BinaryOp.XorAssign } binary:
                    suspends = AllowAwaitAtEmptyStack(binary.Left) | AllowAwaitAtEmptyStack(binary.Right);
                    break;
                case SubscriptExpr subscript:
                    suspends = AllowAwaitAtEmptyStack(subscript.TargetExpr);
                    foreach (var index in subscript.Indices) suspends |= AllowAwaitAtEmptyStack(index);
                    break;
                case ConditionalExpr choice:
                    suspends = AllowAwaitAtEmptyStack(choice.CondExpr) | AllowAwaitAtEmptyStack(choice.TrueExpr) |
                        AllowAwaitAtEmptyStack(choice.FalseExpr);
                    break;
                case MemberAccessExpr member:
                    suspends = AllowAwaitAtEmptyStack(member.ObjectExpr);
                    break;
                case CastExpr cast:
                    suspends = AllowAwaitAtEmptyStack(cast.ObjectExpr);
                    break;
                case NewExpr { IsStackAlloc: false } construction:
                    suspends = false;
                    foreach (var arg in construction.Arguments) suspends |= AllowAwaitAtEmptyStack(arg);
                    break;
                case CallExpr call:
                    suspends = AllowAwaitAtEmptyStack(call.FuncTag);
                    foreach (var arg in call.CallArgs) suspends |= AllowAwaitAtEmptyStack(arg);
                    break;
                default: return false;
            }
            if (suspends) machine.SuspendingExpressions.Add(expression);
            return suspends;
        }

        private int LastSuspendingInput(IReadOnlyList<AstExpr> arguments)
        {
            if (machine != null)
                for (int i = arguments.Count - 1; i >= 0; i--)
                    if (machine.SuspendingExpressions.Contains(arguments[i])) return i;
            return -1;
        }

        // Save the prefix in source order. Each slot is live only while later inputs are evaluated.
        private Action StageAsyncInputs(ValueCode[] inputs, int last)
        {
            var original = inputs[..(last + 1)];
            var slots = original.Select(v => il.DeclareLocal(v.Type)).ToArray();
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                inputs[i] = new(slot.LocalType, () => il.Emit(OpCodes.Ldloc, slot), Flags: original[i].Flags);
            }
            return () =>
            {
                try
                {
                    for (int i = 0; i < slots.Length; i++)
                    {
                        original[i].Emit();
                        il.Emit(OpCodes.Stloc, slots[i]);
                        machine!.LiveTemporaries.Add(slots[i]);
                    }
                }
                finally { machine!.LiveTemporaries.ExceptWith(slots); }
            };
        }

        private void EmitAsyncAssignmentInputs(BinaryExpr expression, Storage target, ValueCode right, bool compound)
        {
            if (!target.HasReceiver && !compound)
            {
                target.Address();
                right.Emit();
                return;
            }
            var live = new List<LocalBuilder>(target.IndexSlots ?? []);
            LocalBuilder? receiver = null;
            LocalBuilder? oldValue = null;
            if (target.HasReceiver)
            {
                if (target.ReceiverType == null || target.ReceiverType.IsValueType || target.ReceiverType.IsGenericParameter)
                    throw Error(expression.Left, "Cannot preserve a managed reference to this assignment target across await.");
                receiver = il.DeclareLocal(target.ReceiverType);
            }
            target.Address();
            if (receiver != null)
            {
                il.Emit(OpCodes.Stloc, receiver);
                live.Add(receiver);
            }
            if (compound)
            {
                if (receiver != null) il.Emit(OpCodes.Ldloc, receiver);
                target.Load();
                oldValue = il.DeclareLocal(target.Type);
                il.Emit(OpCodes.Stloc, oldValue);
                live.Add(oldValue);
            }
            machine!.LiveTemporaries.UnionWith(live);
            try { right.Emit(); }
            finally { machine.LiveTemporaries.ExceptWith(live); }
            var operand = il.DeclareLocal(right.Type);
            il.Emit(OpCodes.Stloc, operand);
            if (receiver != null) il.Emit(OpCodes.Ldloc, receiver);
            if (oldValue != null) il.Emit(OpCodes.Ldloc, oldValue);
            il.Emit(OpCodes.Ldloc, operand);
        }

        private ValueCode BindAwait(UnaryExpr expression)
        {
            if (machine == null) throw Error(expression, "await requires an async function.");
            if (!machine.SuspendingExpressions.Contains(expression))
                throw Error(expression, "await is not supported at this position in the expression.");
            var value = Bind(expression.Operand);
            if (!compiler.IsTaskType(value.Type))
                throw Error(expression, "await requires Task, ValueTask or their generic forms.");
            CheckReceiver(value, expression.Operand);
            return AwaitValue(value, expression);
        }

        private ValueCode AwaitValue(ValueCode value, AstNode location)
        {
            var getAwaiter = AsyncMember(value.Type, "GetAwaiter");
            var awaiter = compiler.MemberType(getAwaiter.ReturnType, value.Type);
            var getResult = AsyncMember(awaiter, "GetResult");
            return new(compiler.MemberType(getResult.ReturnType, awaiter), () =>
            {
                int index = machine!.ResumePoints.Count;
                var resume = il.DefineLabel();
                var ready = il.DefineLabel();
                machine.ResumePoints.Add(resume);
                var slot = il.DeclareLocal(awaiter);
                var saved = machine.Type.DefineField($"awaiter{index}", awaiter, FieldAttributes.Private);
                EmitReceiver(value);
                il.Emit(value.Type.IsValueType ? OpCodes.Call : OpCodes.Callvirt, getAwaiter);
                il.Emit(OpCodes.Stloc, slot);
                il.Emit(OpCodes.Ldloca, slot);
                il.Emit(OpCodes.Call, AsyncMember(awaiter, "get_IsCompleted"));
                il.Emit(OpCodes.Brtrue, ready);
                var live = locals.Values.Select(v => v.Local).Where(slot => !localCells.ContainsKey(slot))
                    .Concat(machine.LiveTemporaries).Distinct().ToArray();
                foreach (var local in live)
                {
                    if (local.LocalType.IsPointer || local.LocalType.IsByRef || !local.LocalType.IsGenericParameter && DeclarationOf(local.LocalType) is not TypeBuilder && !local.LocalType.IsArray && local.LocalType.IsByRefLike)
                        throw Error(location, $"Cannot preserve {local.LocalType} across await.");
                    if (!machine.Spilled.TryGetValue(local, out var field))
                        machine.Spilled.Add(local, field = machine.Type.DefineField($"local{local.LocalIndex}", local.LocalType, FieldAttributes.Private));
                    LoadMachine();
                    il.Emit(OpCodes.Ldloc, local);
                    il.Emit(OpCodes.Stfld, FieldForEmit(field));
                }
                LoadMachine();
                il.Emit(OpCodes.Ldloc, slot);
                il.Emit(OpCodes.Stfld, FieldForEmit(saved));
                SetState(index);
                var self = il.DeclareLocal(machine.Self);
                LoadMachine();
                il.Emit(OpCodes.Stloc, self);
                LoadBuilder();
                il.Emit(OpCodes.Ldloca, slot);
                il.Emit(OpCodes.Ldloca, self);
                il.Emit(OpCodes.Call, AsyncMember(machine.Builder.FieldType, "AwaitUnsafeOnCompleted", awaiter, machine.Self));
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stloc, suspending!);
                il.Emit(OpCodes.Leave, suspended);
                il.MarkLabel(resume);
                SetState(-1);
                LoadMachine();
                il.Emit(OpCodes.Ldfld, FieldForEmit(saved));
                il.Emit(OpCodes.Stloc, slot);
                LoadMachine();
                il.Emit(OpCodes.Ldflda, FieldForEmit(saved));
                il.Emit(OpCodes.Initobj, awaiter);
                foreach (var local in live)
                {
                    LoadMachine();
                    var field = machine.Spilled[local];
                    il.Emit(OpCodes.Ldfld, FieldForEmit(field));
                    il.Emit(OpCodes.Stloc, local);
                    if (!local.LocalType.IsPrimitive)
                    {
                        LoadMachine();
                        il.Emit(OpCodes.Ldflda, FieldForEmit(field));
                        il.Emit(OpCodes.Initobj, local.LocalType);
                    }
                }
                il.MarkLabel(ready);
                il.Emit(OpCodes.Ldloca, slot);
                il.Emit(OpCodes.Call, getResult);
            }, Flags: value.Flags?.Skip(1).ToArray());
        }
    }
}
