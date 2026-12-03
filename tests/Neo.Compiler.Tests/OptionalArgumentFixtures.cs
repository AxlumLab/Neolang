using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Neo.Compiler.Tests;

public sealed class OptionalFixture(int start = 40)
{
    public int Add(int n = 2) => start + n;
    public static string Label(string prefix = "value", DayOfWeek day = DayOfWeek.Friday) => $"{prefix}/{day}";
    public static decimal Price(decimal amount = 12.50m) => amount;
    public static DateTime Stamp([Optional, DateTimeConstant(1234)] DateTime date) => date;
    public static T Echo<T>(T value = default!) => value;
    public static int Pick(int x) => 1;
    public static int Pick(int x, int y = 0) => 2;
    public static int Ambiguous(int x = 0) => 1;
    public static int Ambiguous(string x = "") => 2;
    public static int Required(int x, int y = 2) => x + y;
}

public static class OptionalExtensions
{
    public static int Plus(this int x, int extra = 3) => x + extra;
}

public sealed record CallerDetails
{
    public string Member { get; }
    public string File { get; }
    public int Line { get; }

    public CallerDetails([CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        => (Member, File, Line) = (member, file, line);
}

public static class CallerExtensions
{
    public static string Describe(this string value, [CallerArgumentExpression(nameof(value))] string expression = "") => expression;
    public static string Capture(long value, [CallerArgumentExpression(nameof(value))] string expression = "") => expression;
}
