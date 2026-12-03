using System.Diagnostics;
using System.Text.Json;

namespace Neo.LanguageServer;

internal sealed record ProjectInputs(string[] Sources, string[] References, Neo.Compiler.Emit.NullCheckMode NullChecks);

// Discover projects from open files. Only evaluate projects inside client-supplied workspace roots.
internal sealed class ProjectWorkspace
{
    private readonly List<string> roots = [];
    private readonly Dictionary<string, ProjectInputs> projects = [];
    private readonly Dictionary<string, (DateTime Modified, long Length, Document Snapshot)> disk = [];

    public void Initialize(JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Object) return;
        if (options.TryGetProperty("workspaceFolders", out var folders) && folders.ValueKind == JsonValueKind.Array)
            foreach (var folder in folders.EnumerateArray()) AddRoot(folder.GetProperty("uri"));
        if (roots.Count == 0 && options.TryGetProperty("rootUri", out var root)) AddRoot(root);
    }

    private void AddRoot(JsonElement value)
    {
        if (Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) && uri.IsFile)
            roots.Add(Path.GetFullPath(uri.LocalPath));
    }

    public void Invalidate()
    {
        projects.Clear();
        disk.Clear();
    }

    private IEnumerable<string> FindProjects(string documentUri)
    {
        if (!Uri.TryCreate(documentUri, UriKind.Absolute, out var uri) || !uri.IsFile) yield break;
        var file = Path.GetFullPath(uri.LocalPath);
        var root = roots.Where(path => IsWithin(path, file)).MaxBy(path => path.Length);
        if (root == null) yield break;
        for (var dir = Directory.GetParent(file); dir != null && IsWithin(root, dir.FullName); dir = dir.Parent)
        {
            if (!dir.Exists) continue;
            var candidates = dir.GetFiles("*.neoproj");
            if (candidates.Length == 0) continue;
            foreach (var candidate in candidates) yield return candidate.FullName;
            yield break;
        }
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private ProjectInputs? Load(string path)
    {
        if (projects.TryGetValue(path, out var cached)) return cached;
        var inputs = Evaluate(path, resolve: true) ?? Evaluate(path, resolve: false);
        if (inputs != null) projects[path] = inputs;
        return inputs;
    }

    public ProjectInputs? ProjectFor(string uri)
    {
        foreach (var path in FindProjects(uri))
        {
            var inputs = Load(path);
            if (inputs != null && inputs.Sources.Any(source => new Uri(source).Equals(new Uri(uri)))) return inputs;
        }
        return null;
    }

    public IEnumerable<Document> Documents(IReadOnlyDictionary<string, Document> opened, string? from = null)
    {
        var seen = new HashSet<string>();
        foreach (var uri in from == null ? opened.Keys.AsEnumerable() : [from])
        {
            if (seen.Add(uri) && opened.TryGetValue(uri, out var snapshot)) yield return snapshot;
        }
        var inputsList = from == null ? opened.Keys.SelectMany(FindProjects).Distinct().Select(Load) : [ProjectFor(from)];
        foreach (var inputs in inputsList)
        {
            if (inputs == null) continue;
            foreach (var path in inputs.Sources)
            {
                var uri = new Uri(path).AbsoluteUri;
                if (!seen.Add(uri)) continue;
                if (opened.TryGetValue(uri, out var buffer))
                {
                    yield return buffer;
                    continue;
                }
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                if (!disk.TryGetValue(path, out var entry) || entry.Modified != info.LastWriteTimeUtc || entry.Length != info.Length)
                {
                    try
                    {
                        entry = (info.LastWriteTimeUtc, info.Length, new Document(uri, File.ReadAllText(path), 0));
                    }
                    catch (IOException) { continue; }
                    disk[path] = entry;
                }
                yield return entry.Snapshot;
            }
        }
    }

    private static ProjectInputs? Evaluate(string project, bool resolve)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var arg in new[] { "msbuild", project, "-nologo", "-v:q", "-p:DesignTimeBuild=true",
            "-p:BuildProjectReferences=false", "-getProperty:NeoNullCheck", "-getItem:Compile,ReferencePath" }) start.ArgumentList.Add(arg);
        if (resolve) start.ArgumentList.Add("-target:ResolveReferences");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10000))
        {
            process.Kill(entireProcessTree: true);
            Console.Error.WriteLine($"Timed out evaluating {project}");
            return null;
        }
        if (process.ExitCode != 0)
        {
            Console.Error.WriteLine(stderr.GetAwaiter().GetResult());
            return null;
        }
        using var json = JsonDocument.Parse(stdout.GetAwaiter().GetResult());
        var items = json.RootElement.GetProperty("Items");
        string[] Paths(string type) => items.GetProperty(type).EnumerateArray()
            .Select(item => item.GetProperty("FullPath").GetString()!).Distinct().ToArray();
        var strict = json.RootElement.GetProperty("Properties").GetProperty("NeoNullCheck").GetString() == "strict";
        return new(Paths("Compile"), Paths("ReferencePath"), strict ? Neo.Compiler.Emit.NullCheckMode.Strict : Neo.Compiler.Emit.NullCheckMode.Relaxed);
    }
}
