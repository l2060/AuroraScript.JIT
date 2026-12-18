# AuroraScript.JIT

围绕用户要改变的行为和可验证的结果完成任务。结合现有代码、调用方和测试补齐常规细节，自主选择实现和验证方式。遇到失败先定位原因、修复并复测，保持验收标准。确有阻塞时完成其余工作，说明缺少的条件和未验证的影响。

## 任务模板

- **目标**　谁在什么场景下需要什么行为，哪些行为应保持不变？
- **交付成果**　用户拿到哪些可用的代码、文档、测试或测量结果？
- **验收标准**　用哪些输入、预期输出、边界条件或对照数据判断完成？

按需使用模板，已有信息无需重复确认。交付时给出实际验证结果和影响结论的假设。

## 仓库验证入口

- 在仓库根目录运行 `dotnet test tests/<项目名> -c Release`。编译器与运行时对应 `AuroraScript.Tests`，MCP、语言服务和语言服务器对应 `AuroraScript.Mcp.Tests`、`AuroraScript.LanguageServices.Tests`、`AuroraScript.LanguageServer.Tests`。
- `documents/` 随 MCP 发布，`documents/internal/` 仅供维护。内置 API 元数据还供语言服务使用。文档描述当前行为和用法，不写历史纠错说明。
- 性能结论使用相同环境和输入对比结果、耗时和分配量，参考 [基准说明](benchmark/README.md)。
