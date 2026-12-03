using System.Text.Json;
using Neo.LanguageServer;

var rpc = new Transport(new BufferedStream(Console.OpenStandardInput()), Console.OpenStandardOutput());
var documents = new Dictionary<string, Document>(StringComparer.Ordinal);
var workspace = new ProjectWorkspace();
using var queries = new EditorQueries(workspace);
var bindings = new BindingDiagnostics((uri, version, diagnostics) => Publish(uri, version, diagnostics));
bool initialized = false;
bool shutdown = false;
while (true)
{
    JsonDocument? message;
    try { message = rpc.Read(); }
    catch (JsonException)
    {
        Error(null, -32700, "Parse error");
        continue;
    }
    catch (Exception e) when (e is IOException or InvalidDataException)
    {
        Console.Error.WriteLine($"LSP transport closed: {e.Message}");
        return 1;
    }
    using var frame = message;
    if (frame == null) break;
    var root = frame.RootElement;
    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String)
    {
        Error(null, -32600, "Invalid request");
        continue;
    }
    bool request = root.TryGetProperty("id", out var id);
    var method = m.GetString();
    if (method == "exit") return shutdown ? 0 : 1;
    if ((!initialized && method != "initialize") || shutdown)
    {
        if (request) Error(id, shutdown ? -32600 : -32002, shutdown ? "Server has shut down" : "Server not initialized");
        continue;
    }
    try
    {
        root.TryGetProperty("params", out var p);
        object? result = null;
        switch (method)
        {
            case "initialize" when !initialized && request:
                if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("initializationOptions", out var initOptions) ||
                    initOptions.ValueKind != JsonValueKind.Object ||
                    !initOptions.TryGetProperty("projectEvaluation", out var evaluate) || evaluate.ValueKind != JsonValueKind.False)
                {
                    workspace.Initialize(p);
                    bindings.Workspace.Initialize(p);
                }
                initialized = true;
                result = new { capabilities = new { positionEncoding = "utf-16",
                    semanticTokensProvider = new { legend = new { tokenTypes = Presentation.Legend, tokenModifiers = Array.Empty<string>() }, full = true },
                    documentFormattingProvider = true, textDocumentSync = new { openClose = true, change = 2 }, hoverProvider = true, definitionProvider = true, completionProvider = new { triggerCharacters = new[] { "." } }, workspaceSymbolProvider = true, documentSymbolProvider = true },
                    serverInfo = new { name = "neo-lsp" } };
                break;
            case "shutdown" when request:
                shutdown = true;
                break;
            case "textDocument/didOpen":
            case "textDocument/didChange":
                var doc = p.GetProperty("textDocument");
                var uri = String(doc, "uri");
                int version = doc.GetProperty("version").GetInt32();
                string text;
                if (method == "textDocument/didChange")
                {
                    if (!documents.TryGetValue(uri, out var previous) || version <= previous.Version) continue;
                    var changes = p.GetProperty("contentChanges");
                    if (changes.GetArrayLength() == 0) continue;
                    text = TextEdits.Apply(previous.Text, changes);
                }
                else text = String(doc, "text");
                var analysis = new Document(uri, text, version);
                documents[uri] = analysis;
                Publish(uri, version, analysis.Diagnostics);
                bindings.Schedule(documents);
                break;
            case "textDocument/didClose":
                var closed = String(p.GetProperty("textDocument"), "uri");
                documents.Remove(closed);
                bindings.Schedule(documents);
                Publish(closed, null, []);
                break;
            case "workspace/didChangeWatchedFiles":
                workspace.Invalidate();
                queries.Dispose();
                bindings.Schedule(documents, reload: true);
                break;
            case "textDocument/completion":
            case "textDocument/hover":
            case "textDocument/definition":
                var cursor = p.GetProperty("position");
                result = queries.Query(method, String(p.GetProperty("textDocument"), "uri"),
                    cursor.GetProperty("line").GetInt32(), cursor.GetProperty("character").GetInt32(), documents);
                break;
            case "workspace/symbol":
                var query = String(p, "query");
                result = workspace.Documents(documents).SelectMany(document => document.Symbols)
                    .Where(symbol => symbol.name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                break;
            case "textDocument/semanticTokens/full":
            case "textDocument/formatting":
                if (documents.TryGetValue(String(p.GetProperty("textDocument"), "uri"), out var current))
                {
                    if (method == "textDocument/semanticTokens/full") result = Presentation.Highlight(current);
                    else
                    {
                        var options = p.GetProperty("options");
                        result = Presentation.Format(current, options.GetProperty("tabSize").GetInt32(), options.GetProperty("insertSpaces").GetBoolean());
                    }
                }
                break;
            case "textDocument/documentSymbol":
                documents.TryGetValue(String(p.GetProperty("textDocument"), "uri"), out var snapshot);
                result = snapshot?.Symbols ?? [];
                break;
            default:
                if (request) Error(id, -32601, "Method not found");
                continue;
        }
        if (request) rpc.Write(new { jsonrpc = "2.0", id, result });
    }
    catch (Exception e) when (e is KeyNotFoundException or FormatException or InvalidOperationException or OverflowException)
    {
        Console.Error.WriteLine($"{method}: {e.Message}");
        if (request) Error(id, -32602, "Invalid parameters");
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"{method}: {e.Message}");
        if (request) Error(id, -32603, e.Message);
    }
}
return shutdown ? 0 : 1;

static string String(JsonElement value, string key) =>
    value.GetProperty(key).GetString() ?? throw new FormatException($"Missing {key}");

void Error(object? id, int code, string message) =>
    rpc.Write(new { jsonrpc = "2.0", id, error = new { code, message } });

void Publish(string uri, int? version, List<object> diagnostics) =>
    rpc.Write(new { jsonrpc = "2.0", method = "textDocument/publishDiagnostics",
        @params = version.HasValue ? (object)new { uri, version, diagnostics } : new { uri, diagnostics } });
