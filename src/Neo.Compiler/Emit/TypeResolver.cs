using System.Reflection;
using System.Reflection.Emit;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    private Type? PrimitiveAlias(string name)
    {
        string? primitive = name switch
        {
            "i32" => "Int32", "u32" => "UInt32", "i64" => "Int64", "u64" => "UInt64",
            "i16" => "Int16", "u16" => "UInt16", "i8" => "SByte", "u8" => "Byte",
            "f32" => "Single", "f64" => "Double", "void" => "Void", "bool" => "Boolean",
            "object" => "Object", "string" => "String", "char" => "Char", _ => null
        };
        return primitive == null ? null : Builtin(primitive);
    }

    private readonly Dictionary<AstTypeNode, byte[]> nullability = [];
    private byte[]? Flags(AstTypeNode? node) => node == null ? null : nullability.GetValueOrDefault(node);

    private readonly Dictionary<Type, List<Type>> constructedDeclarations = [];

    private readonly Dictionary<Type, AstNode> constructedTypeUses = [];

    private void CheckConstructedTypes()
    {
        foreach (var (instance, use) in constructedTypeUses)
        {
            foreach (var (parameter, argument) in instance.GetGenericTypeDefinition().GetGenericArguments().Zip(instance.GetGenericArguments()))
            {
                var flags = parameter.GenericParameterAttributes;
                bool valid = SatisfiesTypeKind(argument, flags) &&
                    (!flags.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint) || HasPublicDefaultConstructor(argument));
                Type[] bounds = instance.GetGenericTypeDefinition() is not TypeBuilder ? parameter.GetGenericParameterConstraints()
                    : methodConstraints.TryGetValue(parameter, out var named) ? [named] : [];
                valid = valid && bounds.All(bound => MeetsTypeBound(argument, MemberType(bound, instance)));
                if (!valid) throw Error(use, $"Type argument {argument} does not satisfy the constraints on {parameter.Name} in {instance.Name}.");
            }
        }
    }

    private bool MeetsTypeBound(Type argument, Type required)
    {
        if (argument.IsGenericParameter && required == Builtin("ValueType"))
            return SatisfiesTypeKind(argument, GenericParameterAttributes.NotNullableValueTypeConstraint);
        var effective = argument.IsGenericParameter ? methodConstraints.GetValueOrDefault(argument) : argument;
        while (effective != null)
        {
            if (effective == required) return true;
            if (required is ProjectedType && GenericShapes(effective, required.GetGenericTypeDefinition()).Contains(required))
                return true;
            if (DeclarationOf(effective) is not TypeBuilder local) return required.IsAssignableFrom(effective);
            if (InterfaceBases(effective).Contains(required)) return true;
            effective = local.BaseType;
        }
        return false;
    }

    // Reflection-only framework types cannot be constructed with a TypeBuilder from the output module.
    // Keep the reference declaration for lookup and expose the real arguments to the IL signature encoder.
    private sealed class ProjectedType(AssemblyEmitter emitter, Type definition, Type[] arguments) : ProjectedElement(definition)
    {
        public override Type UnderlyingSystemType => this;
        public override bool IsGenericType => true;
        public override bool IsGenericTypeDefinition => false;
        public override bool IsConstructedGenericType => true;
        public override bool ContainsGenericParameters => arguments.Any(t => t.IsGenericParameter || t.ContainsGenericParameters);
        public override Type GetGenericTypeDefinition() => typeImpl;
        public override Type[] GetGenericArguments() => (Type[])arguments.Clone();
        public override Type? BaseType => typeImpl.BaseType is {} parent ? emitter.MemberType(parent, this) : null;
        public override Type[] GetInterfaces() => typeImpl.GetInterfaces().Select(t => emitter.MemberType(t, this)).ToArray();
        public override IList<CustomAttributeData> GetCustomAttributesData() => typeImpl.GetCustomAttributesData();
        public override bool IsByRefLike => typeImpl.IsByRefLike;
        public override string ToString() => $"{typeImpl}[{string.Join(", ", arguments.Select(t => t.ToString()))}]";
    }

    private abstract class ProjectedElement(Type shape) : TypeDelegator(shape)
    {
        private readonly Dictionary<int, Type> arrayTypes = [];
        public override Type MakeArrayType() => ArrayType(0);
        public override Type MakeArrayType(int rank) => ArrayType(rank);
        private Type ArrayType(int rank)
        {
            if (!arrayTypes.TryGetValue(rank, out var array))
                arrayTypes.Add(rank, array = new ProjectedArray(this, rank == 0 ? typeImpl.MakeArrayType() : typeImpl.MakeArrayType(rank)));
            return array;
        }
    }

    private sealed class ProjectedArray(Type element, Type shape) : ProjectedElement(shape)
    {
        public override Type UnderlyingSystemType => this;
        public override Type GetElementType() => element;
        public override int GetArrayRank() => typeImpl.GetArrayRank();
        public override bool IsSZArray => typeImpl.IsSZArray;
        public override bool ContainsGenericParameters => element.ContainsGenericParameters;
    }

    private static bool NeedsProjection(Type t) => t is ProjectedType or TypeBuilder or GenericTypeParameterBuilder ||
        DeclarationOf(t) is TypeBuilder || t.HasElementType && NeedsProjection(t.GetElementType()!);

    private Type Construct(Type definition, Type[] arguments)
    {
        if (definition is not TypeBuilder && !arguments.Any(NeedsProjection)) return definition.MakeGenericType(arguments);
        if (!constructedDeclarations.TryGetValue(definition, out var instances))
            constructedDeclarations.Add(definition, instances = []);
        var existing = instances.FirstOrDefault(t => t.GetGenericArguments().SequenceEqual(arguments));
        if (existing != null) return existing;
        var instance = definition is TypeBuilder ? definition.MakeGenericType(arguments) : new ProjectedType(this, definition, arguments);
        instances.Add(instance);
        return instance;
    }

    private static Type DeclarationOf(Type type) =>
        type.IsConstructedGenericType && type.GetGenericTypeDefinition() is TypeBuilder builder ? builder : type;

    private Type MemberType(Type signature, Type receiver)
    {
        if (!receiver.IsConstructedGenericType) return signature;
        if (signature.IsGenericTypeParameter && receiver.GetGenericTypeDefinition().GetGenericArguments().Contains(signature))
            return receiver.GetGenericArguments()[signature.GenericParameterPosition];
        if (signature.IsConstructedGenericType)
            return Construct(signature.GetGenericTypeDefinition(), signature.GetGenericArguments().Select(t => MemberType(t, receiver)).ToArray());
        if (!signature.HasElementType) return signature;
        var element = MemberType(signature.GetElementType()!, receiver);
        return signature.IsByRef ? element.MakeByRefType() : signature.IsSZArray ? element.MakeArrayType() : element.MakeArrayType(signature.GetArrayRank());
    }

    private Type Resolve(AstTypeNode node, Scope scope)
    {
        if (node.GetType() != typeof(AstTypeNode) && node is not AstArrayType { Size.Count: 0 }) throw Unsupported(node);
        string text = node.TypeStr;
        int cursor = 0;
        var flags = new List<byte>();

        Type ApplyArrayRanks(Type element, int flagOffset, IReadOnlyList<int> ranks, IReadOnlyList<bool> optionalRanks)
        {
            if (element == Builtin("Void") || !element.IsGenericParameter && DeclarationOf(element) is not TypeBuilder && element.IsByRefLike)
                throw Error(node, $"Invalid array element type {element}.");
            // Array suffixes are written outermost first, including inside generic arguments.
            for (int i = ranks.Count - 1; i >= 0; i--)
            {
                int rank = ranks[i];
                if (rank > 32) throw Error(node, "CLR array rank exceeds 32.");
                element = rank == 1 ? element.MakeArrayType() : element.MakeArrayType(rank);
                flags.Insert(flagOffset, optionalRanks.ElementAtOrDefault(i) ? (byte)2 : (byte)1);
            }
            return element;
        }

        Type ReadType()
        {
            int start = flags.Count;
            var type = ReadNamedType();
            bool optional = cursor < text.Length && text[cursor] == '?';
            if (optional) cursor++;
            bool valueParameter = type.IsGenericParameter && SatisfiesTypeKind(type, GenericParameterAttributes.NotNullableValueTypeConstraint);
            if (!valueParameter && !type.IsValueType) flags.Insert(start, optional ? (byte)2 : (byte)1);
            else
            {
                var nullable = Builtin("Nullable`1");
                bool alreadyNullable = type.IsGenericType && type.GetGenericTypeDefinition() == nullable;
                if (type.IsGenericType && !alreadyNullable) flags.Insert(start, 0);
                if (optional)
                {
                    if (type == Builtin("Void") || DeclarationOf(type) is not TypeBuilder && type.IsByRefLike || alreadyNullable)
                        throw Error(node, $"Nullable value type requires a non-nullable value type, found {type}.");
                    type = NeedsProjection(type) && !type.IsGenericParameter ? Construct(nullable, [type]) : nullable.MakeGenericType(type);
                }
            }
            if (cursor == text.Length || text[cursor] != '[') return type;
            var ranks = new List<int>();
            var optionalRanks = new List<bool>();
            while (cursor < text.Length && text[cursor] == '[')
            {
                cursor++;
                int rank = 1;
                while (cursor < text.Length && text[cursor] == ',') { cursor++; rank++; }
                if (cursor == text.Length || text[cursor] != ']')
                    throw Error(node, $"Expected ']' after array rank in {text}.");
                cursor++;
                ranks.Add(rank);
                bool optionalArray = cursor < text.Length && text[cursor] == '?';
                optionalRanks.Add(optionalArray);
                if (optionalArray) cursor++;
            }
            return ApplyArrayRanks(type, start, ranks, optionalRanks);
        }

        Type ReadNamedType()
        {
            int start = cursor;
            while (cursor < text.Length && text[cursor] is not ('<' or '>' or ',' or '?' or '[' or ']')) cursor++;
            if (start == cursor) throw Error(node, $"Expected type in {text}.");
            string name = text[start..cursor];
            if (cursor < text.Length && text[cursor] == '<')
            {
                cursor++;
                var arguments = new List<Type>();
                while (true)
                {
                    arguments.Add(ReadType());
                    if (cursor == text.Length) throw Error(node, $"Unclosed generic type {text}.");
                    char separator = text[cursor++];
                    if (separator == '>') break;
                    if (separator != ',') throw Error(node, $"Expected ',' in {text}.");
                }
                var definition = FindType(name + "`" + arguments.Count, scope, node)
                    ?? throw Error(node, $"Unknown generic type {name} with {arguments.Count} argument(s).");
                if (arguments.Any(t => t == Builtin("Void")))
                    throw Error(node, $"Unsupported type argument in {text}.");
                var result = Construct(definition, arguments.ToArray());
                constructedTypeUses.TryAdd(result, node);
                return result;
            }
            return scope.TypeParameters?.GetValueOrDefault(name) ?? PrimitiveAlias(name) ?? FindType(name, scope, node) ?? throw Error(node, $"Unknown type {name}.");
        }

        var type = ReadType();
        if (cursor != text.Length) throw Error(node, $"Invalid type {text}.");
        if (node is AstArrayType array) type = ApplyArrayRanks(type, 0, array.Ranks, array.NullableRanks);
        nullability[node] = flags.ToArray();
        return type;
    }
}
