using System.Reflection;
using System.Reflection.Metadata;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private sealed record AttributeValue(Type? Type, object? Value);
    private readonly Dictionary<AttributeNode, Type> attributeTypes = [];

    private void EmitAttributes(AstDecl declaration, Scope scope, AttributeTargets target, Action<ConstructorInfo, byte[]> emit)
    {
        if (declaration.Attributes.Count == 0) return;
        var seen = new HashSet<Type>();
        foreach (var attribute in declaration.Attributes)
        {
            var type = FindType(attribute.Name, scope, declaration) ?? FindType(attribute.Name + "Attribute", scope, declaration);
            if (type == null || type.IsAbstract || !Builtin("Attribute").IsAssignableFrom(type))
                throw Error(declaration, $"Unknown or invalid attribute {attribute.Name}.");

            CustomAttributeData? usage = null;
            for (var ancestor = type; ancestor != null && usage == null; ancestor = ancestor.BaseType)
                usage = ancestor.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.FullName == "System.AttributeUsageAttribute");
            if (usage != null && ((AttributeTargets)(int)usage.ConstructorArguments[0].Value! & target) == 0)
                throw Error(declaration, $"{type.Name} cannot be applied to {target}.");
            if (!seen.Add(type) && usage?.NamedArguments.Any(a => a.MemberName == "AllowMultiple" && Equals(a.TypedValue.Value, true)) != true)
                throw Error(declaration, $"Duplicate attribute {type.Name}.");

            var positional = new List<AttributeValue>();
            var named = new Dictionary<string, (Type Type, bool Field, AttributeValue Value)>();
            foreach (var argument in attribute.Arguments)
            {
                if (argument is BinaryExpr { Op: BinaryOp.Assign, Left: AstIdent id } assignment)
                {
                    var field = type.GetField(id.Name, BindingFlags.Public | BindingFlags.Instance);
                    var property = type.GetProperty(id.Name, BindingFlags.Public | BindingFlags.Instance);
                    var memberType = field is { IsInitOnly: false } ? field.FieldType :
                        property?.SetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0 ? property.PropertyType : null;
                    var constant = AttributeConstant(assignment.Right, scope);
                    if (memberType == null || !AttributeArgumentMatches(constant, memberType) ||
                        !named.TryAdd(id.Name, (memberType, field != null, constant)))
                        throw Error(argument, $"Invalid named argument {id.Name} for {type.Name}.");
                }
                else
                {
                    if (named.Count != 0) throw Error(argument, "Positional attribute arguments must precede named arguments.");
                    positional.Add(AttributeConstant(argument, scope));
                }
            }
            var candidates = type.GetConstructors().Where(c => c.GetParameters().Length == positional.Count &&
                c.GetParameters().Select((p, i) => AttributeArgumentMatches(positional[i], p.ParameterType)).All(ok => ok)).ToArray();
            var constructor = candidates.SingleOrDefault(c => candidates.All(other => c == other ||
                c.GetParameters().Zip(other.GetParameters()).All(pair =>
                    pair.First.ParameterType == pair.Second.ParameterType || pair.Second.ParameterType.IsAssignableFrom(pair.First.ParameterType))));
            if (constructor == null) throw Error(declaration, $"Expected one matching attribute constructor for {type.Name}.");
            var blob = new BlobBuilder();
            blob.WriteUInt16(1);
            var parameters = constructor.GetParameters();
            for (int i = 0; i < parameters.Length; i++) WriteAttributeValue(blob, parameters[i].ParameterType, positional[i]);
            blob.WriteUInt16(checked((ushort)named.Count));
            foreach (var (name, argument) in named)
            {
                blob.WriteByte(argument.Field ? (byte)0x53 : (byte)0x54);
                WriteAttributeType(blob, argument.Type);
                blob.WriteSerializedString(name);
                WriteAttributeValue(blob, argument.Type, argument.Value);
            }
            emit(constructor, blob.ToArray());
            if (target == AttributeTargets.Parameter) attributeTypes[attribute] = type;
        }
    }

    private bool AttributeArgumentMatches(AttributeValue argument, Type target)
    {
        if (argument.Value is AttributeValue[] items)
            return target.IsSZArray && !target.GetElementType()!.IsArray && items.All(v => AttributeArgumentMatches(v, target.GetElementType()!));
        if (argument.Value == null) return target.IsSZArray || target == Builtin("String") || target == Builtin("Type") || target == Builtin("Object");
        return target == argument.Type || target == Builtin("Object");
    }

    private AttributeValue AttributeConstant(AstExpr expr, Scope scope)
    {
        if (expr is ArrayLiteralExpr array) return new(null, array.Elements.Select(e => AttributeConstant(e, scope)).ToArray());
        if (expr is TypeOfExpr typeOf) return new(Builtin("Type"), Resolve(typeOf.Type, scope));
        if (expr is NullExpr) return new(null, null);
        if (expr is MemberAccessExpr { ObjectExpr: AstIdent id } member &&
            FindType(id.Name, scope, id) is {} type && type.IsEnum &&
            type.GetField(member.Member) is { IsLiteral: true } field)
            return new(type, field.GetRawConstantValue());
        object value = expr switch
        {
            StringLiteralExpr s => s.Value, CharLiteralExpr c => c.Value, BoolLiteralExpr b => b.Value,
            NumberLiteralExpr n when n.Value is not decimal => n.Value,
            UnaryExpr { Op: UnaryOp.Minus, Operand: NumberLiteralExpr n } => n.Value switch
            {
                int i => (object)-i, long i => -i, float f => -f, double d => -d,
                _ => throw Error(expr, "Invalid negative attribute constant.")
            },
            _ => throw Error(expr, "An attribute argument requires a primitive constant, string, or enum member.")
        };
        return new(Builtin(value.GetType().Name), value);
    }

    private void WriteAttributeType(BlobBuilder blob, Type type)
    {
        if (type.IsSZArray)
        {
            blob.WriteByte(0x1d);
            WriteAttributeType(blob, type.GetElementType()!);
        }
        else if (type.IsEnum)
        {
            blob.WriteByte(0x55);
            blob.WriteSerializedString(type.AssemblyQualifiedName!);
        }
        else if (type == Builtin("Type")) blob.WriteByte(0x50);
        else if (type == Builtin("Object")) blob.WriteByte(0x51);
        else blob.WriteByte((byte)Enum.Parse<PrimitiveTypeCode>(type.Name));
    }

    private void WriteAttributeValue(BlobBuilder blob, Type target, AttributeValue argument)
    {
        if (target == Builtin("Object"))
        {
            target = argument.Type ?? Builtin("String");
            WriteAttributeType(blob, target);
        }
        if (target.IsSZArray)
        {
            var elements = (AttributeValue[]?)argument.Value;
            blob.WriteInt32(elements?.Length ?? -1);
            if (elements != null)
                foreach (var item in elements) WriteAttributeValue(blob, target.GetElementType()!, item);
        }
        else if (argument.Value is Type type)
            blob.WriteSerializedString(type.Assembly == module.Assembly ? type.FullName! : type.AssemblyQualifiedName!);
        else if (argument.Value is null or string) blob.WriteSerializedString((string?)argument.Value);
        else blob.WriteConstant(argument.Value);
    }
}
