using System.Reflection.Emit;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    // A lexical walk associates each use with its declaration. A loop variable and a
    // same-named variable in another block must not share a cell.
    private sealed class CapturePlan
    {
        public HashSet<AstNode> Lifted { get; } = [];
        public Dictionary<LambdaFuncExpr, HashSet<string>> Imports { get; } = [];

        private readonly Func<string, bool> instanceMember;

        public CapturePlan(FuncDecl function, Func<string, bool> instanceMember)
        {
            this.instanceMember = instanceMember;
            var bindings = function.Args.ToDictionary(a => a.Name, a => ((AstNode)a, 0));
            Visit(function.FuncBody, bindings, []);
        }

        private void Visit(AstNode? node, Dictionary<string, (AstNode Decl, int Depth)> bindings, List<LambdaFuncExpr> path)
        {
            void Walk(AstNode? child) => Visit(child, bindings, path);
            void Scoped(AstNode? child) => Visit(child, new(bindings), path);
            void Declare(string name, AstNode declaration) => bindings[name] = (declaration, path.Count);
            switch (node)
            {
                case AstIdent id when bindings.TryGetValue(id.Name, out var binding) && binding.Depth < path.Count:
                    Lifted.Add(binding.Decl);
                    for (int i = binding.Depth; i < path.Count; i++) Imports[path[i]].Add(id.Name);
                    break;
                case ThisExpr or SuperExpr:
                case AstIdent member when path.Count > 0 && !bindings.ContainsKey(member.Name) && instanceMember(member.Name):
                    foreach (var enclosing in path) Imports[enclosing].Add("this");
                    break;
                case LambdaFuncExpr { Function: {} f } lambda:
                    Imports[lambda] = [];
                    var inner = new Dictionary<string, (AstNode, int)>(bindings);
                    foreach (var arg in f.Args) inner[arg.Name] = (arg, path.Count + 1);
                    path.Add(lambda);
                    Visit(lambda.ExpressionBody ?? (AstNode?)f.FuncBody, inner, path);
                    path.RemoveAt(path.Count - 1);
                    break;
                case CompoundStmt block:
                    var scope = new Dictionary<string, (AstNode, int)>(bindings);
                    foreach (var stmt in block.Statements) Visit(stmt, scope, path);
                    break;
                case DeclStmt decl: Walk(decl.Decl); break;
                case VarDecl decl: Walk(decl.InitExpr); Declare(decl.Name, decl); break;
                case IfStmt stmt:
                    Walk(stmt.IfExpr); Scoped(stmt.DefaultBranch);
                    foreach (var branch in stmt.ElseIfBranches) Scoped(branch);
                    Scoped(stmt.ElseBranch); break;
                case ForStmt loop:
                    var iteration = new Dictionary<string, (AstNode, int)>(bindings);
                    foreach (var child in new AstNode?[] { loop.DeclVar, loop.Cond, loop.Update, loop.Body }) Visit(child, iteration, path);
                    break;
                case ForeachStmt loop:
                    Walk(loop.Object);
                    var each = new Dictionary<string, (AstNode, int)>(bindings);
                    Visit(loop.Declaration, each, path); Visit(loop.Body, each, path); break;
                case WhileStmt loop: Walk(loop.Condition); Scoped(loop.Body); break;
                case TryStmt stmt:
                    Scoped(stmt.Body);
                    foreach (var handler in stmt.Handlers) Scoped(handler);
                    Scoped(stmt.FinallyBody); break;
                case CatchClause handler: Declare(handler.VarName, handler); Walk(handler.HandlerBody); break;
                case WithStmt stmt:
                    Walk(stmt.Resource);
                    if (stmt.Body == null) { if (stmt.Binding != null) Declare(stmt.Binding.Name, stmt.Binding); }
                    else
                    {
                        var resources = new Dictionary<string, (AstNode, int)>(bindings);
                        if (stmt.Binding != null) resources[stmt.Binding.Name] = (stmt.Binding, path.Count);
                        Visit(stmt.Body, resources, path);
                    }
                    break;
                case ExprStmt e: Walk(e.Expr); break;
                case ReturnStmt r: Walk(r.Ret); break;
                case ThrowStmt t: Walk(t.Expr); break;
                case BinaryExpr e: Walk(e.Left); Walk(e.Right); break;
                case UnaryExpr e: Walk(e.Operand); break;
                case PostfixExpr e: Walk(e.TargetExpr); break;
                case ByRefArgumentExpr e: Walk(e.Target); break;
                case MemberAccessExpr e: Walk(e.ObjectExpr); break;
                case CallExpr e: Walk(e.FuncTag); foreach (var arg in e.CallArgs) Walk(arg); break;
                case NewExpr e: foreach (var arg in e.Arguments) Walk(arg); break;
                case ArrayLiteralExpr e: foreach (var item in e.Elements) Walk(item); break;
                case SubscriptExpr e: Walk(e.TargetExpr); foreach (var index in e.Indices) Walk(index); break;
                case CastExpr e: Walk(e.ObjectExpr); break;
                case ConditionalExpr e: Walk(e.CondExpr); Walk(e.TrueExpr); Walk(e.FalseExpr); break;
                case CommaExpr e: Walk(e.LeftExpr); Walk(e.RightExpr); break;
            }
        }
    }

    private sealed partial class Body
    {
        private sealed record Cell(Type Type, bool ReadOnly, byte[]? Flags, Action Load, bool IsReceiver = false)
        {
            public Type PayloadType => IsReceiver ? Type : Type.MakeArrayType();
        }
        private CapturePlan? captures;
        private readonly Dictionary<LocalBuilder, Cell> localCells = [];
        private readonly Dictionary<string, Cell> argumentCells = [];
        private readonly Dictionary<string, Cell> importedCells = [];
        private int ArgumentOffset => importedCells.Count != 0 || method?.Builder.IsStatic == false ? 1 : 0;

        private bool InstanceMember(string name)
        {
            if (!HasThis) return false;
            foreach (var definition in Hierarchy(owner.Type))
            {
                if (definition.Fields.TryGetValue(name, out var field) && !field.IsStatic ||
                    definition.Properties.TryGetValue(name, out var property) && !(property.Getter ?? property.Setter)!.IsStatic ||
                    definition.Methods.Any(m => m.Node.Name == name && !m.Builder.IsStatic)) return true;
            }
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var external = ExternalBase(owner.Type);
            return external.GetMethods(flags).Any(m => m.Name == name) || external.GetField(name, flags) != null ||
                external.GetProperties(flags).Any(p => p.Name == name);
        }

        private void EmitThis()
        {
            if (importedCells.TryGetValue("this", out var receiver)) receiver.Load();
            else if (machine?.Receiver is {} receiverField) { LoadMachine(); il.Emit(owner.Struct != null ? OpCodes.Ldflda : OpCodes.Ldfld, FieldForEmit(receiverField)); }
            else il.Emit(OpCodes.Ldarg_0);
        }

        public void PrepareCaptures()
        {
            captures ??= new CapturePlan(method!.Node, InstanceMember);
            for (int i = 0; i < method!.Node.Args.Count; i++)
            {
                var arg = method.Node.Args[i];
                if (!captures.Lifted.Contains(arg)) continue;
                short index = checked((short)(i + ArgumentOffset));
                var argumentField = machine?.Arguments[i];
                void LoadArgument()
                {
                    if (argumentField == null) il.Emit(OpCodes.Ldarg, index);
                    else { LoadMachine(); il.Emit(OpCodes.Ldfld, FieldForEmit(argumentField)); }
                }
                argumentCells[arg.Name] = MakeCell(arg, method.Parameters[i], false,
                    lambdaParameterFlags?[i] ?? compiler.Flags(arg.Type), LoadArgument);
            }
        }

        private Cell MakeCell(AstNode node, Type type, bool readOnly, byte[]? flags, Action initial)
        {
            if (type.IsByRef || type.IsPointer ||
                !type.IsGenericParameter && DeclarationOf(type) is not TypeBuilder && type.IsByRefLike)
                throw Error(node, $"Cannot capture variable of type {type}.");
            var cellType = type.MakeArrayType();
            var field = machine?.Type.DefineField($"cell{localCells.Count + argumentCells.Count}", cellType, System.Reflection.FieldAttributes.Private);
            if (field != null) LoadMachine();
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, type);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            initial();
            il.Emit(OpCodes.Stelem, type);
            if (field != null)
            {
                il.Emit(OpCodes.Stfld, FieldForEmit(field));
                return new(type, readOnly, flags, () => { LoadMachine(); il.Emit(OpCodes.Ldfld, FieldForEmit(field)); });
            }
            var slot = il.DeclareLocal(cellType);
            il.Emit(OpCodes.Stloc, slot);
            return new(type, readOnly, flags, () => il.Emit(OpCodes.Ldloc, slot));
        }

        private void LiftLocal(AstNode declaration, string name)
        {
            if (captures?.Lifted.Contains(declaration) != true) return;
            var (slot, readOnly) = locals[name];
            localCells[slot] = MakeCell(declaration, slot.LocalType, readOnly, localFlags.GetValueOrDefault(slot), () => il.Emit(OpCodes.Ldloc, slot));
        }

        private Cell? CellFor(string name) => locals.TryGetValue(name, out var local) ? localCells.GetValueOrDefault(local.Local)
            : argumentCells.GetValueOrDefault(name) ?? importedCells.GetValueOrDefault(name);

        private Storage CellStorage(Cell cell)
        {
            void ElementAddress() { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldelema, cell.Type); }
            return new(cell.Type, cell.Load,
                () => { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldelem, cell.Type); },
                () =>
                {
                    var value = il.DeclareLocal(cell.Type);
                    il.Emit(OpCodes.Stloc, value);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Stelem, cell.Type);
                }, cell.ReadOnly, true, ElementAddress, cell.Flags, ReceiverType: cell.PayloadType);
        }

        private Cell[] LambdaCells(LambdaFuncExpr lambda)
        {
            if (captures?.Imports.GetValueOrDefault(lambda) is not {} names) return [];
            return names.Select(name =>
            {
                if (name == "this" && owner.Struct != null) throw Error(lambda, "Copy the struct receiver to a local before capturing it.");
                if (name != "this") return CellFor(name) ?? throw Error(lambda, $"Cannot capture {name} here.");
                if (!HasThis) throw Error(lambda, "Capturing this requires an instance receiver.");
                if (owner.Type.IsValueType)
                    throw Error(lambda, "Capturing this requires a reference type.");
                return new Cell(SelfType, true, null, EmitThis, IsReceiver: true);
            }).ToArray();
        }

        private Type[] LambdaSignature(Type[] parameters, Cell[] cells) => cells.Length switch
        {
            0 => parameters,
            1 => [cells[0].PayloadType, .. parameters],
            _ => [compiler.Builtin("Object").MakeArrayType(), .. parameters]
        };

        private void ImportCells(Body nested, LambdaFuncExpr lambda, Cell[] cells)
        {
            nested.captures = captures;
            int i = 0;
            foreach (var name in captures?.Imports.GetValueOrDefault(lambda) ?? [])
            {
                int index = i++;
                var cell = cells[index];
                nested.importedCells.Add(name, cell with { Load = () => nested.LoadImportedCell(index, cell.PayloadType, cells.Length) });
            }
        }

        private void LoadImportedCell(int index, Type type, int count)
        {
            il.Emit(OpCodes.Ldarg_0);
            if (count == 1) return;
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Castclass, type);
        }
    }
}
