# AuroraScript MCP

通过 stdio 提供 AuroraScript 任务模板、API 查询、编译诊断和可信脚本执行。

## 安装与配置

```bash
dotnet tool install --global AuroraScript.Mcp
codex mcp add aurora-script -- aurora-mcp
```

也可直接配置客户端。

```toml
[mcp_servers.aurora-script]
type = "stdio"
command = "aurora-mcp"
startup_timeout_sec = 10
tool_timeout_sec = 60
enabled = true
```

## 任务模板

`aurora_design_script` 是 MCP 提示词。客户端通过 `prompts/get` 获取任务消息，代理据此实现和验证。只有 `task` 必填，明确目标后可直接开始。下面是 `params` 示例。

```json
{
  "name": "aurora_design_script",
  "arguments": {
    "task": "计算 JSON 坐标到原点的距离平方。",
    "deliverables": "导出 TEST.run(raw) 的模块和可复现的用例。",
    "acceptance": "坐标 (3,4) 返回 25，原点返回 0，null 返回 null。",
    "constraints": "保持输入对象不变。",
    "pattern": "types"
  }
}
```

`pattern` 按需附加一个 `aurora_get_guidance` 主题的参考资料。`jobs` 对应 `callable`，`packed` 对应 `packed-array`。通过 `tools/list` 查看可选主题。`aurora_get_document(id=guide)` 提供修复、优化、宿主集成和补丁任务的验收示例。

实现方式由项目和调用方决定。验证交付物时对照实际结果与预期，失败时定位原因、修复并复测。遇到阻塞继续完成独立部分，交代实测结果、重要假设、尚未验证的条件及原因。

## 语法查询

用 `aurora_list_features` 查询语法，用 `aurora_get_document(id=api)` 按任务找示例。`aurora_get_guidance` 的 `topic` 可选 `null-operators`、`switch`、`loops`、`destructuring`、`bitwise-assignment` 或 `rethrow`。将可信示例的 `source`、`moduleName`、`methodName` 和 `arguments` 传给 `aurora_run_script`，核对结果与 `expected`。

## 按需选择工具

| 要解决的问题 | 工具和结果 |
|---|---|
| 脚本如何调用内置 API | `aurora_get_runtime_api(path=Path.changeExt)` 返回 `access`、签名和定义。同名实例成员在 `alternatives` 中。名称未知时用 `aurora_search_runtime_api` |
| .NET 宿主能调用什么 | `aurora_get_host_api(path=AuroraEngine.BuildAsync)` 返回 `namespace` 和 `definition.overloads`。传类型名可读整个类型，省略 `path` 列出类型 |
| 项目提供哪些原生类型 | `aurora_get_native_type` 读取脚本目录中的声明。实际调用由宿主注册 |
| 如何按类型分支 | `aurora_get_guidance(topic=type-match)` 提供 `is`、`is not` 和短路示例。`aurora_list_features` 中的条目为 `expression.is` |
| 在哪里查用法和用例 | `aurora_get_document(id=api)` 提供查询示例。`aurora_list_documents`、`aurora_list_features`、`aurora_list_examples` 和 `aurora_get_example` 提供参考资料 |
| 编译能否通过 | `aurora_check_script` 和 `aurora_check_file` 返回 `valid`，`aurora_build_workspace` 返回 `success`。用 `aurora_explain_diagnostic(code=AS2101)` 查询诊断 |
| 行为是否符合预期 | `aurora_run_script` 或 `aurora_run_file` 编译并执行可信代码，检查 `success`、`result`、输出和副作用。文件执行需要显式 `moduleName` |
| 优化是否有效 | `aurora_analyze_script` 帮助定位编译位置。在目标宿主用相同输入和 JIT 设置对照预热后的耗时与分配量 |

## 可选宿主包

`aurora_check_script`、`aurora_check_file`、`aurora_analyze_script`、`aurora_validate_best_practices` 和 `aurora_build_workspace` 支持 `packages`。按目标宿主配置选择 `http`、`fs`，默认列表为空。此参数仅供编译检查，执行工具不加载这些包。

使用 `aurora_check_file` 检查独立的 HTML 游戏列表示例，按实际仓库路径填写 `rootDirectory`。

```json
{"rootDirectory":"D:/SourceCode/AuroraScript.JIT/examples/tests","entryPath":"pcplay.as","packages":["http"]}
```

## 热更新

用 `aurora_get_guidance(topic=hot-reload)` 获取可执行的初始模块。用 `aurora_get_document(id=hot-reload)` 或 `aurora://docs/hot-reload` 读取完整契约和两种补丁源码。`aurora_design_script` 的 `pattern` 可选 `hot-reload`。

编写补丁前检查目标模块和 `include` 引入的导出。存在 `export const`、`export enum` 或 `export native func` 时，整个模块禁止补丁。用 `import` 引用稳定模块，调用方仍可保持动态。增量补丁直接引用已有模块级常量、枚举和 Native 函数，保留未涉及的状态。全量替换使用完整源码并重新初始化状态。增量补丁可直接引用已有动态属性，不能根据当前值固定其类型。

MCP 执行工具关闭热更新。用启用 `HotReload` 的宿主在同一测试域依次运行初始模块、增量补丁、全量替换，每一步调用一次 `TEST.run(10)`，预期依次得到 `16`、`22`、`26`。

## XML 文档

`aurora_get_guidance(topic=xml)` 提供可执行示例，通过 `child` 和 `next` 遍历同名元素，结果为 `5`。用 `aurora_get_document(id=xml)` 或 `aurora://docs/xml` 读取完整 API、命名空间、文本处理及资源限制。`aurora_get_runtime_api` 接受 `XML.parse`、`XmlDocument.root` 和 `XmlElement.getAttribute` 等路径。

## 项目 NativeType

脚本目录可包含多个以 `@global();` 开头的声明文件。编译器按文件头识别，合并所有可见声明。每个全局名称只能声明一次。将全局函数、变量、回调签名放入 `global.as`，将宿主类型单独生成到 `native.global.as`。模块直接使用这些名称。

编写 C# 宿主类型时，调用 `aurora_get_guidance`，将 `topic` 设为 `ScriptDoc`、`NativeType` 或 `Export`。也可用 `aurora_get_document` 读取 `script-doc`，查看完整的 C# 实现、声明和脚本调用示例。

`[NativeType]` 指定类型名，`[Export]` 选择脚本可见的成员，`[ScriptDoc]` 描述类型、构造函数、字段、方法和参数。返回值使用 `[return: ScriptDoc("说明")]`。宿主调用 `options.Compiler.GenerateNativeDeclarations()` 生成 `native.global.as`。VS 和 MCP 从紧邻声明的 `///` 注释中读取说明、`@param` 和 `@returns`。

手写声明时，紧邻声明上方或同一行末尾的 `//` 注释也会显示在悬停提示中。用空行分隔独立备注。

从仓库根目录运行示例宿主即可导出声明。需要整体替换已有文件时，在命令末尾加上 `--overwrite`。

```powershell
dotnet run --project examples/Examples.csproj -c Release -- --export-native-api examples/tests
```

下列工具接受 `rootDirectory`、`sourcePath` 或 `source` 三者之一，分别对应脚本目录、声明文件路径或声明文本。

| 工具 | 参数示例 | 返回内容 |
|---|---|---|
| `aurora_get_native_type` | `{"rootDirectory":"D:/game/scripts","name":"Vec2"}` | 类型、成员、参数和返回值说明。省略 `name` 时列出类型名 |
| `aurora_generate_native_declarations` | `{"sourcePath":"D:/game/scripts/native.global.as"}` | 提取对象类型声明并格式化为文本。指定 `outputPath` 可写入专用文件 |
| `aurora_validate_native_declarations` | `{"sourcePath":"D:/game/scripts/native.global.as"}` | `valid` 和诊断信息。可用 `expected` 传入宿主生成的声明文本，或用 `expectedPath` 指定参照文件，查看 `compared` 和 `differences` |

`outputPath` 接受现有目录或完整的 `.as` 文件绝对路径。内容相同时跳过写入，内容不同时需设置 `overwrite=true` 才能整体替换。

同名重载在 `members` 中各占一项。先按 `isStatic` 选择静态或实例成员，再核对参数个数、顺序、类型和 `rest` 标记。省略 `defaultValue` 表示没有默认值，显式的 `null` 是默认值。

签名比较检查类型、读写权限、静态或实例作用域、参数顺序、可变参数、默认值和返回值。注释、成员顺序及参数名称不影响匹配。实际调用需在注册相应类型的宿主中验证。

## 分析与验证

`aurora_analyze_script` 的请求示例使用显式脚本对象构造。JSON 对象作为动态数据传入，脚本负责选择字段并建立类型契约。分析时可选传入 `moduleName`、`methodName` 和 `arguments`，检查 JSON 实参是否直接进入了要求脚本实例的参数。

```json
{
  "source": "@module(TEST); type Point { Number x; Number y; } native func sum(Point p) Number { return p.x+p.y; } export func run(raw) Number { return sum(new Point {x:raw.x,y:raw.y}); }"
}
```

执行该源码时，传入 `arguments` 为 `[{"x":2,"y":3}]`，结果为 `5`。模块模式通过显式模块名和导出函数名调用，内存执行默认使用 `TEST` 和 `run`。函数体模式传入 `mode=block` 和参数名数组 `parameters`。依赖文件通过 `sources` 传入，以相对路径作为键。

| 字段 | 用法 |
|---|---|
| `valid`、`diagnostics` | 编译是否通过，诊断包含编号、阶段、级别、消息和源码范围 |
| `functions` | 函数入口、返回值、捕获数量及变量声明。`contract` 是持久契约，`initialShape` 描述初始化表达式，`flowType` 是编译器使用的内部类型信息 |
| `sites` | 选定的静态发射位置，包括直接调用、声明字段读取、动态访问、数值运算和存储访问。位置数与实际执行次数独立 |
| `warnings` | 带来源位置和适用条件的建议。`aurora_validate_best_practices` 返回精简分析结果。建议不影响编译有效性 |
| `truncated` | 报告上限为 128 个函数入口、每个入口 64 个绑定、256 个位置。分析热点时优先提交最小可运行模块 |

检查与分析均只编译。执行请求使用独立进程，`timeoutMs` 范围 100 到 30000，默认 5000，包含启动和编译。标准输出和错误输出各限 65536 个字符，序列化响应限 1048576 个字符。进程使用本机账户权限，只运行可信源码。时限和输出限制不提供文件系统或内存隔离。

## 开发与验证

```powershell
dotnet test tests/AuroraScript.Mcp.Tests -c Release
pwsh -File language-tools/AuroraScript.Mcp/Test-DesignPrompt.ps1
```
