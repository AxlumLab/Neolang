const vscode = require("vscode");
const { LanguageClient } = require("vscode-languageclient/node");

let client;
async function activate(context) {
    require("./projects").registerProjects(context);
    const configured = vscode.workspace.getConfiguration("neolang").get("serverPath");
    const server = configured ? { command: configured } :
        { command: "dotnet", args: [context.asAbsolutePath("server/Neo.LanguageServer.dll")] };
    const watcher = vscode.workspace.createFileSystemWatcher("**/*.{neo,neoproj,props,targets}");
    const assets = vscode.workspace.createFileSystemWatcher("**/project.assets.json");
    context.subscriptions.push(watcher, assets);
    client = new LanguageClient("neolang", "Neolang", server, {
        documentSelector: [{ scheme: "file", language: "neo" }, { scheme: "untitled", language: "neo" }],
        initializationOptions: { projectEvaluation: vscode.workspace.isTrusted },
        synchronize: { fileEvents: [watcher, assets] }
    });
    await client.start();
}
async function deactivate() {
    if (client) await client.stop();
}
module.exports = { activate, deactivate };
