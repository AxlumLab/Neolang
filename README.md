# Neolang

Neolang 是面向 .NET 10 的通用编程语言。编译器直接生成 CLR 程序集，可以调用 .NET BCL，也可以由 C# 项目引用。

安装 SDK 与项目模板后，新项目可以使用标准 .NET CLI 命令。首次安装步骤见 [SDK 使用说明](docs/sdk.md)。

```sh
dotnet new neoconsole -n Hello
cd Hello
dotnet build
dotnet run
```

创建类库用 `dotnet new neolib -n MyLibrary`。VS Code 提供 Neolang 项目构建、运行、调试和日志菜单。[编辑器使用说明](docs/lsp.md#vs-code)

开发编译器时，在仓库根目录构建解决方案并运行回归测试：

```sh
dotnet build Neolang.slnx
dotnet test Neolang.slnx --no-build
```

编译器和解析器的输入用例位于 `tests/fixtures`。在根目录运行以下命令可分别验证项目引用、NuGet 包引用和语言服务器：

```sh
bash tests/clrInterop/run.sh
bash tests/nugetInterop/run.sh
python3 tests/lsp/smoke.py dotnet src/Neo.LanguageServer/bin/Debug/net10.0/Neo.LanguageServer.dll
```

[语言设计](docs/language-design.md) · [SDK 与项目模板](docs/sdk.md) · [编辑器与调试](docs/lsp.md) · [MIT 许可证](LICENSE)
