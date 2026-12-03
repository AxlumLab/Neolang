using System.Reflection;
using System.Reflection.Emit;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private readonly Dictionary<VarDecl, object?> parameterDefaults = [];

    private object? DefaultConstant(VarDecl parameter, Type target, Scope scope)
    {
        var expression = parameter.InitExpr!;
        bool nullableValue = target.IsGenericType && target.GetGenericTypeDefinition() == Builtin("Nullable`1");
        if (expression is NullExpr)
        {
            if ((target.IsValueType || enums.ContainsKey(target)) && !nullableValue) throw Error(expression, $"Null cannot be a default for {target}.");
            if (!target.IsValueType && Flags(parameter.Type) is not [2, ..])
                ReportNull(expression, $"Null assigned to non-nullable {target}.");
            return null;
        }
        if (nullableValue) target = target.GetGenericArguments()[0];
        if (expression is MemberAccessExpr { ObjectExpr: AstIdent id } member && FindType(id.Name, scope, id) == target)
        {
            if (enums.TryGetValue(target, out var definition) && definition.Members.TryGetValue(member.Member, out var value))
                return value;
            if (target is not TypeBuilder && target.IsEnum && target.GetField(member.Member) is { IsLiteral: true } field)
                return field.GetRawConstantValue();
        }
        object raw = expression switch
        {
            NumberLiteralExpr n => n.Value,
            CharLiteralExpr c => c.Value,
            BoolLiteralExpr b => b.Value,
            StringLiteralExpr s => s.Value,
            UnaryExpr { Op: UnaryOp.Minus, Operand: NumberLiteralExpr n } => n.Value switch
            {
                int v => (object)-v, long v => -v, float v => -v, double v => -v, decimal v => -v,
                _ => throw Error(expression, "Unsupported negated default constant.")
            },
            _ => throw Error(expression, "A parameter default requires a literal or an enum member.")
        };
        var source = Builtin(raw.GetType().Name);
        if (source == target) return raw;
        if (NumericConversion.TryBind(source, target, core, out _))
            return Convert.ChangeType(raw is char ch ? (object)(ushort)ch : raw, Type.GetType(target.FullName!, true)!);
        throw Error(expression, $"Default value of type {source} cannot be used for {target}.");
    }

    private void SetDefaultConstant(ParameterBuilder parameter, object? value)
    {
        if (value is not decimal number)
        {
            parameter.SetConstant(value);
            return;
        }
        // Decimal has no Constant table element type. Its standard attribute carries the bits.
        var bits = decimal.GetBits(number);
        var attribute = Builtin("Runtime.CompilerServices.DecimalConstantAttribute");
        var small = Builtin("Byte");
        var word = Builtin("UInt32");
        using var blob = new MemoryStream();
        using var writer = new BinaryWriter(blob);
        writer.Write((ushort)1);
        writer.Write((byte)(bits[3] >> 16));
        writer.Write((byte)(bits[3] < 0 ? 128 : 0));
        writer.Write(bits[2]);
        writer.Write(bits[1]);
        writer.Write(bits[0]);
        writer.Write((ushort)0);
        parameter.SetCustomAttribute(attribute.GetConstructor([small, small, word, word, word])!, blob.ToArray());
    }
}
