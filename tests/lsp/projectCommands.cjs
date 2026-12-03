// Open a neoconsole template project in the extension test host with netcoredbg configured.
const vscode = require("vscode");
const assert = require("node:assert/strict");

exports.run = async function () {
    const root = vscode.workspace.workspaceFolders[0].uri;
    const uri = vscode.Uri.joinPath(root, "main.neo");
    const doc = await vscode.workspace.openTextDocument(uri);
    await vscode.window.showTextDocument(doc);
    await vscode.extensions.getExtension("neolang.neo-language-client").activate();
    assert.notEqual(await vscode.commands.executeCommand("neolang.build"), false);
    await vscode.commands.executeCommand("neolang.showBuildLog");

    const exited = new Promise(resolve => {
        const subscription = vscode.tasks.onDidEndTaskProcess(e => {
            if (e.execution.task.source === "Neolang") {
                subscription.dispose();
                resolve(e.exitCode);
            }
        });
    });
    assert.notEqual(await vscode.commands.executeCommand("neolang.run"), false);
    assert.equal(await timeout(exited), 0);

    const line = doc.positionAt(doc.getText().indexOf("Console.WriteLine")).line;
    const breakpoint = new vscode.SourceBreakpoint(new vscode.Location(uri, new vscode.Position(line, 0)));
    let tracker;
    const stopped = new Promise((resolve, reject) => {
        tracker = vscode.debug.registerDebugAdapterTrackerFactory("neolang", {
            createDebugAdapterTracker(session) {
                return { async onDidSendMessage(message) {
                    if (message.event !== "stopped") return;
                    try {
                        assert.equal(message.body.reason, "breakpoint");
                        const trace = await session.customRequest("stackTrace", { threadId: message.body.threadId });
                        resolve(trace.stackFrames[0]);
                    } catch (error) { reject(error); }
                } };
            }
        });
    });
    vscode.debug.addBreakpoints([breakpoint]);
    try {
        assert.notEqual(await vscode.commands.executeCommand("neolang.debug"), false);
        const frame = await timeout(stopped);
        assert.equal(frame.source.path, uri.fsPath);
        assert.equal(frame.line, line + 1);
        console.log("Neolang build, run and source breakpoint passed");
    } finally {
        tracker.dispose();
        vscode.debug.removeBreakpoints([breakpoint]);
        await vscode.debug.stopDebugging();
    }
};

async function timeout(promise) {
    let timer;
    try {
        return await Promise.race([promise, new Promise((_, reject) => {
            timer = setTimeout(() => reject(new Error("Timed out waiting for VS Code")), 30000);
        })]);
    } finally { clearTimeout(timer); }
}
