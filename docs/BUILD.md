# 编译、发布与部署（BUILD）

从源码到可在 Windows 本机运行的 `BridgeAgent.exe` + `AdapterHost.exe` + 适配器 DLL，再到部署、冒烟与排障。

## 1. 前置要求

| 项 | 要求 | 说明 |
|---|---|---|
| SDK | .NET 8（锁定 `8.0.428`，`rollForward: latestPatch`） | 见根目录 `global.json` |
| 目标框架 | `net8.0`（6 个项目统一） | 见 `Directory.Build.props` |
| 系统 | Windows 10/11 运行；Linux / macOS 可编译 | `EnableWindowsTargeting=true` |
| 网络 | 首次 restore 可访问 NuGet（仅框架包，无第三方运行时依赖） | — |
| 工具 | `dotnet`、可选 `python3` + `jsonschema` | Schema 样例校验可选 |

> 跨平台可编译，但 Named Pipe ACL 的 Windows 行为以及 UIA/COM/托盘等运行时操作只能在 Windows 实测。当前实现使用 BCL 的 `PipeOptions.CurrentUserOnly` 限制 Windows 管道为当前用户。

### 确认 SDK 版本

```sh
dotnet --list-sdks
dotnet --version
```

检查点：显示 `8.0.x`（≥ `8.0.428`）。若版本更低，安装 .NET 8 SDK 或调整 `global.json` 的 `version`。

### 安装 SDK（如未安装）

Windows（PowerShell）：

```powershell
winget install Microsoft.DotNet.SDK.8
dotnet --version
```

Linux / macOS：

```sh
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
chmod +x /tmp/dotnet-install.sh
/tmp/dotnet-install.sh --channel 8.0 --install-dir /usr/share/dotnet --no-path
export PATH="$PATH:/usr/share/dotnet"
dotnet --list-sdks
```

> 本次构建验证使用官方 `dotnet-install.sh --channel 8.0`，实际落盘版本 `8.0.428`。

## 2. 获取源码

```sh
git clone https://github.com/Qingyi0/dsh-agent-bridge.git
cd dsh-agent-bridge
```

## 3. 还原依赖并编译

```sh
dotnet restore DeepSeekHarnessBridge.sln
dotnet build DeepSeekHarnessBridge.sln
dotnet build DeepSeekHarnessBridge.sln -c Release
```

检查点：输出 `0 Warning(s), 0 Error(s)`（本项目启用 `TreatWarningsAsErrors`）。

单项目示例（自动级联依赖）：

```sh
dotnet build src/DeepSeekHarness.Bridge.Agent/DeepSeekHarness.Bridge.Agent.csproj -c Release
```

## 4. 运行三项验证（必做）

编译成功 ≠ 链路可用。依次跑业务自检、契约验证、并发压力探针。

```sh
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --selftest --output selftest.log
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --verify   --output verify.log
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --stress   --output stress.log
```

预期输出：

```text
SELFTEST SUMMARY: 10 passed, 0 failed
SELFTEST PASS
VERIFY SUMMARY: 20 passed, 0 failed
STRESS SUMMARY: 8 passed, 0 failed
```

- **`--selftest`（10 项）**：ping/pong、适配器注册表、内置适配器、外部适配器、异步事件、高风险确认、任务取消、任务超时、幂等控制、状态查询。
- **`--verify`（20 项）**：错误码目录一致性、13 条样例契约校验、Schema 覆盖、版本协商、不兼容版本、鉴权失败、畸形 JSON 容错、未知消息/字段/适配器/能力、策略拒绝、确认拒绝/超时、外部事件单次转发、`result.events` 为空、并发幂等 single-flight、shutdown 禁用、取消不存在任务、结构化失败与服务存活。
- **`--stress`（8 项）**：12 并发同键幂等唯一性、60 并发无串扰、窗口锁无泄漏、结构化错误、取消不存在任务、畸形输入容错、40 路混合负载、幂等缓存 1000 上限与服务存活。

> 验证模式使用临时目录、临时配置和独立管道名，不会修改 `config/bridge.json`，也不会写入默认状态目录。

### JSON Schema 样例校验（可选）

```sh
python3 -m pip install jsonschema
python3 - <<'PY'
import json
from jsonschema import Draft202012Validator as V
s = json.load(open('contracts/bridge.schema.json')); v = V(s); v.check_schema(s)
msgs = [json.loads(l) for l in open('contracts/examples.jsonl') if l.strip()]
[v.validate(m) for m in msgs]
print(f'{len(msgs)} examples OK')
PY
```

期望：`13 examples OK`。

### 一键校验脚本

`scripts/build-check.sh`：

```sh
bash scripts/build-check.sh
```

等价于：构建解决方案 → selftest → verify → stress，并在输出中 grep 关键汇总行。任何一步失败立即退出非零。

## 5. 发布可部署产物

目标机已装 .NET 8 用「依赖框架模式」；无需安装 .NET 用「独立单文件模式」。

### 依赖框架模式（推荐，体积小）

```powershell
dotnet publish src/DeepSeekHarness.Bridge.Agent -c Release -r win-x64 --self-contained false -o publish/agent
dotnet publish src/DeepSeekHarness.Bridge.AdapterHost -c Release -r win-x64 --self-contained false -o publish/host
dotnet publish src/DeepSeekHarness.Cli -c Release -r win-x64 --self-contained false -o publish/cli
```

### 独立单文件模式（目标机无需装 .NET）

```powershell
dotnet publish src/DeepSeekHarness.Bridge.Agent -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/agent
dotnet publish src/DeepSeekHarness.Bridge.AdapterHost -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/host
dotnet publish src/DeepSeekHarness.Cli -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/cli
```

### 外部适配器（类库，只需 DLL）

```powershell
dotnet build src/DeepSeekHarness.SampleAdapter -c Release
```

`SampleAdapter` 是类库，不需要 `publish`。若适配器依赖其他 NuGet 包，把其 `bin/Release/net8.0/` 下 DLL 一并放到部署目录，并确保 `DeepSeekHarness.Bridge.Contracts.dll` 版本与 Bridge 端一致。

## 6. 部署目录与配置

推荐部署结构：

```text
C:\DeepSeekHarnessBridge\
├── BridgeAgent.exe
├── AdapterHost.exe
├── DeepSeekHarness.Cli.exe
├── DeepSeekHarness.Bridge.Contracts.dll
├── adapters\
│   └── SampleAdapter.dll
├── config\
│   └── bridge.json
└── logs\
```

把 `config/bridge.json` 的 `host_path` 设为 `C:\DeepSeekHarnessBridge\AdapterHost.exe`，`adapter_path` 设为 `C:\DeepSeekHarnessBridge\adapters\SampleAdapter.dll`（**用绝对路径**，避免相对路径基准歧义）。`AdapterHost.exe` 也可换成 `dotnet` + `AdapterHost.dll` 的路径，Bridge 会按扩展名自动选择启动方式。

### 配置字段

| 字段 | 默认 / 含义 |
|---|---|
| `bridge_id` | 默认 `deepseek-harness-bridge` |
| `pipe_name` | 留空 → `deepseek-harness-bridge-<当前用户>`（仅允许字母、数字、`.`、`_`、`-`） |
| `auth_token` | 留空 → 随机 64 位十六进制（256-bit） |
| `state_directory` | 留空 → `%LOCALAPPDATA%\DeepSeekHarnessBridge`（Windows）或 `$XDG_DATA_HOME` / `~/.local/share/DeepSeekHarnessBridge` |
| `max_clients` | 最大并发客户端，默认 16 |
| `max_message_bytes` | 单帧上限，默认 8388608（8 MiB），合法范围 `256..8388608` |
| `default_timeout_ms` | 默认任务超时，默认 30000 |
| `enable_remote_shutdown` | 远程 `shutdown` 开关，默认 `false` |
| `policy.auto_approve_risks` | 自动批准的风险等级，默认 `["low","medium"]` |
| `policy.denied_capabilities` | 能力黑名单（如 `["echo.blocked"]`） |
| `policy.confirmation_timeout_ms` | 确认等待超时，默认 120000 |
| `external_adapters[].id` | 进程注册 id（唯一） |
| `external_adapters[].host_path` | `AdapterHost.dll` 或 `AdapterHost.exe` 路径 |
| `external_adapters[].adapter_path` | 适配器 DLL 路径 |
| `external_adapters[].enabled` | 是否启用 |
| `external_adapters[].restart_on_crash` | 进程异常退出后是否重启，默认 `true` |
| `external_adapters[].max_restarts` | 最大重启次数，默认 3 |

首次启动时若 `pipe_name` / `auth_token` 为空会自动生成并写回配置文件。Linux 权限 `0600`；Windows 请手动确认只有当前用户可读写该文件（含明文 token）。

## 7. 启动与冒烟测试

```powershell
# 启动 Bridge（Ctrl+C 停止）
dotnet run --project src/DeepSeekHarness.Bridge.Agent --no-build -- --config config/bridge.json
```

另开终端，CLI 从状态文件读取连接信息：

```sh
%LOCALAPPDATA%\DeepSeekHarnessBridge\bridge.json   # 含 pipe_name / auth_token / pid
```

```powershell
dotnet run --project src/DeepSeekHarness.Cli --no-build -- status
dotnet run --project src/DeepSeekHarness.Cli --no-build -- invoke --adapter echo --capability echo.echo --params '{"text":"hello"}'
```

也可以显式传参（全局参数位置不限）：

```powershell
DeepSeekHarness.Cli.exe --pipe <pipe_name> --token <auth_token> status
DeepSeekHarness.Cli.exe --pipe <pipe_name> --token <auth_token> list
DeepSeekHarness.Cli.exe --pipe <pipe_name> --token <auth_token> invoke --adapter echo --capability echo.echo --params '{"text":"hello"}' --timeout 10000 --idempotency-key task-001-step-03
```

检查点：`invoke` 返回 `status: "ok"`、`task_id: "task-..."` 与 `data.text == "hello"`；`list` 同时列出 `echo`（builtin）与 `sample-adapter`（external）。

优雅关闭：在 Bridge 控制台按 `Ctrl+C`（进程处理 SIGINT / SIGTERM），会停止接受新连接、取消任务、停止外部适配器并删除状态文件。

## 8. 常见问题

| 现象 | 原因 | 处理 |
|---|---|---|
| `SDK version not found` | `global.json` 锁定 `8.0.428` | 安装 8.0 SDK 或调整 `global.json` 的 `version` |
| `NU1301` 无法访问 nuget.org | 网络/代理 | 配置代理或内网 NuGet 源 |
| `adapter.unhealthy` | 路径指向不存在的 DLL | 改为发布目录绝对路径 |
| 找不到 `IAdapter` 实现 | 无公共无参构造函数 / 未引用 Contracts | 补无参构造函数并引用 `DeepSeekHarness.Bridge.Contracts` |
| `UNAUTHORIZED` | token 不匹配 | 从状态文件读取最新 `auth_token` |
| `INCOMPATIBLE_PROTOCOL` | 客户端 protocol 主版本不符 | 客户端使用 `1.0` |
| `REMOTE_SHUTDOWN_DISABLED` | 未开启远程关闭 | 配置 `enable_remote_shutdown: true`（谨慎） |
| `ADAPTER_ERROR` 且提示 unhealthy | 外部适配器进程退出或重启耗尽 | 查看 Bridge 日志与 `AdapterHost` stderr；检查 `max_restarts` |
| 测试报找不到 `AdapterHost.dll` | 只构建了 Agent | 先 `dotnet build DeepSeekHarnessBridge.sln` 或使用 `scripts/build-check.sh` |
| UIA 操作无效 | Bridge 与目标软件完整性级别不同（UIPI） | 让二者保持相同完整性级别 |

## 9. 发行版打包与发布

### 本地打包

```sh
bash scripts/package-release.sh dist
```

脚本按 `Directory.Build.props` 的 `<Version>`（当前 `1.0.0`）生成以下资产，并计算 `SHA256SUMS.txt`：

| 资产 | 说明 |
|---|---|
| `dsh-agent-bridge-v1.0.0-win-x64.zip` | Windows x64 自包含（无需 .NET），含 BridgeAgent / AdapterHost / Cli / SampleAdapter / config / contracts / docs |
| `dsh-agent-bridge-v1.0.0-win-x64-fdd.zip` | Windows x64 框架依赖（需 .NET 8 Runtime） |
| `dsh-agent-bridge-v1.0.0-linux-x64.tar.gz` | Linux x64 自包含；打包后在 Linux 上自动解压并运行 `--selftest`、`--verify`、`--stress` 与 CLI/外部适配器冒烟 |

可调环境变量：`VERSION`（覆盖版本号）、`RIDS`（如只打 `win-x64`）、`SMOKE=0`（跳过 Linux 冒烟）。

包装配置要点：发布包内 `config/bridge.json` 的 `external_adapters[].host_path` 为 `../AdapterHost.exe`（Linux 为 `../AdapterHost`），`adapter_path` 为 `../adapters/SampleAdapter.dll`（相对于 `config/` 目录解析）。发布布局下 `--selftest` / `--verify` / `--stress` 直接可用，不依赖源码树。

### GitHub Release 自动发布

`.github/workflows/release.yml` 在以下情况运行：

- 推送 `v*` 标签；
- 手动触发 `workflow_dispatch`（可选输入 `tag`，缺省为 `v<Version>`）；
- 推送修改了 `.github/workflows/release.yml` 的 `main` 提交（用于初始化/验证发布流水线）。

流水线先跑 `Release` 构建与 `scripts/build-check.sh`，再执行 `scripts/package-release.sh dist`，最后用 `GITHUB_TOKEN`（`contents: write`）创建或更新 `v<版本>` 的 GitHub Release（说明取自 `docs/releases/v<版本>.md`，缺省回退 `CHANGELOG.md`），上传全部发行包与 `SHA256SUMS.txt`。重复运行是幂等的：已存在的 Release 只覆盖上传资产并更新说明。

