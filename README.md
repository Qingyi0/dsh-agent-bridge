# DeepSeekHarness Bridge

连接 **DeepSeekHarness（dsh）** 与 Windows 任意软件的本地三层桥接。核心思路是解耦：不让模型直接操控界面，而是让 Harness 插件经由 **Bridge** 调用 **应用适配器**。同一个 Bridge 既能服务有 API 的软件，也能服务只能通过 UI 操作的软件。

```text
L1  DeepSeekHarness 插件（Python / Node / C#）
        │  Named Pipe · 4 字节长度 + UTF-8 JSON · 握手鉴权
L2  BridgeAgent.exe（当前用户桌面会话常驻）
        │  进程内 IAdapter / AdapterHost.exe 标准输入输出逐行 JSON
L3  应用适配器（DLL 或内置）
        │  原生 API · COM · CLI / 文件 · UIA · Win32 · OCR
    Windows 目标软件
```

> 版本：协议 v1.0 · .NET 8 (`net8.0`) · 6 个项目 · 13 种消息 · 13 个错误码 · 7 种事件

## 功能一览

- **协议 v1.0**：命名管道分帧（4 字节小端长度 + UTF-8 JSON，单帧上限 8 MiB），严格 `snake_case`，13 种消息全量建模，`ProtocolContract.cs` 作为运行时校验单一真相源。
- **Bridge 核心**：握手鉴权、版本协商、消息路由、single-flight 幂等（TTL 1 小时、上限 1000、最旧淘汰）、按窗口引用计数执行锁、超时与取消、风险策略与人工确认、统一事件总线、JSONL 审计。
- **适配器**：内置 `echo` 适配器；外部适配器通过 `AdapterHost.exe --adapter <dll>` 独立进程运行，崩溃隔离并可自动重启；自带 `SampleAdapter.dll` 示例。
- **契约文件**：`contracts/bridge.schema.json`（JSON Schema 2020-12）、`contracts/error-codes.json`（13 个错误码）、`contracts/examples.jsonl`（13 条消息样例）。
- **验证模式**：`--selftest`（10 项）、`--verify`（20 项）、`--stress`（8 项），以及 CLI 端到端冒烟测试。
- **参考 CLI**：`status`、`list`、`ping`、`cancel`、`invoke`，全局参数位置不限，未指定时从状态文件读取连接信息。

## 下载与安装（发行版）

无需编译，直接下载最新发行版：**[Releases · v1.0.0](https://github.com/Qingyi0/dsh-agent-bridge/releases/tag/v1.0.0)**

| 资产 | 平台 | 运行时依赖 | 说明 |
|---|---|---|---|
| `dsh-agent-bridge-v1.0.0-win-x64.zip` | Windows 10/11 x64 | 无（自包含） | 推荐，解压即用 |
| `dsh-agent-bridge-v1.0.0-win-x64-fdd.zip` | Windows x64 | .NET 8 Runtime | 体积小，适合已装 .NET 8 的机器 |
| `dsh-agent-bridge-v1.0.0-linux-x64.tar.gz` | Linux x64 | 无（自包含） | 开发、CI 与通道验证 |
| `SHA256SUMS.txt` | — | — | 全部资产的 SHA-256 校验和 |

Windows 快速体验：

```powershell
Expand-Archive dsh-agent-bridge-v1.0.0-win-x64.zip
cd dsh-agent-bridge-v1.0.0-win-x64

.\BridgeAgent.exe --config config\bridge.json        # 终端 1
.\DeepSeekHarness.Cli.exe status                      # 终端 2
.\DeepSeekHarness.Cli.exe list
.\DeepSeekHarness.Cli.exe invoke --adapter sample-adapter --capability sample.echo --params '{"text":"hello"}'
```

发行包内的 `config/bridge.json` 已预置 `AdapterHost.exe` 与 `adapters/SampleAdapter.dll` 的相对路径；`--selftest` / `--verify` / `--stress` 也可直接在解压目录运行。发行说明与资产清单见 [docs/releases/v1.0.0.md](docs/releases/v1.0.0.md)，变更记录见 [CHANGELOG.md](CHANGELOG.md)。

## 快速开始（从源码）

要求：**.NET SDK 8.0.428**（`global.json` 已锁定，`rollForward: latestPatch`）、Windows 10/11 运行，Linux/macOS 可编译（`EnableWindowsTargeting=true`）但 UIA/COM/托盘等只能在 Windows 实测。

```sh
dotnet restore DeepSeekHarnessBridge.sln
dotnet build DeepSeekHarnessBridge.sln

# 三项验证（必做）
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --selftest --output selftest.log
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --verify   --output verify.log
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --stress   --output stress.log
```

期望输出：

```text
SELFTEST SUMMARY: 10 passed, 0 failed
SELFTEST PASS
VERIFY SUMMARY: 20 passed, 0 failed
STRESS SUMMARY: 8 passed, 0 failed
```

JSON Schema 样例校验（可选，需 `pip install jsonschema`）：

```sh
python3 - <<'PY'
import json
from jsonschema import Draft202012Validator as V
s = json.load(open('contracts/bridge.schema.json'))
v = V(s); v.check_schema(s)
msgs = [json.loads(l) for l in open('contracts/examples.jsonl') if l.strip()]
[v.validate(m) for m in msgs]
print(f'{len(msgs)} examples OK')
PY
```

## 运行 Bridge 与 CLI 冒烟测试

```sh
# 终端 1：启动 Bridge（Ctrl+C 停止）
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --config config/bridge.json

# 终端 2：默认从状态文件读取 pipe_name / auth_token
dotnet run --project src/DeepSeekHarness.Cli --no-build -- status
dotnet run --project src/DeepSeekHarness.Cli --no-build -- list
dotnet run --project src/DeepSeekHarness.Cli --no-build -- invoke --adapter echo --capability echo.echo --params '{"text":"hello"}'
```

状态文件：Windows `%LOCALAPPDATA%\DeepSeekHarnessBridge\bridge.json`，Linux/macOS `$XDG_DATA_HOME/DeepSeekHarnessBridge/bridge.json` 或 `~/.local/share/DeepSeekHarnessBridge/bridge.json`，Unix 权限 `0600`。首次启动会自动生成 `pipe_name` / `auth_token` 并写回配置文件。

## 仓库结构

```text
DeepSeekHarnessBridge/
├── DeepSeekHarnessBridge.sln
├── global.json                 # SDK 版本锁定 8.0.428
├── Directory.Build.props       # 全局编译属性（net8.0, nullable, warnings as errors）
├── config/bridge.json          # Bridge 配置模板（token 首次启动生成）
├── contracts/                  # JSON Schema / 错误码 / 消息样例
├── docs/                       # 指南与文档（含 DeepSeekHarnessBridge-Guide.html）
├── scripts/build-check.sh      # 一键构建 + 三项验证
├── src/
│   ├── DeepSeekHarness.Bridge.Contracts/     # 协议、传输、客户端（类库）
│   ├── DeepSeekHarness.Bridge.Core/          # Bridge 核心（类库）
│   ├── DeepSeekHarness.Bridge.Agent/         # BridgeAgent 可执行程序
│   ├── DeepSeekHarness.Bridge.AdapterHost/   # 外部适配器宿主可执行程序
│   ├── DeepSeekHarness.SampleAdapter/        # 示例外部适配器（类库）
│   └── DeepSeekHarness.Cli/                  # 参考 CLI 可执行程序
└── .github/workflows/ci.yml
```

核心文件：

| 文件 | 作用 |
|---|---|
| `BridgeProtocol.cs` | 协议常量、消息模型、错误码目录、事件类型、序列化选项 |
| `ProtocolContract.cs` | 运行时契约校验（版本协商前置、字段检查） |
| `Transports.cs` | 分帧、LineJson、`BridgeClient`（握手/关联/事件/确认） |
| `BridgeHost.cs` | Bridge 启动装配、状态文件、优雅关闭 |
| `MessageRouter.cs` | 路由、single-flight 幂等、超时取消、审计 |
| `ClientSession.cs` | 握手、版本协商、契约校验、消息分发、订阅 |
| `NamedPipeServer.cs` | Named Pipe 服务端、当前用户限制 |
| `PolicyEngine.cs` | 风险分级、拒绝列表、高风险确认 |
| `ExternalAdapterProcess.cs` | 独立适配器进程管理、事件转发、崩溃重启 |

## 配置

`config/bridge.json`（完整字段说明见 [docs/BUILD.md](docs/BUILD.md)）：

```json
{
  "bridge_id": "deepseek-harness-bridge",
  "pipe_name": "",
  "auth_token": "",
  "state_directory": "",
  "max_clients": 16,
  "max_message_bytes": 8388608,
  "default_timeout_ms": 30000,
  "enable_remote_shutdown": false,
  "policy": {
    "auto_approve_risks": ["low", "medium"],
    "denied_capabilities": [],
    "confirmation_timeout_ms": 120000
  },
  "external_adapters": [
    {
      "id": "sample-external",
      "host_path": "../src/DeepSeekHarness.Bridge.AdapterHost/bin/Debug/net8.0/AdapterHost.dll",
      "adapter_path": "../src/DeepSeekHarness.SampleAdapter/bin/Debug/net8.0/SampleAdapter.dll",
      "enabled": true,
      "restart_on_crash": true,
      "max_restarts": 3
    }
  ]
}
```

- `pipe_name` / `auth_token` 留空 → 首次启动自动生成并写回配置文件。
- `external_adapters[].host_path` / `adapter_path` 为相对路径时相对于**配置文件所在目录**解析；部署时建议使用绝对路径。
- `enable_remote_shutdown` 默认 `false`（安全）。远程 `shutdown` 消息只有在显式开启后才生效。

## 文档

- [docs/BUILD.md](docs/BUILD.md) — 编译、发布、部署、冒烟测试与排障
- [docs/PROTOCOL.md](docs/PROTOCOL.md) — 通信协议、消息字段、错误码与事件语义
- [docs/COMPONENTS_GUIDE.md](docs/COMPONENTS_GUIDE.md) — 三层部件与各项目职责
- [docs/DEVELOPMENT_GUIDE.md](docs/DEVELOPMENT_GUIDE.md) — L1 插件接入与 L3 适配器开发
- [docs/DeepSeekHarnessBridge-Guide.html](docs/DeepSeekHarnessBridge-Guide.html) — 单文件完整指南与编译教学

## 安全说明

- Bridge 必须作为**当前用户桌面会话**的常驻程序运行；不要注册为 Windows 服务（Session 0 无法操作用户桌面）。
- Named Pipe 在 Windows 上使用 `PipeOptions.CurrentUserOnly` 限制为当前用户；配置文件写入的 `auth_token` 在 Unix 上以 `0600` 保存。
- 插件在宿主进程内运行并拥有所配置适配器的全部能力；只安装可信来源的适配器 DLL。
- 高风险能力（保存/删除/发送/付款等）声明为 `high` / `critical`，由策略引擎要求人工确认；不要静默批准 `confirmation.required`。
- 目标软件以管理员运行时受 UIPI 限制，Bridge 与目标软件需保持相同完整性级别。
