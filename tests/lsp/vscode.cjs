const vscode = require("vscode");
const assert = require("node:assert/strict");

exports.run = async function () {
    const root = vscode.workspace.workspaceFolders[0].uri;
    const doc = await vscode.workspace.openTextDocument(vscode.Uri.joinPath(root, "main.neo"));
    const editor = await vscode.window.showTextDocument(doc);
    assert.equal(doc.languageId, "neo");
    const extension = vscode.extensions.getExtension("neolang.neo-language-client");
    for (let i = 0; i < 200 && !extension.isActive; i++) await new Promise(resolve => setTimeout(resolve, 50));
    assert(extension.isActive, "Opening a .neo file should activate the installed extension");
    const semantic = await vscode.commands.executeCommand("vscode.provideDocumentSemanticTokens", doc.uri);
    assert(semantic && semantic.data.length >= 5, "Expected highlighting tokens from the server");
    const body = doc.getText().indexOf("Console.WriteLine");
    const line = doc.lineAt(doc.positionAt(body).line);
    await editor.edit(edit => edit.delete(new vscode.Range(line.range.start, doc.positionAt(body))));
    const formatted = await vscode.commands.executeCommand("vscode.executeFormatDocumentProvider", doc.uri, { tabSize: 4, insertSpaces: true });
    assert(formatted.some(edit => edit.newText === "    "), "Expected indentation edit");
    const at = word => doc.positionAt(doc.getText().indexOf(word) + 2);
    const definitions = await vscode.commands.executeCommand("vscode.executeDefinitionProvider", doc.uri, at("sibling"));
    assert.equal(definitions[0].uri.toString(), vscode.Uri.joinPath(root, "other.neo").toString());
    const completion = await vscode.commands.executeCommand("vscode.executeCompletionItemProvider", doc.uri, at("WriteLine"));
    assert(completion.items.some(item => item.label === "WriteLine"));
    const bad = '\nfun invalid() {\nvar a = "hello"\na.Something\nvar v : string = "ok"\nv = 42\n}';
    await editor.edit(edit => edit.insert(doc.positionAt(doc.getText().length), bad));
    async function waitFor(check) {
        for (let i = 0; i < 200; i++) {
            if (check(vscode.languages.getDiagnostics(doc.uri))) return;
            await new Promise(resolve => setTimeout(resolve, 50));
        }
        throw new Error("Unexpected diagnostics: " + JSON.stringify(vscode.languages.getDiagnostics(doc.uri)));
    }
    await waitFor(ds => ds.some(d => doc.getText(d.range) === "Something" && d.message.includes("Something")) &&
        ds.some(d => d.message.includes("System.String") && d.message.includes("System.Int32")));
    await vscode.commands.executeCommand("workbench.action.files.revert");
    await waitFor(ds => !ds.some(d => d.source === "neo"));
    const end = doc.positionAt(doc.getText().length);
    await editor.edit(edit => edit.insert(end, "\n`"));
    for (let i = 0; i < 100; i++) {
        if (vscode.languages.getDiagnostics(doc.uri).some(d => d.source === "neo")) {
            await vscode.commands.executeCommand("workbench.action.files.revert");
            console.log("VS Code Neolang integration passed");
            return;
        }
        await new Promise(resolve => setTimeout(resolve, 50));
    }
    throw new Error("No Neolang diagnostic received after editing");
};
