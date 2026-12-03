# Neo 语言服务器

`neo-lsp` 是使用标准输入输出的 .NET 10 工具。客户端启动命令为 `neo-lsp`，文件扩展名为 `.neo`，语言标识建议使用 `neo`。每个编辑器会话启动一个进程，日志写入标准错误。

从仓库根目录构建并安装到本地目录：

```sh
dotnet pack src/Neo.LanguageServer -o artifacts/packages
dotnet tool install Neo.LanguageServer --version 0.1.0-preview.6 --source ./artifacts/packages --tool-path ./artifacts/tools
python3 tests/lsp/smoke.py ./artifacts/tools/neo-lsp
```

编辑器可直接配置刚安装的可执行文件。开发时也可以运行 `dotnet build src/Neo.LanguageServer`，将客户端启动命令设为 `dotnet`，参数设为编译出的 Neo.LanguageServer.dll 的绝对路径。

服务器通过 initialize 协商 UTF-16 位置和增量同步，同时接受全文替换。打开或修改文档时，用未保存文本运行编译器的词法、语法和单文件分析，并发送带版本的 publishDiagnostics。关闭文件时清除诊断。documentSymbol 返回带位置和容器名的声明列表，可用于文件大纲。workspace/symbol 可搜索打开的文档，以及这些文档所在项目中尚未打开的源文件。客户端应在 initialize 中传入 workspaceFolders 或 rootUri。服务器在该目录内查找最近的 .neoproj，按 MSBuild 的 Compile 项收集源文件，以未保存缓冲区覆盖磁盘版本。收到 workspace/didChangeWatchedFiles 后会重新求值项目。

项目加载使用本机 dotnet msbuild 的设计时 ResolveReferences 获取 ReferencePath。缺少还原产物时会尝试单独求值 Compile；可在项目中执行 dotnet restore 后通知服务器刷新。编辑时先返回语法诊断，再用项目源文件、当前缓冲区和程序集引用检查成员及类型转换。对同项目的顶层声明，支持名称补全，以及唯一同名声明的签名悬停和定义跳转。对已导入命名空间中的 CLR 类型，支持静态成员补全与签名查询。对显式类型的局部变量和由 new 初始化的变量，支持实例成员查询。当前泛型成员签名来自泛型定义，重载以候选签名列表展示。复杂表达式、扩展方法和局部作用域绑定仍需更完整的编译器语义查询。

## VS Code

从仓库根目录构建并安装 VSIX：

```sh
mkdir -p artifacts/editors
(cd editors/vscode && npm ci && npx --package @vscode/vsce vsce package --allow-missing-repository -o ../../artifacts/editors/neolang-0.1.9.vsix)
code --install-extension ./artifacts/editors/neolang-0.1.9.vsix
```

扩展内置语言服务器，需要 .NET 10 SDK。打开 .neo 文件会自动激活。仅在使用独立服务器时设置 neolang.serverPath。受限模式支持单文件编辑；信任工作区后重新加载窗口可启用 MSBuild 项目解析。格式化命令按编辑器设置整理代码块缩进。

在受信任的项目目录中打开 .neo 文件，可在编辑器标题栏的“…”菜单、.neoproj 的右键菜单或命令面板中使用这些命令：

| 命令 | 默认快捷键 | 结果 |
| --- | --- | --- |
| Neolang: Build Project | Ctrl+Shift+B（macOS 为 Cmd+Shift+B） | 先保存修改，再执行 Debug 构建 |
| Neolang: Run Project | Ctrl+F5 | 构建成功后在任务终端运行，可输入控制台数据 |
| Neolang: Debug Project | F5（未选择其他调试配置时） | 构建成功后启动调试器，使用 MSBuild 返回的 DLL 路径 |
| Neolang: Show Build Log | 命令面板 | 打开“输出 → Neolang Build”，查看构建命令、警告和错误 |

快捷键在 .neo 或 .neoproj 编辑器内生效。扩展优先使用当前文件最近的上级项目，同一目录有多个项目时会弹出选择列表。右键 .neoproj 可以直接指定项目。运行与调试要求可执行项目；类库可通过引用它的宿主程序调试。

可使用已安装的 Microsoft C# 扩展提供的 coreclr 调试器，或安装 netcoredbg 并将其加入 PATH。用户设置 `neolang.netcoredbgPath` 可以指定 netcoredbg 可执行文件的绝对路径，此设置优先。调试输出位于调试控制台。项目命令无需 launch.json，需要自定义参数时仍可使用 VS Code 调试配置。

扩展为 .neo 注册了源码断点。使用 .NET 调试适配器启动带嵌入式 Portable PDB 的 Neolang DLL，即可在对应的 .neo 行上停下。Linux 验收使用 netcoredbg 的 DAP 模式。调试适配器需单独安装。

扩展源码在 `editors/vscode`，依赖可用 `npm ci` 安装。独立语言服务器也可由其他支持 stdio LSP 的客户端启动。
