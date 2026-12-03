using System.Reflection;
using System.Reflection.Emit;
using Neo.Compiler.Ast;

namespace Neo.Compiler.Emit;

internal sealed partial class AssemblyEmitter
{
    // Probe bodies use the same metadata universe as the output, but never become part of its PE.
    private TypeBuilder? inferenceHost;
    private int inferenceMethodCount;

    private MethodBuilder CreateInferenceMethod(Type result, Type[] parameters)
    {
        inferenceHost ??= new PersistedAssemblyBuilder(new AssemblyName("NeoInference"), core)
            .DefineDynamicModule("Inference").DefineType("Inference");
        return inferenceHost.DefineMethod($"Probe{inferenceMethodCount++}", MethodAttributes.Static, result, parameters);
    }

    private IEnumerable<Type> GenericShapes(Type argument, Type definition)
    {
        if (argument.IsGenericParameter)
        {
            if (!methodConstraints.TryGetValue(argument, out var bound)) yield break;
            argument = bound;
        }
        if (argument.IsArray && NeedsProjection(argument))
        {
            if (argument.IsSZArray && Builtin("Int32").MakeArrayType().GetInterfaces()
                .Any(i => i.IsConstructedGenericType && i.GetGenericTypeDefinition() == definition))
                yield return Construct(definition, [argument.GetElementType()!]);
            yield break;
        }
        for (var type = argument; type != null; type = DeclarationOf(type) is TypeBuilder local ? local.BaseType : type.BaseType)
        {
            if (type.IsConstructedGenericType && type.GetGenericTypeDefinition() == definition) yield return type;
            if (!definition.IsInterface) continue;
            var interfaces = InterfaceBases(type);
            foreach (var contract in interfaces)
                if (contract.IsConstructedGenericType && contract.GetGenericTypeDefinition() == definition)
                    yield return contract;
        }
    }

    private MethodInfo? BindGenericMethod(MethodInfo method, Type[] actual, Type[] explicitTypes, Func<int, Type, Type?> inferLambdaResult, out Type[]? openArguments, out string? failure)
    {
        openArguments = null;
        failure = null;
        if (!method.IsGenericMethod || !method.ContainsGenericParameters) return explicitTypes.Length == 0 ? method : null;
        if (!method.IsGenericMethodDefinition) return null;
        var parameters = method.GetParameters();
        if (parameters.Length < actual.Length || parameters.Skip(actual.Length).Any(p =>
            !p.IsOptional || p.ParameterType.IsByRef || !p.HasDefaultValue)) return null;
        var variables = method.GetGenericArguments();
        bool InvalidArgument(Type t) => t.IsPointer || t.IsByRef || t == Builtin("Void") ||
            !t.IsGenericParameter && !t.IsArray && DeclarationOf(t) is not TypeBuilder && t.IsByRefLike;
        if (explicitTypes.Length != 0 && (explicitTypes.Length != variables.Length || explicitTypes.Any(InvalidArgument))) return null;
        var inferred = explicitTypes.Length == 0 ? new Type[variables.Length] : explicitTypes;

        bool Match(Type pattern, Type argument)
        {
            if (!pattern.ContainsGenericParameters) return true; // Checked during overload selection.
            if (pattern.IsGenericMethodParameter)
            {
                int position = pattern.GenericParameterPosition;
                if (inferred[position] != null) return inferred[position] == argument;
                if (InvalidArgument(argument))
                    return false;
                inferred[position] = argument;
                return true;
            }
            if (pattern.IsByRef || pattern.IsArray)
                return pattern.IsByRef == argument.IsByRef && pattern.IsArray == argument.IsArray &&
                    (!pattern.IsArray || pattern.IsSZArray == argument.IsSZArray && pattern.GetArrayRank() == argument.GetArrayRank()) &&
                    Match(pattern.GetElementType()!, argument.GetElementType()!);
            if (!pattern.IsGenericType) return false;
            var definition = pattern.GetGenericTypeDefinition();
            var candidates = GenericShapes(argument, definition).Distinct().ToArray();
            if (candidates.Length != 1) return false;
            return pattern.GetGenericArguments().Zip(candidates[0].GetGenericArguments()).All(pair => Match(pair.First, pair.Second));
        }

        for (int i = 0; explicitTypes.Length == 0 && i < actual.Length; i++)
            if (actual[i] != typeof(NullExpr) && actual[i] != typeof(LambdaFuncExpr) &&
                !Match(parameters[i].ParameterType, actual[i])) return null;

        Type Substitute(Type type)
        {
            if (!type.ContainsGenericParameters) return type;
            if (type.IsGenericParameter) return type.IsGenericMethodParameter ? inferred[type.GenericParameterPosition] ?? type : type;
            if (type.IsByRef) return Substitute(type.GetElementType()!).MakeByRefType();
            if (type.IsArray)
            {
                var element = Substitute(type.GetElementType()!);
                return type.IsSZArray ? element.MakeArrayType() : element.MakeArrayType(type.GetArrayRank());
            }
            return Construct(type.GetGenericTypeDefinition(), type.GetGenericArguments().Select(Substitute).ToArray());
        }

        bool NeedsInference(Type type)
        {
            if (type.IsGenericParameter) return variables.Contains(type) && inferred[type.GenericParameterPosition] == null;
            if (type.HasElementType) return NeedsInference(type.GetElementType()!);
            return type.IsConstructedGenericType && type.GetGenericArguments().Any(NeedsInference);
        }

        // A delegate result may supply the input type for a later (or earlier) lambda.
        while (inferred.Any(t => t == null))
        {
            int missing = inferred.Count(t => t == null);
            for (int i = 0; i < actual.Length; i++)
            {
                if (actual[i] != typeof(LambdaFuncExpr)) continue;
                var target = Substitute(parameters[i].ParameterType);
                if (target.BaseType != Builtin("MulticastDelegate")) continue;
                var invoke = target.GetMethod("Invoke")!;
                var output = MemberType(invoke.ReturnType, target);
                if (!NeedsInference(output) ||
                    invoke.GetParameters().Any(p => NeedsInference(MemberType(p.ParameterType, target)))) continue;
                var result = inferLambdaResult(i, target);
                if (result == null || !Match(output, result))
                {
                    failure = $"Cannot infer {output} from the lambda for parameter {parameters[i].Name} of {method.DeclaringType}.{method.Name}.";
                    return null;
                }
            }
            if (missing == inferred.Count(t => t == null))
            {
                var unresolved = variables.Where((_, index) => inferred[index] == null).Select(t => t.Name);
                failure = $"Cannot infer {string.Join(", ", unresolved)} for {method.DeclaringType}.{method.Name}.";
                return null;
            }
        }

        for (int i = 0; i < variables.Length; i++)
        {
            var type = inferred[i];
            var flags = variables[i].GenericParameterAttributes;
            string? required = null;
            if (!SatisfiesTypeKind(type, flags))
                required = flags.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint) ? "class" : "struct";
            else if (flags.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint) && !HasPublicDefaultConstructor(type))
                required = "new()";
            else
                required = variables[i].GetGenericParameterConstraints().Select(Substitute)
                    .FirstOrDefault(bound => !MeetsTypeBound(type, bound))?.ToString();
            if (required != null)
            {
                failure = $"{method.DeclaringType}.{method.Name} requires {variables[i].Name} to satisfy {required}. Type argument {type} does not satisfy this constraint.";
                return null;
            }
        }
        if (inferred.Any(NeedsProjection))
        {
            // The reference assembly cannot construct a MethodInfo with a parameter owned by our TypeBuilder.
            // Keep the declaration open until emitting its MethodSpec.
            openArguments = inferred;
            return method;
        }
        return method.MakeGenericMethod(inferred);
    }
}
