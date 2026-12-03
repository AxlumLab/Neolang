namespace Neo.Compiler.Tests;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class MetadataTagAttribute(string name) : Attribute
{
    public string Name { get; } = name;
    public DayOfWeek Day { get; set; }
    public bool Enabled;
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Enum)]
public sealed class SchemaAttribute(Type model, string?[] names) : Attribute
{
    public Type Model { get; } = model;
    public string?[] Names { get; } = names;
    public Type?[]? Types { get; set; }
    public object?[]? Values { get; set; }
    public DayOfWeek[]? Days { get; set; }
}
