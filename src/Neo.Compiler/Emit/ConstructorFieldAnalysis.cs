using System.Reflection;
using System.Reflection.Emit;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private readonly HashSet<CallExpr> constructorReceiverCalls = [];

    private bool RequiresInitialization(Type type, byte[]? flags)
    {
        if (type.IsGenericParameter) return flags is not [2, ..];
        if (type.IsPointer || type.IsFunctionPointer) return false;
        if (!type.IsValueType) return flags is not [2, ..];
        if (type.IsPrimitive || enums.ContainsKey(type) || DeclarationOf(type) is not TypeBuilder && type.IsEnum ||
            type.IsGenericType && type.GetGenericTypeDefinition() == Builtin("Nullable`1")) return false;
        var declaration = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        IEnumerable<FieldInfo> layout = declaration is TypeBuilder local && types.TryGetValue(local.FullName!, out var definition)
            ? definition.Fields.Values.Where(f => !f.IsStatic) : declaration.GetFields(fields);
        foreach (var field in layout)
        {
            var fieldType = MemberType(field.FieldType, type);
            var annotations = field is FieldBuilder ? fieldFlags.GetValueOrDefault(field) :
                Body.AttributeFlags(field.GetCustomAttributesData(), "NullableAttribute") ?? Body.ContextFlags(field);
            annotations = MemberFlags(field.FieldType, annotations, type, flags);
            if (RequiresInitialization(fieldType, annotations)) return true;
        }
        return false;
    }

    private static byte[]? MemberFlags(Type signature, byte[]? declared, Type? receiver, byte[]? flags, Func<Type, byte[]?>? methodArgument = null)
    {
        if ((flags == null || receiver?.IsConstructedGenericType != true) && methodArgument == null ||
            !signature.IsGenericParameter && !signature.ContainsGenericParameters) return declared;
        return Body.ProjectFlags(signature, declared, variable =>
        {
            if (variable.IsGenericMethodParameter) return methodArgument?.Invoke(variable);
            if (!variable.IsGenericTypeParameter || flags == null || receiver?.IsConstructedGenericType != true) return null;
            var arguments = receiver.GetGenericArguments();
            int index = variable.GenericParameterPosition;
            int offset = 1 + arguments.Take(index).Sum(AnnotationCount);
            int count = AnnotationCount(arguments[index]);
            return offset + count <= flags.Length ? flags[offset..(offset + count)] : null;
        });
    }

    private static int AnnotationCount(Type type)
    {
        if (type.IsArray) return 1 + AnnotationCount(type.GetElementType()!);
        if (type.IsGenericType)
            return (type.GetGenericTypeDefinition().FullName == "System.Nullable`1" ? 0 : 1) +
                type.GetGenericArguments().Sum(AnnotationCount);
        return type.IsValueType && !type.IsGenericParameter ? 0 : 1;
    }

    private sealed record StaticAccess(Definition Owner, FieldBuilder? Storage, FieldDecl? Property);
    private readonly Dictionary<AstExpr, StaticAccess> staticAccesses = [];
    private readonly Dictionary<CallExpr, (Definition Owner, FuncDecl Function)> staticCalls = [];

    private readonly Dictionary<AstNode, (Definition Owner, FuncDecl Function)> sourceConstructors = [];

    private void CheckStaticInitialization(Definition d)
    {
        var initializers = OrderedInitializers(d, true).ToArray();
        foreach (var (variable, _) in d.Variables)
            Check(variable, variable.Name, d.Fields[variable.Name]);
        foreach (var property in d.Class?.Fields ?? d.Struct?.Fields ?? [])
            if (property.NeedsStorage) Check(property, property.Name, d.Fields[property.BackingName]);

        void Check(AstDecl declaration, string name, FieldBuilder field)
        {
            if (!field.IsStatic || !RequiresInitialization(field.FieldType, fieldFlags.GetValueOrDefault(field))) return;
            var analysis = new ConstructorFieldAnalysis(this, name, field);
            foreach (var init in initializers)
                if (analysis.Assigns(init.Value, false) || init.Declaration == declaration) return;
            ReportNull(declaration, $"Non-nullable static member {name} may be uninitialized after type initialization.");
        }
    }

    private void CheckConstructorFields(Definition d, FuncDecl ctor)
    {
        foreach (var (field, _) in d.Variables)
            if (!field.Modifier.IsStatic && RequiresInitialization(d.Fields[field.Name].FieldType, Flags(field.Type)))
                Check(field, field.Name);

        foreach (var property in d.Class?.Fields ?? d.Struct?.Fields ?? [])
            if (!property.Modifier.IsStatic && property.NeedsStorage &&
                RequiresInitialization(d.Properties[property.Name].Type, Flags(property.Type)))
                Check(property, property.Name);

        void Check(AstNode declaration, string name)
        {
            var analysis = new ConstructorFieldAnalysis(this, name);
            bool shadowed = ctor.Args.Any(a => a.Name == name);
            foreach (var init in OrderedInitializers(d, false))
                if (analysis.Assigns(init.Value, ctor == d.Class?.PrimaryConstructor && shadowed) || init.Declaration == declaration) return;

            var pending = analysis.Visit(ctor.FuncBody, shadowed);
            if ((pending & (PendingExit.Next | PendingExit.Return)) != 0)
                ReportNull(ctor, $"Constructor can return before non-nullable member {name} is initialized.");
        }
    }

    // Only paths on which this particular member still needs initialization are tracked.
    [Flags]
    private enum PendingExit { None = 0, Next = 1, Return = 2, Break = 4, Continue = 8 }

    private sealed class ConstructorFieldAnalysis(AssemblyEmitter compiler, string name, FieldBuilder? staticField = null)
    {
        private readonly HashSet<FuncDecl> activeCalls = [];

        private readonly HashSet<Definition> initializing = [];

        // Another CLR type can start its initializer on first access and call back into this one.
        private void InspectTypeInitializer(Definition type)
        {
            if (type.Type == staticField?.DeclaringType || !initializing.Add(type)) return;
            try
            {
                foreach (var init in OrderedInitializers(type, true))
                    if (Assigns(init.Value, false)) break;
            }
            finally { initializing.Remove(type); }
        }

        private bool IsMember(AstExpr? expr, bool shadowed, bool write = false)
        {
            if (staticField != null)
                return expr != null && compiler.staticAccesses.TryGetValue(expr, out var access) && access.Storage == staticField &&
                    (write ? access.Property?.Setter : access.Property?.Getter) == null;
            return expr is MemberAccessExpr { ObjectExpr: ThisExpr } m && m.Member == name ||
                !shadowed && expr is AstIdent id && id.Name == name;
        }

        private bool Executes(FuncDecl? function)
        {
            if (function?.FuncBody == null || function.Modifier.IsAsync || !activeCalls.Add(function)) return false;
            try { return (Visit(function.FuncBody, false) & (PendingExit.Next | PendingExit.Return)) == 0; }
            finally { activeCalls.Remove(function); }
        }

        private bool Constructs(AstNode site)
        {
            if (staticField == null || !compiler.sourceConstructors.TryGetValue(site, out var target) || !activeCalls.Add(target.Function))
                return false;
            try
            {
                InspectTypeInitializer(target.Owner);
                var ctor = target.Function;
                if (ctor.InitStmt?.InitialStmts is [CallExpr baseCall] && Arguments(baseCall.CallArgs, false)) return true;
                if (Constructs(ctor.InitStmt ?? (AstNode)ctor)) return true;
                foreach (var init in OrderedInitializers(target.Owner, false))
                    if (Assigns(init.Value, false)) return true;
                return (Visit(ctor.FuncBody, false) & (PendingExit.Next | PendingExit.Return)) == 0;
            }
            finally { activeCalls.Remove(target.Function); }
        }

        private bool Arguments(IEnumerable<AstExpr> args, bool shadowed, CallExpr? call = null)
        {
            bool writesOnReturn = false;
            foreach (var arg in args)
            {
                if (arg is ByRefArgumentExpr { IsOut: true } o && IsMember(o.Target, shadowed, write: true))
                    writesOnReturn = true;
                else if (Assigns(arg, shadowed)) return true;
            }
            if (staticField == null && call != null && compiler.constructorReceiverCalls.Contains(call))
                compiler.ReportNull(call, $"Instance call may expose this before non-nullable member {name} is initialized.");
            if (staticField != null && call != null && compiler.staticCalls.TryGetValue(call, out var callee))
            {
                InspectTypeInitializer(callee.Owner);
                if (Executes(callee.Function)) return true;
            }
            return writesOnReturn;
        }

        public bool Assigns(AstExpr? expr, bool shadowed)
        {
            if (IsMember(expr, shadowed))
            {
                compiler.ReportNull(expr!, $"Non-nullable member {name} is read before initialization.");
                return false;
            }
            if (staticField != null && expr != null && compiler.staticAccesses.TryGetValue(expr, out var access))
            {
                InspectTypeInitializer(access.Owner);
                return Executes(access.Property?.Getter);
            }
            switch (expr)
            {
                case ThisExpr self when staticField == null:
                    compiler.ReportNull(self, $"Instance may escape before non-nullable member {name} is initialized.");
                    return false;
                case BinaryExpr { Op: BinaryOp.Assign } b when IsMember(b.Left, shadowed, write: true):
                    Assigns(b.Right, shadowed);
                    return true;
                case BinaryExpr { Op: BinaryOp.Assign } b when staticField != null && compiler.staticAccesses.TryGetValue(b.Left, out var target):
                    if (Assigns(b.Right, shadowed)) return true;
                    InspectTypeInitializer(target.Owner);
                    return Executes(target.Property?.Setter);
                case BinaryExpr b:
                    if (Assigns(b.Left, shadowed)) return true;
                    if (b.Left is BoolLiteralExpr literal && b.Op is BinaryOp.LAnd or BinaryOp.LOr)
                        return (b.Op == BinaryOp.LAnd ? literal.Value : !literal.Value) && Assigns(b.Right, shadowed);
                    bool right = Assigns(b.Right, shadowed);
                    return b.Op is not (BinaryOp.LAnd or BinaryOp.LOr) && right;
                case ConditionalExpr c:
                    if (c.CondExpr is BoolLiteralExpr condition)
                        return Assigns(condition.Value ? c.TrueExpr : c.FalseExpr, shadowed);
                    return Assigns(c.CondExpr, shadowed) || (Assigns(c.TrueExpr, shadowed) & Assigns(c.FalseExpr, shadowed));
                case MemberAccessExpr m:
                    return m.ObjectExpr is not ThisExpr && Assigns(m.ObjectExpr, shadowed);
                case CallExpr c: return Assigns(c.FuncTag, shadowed) || Arguments(c.CallArgs, shadowed, c);
                case NewExpr n: return Arguments(n.Arguments, shadowed) || Constructs(n);
                case SubscriptExpr s: return Assigns(s.TargetExpr, shadowed) || Arguments(s.Indices, shadowed);
                case ArrayLiteralExpr a: return Arguments(a.Elements, shadowed);
                case UnaryExpr u: return Assigns(u.Operand, shadowed);
                case PostfixExpr p: return Assigns(p.TargetExpr, shadowed);
                case CastExpr c: return Assigns(c.ObjectExpr, shadowed);
                case ByRefArgumentExpr r: return Assigns(r.Target, shadowed);
                case CommaExpr c: return Assigns(c.LeftExpr, shadowed) || Assigns(c.RightExpr, shadowed);
                default: return false;
            }
        }

        public PendingExit Visit(AstStmt? stmt, bool shadowed)
        {
            switch (stmt)
            {
                case CompoundStmt block:
                    var paths = PendingExit.Next;
                    foreach (var child in block.Statements)
                    {
                        if (!paths.HasFlag(PendingExit.Next)) break;
                        paths = (paths & ~PendingExit.Next) | Visit(child, shadowed);
                        shadowed |= child is DeclStmt { Decl: VarDecl v } && v.Name == name ||
                            child is WithStmt { Body: null, Binding: {} binding } && binding.Name == name;
                    }
                    return paths;
                case ExprStmt e: return After(e.Expr);
                case DeclStmt { Decl: VarDecl v }: return After(v.InitExpr);
                case ReturnStmt r: return Assigns(r.Ret, shadowed) ? PendingExit.None : PendingExit.Return;
                case BreakStmt: return PendingExit.Break;
                case ContinueStmt: return PendingExit.Continue;
                case ThrowStmt t:
                    Assigns(t.Expr, shadowed);
                    return PendingExit.None;
                case WithStmt w:
                    return Assigns(w.Resource, shadowed) ? PendingExit.None : Visit(w.Body, shadowed || w.Binding?.Name == name);
                case IfStmt conditional:
                    var branches = PendingExit.None;
                    foreach (var arm in conditional.ElseIfBranches.Prepend(conditional).Cast<IfStmt>())
                    {
                        if (Assigns(arm.IfExpr, shadowed)) return branches;
                        if (arm.IfExpr is not BoolLiteralExpr { Value: false }) branches |= Visit(arm.DefaultBranch, shadowed);
                        if (arm.IfExpr is BoolLiteralExpr { Value: true }) return branches;
                    }
                    return branches | Visit(conditional.ElseBranch, shadowed);
                case WhileStmt w: return Loop(w.Condition, w.Body, null, shadowed);
                case ForStmt f:
                    return Assigns(f.DeclVar?.InitExpr, shadowed) ? PendingExit.None :
                        Loop(f.Cond, f.Body, f.Update, shadowed || f.DeclVar?.Name == name);
                case ForeachStmt f:
                    if (Assigns(f.Object, shadowed)) return PendingExit.None;
                    var body = Visit(f.Body, shadowed || f.Declaration is DeclStmt { Decl: VarDecl item } && item.Name == name);
                    return PendingExit.Next | (body & PendingExit.Return);
                case TryStmt t:
                    var exits = Visit(t.Body, shadowed);
                    foreach (var h in t.Handlers) exits |= Visit(h.HandlerBody, shadowed || h.VarName == name);
                    // An exception can enter finally before any assignment in the try block.
                    if (t.FinallyBody != null && !Visit(t.FinallyBody, shadowed).HasFlag(PendingExit.Next))
                        return PendingExit.None;
                    return exits;
                default: return PendingExit.Next;
            }

            PendingExit After(AstExpr? expr) => Assigns(expr, shadowed) ? PendingExit.None : PendingExit.Next;
        }

        private PendingExit Loop(AstExpr? condition, AstStmt? body, AstExpr? update, bool shadowed)
        {
            if (Assigns(condition, shadowed)) return PendingExit.None;
            if (condition is BoolLiteralExpr { Value: false }) return PendingExit.Next;
            var exits = Visit(body, shadowed);
            if ((exits & (PendingExit.Next | PendingExit.Continue)) != 0) Assigns(update, shadowed);
            var result = exits & PendingExit.Return;
            if (exits.HasFlag(PendingExit.Break) || condition is not (null or BoolLiteralExpr { Value: true }))
                result |= PendingExit.Next;
            return result;
        }
    }
}
