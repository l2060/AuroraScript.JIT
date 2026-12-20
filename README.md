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

AuroraScript 是面向 .NET 宿主程序的轻量脚本引擎。它将脚本编译为 CIL 并交给 CLR/JIT 执行，适合嵌入规则、业务逻辑、配置化流程、热修复和小型表达式。

它借鉴 JavaScript 的表达式、对象、数组、闭包和模块写法，但不是 ECMAScript 实现，也不承诺兼容浏览器或 Node.js 语义。

## 特性

- CIL/JIT 执行、模块化脚本和独立 `ScriptDomain`。
- `Dynamic`、`OnlyRun`、`Persistence` 三种编译模式。
- CLR 类型注册与受控互操作。
- 内存、文件系统和组合脚本来源。
- 热更新、`CompileBlock`、标准对象和语言工具支持。

## 安装

```bash
dotnet add package AuroraScript.JIT --version 5.0.0
```

包支持 `net8.0`、`net9.0` 和 `net10.0`。`Dynamic` 与 `OnlyRun` 支持全部目标；`Persistence` 需要 `net9.0` 或更高版本。

## 快速开始

创建 `scripts/main.as`：

```javascript
@module(MAIN);

export func main(value) {
    return value + 22;
}
```

在宿主中编译并执行：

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

这里的 `@module(MAIN);` 为入口提供显式查询名称，使宿主可以通过 `Execute("MAIN", ...)`、`GetMethod` 或 `GetModule` 访问它，脚本也可以通过 `global.getModule("MAIN")` 动态查询它。仅被其他脚本 `import` / `include` 的文件可以省略 `@module`；省略后模块保持匿名，编译器不会根据文件名推导默认模块名。

## 文档

[任务模板与验收示例](documents/docs/ai-programming-guide.md) · [MCP 配置与调用](language-tools/AuroraScript.Mcp/README.md) · [API 查询](documents/docs/api-reference.md)

[中文 Wiki 首页](https://github.com/l2060/AuroraScript.JIT/wiki) · [文档地图](https://github.com/l2060/AuroraScript.JIT/wiki/文档地图) · [成员索引](https://github.com/l2060/AuroraScript.JIT/wiki/成员索引)

| 我想做什么 | 阅读入口 |
|---|---|
| 了解项目并运行第一条规则 | [项目介绍](https://github.com/l2060/AuroraScript.JIT/wiki/项目介绍) · [安装指南](https://github.com/l2060/AuroraScript.JIT/wiki/安装指南) · [快速开始](https://github.com/l2060/AuroraScript.JIT/wiki/快速开始) |
| 学习脚本和宿主集成 | [入门教程](https://github.com/l2060/AuroraScript.JIT/wiki/入门教程) · [进阶指南](https://github.com/l2060/AuroraScript.JIT/wiki/进阶指南) · [NativeType 原生业务对象](https://github.com/l2060/AuroraScript.JIT/wiki/原生类型) |
| 查询接口与示例 | [脚本 API 查询](https://github.com/l2060/AuroraScript.JIT/wiki/脚本API查询) · [C# 宿主 API 查询](https://github.com/l2060/AuroraScript.JIT/wiki/宿主API查询) · [最佳案例](https://github.com/l2060/AuroraScript.JIT/wiki/最佳案例) |
| 开发与排查问题 | [使用技巧](https://github.com/l2060/AuroraScript.JIT/wiki/使用技巧) · [开发工具](https://github.com/l2060/AuroraScript.JIT/wiki/开发工具) · [性能优化](https://github.com/l2060/AuroraScript.JIT/wiki/性能优化) · [问题排查](https://github.com/l2060/AuroraScript.JIT/wiki/问题排查) |


## 从源码构建

```bash
git clone https://github.com/l2060/AuroraScript.JIT.git
cd AuroraScript.JIT
dotnet build src/AuroraScript.csproj -c Release
```

## 许可

本项目基于 [MIT License](LICENSE) 发布。
