using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;

namespace Neo.Compiler.Emit;

// PersistedAssemblyBuilder inspects modified parameter types when encoding a MemberRef.
// MetadataLoadContext's modified generic types do not implement GetGenericTypeDefinition.
// For plain signatures expose the original reference-pack type to the signature encoder.
// A method specification may reference generic parameters owned by the assembly under construction.
// Keep those arguments separate from the open declaration in the reference assembly.
internal sealed class ReferenceMethod(MethodInfo source, Type[]? emittedArguments = null, Type? declaringInstance = null) : MethodInfo
{
    // A MemberRef has a constructed parent but a signature from the open declaration.
    // Retain both when Reflection.Emit asks the parent for the original member.
    private sealed class ConstructedParent(Type type) : TypeDelegator(type)
    {
        public override bool IsConstructedGenericType => true;
        public override Type[] GetGenericArguments() => typeImpl.GetGenericArguments();
        public override Type GetGenericTypeDefinition() => new OpenParent(typeImpl.GetGenericTypeDefinition());
    }

    private sealed class OpenParent(Type type) : TypeDelegator(type)
    {
        public override MemberInfo GetMemberWithSameMetadataDefinitionAs(MemberInfo member)
        {
            if (member is ReferenceConstructor ctor) return ctor.Source;
            var original = typeImpl.GetMemberWithSameMetadataDefinitionAs(((ReferenceMethod)member).Source);
            return new ReferenceMethod((MethodInfo)original);
        }
    }

    internal sealed class ReferenceConstructor(ConstructorInfo source, Type instance) : ConstructorInfo
    {
        public ConstructorInfo Source => source;
        public override Type DeclaringType => new ConstructedParent(instance);
        public override Type ReflectedType => instance;
        public override Module Module => source.Module;
        public override string Name => source.Name;
        public override MethodAttributes Attributes => source.Attributes;
        public override CallingConventions CallingConvention => source.CallingConvention;
        public override RuntimeMethodHandle MethodHandle => source.MethodHandle;
        public override MethodImplAttributes GetMethodImplementationFlags() => source.GetMethodImplementationFlags();
        public override ParameterInfo[] GetParameters() => source.GetParameters();
        public override object[] GetCustomAttributes(bool inherit) => source.GetCustomAttributes(inherit);
        public override object[] GetCustomAttributes(Type type, bool inherit) => source.GetCustomAttributes(type, inherit);
        public override bool IsDefined(Type type, bool inherit) => source.IsDefined(type, inherit);
        public override object Invoke(BindingFlags flags, Binder? binder, object?[]? args, CultureInfo? culture) => throw new NotSupportedException();
        public override object Invoke(object? obj, BindingFlags flags, Binder? binder, object?[]? args, CultureInfo? culture) => throw new NotSupportedException();
    }

    private MethodInfo Source => source;
    public static MethodInfo ForEmit(MethodInfo method)
    {
        if (method is ReferenceMethod) return method;
        if (method is MethodBuilder)
        {
            var owner = method.DeclaringType!;
            return owner.IsGenericTypeDefinition ? TypeBuilder.GetMethod(owner.MakeGenericType(owner.GetGenericArguments()), method) : method;
        }
        if (method.IsGenericMethod) return new ReferenceMethod(method);
        if (!method.ReturnType.IsGenericType && !method.GetParameters().Any(p => p.ParameterType.IsGenericType))
            return method;
        return new ReferenceMethod(method);
    }

    private sealed class Parameter(ParameterInfo source) : ParameterInfo
    {
        public override Type ParameterType => source.ParameterType;
        public override Type GetModifiedParameterType() => source.ParameterType;
        public override Type[] GetRequiredCustomModifiers() => source.GetRequiredCustomModifiers();
        public override Type[] GetOptionalCustomModifiers() => source.GetOptionalCustomModifiers();
    }

    public override ParameterInfo ReturnParameter => new Parameter(source.ReturnParameter);
    public override ParameterInfo[] GetParameters() => source.GetParameters().Select(p => (ParameterInfo)new Parameter(p)).ToArray();
    public override MethodAttributes Attributes => source.Attributes;
    public override CallingConventions CallingConvention => source.CallingConvention;
    public override string Name => source.Name;
    public override Type? DeclaringType => (declaringInstance ?? source.DeclaringType) is { IsConstructedGenericType: true } parent
        ? new ConstructedParent(parent) : source.DeclaringType;
    public override Type? ReflectedType => source.ReflectedType;
    public override Module Module => source.Module;
    public override int MetadataToken => source.MetadataToken;
    public override Type ReturnType => source.ReturnType;
    public override ICustomAttributeProvider ReturnTypeCustomAttributes => source.ReturnTypeCustomAttributes;
    public override RuntimeMethodHandle MethodHandle => source.MethodHandle;
    public override MethodImplAttributes GetMethodImplementationFlags() => source.GetMethodImplementationFlags();
    public override MethodInfo GetBaseDefinition() => source.GetBaseDefinition();
    public override bool IsGenericMethod => source.IsGenericMethod;
    public override bool IsGenericMethodDefinition => emittedArguments == null && source.IsGenericMethodDefinition;
    public override bool ContainsGenericParameters => source.ContainsGenericParameters;
    public override MethodInfo GetGenericMethodDefinition() => new ReferenceMethod(emittedArguments == null ? source.GetGenericMethodDefinition() : source, declaringInstance: declaringInstance);
    public override Type[] GetGenericArguments() => emittedArguments ?? source.GetGenericArguments();
    public override object[] GetCustomAttributes(bool inherit) => source.GetCustomAttributes(inherit);
    public override object[] GetCustomAttributes(Type type, bool inherit) => source.GetCustomAttributes(type, inherit);
    public override bool IsDefined(Type type, bool inherit) => source.IsDefined(type, inherit);
    public override object? Invoke(object? obj, BindingFlags flags, Binder? binder, object?[]? parameters, CultureInfo? culture) =>
        throw new NotSupportedException();
}
