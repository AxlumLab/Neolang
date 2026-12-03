"""Run against an installed neo-lsp or a dotnet <server.dll> command."""
import json
import subprocess
import sys
import tempfile
import time
from pathlib import Path

fixture = tempfile.TemporaryDirectory()
root = Path(fixture.name)
props = Path(__file__).resolve().parents[2] / "build/Neolang.props"
(root / "Sample.neoproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <Import Project="{props}" />
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><Compile Remove="excluded.neo" /></ItemGroup>
</Project>""")
(root / "中文.neo").write_text("fun diskVersion() i32 { return 1; }")
(root / "other.neo").write_text("fun sibling() i32 { return 2; }")
(root / "excluded.neo").write_text("fun excluded() i32 { return 3; }")
uri = (root / "中文.neo").as_uri()
source = (Path(__file__).resolve().parents[2] / "templates/console/main.neo").read_text()
source = source.replace("import System;", "import System;\nimport System.Collections.Generic;")
source = source.replace("return 0;", """var counts = new Dictionary<string,i32>();
    if (true) {
        var counts = new List<string>();
        counts.Add("inner");
    }
    var n = 0;
    counts.TryGetValue("x", out n);
    return sibling();""")
subprocess.run(["dotnet", "restore", str(root / "Sample.neoproj")], check=True, stdout=subprocess.DEVNULL)
for i in range(128):
    (root / f"library{i}.neo").write_text("\n".join(
        f"fun item{i}_{n}() i32 {{ return {n}; }}" for n in range(16)))
frames = []


def send(method, params=None, request_id=None):
    message = {"jsonrpc": "2.0", "method": method}
    if params is not None:
        message["params"] = params
    if request_id is not None:
        message["id"] = request_id
    body = json.dumps(message, ensure_ascii=False).encode()
    frames.append(f"Content-Length: {len(body)}\r\n\r\n".encode() + body)


def change(version, text):
    send("textDocument/didChange", {"textDocument": {"uri": uri, "version": version},
                                    "contentChanges": [{"text": text}]})


send("initialize", {"capabilities": {}, "rootUri": root.as_uri()}, 1)
send("initialized", {})
send("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "neo",
                                               "version": 1, "text": source}})
send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, "outline")
send("workspace/symbol", {"query": ""}, "project")
send("workspace/symbol", {"query": "item"}, "all-library")


def query(method, word, offset):
    lines = source.splitlines()
    line = next(i for i, text in enumerate(lines) if word in text)
    send("textDocument/" + method, {"textDocument": {"uri": uri},
         "position": {"line": line, "character": lines[line].index(word) + offset}}, method)


query("definition", "sibling", 2)
query("hover", "sibling", 2)
query("completion", "Console.WriteLine", len("Console.Wr"))
query("completion", "counts.TryGetValue", len("counts."))
query("hover", "counts.TryGetValue", len("counts.Try"))
query("completion", "counts.Add", len("counts."))
send("textDocument/definition", {"textDocument": {"uri": uri}}, "invalid-params")
frames.append(b"Content-Length: 1\r\n\r\n{")
bad = 'import System;\r\n/* 中文😀 */ `'
change(2, bad)
change(1, source)
send("textDocument/didChange", {
    "textDocument": {"uri": uri, "version": 3},
    "contentChanges": [
        {"range": {"start": {"line": 1, "character": 11}, "end": {"line": 1, "character": 12}},
         "text": "\r\nfun changed() i32 { return 1; }"},
        {"range": {"start": {"line": 2, "character": 4}, "end": {"line": 2, "character": 11}},
         "text": "edited"}
    ]})
send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, "edited")
for version in range(4, 204):
    change(version, f"fun revision{version}() i32 {{ return {version}; }}")
send("textDocument/documentSymbol", {"textDocument": {"uri": uri}}, "last")
send("textDocument/didClose", {"textDocument": {"uri": uri}})
wordcount = Path(__file__).resolve().parents[2] / "tests/wordcount/main.neo"
send("textDocument/didOpen", {"textDocument": {"uri": wordcount.as_uri(), "languageId": "neo",
                                               "version": 1, "text": wordcount.read_text()}})
send("shutdown", request_id=2)
send("exit")

started = time.monotonic()
out = subprocess.run(sys.argv[1:] or ["neo-lsp"], input=b"".join(frames),
                     check=True, stdout=subprocess.PIPE, timeout=20).stdout
responses = []
while out:
    header, body = out.split(b"\r\n\r\n", 1)
    length = int(header.split(b":")[1])
    responses.append(json.loads(body[:length]))
    out = body[length:]
init, opened, outline, project, library, definition, hover, completion, generic, generic_hover, inner, invalid_params, parse_error, invalid, corrected, edited = responses[:16]
burst = responses[16:-4]
last, closed, sample, shutdown = responses[-4:]
assert sample["params"]["diagnostics"] == [], sample
assert [r["params"]["version"] for r in burst] == list(range(4, 204))
assert last["result"][0]["name"] == "revision203"
assert invalid_params["error"]["code"] == -32602 and parse_error["error"]["code"] == -32700
assert len(library["result"]) == 2048
assert "Add" in {m["label"] for m in inner["result"]}
assert "TryGetValue" not in {m["label"] for m in inner["result"]}
assert init["result"]["capabilities"]["documentSymbolProvider"]
assert opened["params"]["diagnostics"] == [], opened
assert outline["id"] == "outline"
assert any(s["name"] == "main" and s["location"]["uri"] == uri for s in outline["result"])
project_names = {s["name"] for s in project["result"]}
assert project_names == {"main", "sibling"} | {f"item{i}_{n}" for i in range(128) for n in range(16)}
assert definition["result"]["uri"] == (root / "other.neo").as_uri(), definition
assert definition["result"]["range"] == {"start": {"line": 0, "character": 4}, "end": {"line": 0, "character": 11}}
assert hover["result"]["contents"]["value"] == "fun sibling() i32", hover
assert "WriteLine" in [item["label"] for item in completion["result"]], completion
assert "TryGetValue" in [item["label"] for item in generic["result"]], generic
assert "TryGetValue" in generic_hover["result"]["contents"]["value"], generic_hover
errors = invalid["params"]["diagnostics"]
assert invalid["params"]["version"] == 2 and errors, invalid
assert errors[0]["range"]["start"] == {"line": 1, "character": 11}, errors
assert corrected["params"]["version"] == 3 and corrected["params"]["diagnostics"] == []
assert [s["name"] for s in edited["result"]] == ["edited"]
assert init["result"]["capabilities"]["textDocumentSync"]["change"] == 2
assert closed["params"] == {"uri": uri, "diagnostics": []}
assert shutdown["result"] is None
fixture.cleanup()
print(f"LSP smoke test passed ({time.monotonic() - started:.2f}s server session)")
