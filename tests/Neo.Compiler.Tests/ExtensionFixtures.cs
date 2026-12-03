using System.Diagnostics.CodeAnalysis;

namespace Neo.Compiler.Tests.ExtensionFixtures
{
    public sealed class Receiver
    {
        public int Choose(int n) => n + 1;
    }

    public static class FirstExtensions
    {
        public static int Choose(this Receiver value, int n) => -1;
        public static int Choose(this Receiver value, string text) => text.Length;
        public static int Shared(this string value) => 1;
        public static bool HasText([NotNullWhen(true)] this string? value) => !string.IsNullOrEmpty(value);
        public static void Bump(this ref int value) => value++;
        public static int Twice(this in int value) => value * 2;
        public static TResult MapTwice<T, TMiddle, TResult>(this T value, Func<TMiddle, TResult> finish, Func<T, TMiddle> start) =>
            finish(start(value));

        public static int Ordinary(string value) => 0;
    }
}

namespace Neo.Compiler.Tests.OtherExtensions
{
    public static class SecondExtensions
    {
        public static int Shared(this string value) => 2;
    }
}
