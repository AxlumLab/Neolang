using System.Reflection;
using System.Reflection.Emit;

namespace Neo.Compiler.Emit;

internal readonly record struct NumericConversion(OpCode Instruction, bool UnsignedFloat, MethodInfo? Operator = null)
{
    public void Emit(ILGenerator il)
    {
        if (Operator != null) il.Emit(OpCodes.Call, Operator);
        if (UnsignedFloat) il.Emit(OpCodes.Conv_R_Un);
        if (Instruction != OpCodes.Nop) il.Emit(Instruction);
    }

    public static bool TryBind(Type from, Type to, Assembly core, out NumericConversion conversion, bool explicitCast = false)
    {
        conversion = default;
        if (from.Assembly != core || to.Assembly != core || from.Namespace != "System" || to.Namespace != "System")
            return false;
        string dest = to.Name;
        bool allowed = from.Name switch
        {
            "SByte" => dest is "Int16" or "Int32" or "Int64" or "Single" or "Double",
            "Byte" => dest is "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64" or "Single" or "Double",
            "Int16" => dest is "Int32" or "Int64" or "Single" or "Double",
            "UInt16" or "Char" => dest is "Int32" or "UInt32" or "Int64" or "UInt64" or "Single" or "Double"
                || from.Name == "Char" && dest == "UInt16",
            "Int32" => dest is "Int64" or "Single" or "Double",
            "UInt32" => dest is "Int64" or "UInt64" or "Single" or "Double",
            "Int64" or "UInt64" => dest is "Single" or "Double",
            "Single" => dest == "Double",
            _ => false
        };
        if (!allowed)
        {
            if (!explicitCast || !IsNumeric(from.Name) || !IsNumeric(dest)) return false;
            if (from == to)
            {
                conversion = new(OpCodes.Nop, false);
                return true;
            }
            if (from.Name == "Decimal" || dest == "Decimal")
            {
                var decimalType = from.Name == "Decimal" ? from : to;
                var method = decimalType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .SingleOrDefault(m => m.Name is "op_Implicit" or "op_Explicit" && m.ReturnType == to &&
                        m.GetParameters() is [var arg] && arg.ParameterType == from);
                if (method == null) return false;
                conversion = new(OpCodes.Nop, false, method);
                return true;
            }
        }
        bool unsigned = from.Name is "Byte" or "UInt16" or "Char" or "UInt32" or "UInt64";
        bool floating = from.Name is "Single" or "Double";
        var instruction = dest switch
        {
            "SByte" => floating ? OpCodes.Conv_Ovf_I1 : OpCodes.Conv_I1,
            "Byte" => floating ? OpCodes.Conv_Ovf_U1 : OpCodes.Conv_U1,
            "Int16" => floating ? OpCodes.Conv_Ovf_I2 : OpCodes.Conv_I2,
            "UInt16" or "Char" => floating ? OpCodes.Conv_Ovf_U2 : OpCodes.Conv_U2,
            "Int32" => floating ? OpCodes.Conv_Ovf_I4 : OpCodes.Conv_I4,
            "UInt32" => floating ? OpCodes.Conv_Ovf_U4 : OpCodes.Conv_U4,
            "Int64" when floating => OpCodes.Conv_Ovf_I8,
            "UInt64" when floating => OpCodes.Conv_Ovf_U8,
            "Int64" or "UInt64" => unsigned ? OpCodes.Conv_U8 : OpCodes.Conv_I8,
            "Single" => OpCodes.Conv_R4,
            "Double" => OpCodes.Conv_R8,
            _ => throw new InvalidOperationException($"Unknown numeric destination {dest}.")
        };
        if (allowed && dest is ("Int16" or "UInt16" or "Int32" or "UInt32")) instruction = OpCodes.Nop;
        conversion = new(instruction, unsigned && dest is ("Single" or "Double"));
        return true;
    }
    private static bool IsNumeric(string name) => name is "SByte" or "Byte" or "Int16" or "UInt16" or "Char" or
        "Int32" or "UInt32" or "Int64" or "UInt64" or "Single" or "Double" or "Decimal";
}
