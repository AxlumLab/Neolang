using System.Text;

namespace Neo.Compiler.Syntax;

public sealed class TreeNode
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public List<TreeNode> Nodes { get; } = [];

    public TreeNode AddChild(string name, string value = "")
    {
        var child = new TreeNode { Name = name, Value = value };
        Nodes.Add(child);
        return child;
    }
}

public interface IDebugPrintable
{
    void DebugPrint(DebugOutput output);
}

public abstract class DebugOutput
{
    protected TreeNode Root { get; } = new();
    private TreeNode? _current;
    private readonly Stack<TreeNode?> _stack = new();

    public void BeginRoot(string name)
    {
        Root.Name = name;
        Root.Value = string.Empty;
        Root.Nodes.Clear();
        _stack.Clear();
        _current = Root;
    }

    public void EndRoot()
    {
        _current = null;
    }

    public void BeginObject(string name)
    {
        if (_current is null)
        {
            throw new InvalidOperationException("DebugOutput has no active root node.");
        }

        var node = _current.AddChild(name);
        _stack.Push(_current);
        _current = node;
    }

    public void EndObject()
    {
        if (_stack.Count == 0)
        {
            return;
        }

        _current = _stack.Pop();
    }

    public void PrintItem(string label, string value)
    {
        if (_current is null)
        {
            throw new InvalidOperationException("DebugOutput has no active root node.");
        }

        _current.AddChild(label, value);
    }

    public void PrintItem<T>(string label, T value)
        => PrintItem(label, value?.ToString() ?? string.Empty);

    public void PrintArray<T>(string label, IEnumerable<T> items, Action<DebugOutput, T> printer)
    {
        BeginObject(label);
        foreach (var item in items)
        {
            printer(this, item);
        }
        EndObject();
    }

    public void PrintArrayItem(string value)
    {
        if (_current is null)
        {
            throw new InvalidOperationException("DebugOutput has no active root node.");
        }

        _current.AddChild(value);
    }

    public void PrintChild(string label, IDebugPrintable? child)
    {
        if (child is null)
        {
            PrintItem(label, "<null>");
            return;
        }

        BeginObject(label);
        child.DebugPrint(this);
        EndObject();
    }

    public void PrintChildren<T>(string label, IReadOnlyList<T> items) where T : IDebugPrintable
    {
        if (items.Count == 0)
        {
            PrintItem(label, "<empty>");
            return;
        }

        BeginObject(label);
        for (int i = 0; i < items.Count; i++)
        {
            BeginObject($"[{i}]");
            items[i].DebugPrint(this);
            EndObject();
        }
        EndObject();
    }

    protected static void WriteTree(TreeNode root, TextWriter writer)
    {
        writer.Write(root.Name);
        if (!string.IsNullOrEmpty(root.Value))
        {
            writer.Write(": ");
            writer.Write(root.Value);
        }
        writer.WriteLine();

        for (int i = 0; i < root.Nodes.Count; i++)
        {
            WriteSubTree(root.Nodes[i], writer, string.Empty, i + 1 == root.Nodes.Count);
        }
    }

    private static void WriteSubTree(TreeNode node, TextWriter writer, string prefix, bool isLast)
    {
        const string mid = "├── ";
        const string lastPref = "└── ";
        const string vert = "│   ";
        const string space = "    ";

        writer.Write(prefix);
        writer.Write(isLast ? lastPref : mid);
        writer.Write(node.Name);
        if (!string.IsNullOrEmpty(node.Value))
        {
            if (!string.IsNullOrEmpty(node.Name))
            {
                writer.Write(": ");
            }
            writer.Write(node.Value);
        }
        writer.WriteLine();

        var nextPrefix = prefix + (isLast ? space : vert);
        for (int i = 0; i < node.Nodes.Count; i++)
        {
            WriteSubTree(node.Nodes[i], writer, nextPrefix, i + 1 == node.Nodes.Count);
        }
    }

    public abstract bool Print();
}

public sealed class ConsoleDebugOutput : DebugOutput
{
    public override bool Print()
    {
        WriteTree(Root, Console.Out);
        return true;
    }
}

public sealed class StringDebugOutput : DebugOutput
{
    public string Result { get; private set; } = string.Empty;

    public override bool Print()
    {
        using var sw = new StringWriter(new StringBuilder());
        WriteTree(Root, sw);
        Result = sw.ToString();
        return true;
    }
}

public sealed class FileDebugOutput(string path) : DebugOutput
{
    public override bool Print()
    {
        using var writer = new StreamWriter(path, append: false, Encoding.UTF8);
        WriteTree(Root, writer);
        return true;
    }
}
