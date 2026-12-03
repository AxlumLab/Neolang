using System.Diagnostics.CodeAnalysis;

namespace Neo.Compiler.Tests;

public static class ReferenceContractFixtures
{
    public static List<List<string?>> Nested() => [];
    public static void Mutate(List<List<string?>> items) => items.Add([null]);
    public static void WriteMaybe([MaybeNull] out string value) => value = null;
    public static void WriteRequired([NotNull] out string? value) => value = "ready";
    public static void ReadRequired([DisallowNull] ref string? value) => _ = value.Length;
}

#nullable disable
public static class LegacyReferenceFixture
{
    public static string Read() => null;
    public static string Text = null;
    public static string[] Items => [null];
}
#nullable restore
