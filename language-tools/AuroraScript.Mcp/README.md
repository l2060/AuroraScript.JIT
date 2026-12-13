# AuroraScript MCP Server

AuroraScript 的 stdio MCP 服务器，为支持 MCP 的 AI 编码客户端提供脚本文档、运行时 API 元数据、示例、诊断、校验和执行能力。

> The AuroraScript stdio MCP server exposes script documentation, runtime API metadata, examples, diagnostics, validation, and execution to MCP-capable AI coding clients.

适用版本：**4.0.1**。

> Applies to **4.0.1**.

## 安装

```bash
dotnet tool install --global AuroraScript.Mcp --version 4.0.1
```

更新已有安装：

> Update an existing installation:

```bash
dotnet tool update --global AuroraScript.Mcp --version 4.0.1
```

工具命令为 `aurora-mcp`。

> The tool command is `aurora-mcp`.

## Codex 配置

```bash
codex mcp add aurora-script -- aurora-mcp
```

也可以手动加入 Codex 配置：

> You can also add it to the Codex configuration manually:

```toml
[mcp_servers.aurora-script]
type = "stdio"
command = "aurora-mcp"
startup_timeout_sec = 10
tool_timeout_sec = 60
enabled = true
```

## 完整文档

资源 URI、全部工具的 `Parameters:` / `Returns`、请求示例、工作区覆盖规则和故障排查见 [Wiki：MCP 工具](https://github.com/l2060/AuroraScript.JIT/wiki/Tooling-MCP)。

> See [Wiki: MCP Tooling](https://github.com/l2060/AuroraScript.JIT/wiki/Tooling-MCP) for resource URIs, every tool's `Parameters:` / `Returns`, request examples, workspace-overlay rules, and troubleshooting.

## 使用 AI 设计脚本

调用 MCP 提示词 `aurora_design_script`，传入 `task` 和可选的 `pattern`。使用 `jobs` 获取强类型回调和对象方法案例，使用 `packed` 获取批量计算与缓冲区复用案例。没有提示词入口的客户端可以直接使用 `aurora_get_document` 读取 `typed-patterns`，再通过 `aurora_get_example` 读取 `valid/typed-jobs.as` 或 `valid/packed-scale.as`。

先明确宿主能力、输入输出、可变状态和性能要求，再设计模块。使用 `aurora_check_script` 做编译检查，使用 `aurora_validate_best_practices` 辅助审查。两个示例都可以用 `aurora_run_script` 执行，模块名为 `TEST`，入口为 `run`，预期分别返回 `[16, 2]` 和 `[3, 3, 12]`。

宿主项目可在配置好 NativeTypes 后，调用 `options.Compiler.GenerateNativeDeclarations()` 并将结果保存为项目脚本根目录下的 `native.global.as`。将文件与脚本一起交给 MCP 或 VS，方便 AI 查阅接口、编辑器跳转和宿主编译检查。MCP 自带的执行环境不加载应用的宿主程序集。

## 模块名称与工具执行

`aurora_check_script` 和 `aurora_check_file` 可以校验匿名模块；没有 `@module(NAME);` 时不会从文件名推导默认名称。`import` / `include` 始终通过 Source Resolver 路径解析，因此依赖文件通常可以保持匿名。

`aurora_run_script` 和 `aurora_run_file` 的模块模式通过宿主模块名执行，所以编译后的模块图中必须存在与 `moduleName` 相同的显式 `@module` 名称；通常由入口模块声明。`aurora_run_script` 省略 `moduleName` 时使用 `TEST`，此时模块图中应包含 `@module(TEST);`。

脚本需要按显式名称动态获取已加载模块时可使用 `global.getModule("NAME")`；未命名或不存在的模块返回 `null`。`global.modules` 仍只以解析后的 `FullPath` 为键，不会增加模块名别名。该 API 已包含在 MCP 的 `aurora://schema/runtime-api` 资源和运行时 API 查询工具中。

脚本类型规则见 `aurora://docs/language-design`（`aurora_get_document` 的 `id` 为 `language-design`）。模块和局部变量可写 `var Number rate = 1.5;` 或 `const Array cases = [];`，必须初始化，读取时直接使用变量名。`as` 只检查当前值。`for (var Number item in values)` 逐项检查。`try { ... } finally { ... }` 会吞掉 try 块的异常并执行清理。

宿主侧用 C# 实现静态或可实例化 Native Type 时，阅读 MCP 资源 `aurora://docs/host-integration` 与 `aurora://schema/host-api` 中的 `[NativeType]` / `[Export]` / `INativeTypedDocument` 说明；不要猜测 Bonding 回调签名。应用类型通过 `AddNativeType<T>()`、`WithNativeTypes(...)` 或 `AddNativeTypes(...)` 加入引擎 catalog；`Math` / `JSON` / `TDoc` / `console` / `Conv8` / `Env` / `HotPatch` 是基础设施 Type，无需列出。脚本 `tdoc Vec2 { ... }` / `tdoc Vec2 [ ... ]` / `tdoc Flag false` 以及宿主 TDoc 序列化要求 NativeType 实现 `INativeTypedDocument`。宿主可用 `options.Compiler.GenerateNativeDeclarations()` 导出包含 `declare type` 的独立 `@global()` 文件，不要使用 `declare class` 或 `declare module`。`native func ... void` 与 packed array 可空参数见 `aurora://docs/language`、`aurora://docs/performance` 与 `aurora://schema/features`。语法索引见 `aurora://schema/features` 与 `aurora://schema/ebnf`。

> `aurora_check_script` and `aurora_check_file` can validate anonymous modules; no default name is derived from a filename when `@module(NAME);` is absent. Imports and includes are resolved by Source Resolver path, so dependency files can normally remain anonymous.
>
> Module mode in `aurora_run_script` and `aurora_run_file` executes through the host module-name API. The compiled graph must contain the same explicit `@module` name as `moduleName`, normally on the entry module. When `aurora_run_script` omits `moduleName`, it defaults to `TEST`, so the graph should contain `@module(TEST);`.
>
> Scripts can use `global.getModule("NAME")` to look up an already loaded module by its explicit name; anonymous or missing modules return `null`. `global.modules` remains keyed only by resolved `FullPath`, with no module-name aliases. The API is available through the MCP `aurora://schema/runtime-api` resource and runtime API query tools.
>
> See `aurora://docs/language-design` (document ID `language-design`) for type boundaries. Initialize typed module and local bindings such as `var Number rate = 1.5;` and `const Array cases = [];` and read them directly. An `as` assertion checks only the current value. A loop such as `for (var Number item in values)` checks each item. A bare `try { ... } finally { ... }` consumes errors from the try block and runs cleanup.
>
> When generating static or constructible native Types, read `aurora://docs/host-integration` and `aurora://schema/host-api` for `[NativeType]` / `[Export]` / `INativeTypedDocument` rather than inventing Bonding callback signatures. Select application types with `AddNativeType<T>()`, `WithNativeTypes(...)`, or `AddNativeTypes(...)`. Math, JSON, TDoc, console, Conv8, Env, and HotPatch are always available. Script `tdoc` literals and host TDoc serialize/deserialize require `INativeTypedDocument` on the NativeType. Script contracts use `declare type` in an `@global()` file; `declare class` and `declare module` are invalid. `native func ... void` and nullable packed-array parameters are in `aurora://docs/language`, `aurora://docs/performance`, and `aurora://schema/features`. See `aurora://schema/features` and `aurora://schema/ebnf`.

## 开发

```bash
dotnet build language-tools/AuroraScript.Mcp/AuroraScript.Mcp.csproj -c Release
pwsh -File language-tools/AuroraScript.Mcp/Test-DesignPrompt.ps1
dotnet pack language-tools/AuroraScript.Mcp/AuroraScript.Mcp.csproj -c Release -o artifacts/mcp-tool
```
