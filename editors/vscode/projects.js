const vscode = require("vscode");
const path = require("node:path");
const { spawn } = require("node:child_process");

async function selectProject(uri) {
    const active = uri ?? vscode.window.activeTextEditor?.document.uri;
    const projects = await vscode.workspace.findFiles("**/*.neoproj", "**/{bin,obj,node_modules,.git}/**");
    if (!projects.length) throw new Error("Open a workspace containing a .neoproj file.");
    if (active?.scheme === "file") {
        const exact = projects.find(p => p.fsPath === active.fsPath);
        if (exact) return exact;
        const folder = vscode.workspace.getWorkspaceFolder(active);
        const local = projects.filter(p => vscode.workspace.getWorkspaceFolder(p)?.uri.toString() === folder?.uri.toString());
        const parents = local.filter(p => {
            const relative = path.relative(path.dirname(p.fsPath), active.fsPath);
            return !relative.startsWith(".." + path.sep) && relative !== ".." && !path.isAbsolute(relative);
        });
        if (parents.length) {
            const nearest = parents.sort((a, b) => path.dirname(b.fsPath).length - path.dirname(a.fsPath).length)[0];
            const siblings = parents.filter(p => path.dirname(p.fsPath) === path.dirname(nearest.fsPath));
            if (siblings.length === 1) return nearest;
            return pick(siblings);
        }
        if (local.length) return pick(local);
    }
    return pick(projects);
}

async function pick(projects) {
    if (projects.length === 1) return projects[0];
    const choices = projects.map(uri => ({ label: vscode.workspace.asRelativePath(uri, true), uri }));
    choices.sort((a, b) => a.label.localeCompare(b.label));
    return (await vscode.window.showQuickPick(choices, { placeHolder: "Select a Neolang project" }))?.uri;
}

function registerProjects(context) {
    const output = vscode.window.createOutputChannel("Neolang Build");
    const builds = new Map();
    const children = new Set();
    context.subscriptions.push(output, { dispose() { for (const child of children) child.kill(); } });

    function dotnet(project, args, capture = false) {
        const cwd = path.dirname(project.fsPath);
        output.appendLine(`[${cwd}] dotnet ${args.map(a => /\s/.test(a) ? JSON.stringify(a) : a).join(" ")}`);
        return new Promise((resolve, reject) => {
            const child = spawn("dotnet", args, { cwd, windowsHide: true });
            children.add(child);
            let text = "";
            child.stdout.setEncoding("utf8");
            child.stderr.setEncoding("utf8");
            child.stdout.on("data", chunk => {
                if (capture) text += chunk;
                else output.append(chunk);
            });
            child.stderr.on("data", chunk => output.append(chunk));
            child.once("error", reject);
            child.once("close", code => {
                children.delete(child);
                if (code === 0) resolve(text);
                else {
                    if (text) output.append(text);
                    reject(new Error(`dotnet ${args[0]} failed (exit ${code}). See Neolang Build output.`));
                }
            });
        });
    }

    async function execute(action, uri) {
        if (!vscode.workspace.isTrusted) throw new Error("Trust this workspace to build or run a project.");
        const project = await selectProject(uri);
        if (!project) return;
        if (!(await vscode.workspace.saveAll(false))) throw new Error("Could not save changes before building.");
        const folder = vscode.workspace.getWorkspaceFolder(project);
        const cwd = path.dirname(project.fsPath);
        output.show(true);
        let build = builds.get(project.fsPath);
        if (!build) {
            build = dotnet(project, ["build", project.fsPath, "-c", "Debug", "--nologo"])
                .finally(() => builds.delete(project.fsPath));
            builds.set(project.fsPath, build);
        }
        await build;
        if (action === "build") return;
        const properties = JSON.parse(await dotnet(project, ["msbuild", project.fsPath, "-nologo",
            "-p:Configuration=Debug", "-getProperty:TargetPath,OutputType"], true)).Properties;
        if (!["exe", "winexe"].includes(properties.OutputType.toLowerCase()))
            throw new Error("This project builds a library. Select an executable project to run or debug.");
        const program = path.resolve(cwd, properties.TargetPath);
        if (action === "run") {
            const task = new vscode.Task({ type: "neolang", project: project.fsPath }, folder,
                `Run ${path.basename(project.fsPath)}`, "Neolang", new vscode.ProcessExecution("dotnet", [program], { cwd }));
            return vscode.tasks.executeTask(task);
        }
        const adapter = vscode.workspace.getConfiguration("neolang").get("netcoredbgPath");
        const type = !adapter && vscode.extensions.getExtension("ms-dotnettools.csharp") ? "coreclr" : "neolang";
        const started = await vscode.debug.startDebugging(folder, {
            type, request: "launch", name: `Debug ${path.basename(project.fsPath)}`, program, cwd,
            console: "internalConsole", stopAtEntry: false
        });
        if (!started) throw new Error("Debug session could not start. Install the C# debugger or configure neolang.netcoredbgPath.");
    }

    for (const action of ["build", "run", "debug"]) {
        context.subscriptions.push(vscode.commands.registerCommand(`neolang.${action}`, async uri => {
            try { return await execute(action, uri); }
            catch (error) {
                output.appendLine(error.message);
                void vscode.window.showErrorMessage(error.message);
                return false;
            }
        }));
    }
    context.subscriptions.push(
        vscode.commands.registerCommand("neolang.showBuildLog", () => output.show()),
        vscode.debug.registerDebugAdapterDescriptorFactory("neolang", {
            createDebugAdapterDescriptor() {
                if (!vscode.workspace.isTrusted) throw new Error("Debugging requires a trusted workspace.");
                const executable = vscode.workspace.getConfiguration("neolang").get("netcoredbgPath") || "netcoredbg";
                return new vscode.DebugAdapterExecutable(executable, ["--interpreter=vscode"]);
            }
        })
    );
}
module.exports = { registerProjects };
