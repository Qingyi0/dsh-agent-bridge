# 更新日志

本项目遵循 [语义化版本 2.0.0](https://semver.org/lang/zh-CN/)。

## [v1.0.0] - 2026-12-27

首个公开发行版。仓库： <https://github.com/Qingyi0/dsh-agent-bridge>

### 新增

- **协议 v1.0**
  - 4 字节小端长度前缀 + UTF-8 JSON 分帧，单帧上限 8 MiB；Named Pipe 传输。
  - 13 种消息、13 个错误码、7 种事件，字段严格 `snake_case`，`ProtocolContract.cs` 作为运行时契约校验的单一真相源。
  - 握手鉴权（`auth_token`）、版本协商（`protocol` 1.0）、不兼容版本拒绝。
  - `contracts/bridge.schema.json`（JSON Schema 2020-12）、`contracts/error-codes.json`、`contracts/examples.jsonl`（13 条消息样例）。
- **Bridge 核心**
  - 会话与客户端管理、消息路由、single-flight 幂等（TTL 1 小时、上限 1000、最旧淘汰）、按窗口引用计数执行锁。
  - 超时与取消、风险策略引擎（`low` / `medium` / `high` / `critical` 与人工确认）、事件总线、JSONL 审计。
  - 状态文件（`pipe_name` / `auth_token` / `pid`，Unix `0600`）与优雅关闭。
- **适配器体系**
  - 内置 `echo` 适配器。
  - 外部适配器通过 `AdapterHost` 独立进程运行（line-JSON over stdio），崩溃隔离与自动重启（`max_restarts`）。
  - 示例外部适配器 `SampleAdapter`（`sample.echo` / `sample.progress` / `sample.save`）。
- **参考 CLI**：`status`、`list`、`ping`、`cancel`、`invoke`；连接参数可显式传入或从状态文件读取。
- **验证模式**：`--selftest`（10 项）、`--verify`（20 项）、`--stress`（8 项）；支持在源码仓库和发行包布局下运行。
- **工程化**
  - 6 个 .NET 8 项目、`TreatWarningsAsErrors`、确定性构建、`global.json` 锁定 SDK 8.0.428。
  - `scripts/build-check.sh` 一键构建与三项验证；`.github/workflows/ci.yml` 持续集成。
  - `scripts/package-release.sh` 发行包打包脚本与 `.github/workflows/release.yml` 发布工作流。
  - 发行包：Windows x64 自包含、Windows x64 框架依赖、Linux x64 自包含，附 `SHA256SUMS.txt`。
- **文档**：`README.md`、`docs/PROTOCOL.md`、`docs/BUILD.md`、`docs/COMPONENTS_GUIDE.md`、`docs/DEVELOPMENT_GUIDE.md`、`docs/DeepSeekHarnessBridge-Guide.html`。

### 兼容性

- 运行时：.NET 8（`net8.0`）；构建基准 SDK `8.0.428`。
- 协议：`protocol = "1.0"`。
- 平台：Windows 10/11 为目标运行环境；Linux / macOS 用于开发、CI 与通道验证（UIA / COM / 托盘等 Windows 专属能力只能在 Windows 实测）。

### 已知限制

- 仓库自带 `echo` 内置适配器与 `SampleAdapter` 示例，不包含记事本 UIA、Office COM 等具体业务适配器；按 `docs/DEVELOPMENT_GUIDE.md` 扩展。
- Windows Named Pipe ACL 使用 `PipeOptions.CurrentUserOnly`，只在 Windows 上实测；Linux 映射到 Unix domain socket。
- 外部适配器与插件均以宿主权限运行，请只加载可信 DLL。
