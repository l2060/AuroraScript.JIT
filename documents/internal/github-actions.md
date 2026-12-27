# GitHub Actions 构建与发布

工作流合入默认分支 `develop` 后，可以在 [Actions](https://github.com/l2060/AuroraScript.JIT/actions) 里手动运行。

## 持续集成

向 `develop` 推送提交或创建以它为目标的拉取请求时，[`CI`](../../.github/workflows/ci.yml) 会构建引擎的全部目标框架，运行引擎、MCP、语言服务和语言服务器测试。测试报告在 `test-results` 中保留 7 天。

## 手动打包与发布

1. 打开 [Release](https://github.com/l2060/AuroraScript.JIT/actions/workflows/release.yml)，选择 **Run workflow** 和 `develop`。
2. 选择 `target`，按需填写各自的版本号。NuGet 支持 `5.1.0` 或 `5.1.0-rc.1` 这样的版本号，VSIX 使用三段或四段数字。留空时取对应项目或 VSIX 清单中的版本。工作流不会提交版本变更。
3. 默认只测试和打包。首次配置或修改策略后，单独勾选 `check_auth` 可验证所选服务能否签发短期凭据，保留构建产物，跳过对外上传。此检查无法验证具体版本的上传权限。
4. 确认要上线的提交和新版本后，再次选择 **Run workflow**，取消 `check_auth` 并勾选 `publish`。同时勾选两项会报错。测试与所有选定产物的校验都通过后，才会进入发布任务。

| target | 产物 | 发布环境 |
| --- | --- | --- |
| `nuget`（默认） | 引擎和 MCP，可分别设置 `engine_version` 和 `mcp_version` | `nuget` |
| `engine` | AuroraScript.JIT 和符号包 | `nuget` |
| `mcp` | 四个平台包及 AuroraScript.Mcp 主包 | `nuget` |
| `vsix` | Visual Studio 扩展，版本由 `vsix_version` 指定 | `marketplace` |
| `all` | 以上全部 | `nuget` 和 `marketplace` |

## 标签自动发布

**推送下表格式的标签会直接请求正式发布。** 普通分支推送与拉取请求不会发布。仅在准备好上线的提交上创建发布标签。

| 标签示例 | 发布内容 |
| --- | --- |
| `jit-v5.1.0` | 引擎 5.1.0 |
| `mcp-v5.1.2` | MCP 5.1.2 |
| `nuget-v5.1.0` | 引擎和 MCP 均为 5.1.0 |
| `vs-v5.1.3` | Visual Studio 扩展 5.1.3 |

## 身份与重试

两个发布任务都在 [`release.yml`](../../.github/workflows/release.yml) 中通过 GitHub OIDC 获取短期凭据。只有发布任务拥有 `id-token: write`。建议在仓库 **Settings → Environments** 为下列环境设置部署分支和标签限制，并使用规则集限制发布标签的创建权限。

| 环境 | 允许的分支 | 允许的标签 | 发布身份 |
| --- | --- | --- | --- |
| `nuget` | `develop` | `jit-v*`、`mcp-v*`、`nuget-v*` | 策略创建者 `vblegend`，包所有者 `l2060`，范围 `AuroraScript.*`，仅现有包的新版本 |
| `marketplace` | `develop` | `vs-v*` | [AuroraScript.AuroraScript](https://marketplace.visualstudio.com/items?itemName=AuroraScript.AuroraScript) |

NuGet 按顺序推送，先发布 MCP 的所有平台包，最后发布 MCP 主包。已存在的版本会被跳过。要修改已上线的内容，请使用新版本号。新增平台包时，需要先确认该 ID 已有首版或调整 NuGet 发布策略。

Marketplace 的 [发布清单](../../.github/marketplace/vs-publish.json) 使用发布者 `AuroraScript` 和内部名称 `AuroraScript`，VSIX 安装标识为 `AuroraScript.VisualStudio`。工作流用 GitHub OIDC 换取 Marketplace 短期凭据，通过 `VsixPublisher` 的 `-personalAccessToken` 参数传入，无需保存长期 PAT。发布时会上传 [扩展介绍](../../.github/marketplace/overview.md)。

两个服务独立发布，成功的上传不会因另一项失败而回滚。临时故障可以从原运行选择 **Re-run failed jobs** 重试。此操作沿用原提交。修改工作流或版本号后，应从 `develop` 重新选择 **Run workflow**，仅选择仍需发布的目标。
