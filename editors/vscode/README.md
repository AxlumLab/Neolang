# Neolang for VS Code

Install the .NET 10 SDK and open a .neo file. The extension includes the language server and provides highlighting, completion, diagnostics and block indentation formatting. Project reference resolution uses MSBuild in trusted workspace folders. Set neolang.serverPath only when testing a separate server executable.

In a trusted workspace, use the editor title menu or right-click a .neoproj to build, run or debug. The command palette lists the same actions under Neolang. Ctrl+Shift+B (Cmd+Shift+B on macOS) builds, Ctrl+F5 runs, and F5 starts debugging when no other launch configuration is selected. See the Neolang Build output channel for build commands and diagnostics. Run output uses the task terminal. Debugging uses the C# extension or netcoredbg on PATH. Set neolang.netcoredbgPath to select a specific netcoredbg executable.
