# 部件与实现说明（COMPONENTS_GUIDE）

## 1. 三层架构

| 层 | 组成 | 职责 | 不负责 |
|---|---|---|---|
| **L1 · Harness 插件** | Python / Node / C# 客户端 | 注册工具、前置参数校验、把模型调用映射为 `invoke`、把结果转成工具输出、把事件/确认接到用户界面 | 找不到窗口、不点按钮、不做应用分支判断 |
| **L2 · BridgeAgent** | `BridgeAgent.exe`（当前用户桌面会话常驻） | 鉴权、版本协商、路由、队列、超时、取消、幂等、确认、事件、审计、适配器进程管理 | 不写 `if app == xxx`，只按 manifest 路由 |
| **L3 · 应用适配器** | 内置适配器或独立 `AdapterHost.exe` 加载的 DLL | 通过原生 API / COM / CLI / 文件 / UIA / Win32 / MSAA / OCR 真正操作软件 | 不感知 Harness 协议，只实现 `IAdapter` |

> Bridge 必须作为**当前用户桌面会话**的常驻程序运行；不要注册为 Windows 服务（Session 0 无法操作用户桌面）。

适配器技术优先级（越靠前越稳定）：

1. 原生 API / SDK / COM（Office COM、自有软件接口）
2. CLI / 文件导入导出
3. Windows UI Automation（通用 GUI 控件树，主力方案）
4. Win32 消息 / MSAA（老程序）
5. 截图 + OCR + 坐标点击（最后兜底）

原则：暴露 `click_button("保存")`、`set_text(...)` 这类**语义动作**，不要把屏幕坐标直接暴露给模型。

## 2. Bridge 内部模块

| 模块 | 对应实现 | 职责 |
|---|---|---|
| Transport | `NamedPipeServer.cs`、`Transports.cs` | Named Pipe 监听、4 字节小端分帧、LineJson、心跳、`BridgeClient` 断线感知；Windows 使用 `PipeOptions.CurrentUserOnly` |
| Protocol | `BridgeProtocol.cs`、`ProtocolContract.cs` | 消息模型、错误码目录、事件类型、版本兼容、运行时契约校验 |
| AdapterRegistry | `AdapterRegistry.cs` | 适配器注册、能力清单、健康状态、启动/停止、`list` 数据 |
| SessionManager | `SessionManager.cs` / `ClientSession.cs` | 连接会话生命周期；按窗口串行执行锁（引用计数回收，无泄漏） |
| MessageRouter | `MessageRouter.cs` | 能力路由、single-flight 幂等、任务注册、超时取消、审计 |
| PolicyEngine | `PolicyEngine.cs` | 风险分级、能力黑名单、高风险动作二次确认 |
| EventBus | `EventBus.cs` | 窗口/任务/适配器事件统一发布到匹配订阅者 |
| 外部适配器管理 | `ExternalAdapterProcess.cs` | 启动 `AdapterHost`、行协议请求关联、事件转发、崩溃重启、stderr 日志 |
| 审计/日志 | `Logging.cs` | 控制台结构化日志；状态目录 `audit.jsonl`（snake_case JSONL） |

## 3. 六个项目

```text
src/
├── DeepSeekHarness.Bridge.Contracts/   # 类库：协议、模型、分帧、客户端、适配器契约、状态路径
├── DeepSeekHarness.Bridge.Core/        # 类库：Bridge 启动装配与全部核心模块
├── DeepSeekHarness.Bridge.Agent/       # 可执行：BridgeAgent + --selftest/--verify/--stress
├── DeepSeekHarness.Bridge.AdapterHost/ # 可执行：反射加载适配器 DLL，逐行 JSON 宿主
├── DeepSeekHarness.SampleAdapter/      # 类库：参考外部适配器（sample.echo / sample.progress / sample.save）
└── DeepSeekHarness.Cli/                # 可执行：参考 CLI（status / list / ping / cancel / invoke）
```

### 3.1 Contracts（共享协议层）

- `BridgeProtocol.cs`：`BridgeProtocol` 常量、`MessageTypes`（13）、`ErrorCode`、`ErrorCatalog`（13）、`EventType`（7）、`EventTypes`、全部消息 POCO、`BridgeJson.Options`（全局 `snake_case`、忽略 null、宽松中文转义）。
- `ProtocolContract.cs`：`Validate(JsonElement)` / `ValidateJson(string, out JsonElement)`；检查顺序为 **JSON 根对象 → protocol 解析/主版本 → type → id → 类型特有字段**，确保版本不兼容优先返回 `INCOMPATIBLE_PROTOCOL` 而非 `BAD_REQUEST`。
- `Transports.cs`：`FrameCodec`（分帧）、`LineJson`（AdapterHost 行协议）、`BridgeClient`（连接、握手、请求关联、事件分发、`InvokeAsync` / `StatusAsync` / `ListAsync` / `CancelAsync` / `SubscribeAsync` / `ConfirmAsync` / `PingAsync` / `ShutdownAsync`）。
- `AdapterContracts.cs`：`IAdapter`、`AdapterManifest`、`CapabilityDescriptor`、`RiskLevel`、`AdapterInvocation`（含 `EmitEventAsync`）、`AdapterInvokeResult`（`Ok` / `Fail` / `UnknownCapability`）。
- `AdapterHostProtocol.cs`：Bridge ↔ AdapterHost 的行协议消息模型。
- `BridgeState.cs`：状态文件路径解析、原子写入、Unix `0600` / `0700` 权限。

### 3.2 Core（Bridge 核心）

`BridgeHost.cs` 中的 `BridgeRuntime` 负责装配：

1. 读取/生成配置（`BridgeConfig.cs`）：`BridgeConfigLoader.LoadOrCreate` 校验范围、生成 `pipe_name` / `auth_token` 并写回配置。
2. 注册 `EchoAdapter`（内置）与每个启用的外部适配器（`ExternalAdapterProcess`）。
   - 启动失败的外部适配器会登记为 unhealthy 并发布 `adapter.unhealthy`，不阻塞 Bridge 启动。
3. 启动 `PipeBridgeServer`，写入状态文件（`bridge_id / pipe_name / auth_token / pid / version / started_at`）。
4. 优雅关闭：停止接新连接 → 短暂 drain → 关闭会话 → 取消任务/确认 → 停止适配器 → 关闭审计 → 删除状态文件。

`MessageRouter` 的核心执行顺序：

```text
invoke (契约已通过)
  → 解析 adapter / capability（UNKNOWN_ADAPTER / UNKNOWN_CAPABILITY）
  → 健康检查（unhealthy → ADAPTER_ERROR）
  → 幂等键：single-flight 或直接执行
      → 生成 task_id + active task
      → 发布 task.started
      → PolicyEngine（deny / ask 确认 / allow）
      → 按窗口获取引用计数执行锁
      → adapter.InvokeAsync（linked CTS：任务取消 + timeout）
      → 成功：发布 task.succeeded / 失败：发布 task.failed + 结构化错误
      → 审计记录（audit.jsonl）
      → 移除 active task；结果 ResultMessage（events 恒为空）
```

幂等缓存：`Dictionary<string, IdempotencyEntry>` + 锁 + `Lazy<Task<InvocationOutcome>>`（`Task.Run` 调度）；`TTL 1h`、上限 `1000`、超出淘汰最旧；`status.idempotency_entries` 可观测。

### 3.3 Agent（BridgeAgent 可执行）

- 默认模式：`BridgeAgent [--config config/bridge.json]`，注册 SIGINT / SIGTERM 优雅关闭。
- 验证模式：`--selftest` / `--verify` / `--stress` 可带 `--output <log>`；每次创建隔离的临时配置、临时状态目录、随机管道名和随机 token，测试结束清理。
- 测试代码：`TestSupport.cs`、`SelfTestRunner.cs`、`VerifyRunner.cs`、`StressRunner.cs`。

### 3.4 AdapterHost（外部适配器宿主）

`AdapterHost.exe --adapter <DLL绝对路径>`：

1. 反射加载 DLL；设置 `AssemblyLoadContext.Default.Resolving`，从适配器目录与宿主目录解析依赖。
2. 选择第一个 `class`、非抽象、实现 `IAdapter` 且带公共无参构造函数的类型。
3. `StartAsync` → 读取 `Manifest` → 向 stdout 写 `hello` 行（含 manifest）。
4. 循环读取 stdin 行：`invoke` 以独立后台任务运行（可并发 `cancel`），`ping` → `pong`，`shutdown` 优雅退出。
5. `EmitEventAsync` → stdout 写 `{"type":"event","event":{...}}`；结果写 `{"type":"result",...}`。所有 stdout 写入由信号量串行化，日志仅写 stderr。

### 3.5 SampleAdapter

`sample-adapter`（external）：

- `sample.echo`（low）：回显 `text`。
- `sample.progress`（low）：先 `EmitEventAsync(task.progress, {stage:"half", percent:50})`，再成功返回。
- `sample.save`（high）：模拟保存，需要人工确认。

### 3.6 Cli

```
DeepSeekHarness.Cli [global] <command> [options]
  global: --pipe <name> --token <token> --state-dir <dir> -h/--help
  commands: status | list | ping | cancel --task-id <id> |
            invoke --adapter <id> --capability <name> [--params <json>] [--timeout <ms>]
                   [--idempotency-key <key>] [--window-id <id>]
```

未提供 `--pipe` / `--token` 时从默认状态文件（或 `--state-dir`）读取；`status` / `list` 打印 `data` 的缩进 JSON；`invoke` 打印完整 `result`；失败退出码非 0。

## 4. 设计不变量

- **事件单路**：事件只经 `EventBus.PublishAsync`，`result.events` 恒为空数组；`AdapterInvokeResult.Events` 仅为兼容保留，Router 不会二次发布。
- **幂等只执行一次**：并发同键共享 `Lazy<Task>`；共享任务不被单个调用方取消，由自身超时控制。
- **锁不泄漏**：窗口锁引用计数，最后一个释放即从字典移除；`status.execution_locks` 在空闲时为 0。
- **失败结构化**：所有预期失败经 `ErrorCode` + `ErrorCatalog` 输出；客户端只重试 `retryable=true` 的错误并复用幂等键。
- **版本协商前置**：协议主版本不兼容优先于通用字段校验。
- **外部适配器隔离**：独立进程 + 自动重启 + `adapter.unhealthy` / `adapter.recovered` 事件；一个适配器崩溃不拖垮 Bridge。
