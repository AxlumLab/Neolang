# Neolang.Sdk

安装 .NET 10 SDK 后，可以用这个 MSBuild SDK 构建 Neolang 类库和命令行程序。编译器随 NuGet 包提供。

## 使用本地包源

在 Neolang 源码根目录打包，输出目录使用你选定的本地包源路径。

```sh
dotnet pack src/Neo.Cli -c Release -o /path/to/local-feed
```

在使用方项目的目录中创建或更新 `NuGet.Config`，在 `packageSources` 中加入该目录。

```xml
<configuration>
  <packageSources>
    <add key="neolang-local" value="/path/to/local-feed" />
  </packageSources>
</configuration>
```

将模板安装到当前用户的 .NET CLI 环境。运行下面第一条命令时，当前目录应为 Neolang 仓库根目录。在已配置上述 NuGet 源的目录中运行其余命令：

```sh
dotnet new install ./templates
dotnet new neoconsole -n Hello
cd Hello
dotnet build
dotnet run
```

程序输出 `Hello from Neolang!`。创建类库使用 `dotnet new neolib -n DemoLib`，然后在 `DemoLib` 目录执行 `dotnet build`。每个模板生成一个 `.neoproj`；项目目录中只有一个项目时，.NET CLI 会自动选中它。SDK 随还原提供编译器。`dotnet build -c Release` 生成 Release 配置的 DLL。

新建 `MyLibrary.neoproj`，将 `.neo` 源文件放在同一目录或其子目录中。

```xml
<Project Sdk="Neolang.Sdk/0.1.0-preview.45">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
```

在项目目录运行 `dotnet build MyLibrary.neoproj`。要生成命令行程序，在属性组中加入 `<OutputType>Exe</OutputType>`，定义顶层 `main`，然后运行 `dotnet run --project MyLibrary.neoproj`。使用 `<NeoNullCheck>strict</NeoNullCheck>` 开启严格空检查。

C# 或 Neolang 项目可使用普通项目引用，例如 `<ProjectReference Include="../MyLibrary/MyLibrary.neoproj" />`。使用方项目的 SDK 版本应与本地包的版本一致。

Debug 配置默认把 Portable PDB 嵌入 DLL。异常堆栈可以显示编译时的 `.neo` 文件路径和行号。此模式启用 JIT 调试跟踪并关闭 JIT 优化；指定 `-p:DebugType=none` 可关闭符号生成。在其他配置中可用 `-p:DebugType=embedded` 显式开启。直接使用命令行编译器时，传入 `--embed-pdb -o App.dll`。

在 Linux 上用 netcoredbg 调试时，可以运行 `netcoredbg --interpreter=cli -- dotnet /path/to/App.dll`，输入 `break /path/to/file.neo:4` 和 `run`。命中断点后，`next` 执行到下一源码位置，`print name` 查看作用域内的局部变量或参数，`bt` 查看 Neolang 调用栈。对多行 `for`，可分别在条件和更新表达式上设置断点。

## 通过 NuGet 跨语言调用

在 .neoproj 的 ItemGroup 里添加普通 PackageReference，指定包 ID 和版本。还原后，Neolang 可以导入包中公开的 CLR 命名空间，按元数据中的大小写调用其成员。带 PackageId 的 Neolang 类库可用 `dotnet pack Bridge.neoproj -c Release -o /path/to/local-feed` 打包。消费方配置同一包源，在 .csproj 中引用这个包即可。类库的普通包依赖随 NuGet 传递还原。

从仓库根目录运行 `bash tests/nugetInterop/run.sh` 可验证整个流程。脚本构建本地 SDK，再用临时包源和独立缓存打包 C# 的 Contracts 与 Neolang 的 Bridge。C# 宿主只引用 Bridge 包，调用 `Bridge.Module.next(41)`，由 Neolang 调用 Contracts 的 `Counter.Increment`，最终输出 42。
