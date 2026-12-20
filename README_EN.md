<p align="center">
  <img src="icon.png" width="128" alt="AuroraScript Logo" />
</p>

<p align="center">
  <a href="./README.md">简体中文</a> | <a href="./README_EN.md">English</a>
</p>

# AuroraScript

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Version](https://img.shields.io/badge/version-5.0.0-orange.svg)](src/AuroraScript.csproj)
[![Target](https://img.shields.io/badge/.NET-8.0%20%7C%209.0%20%7C%2010.0-blueviolet.svg)](src/AuroraScript.csproj)

AuroraScript is a lightweight scripting engine for .NET hosts. It compiles scripts to CIL for CLR/JIT execution, making it suitable for embedded rules, business logic, configurable workflows, hot patches, and small expressions.

Its syntax borrows familiar JavaScript-style expressions, objects, arrays, closures, and modules. It is not an ECMAScript implementation and does not promise browser or Node.js compatibility.

## Highlights

- CIL/JIT execution, modules, and isolated `ScriptDomain` instances.
- `Dynamic`, `OnlyRun`, and `Persistence` compilation modes.
- Controlled CLR type registration and interop.
- Memory, file-system, and composite script sources.
- Hot patching, `CompileBlock`, standard objects, and language tooling.

## Install

```bash
dotnet add package AuroraScript.JIT --version 5.0.0
```

The package targets `net8.0`, `net9.0`, and `net10.0`. `Dynamic` and `OnlyRun` work on all targets; `Persistence` requires `net9.0` or later.

## Quick Start

Create `scripts/main.as`:

```javascript
@module(MAIN);

export func main(value) {
    return value + 22;
}
```

Build and execute it from the host:

```csharp
using AuroraScript;
using AuroraScript.Core;
using AuroraScript.Runtime;

var options = EngineOptions.Default.WithCompiler(compiler =>
{
    compiler.SourceResolver = ScriptSources.FileSystem("./scripts");
    compiler.Mode = CompilationMode.Dynamic;
});

var engine = new AuroraEngine(options);
await engine.BuildAsync("main.as");

using var domain = engine.CreateDomain();
var result = domain.Execute("MAIN", "main", ScriptDatum.FromNumber(20));
Console.WriteLine(result); // 42
```

`@module(MAIN);` gives the entry an explicit lookup name. The host can address it through `Execute("MAIN", ...)`, `GetMethod`, or `GetModule`, and scripts can query it dynamically through `global.getModule("MAIN")`. Files used only through script `import` / `include` may omit `@module`; those modules remain anonymous, and no default name is derived from the filename.

## Documentation

[Task templates and acceptance examples](documents/docs/ai-programming-guide.md) · [MCP configuration](language-tools/AuroraScript.Mcp/README.md) · [API lookup](documents/docs/api-reference.md)

[Wiki home](https://github.com/l2060/AuroraScript.JIT/wiki) · [Guide index](https://github.com/l2060/AuroraScript.JIT/wiki/文档地图) · [Member index](https://github.com/l2060/AuroraScript.JIT/wiki/成员索引) (in Chinese)

- [Overview](https://github.com/l2060/AuroraScript.JIT/wiki/项目介绍) · [Installation](https://github.com/l2060/AuroraScript.JIT/wiki/安装指南) · [Quick start](https://github.com/l2060/AuroraScript.JIT/wiki/快速开始)
- [Tutorial](https://github.com/l2060/AuroraScript.JIT/wiki/入门教程) · [Advanced topics](https://github.com/l2060/AuroraScript.JIT/wiki/进阶指南) · [Native host types](https://github.com/l2060/AuroraScript.JIT/wiki/原生类型)
- [Script API](https://github.com/l2060/AuroraScript.JIT/wiki/脚本API查询) · [C# host API](https://github.com/l2060/AuroraScript.JIT/wiki/宿主API查询) · [Examples](https://github.com/l2060/AuroraScript.JIT/wiki/最佳案例)
- [Tips](https://github.com/l2060/AuroraScript.JIT/wiki/使用技巧) · [Developer tools](https://github.com/l2060/AuroraScript.JIT/wiki/开发工具) · [Performance](https://github.com/l2060/AuroraScript.JIT/wiki/性能优化) · [Troubleshooting](https://github.com/l2060/AuroraScript.JIT/wiki/问题排查)


## Build from Source

```bash
git clone https://github.com/l2060/AuroraScript.JIT.git
cd AuroraScript.JIT
dotnet build src/AuroraScript.csproj -c Release
```

## License

Released under the [MIT License](LICENSE).
