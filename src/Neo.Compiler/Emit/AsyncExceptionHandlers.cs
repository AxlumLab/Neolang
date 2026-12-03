using System.Reflection.Emit;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private sealed partial class Body
    {
        private sealed record PendingExit(Label Target, int Depth, Label Entry);
        private sealed record AsyncCleanup(int Depth)
        {
            public List<PendingExit> Exits { get; } = [];
        }

        private AsyncCleanup? activeCleanup;
        private LocalBuilder? activeException;
        private int? finallyLoopCount;

        private void Transfer(Label target, int depth)
        {
            if (activeCleanup is {} cleanup && depth < cleanup.Depth)
            {
                var exit = cleanup.Exits.Find(e => e.Target.Equals(target) && e.Depth == depth);
                if (exit == null)
                {
                    exit = new(target, depth, il.DefineLabel());
                    cleanup.Exits.Add(exit);
                }
                il.Emit(OpCodes.Leave, exit.Entry);
            }
            else il.Emit(protectedDepth > depth ? OpCodes.Leave : OpCodes.Br, target);
        }

        private void RethrowSaved(LocalBuilder exception)
        {
            var info = compiler.Builtin("Runtime.ExceptionServices.ExceptionDispatchInfo");
            il.Emit(OpCodes.Ldloc, exception);
            il.Emit(OpCodes.Call, info.GetMethod("Throw", [compiler.Builtin("Exception")])!);
            // Throw(Exception) never returns; terminate this IL path for the verifier too.
            il.Emit(OpCodes.Ldloc, exception);
            il.Emit(OpCodes.Throw);
        }

        private bool EmitAsyncCatches(TryStmt statement)
        {
            if (statement.Handlers.Count == 0) return Statement(statement.Body!);
            BeginResumableTry(out var region);
            protectedDepth++;
            bool exits = Statement(statement.Body!);
            EndResumableTryBody(region);
            var exception = compiler.Builtin("Exception");
            var bodies = new List<(CatchClause Handler, LocalBuilder Error, Label Entry)>();
            foreach (var handler in statement.Handlers)
            {
                var type = handler.ErrorType == null ? exception : compiler.Resolve(handler.ErrorType, scope);
                if (!Compatible(type, exception)) throw Error(handler, "catch requires an exception type.");
                if (bodies.Any(h => Compatible(type, h.Error.LocalType))) throw Error(handler, "Unreachable catch clause.");
                var saved = il.DeclareLocal(type);
                var entry = il.DefineLabel();
                bodies.Add((handler, saved, entry));
                il.BeginCatchBlock(type);
                il.Emit(OpCodes.Stloc, saved);
                il.Emit(OpCodes.Leave, entry);
            }
            il.EndExceptionBlock();
            protectedDepth--;
            var done = il.DefineLabel();
            il.Emit(OpCodes.Br, done);
            foreach (var (handler, saved, entry) in bodies)
            {
                il.MarkLabel(entry);
                knownNonNull.Clear();
                if (handler.VarName.Length != 0)
                {
                    if (locals.ContainsKey(handler.VarName) || method!.Node.Args.Any(a => a.Name == handler.VarName))
                        throw Error(handler, $"Duplicate catch variable {handler.VarName}.");
                    locals.Add(handler.VarName, (saved, true));
                    LiftLocal(handler, handler.VarName);
                }
                var previous = activeException;
                activeException = saved;
                machine!.LiveTemporaries.Add(saved);
                exits &= Statement(handler.HandlerBody ?? throw Unsupported(handler));
                machine.LiveTemporaries.Remove(saved);
                activeException = previous;
                if (handler.VarName.Length != 0) locals.Remove(handler.VarName);
                il.Emit(OpCodes.Br, done);
            }
            il.MarkLabel(done);
            il.Emit(OpCodes.Nop);
            return exits;
        }

        private bool EmitAsyncTry(TryStmt statement)
        {
            return statement.FinallyBody == null ? EmitAsyncCatches(statement) :
                EmitAsyncFinally(() => EmitAsyncCatches(statement), () => Statement(statement.FinallyBody));
        }

        private bool EmitAsyncFinally(Func<bool> emitBody, Func<bool> emitCleanup)
        {
            var error = il.DeclareLocal(compiler.Builtin("Exception"));
            var reason = il.DeclareLocal(Int);
            var cleanupEntry = il.DefineLabel();
            BeginResumableTry(out var region);
            protectedDepth++;
            var parent = activeCleanup;
            var cleanup = new AsyncCleanup(protectedDepth);
            activeCleanup = cleanup;
            bool exits = emitBody();
            activeCleanup = parent;
            EndResumableTryBody(region);
            il.BeginCatchBlock(error.LocalType);
            il.Emit(OpCodes.Stloc, error);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, reason);
            il.Emit(OpCodes.Leave, cleanupEntry);
            il.EndExceptionBlock();
            protectedDepth--;

            // Only record a pending jump after intervening CLR finally blocks have unwound.
            var noException = il.DefineLabel();
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Br, noException);
            for (int i = 0; i < cleanup.Exits.Count; i++)
            {
                il.MarkLabel(cleanup.Exits[i].Entry);
                il.Emit(OpCodes.Ldc_I4, i + 1);
                il.Emit(OpCodes.Br, noException);
            }
            il.MarkLabel(noException);
            il.Emit(OpCodes.Stloc, reason);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stloc, error);
            il.MarkLabel(cleanupEntry);
            var previousException = activeException;
            var enclosingFinally = finallyLoopCount;
            activeException = null;
            finallyLoopCount = loops.Count;
            machine!.LiveTemporaries.Add(reason);
            machine.LiveTemporaries.Add(error);
            bool addedReturn = returnValue != null && machine.LiveTemporaries.Add(returnValue);
            knownNonNull.Clear();
            exits |= emitCleanup();
            if (addedReturn) machine.LiveTemporaries.Remove(returnValue!);
            machine.LiveTemporaries.Remove(error);
            machine.LiveTemporaries.Remove(reason);
            finallyLoopCount = enclosingFinally;
            activeException = previousException;

            var normal = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, error);
            il.Emit(OpCodes.Brfalse, normal);
            RethrowSaved(error);
            il.MarkLabel(normal);
            if (cleanup.Exits.Count != 0)
            {
                var targets = cleanup.Exits.Select(_ => il.DefineLabel()).ToArray();
                var done = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, reason);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Switch, targets);
                il.Emit(OpCodes.Br, done);
                for (int i = 0; i < targets.Length; i++)
                {
                    il.MarkLabel(targets[i]);
                    Transfer(cleanup.Exits[i].Target, cleanup.Exits[i].Depth);
                }
                il.MarkLabel(done);
                il.Emit(OpCodes.Nop);
            }
            return exits;
        }
    }
}
