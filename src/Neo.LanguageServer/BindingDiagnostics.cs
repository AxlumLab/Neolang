using Neo.Compiler.Diagnose;
using Neo.Compiler.Emit;

namespace Neo.LanguageServer;

// One background worker owns its project cache. A newer snapshot supersedes queued edits.
internal sealed class BindingDiagnostics(Action<string, int, List<object>> publish)
{
    public ProjectWorkspace Workspace { get; } = new();
    private readonly object gate = new();
    private Dictionary<string, Document> pending = [];
    private long generation;
    private bool running;
    private bool invalidate;
    private HashSet<string> marked = [];

    public void Schedule(Dictionary<string, Document> opened, bool reload = false)
    {
        lock (gate)
        {
            pending = new(opened);
            generation++;
            invalidate |= reload;
            if (running) return;
            running = true;
            _ = Task.Run(Run);
        }
    }

    private async Task Run()
    {
        while (true)
        {
            long version;
            lock (gate) version = generation;
            await Task.Delay(180);
            Dictionary<string, Document> opened;
            lock (gate)
            {
                if (version != generation) continue;
                opened = pending;
                if (invalidate) Workspace.Invalidate();
                invalidate = false;
            }
            var found = new Dictionary<string, List<object>>();
            try
            {
                var checkedProjects = new HashSet<ProjectInputs>();
                foreach (var uri in opened.Keys)
                {
                    var project = Workspace.ProjectFor(uri);
                    if (project != null && !checkedProjects.Add(project)) continue;
                    var files = Workspace.Documents(opened, uri).Where(d => d.Diagnostics.Count == 0)
                        .Select(d => d.Parsed).ToArray();
                    foreach (var error in ClrCompiler.CheckBindings(files, project?.References.Where(File.Exists) ?? [], project?.NullChecks ?? NullCheckMode.Relaxed))
                    {
                        var loc = error.Location;
                        if (!opened.TryGetValue(loc.Path, out var target) || loc.Line <= 0 || loc.Column <= 0) continue;
                        var token = target.Tokens.FirstOrDefault(t => t.Line == loc.Line && t.Cursor == loc.Column);
                        int line = loc.Line - 1, character = loc.Column - 1;
                        var range = new { start = new { line, character }, end = new { line, character = character + Math.Max(1, token.Value?.Length ?? 0) } };
                        if (!found.TryGetValue(loc.Path, out var diagnostics)) found[loc.Path] = diagnostics = [];
                        diagnostics.Add(new { range, severity = error.Level == DiagnosticLevel.Error ? 1 : 2, source = "neo", message = error.Message });
                    }
                    lock (gate) if (version != generation) break;
                }
            }
            catch (Exception error) { Console.Error.WriteLine($"Binding diagnostics: {error.Message}"); }
            lock (gate)
            {
                if (version != generation) continue;
                foreach (var uri in found.Keys.Union(marked))
                    if (opened.TryGetValue(uri, out var doc))
                        publish(uri, doc.Version, [..doc.Diagnostics, ..found.GetValueOrDefault(uri) ?? []]);
                marked = found.Keys.ToHashSet();
                running = false;
                return;
            }
        }
    }
}
