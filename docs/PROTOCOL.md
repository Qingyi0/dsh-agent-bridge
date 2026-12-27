# 通信协议（PROTOCOL）

> 协议版本 **1.0** · 单帧上限 **8 MiB** · 字段一律 `snake_case`

本文件描述 L1 客户端与 `BridgeAgent` 之间的 Named Pipe 协议，以及 Bridge 与 `AdapterHost` 之间的行协议。机器可读契约位于 [`contracts/`](../contracts/)：

- `bridge.schema.json` — JSON Schema 2020-12（13 种消息）
- `error-codes.json` — 13 个标准错误码机器目录
- `examples.jsonl` — 13 条标准消息样例（每种消息一条）
- `src/DeepSeekHarness.Bridge.Contracts/ProtocolContract.cs` — 运行时校验单一真相源

## 1. 传输与分帧

| 项 | 规定 |
|---|---|
| 传输 | Windows Named Pipe（`\\.\pipe\<pipe_name>`）；Linux/macOS 上 .NET 以本地 Unix socket 实现同名管道（编译与测试可用，目标运行环境为 Windows） |
| 分帧 | `4 字节小端有符号长度` + `UTF-8 JSON` 载荷；载荷长度必须 `1..max_message_bytes` |
| 上限 | 默认 `max_message_bytes = 8388608`（8 MiB）；超过则 `BAD_REQUEST` 并关闭该连接 |
| 编码 | UTF-8，无 BOM；JSON 对象根节点 |
| 命名 | 所有属性名严格 `snake_case`（`BridgeJson.Options` 全局配置） |
| 身份 | 首次握手必须发送 `hello`；`auth_token` 使用常量时间比较 |
| 连接上限 | `max_clients` 默认 16；超限握手返回 `hello_ack` 错误 `BAD_REQUEST`（"max_clients reached"）后断开 |

## 2. 版本策略

- 协议字符串格式 `MAJOR.MINOR`，如 `1.0`；缺省或 `null` 视为当前版本 `1.0`。
- **主版本相同即兼容**（`1.x` 客户端可连 `1.y` Bridge）；新增可选字段属于 MINOR，删除字段或改变语义属于 MAJOR。
- 版本协商**先于**通用字段校验：若 `protocol` 的主版本不是 `1`，握手直接返回 `INCOMPATIBLE_PROTOCOL`（不会先报 `BAD_REQUEST`）。
- 不兼容时 Bridge 发送 `hello_ack`（`status: "error"`）后断开。

## 3. 消息总览（13 种）

| 类型 | 方向 | 用途 |
|---|---|---|
| `hello` | C → S | 握手：协议版本、客户端身份、`auth_token`、能力声明 |
| `hello_ack` | S → C | 握手结果：`ok`（含 `bridge_id` / `bridge_version` / `session_id` / `capabilities`）或错误 |
| `invoke` | C → S | 调用能力：target / capability / params / options / idempotency_key |
| `result` | S → C | 请求结果：所有非握手请求的通用响应（`ok` 或 `error`） |
| `cancel` | C → S | 按 `task_id` 取消正在执行的任务 |
| `subscribe` | C → S | 按 `event_types` 订阅异步事件（`"*"` 表示全部） |
| `event` | S → C | 异步事件；无对应请求 id 关联 |
| `confirm` | C → S | 批准 / 拒绝高风险动作确认 |
| `ping` / `pong` | C ↔ S | 心跳，`pong.timestamp` 为 Unix 毫秒 |
| `status` | C → S | 查询运行状态；以 `result` 返回状态数据 |
| `list` | C → S | 查询适配器与能力清单；以 `result` 返回 `adapters` |
| `shutdown` | C → S | 优雅关闭（默认禁用，需 `enable_remote_shutdown: true`） |

> 约定：`status`、`list`、`cancel`、`confirm`、`invoke` 的应答统一为 `result`；`ping` 的应答为 `pong`；握手应答为 `hello_ack`。

### 3.1 请求/应答样例

`invoke`：

```json
{
  "type": "invoke",
  "id": "req-0001",
  "protocol": "1.0",
  "session_id": "session-example",
  "target": { "adapter_id": "notepad-uia", "window_id": "win-123" },
  "capability": "text.set",
  "params": { "text": "hello" },
  "options": { "timeout_ms": 10000, "confirm": false },
  "idempotency_key": "task-001-step-03"
}
```

`result`：

```json
{
  "type": "result",
  "id": "req-0001",
  "protocol": "1.0",
  "status": "ok",
  "task_id": "task-xxx",
  "data": {},
  "events": [],
  "error": null
}
```

失败时 `status = "error"` 且 `error` 必填：`{ "code": "TIMEOUT", "message": "...", "retryable": true }`。

### 3.2 关键字段约束

- `hello`：必填 `type,id,client_id,auth_token`；`client_version`、`capabilities` 可选；`protocol` 可缺省。
- `invoke`：必填 `type,id,target{adapter_id},capability`；`params` 只能是 JSON 对象或 `null`；`options.timeout_ms` 为正整数；`options.confirm` 为布尔（仅提示，是否确认仍由策略决定）；`idempotency_key` 可选。
- `result`：`events` **始终为空数组**（见 §6 事件单路原则）；`data` 可为任意 JSON；`status=error` 时 `error` 必填。
- `subscribe.event_types`：非空数组，元素为 `"*"` 或 7 种事件名之一（未知事件名 → `BAD_REQUEST`）。
- `confirm`：`confirmation_id` 非空、`approved` 布尔、`reason` 可选。
- **校验失败**：返回 `result`（握手阶段为 `hello_ack`），`error.code = "BAD_REQUEST"`；若无法解析出请求 `id`，使用 `error-<随机>` 作为响应 id，连接保持可用（超大帧除外）。

## 4. 握手时序

1. 客户端连接 Named Pipe，发送 `hello`。
2. Bridge 依次检查：JSON / 根对象 → protocol 格式 → **主版本兼容** → 通用 `hello` 字段 → `auth_token`（常量时间比较）→ `max_clients`。
3. 成功：返回 `hello_ack{status:"ok", bridge_id, bridge_version, session_id, capabilities}`，随后该连接进入消息循环。
4. 失败：返回 `hello_ack{status:"error", error:{...}}` 并断开。错误码可能是 `INCOMPATIBLE_PROTOCOL`、`UNAUTHORIZED`、`BAD_REQUEST`。
5. 握手首帧读取超时 15 秒。非 `hello` 首帧 → `BAD_REQUEST` 后断开。

## 5. 幂等、超时、取消与执行锁

### 5.1 single-flight 幂等

- 提供 `idempotency_key` 时，相同键的并发或后续请求**共享同一个执行任务**，只执行一次，返回相同的 `task_id` 与结果（`result.id` 仍回显各自请求 id）。
- 实现：`Lazy<Task<InvocationOutcome>>` + 加锁字典；执行使用独立取消令牌（`CancellationToken.None` 语义），**单个调用方取消或断开不会中断共享任务**；任务只由自身 `timeout_ms` 控制。
- 缓存 TTL **1 小时**；容量上限 **1000 条**；超出后按创建时间淘汰最旧条目。`status` 的 `idempotency_entries` 暴露当前条数。
- 无 `idempotency_key` 时每次调用独立执行。

### 5.2 超时与取消

- 每次 `invoke` 拥有独立超时：`options.timeout_ms`，缺省取 `default_timeout_ms`（默认 30000）。
- `cancel` 按 `task_id` 取消正在执行的任务（策略确认等待、执行锁等待、适配器调用均可被取消）。未知/已完成任务返回 `result{status:"ok", data:{task_id, cancelled:false}}`（结构化无操作，不报错）。
- 错误映射：显式取消 → `CANCELLED`；超时 → `TIMEOUT`（`retryable: true`）；适配器失败 → `ADAPTER_ERROR`（`retryable: true`）；未知异常 → `INTERNAL_ERROR`。

### 5.3 按窗口串行执行锁

- 锁键：`<adapter_id>|<window_id 或 "default">`。同一窗口的调用串行执行，不同窗口可并行。
- 锁条目采用**引用计数**：每个等待/持有者计数，最后一个释放后从字典移除，避免锁泄漏；`status.execution_locks` 可观测当前条目数（空闲时应为 0）。

### 5.4 任务 ID 与事件关联

- `task_id` 由 Bridge 生成，格式 `task-<12 位十六进制>`。
- `task.started` 事件提前发布（在策略与执行锁之前），其 `task_id` 可用于 `cancel`；`result.task_id` 与事件中的 `task_id` 一致。

## 6. 事件（7 种）与单路原则

| `event_type` | 触发时机 | 主要载荷字段 |
|---|---|---|
| `task.started` | 任务开始（策略前） | `adapter_id`, `capability`, `idempotency_key`, `timeout_ms` |
| `task.progress` | 适配器通过 `EmitEventAsync` 上报 | 适配器自定义（如 `stage`, `percent`） |
| `task.succeeded` | 任务成功 | `duration_ms`, `adapter_id`, `capability` |
| `task.failed` | 任务失败 | `duration_ms`, `adapter_id`, `capability`, `code`, `message`, `retryable` |
| `confirmation.required` | 高风险能力待确认 | `confirmation_id`, `task_id`, `adapter_id`, `capability`, `risk`, `reason`, `timeout_ms` |
| `adapter.unhealthy` | 外部适配器进程异常/退出 | `registration_id`, `adapter_id`, `reason` |
| `adapter.recovered` | 自动重启成功 | `registration_id`, `adapter_id`, `reason` |

**事件单路原则**：所有外部事件统一经适配器 `AdapterInvocation.EmitEventAsync`（外部适配器为 AdapterHost `event` 行）→ Bridge `EventBus.PublishAsync` 单路发布。`result.events` 保留字段但始终为空数组；Router 不会把适配器返回值里的 `events` 再发布一遍（防止重复推送）。

事件消息字段：`type:"event"`、可选 `id`、`event_type`、`event_id`、`task_id`、`adapter_id`、`session_id`、`timestamp`（Unix 毫秒）、`payload`（对象或 null）。

订阅：`subscribe{event_types:["*"]}` 或指定事件名；每个连接可多次订阅（叠加，各自独立）；连接断开时自动移除其全部订阅。

## 7. 风险策略与人工确认

1. 能力在 `AdapterManifest.Capabilities` 中声明 `risk`：`low` / `medium` / `high` / `critical`。
2. `policy.denied_capabilities` 命中的能力直接 `POLICY_DENIED`。
3. `risk` 在 `policy.auto_approve_risks` 中 → 自动批准；否则进入确认流程：
   - 生成 `confirmation_id`，发布 `confirmation.required` 事件；等待 `confirm` 消息或 `policy.confirmation_timeout_ms` 超时（默认 120000）。
   - `confirm{approved:true}` → 允许；`approved:false` → `CONFIRMATION_DENIED`；超时 → `CONFIRMATION_TIMEOUT`；任务被取消 → `CANCELLED`。
4. 未知或已过期的 `confirmation_id` → `BAD_REQUEST`。
5. 客户端应把确认展示给用户，不得静默批准（示例代码中的自动批准仅用于演示）。

## 8. `status`、`list` 与 `shutdown`

### `status` 返回的 `data`

```json
{
  "bridge_id": "deepseek-harness-bridge",
  "version": "1.0.0",
  "protocol": "1.0",
  "pid": 8869,
  "uptime_ms": 8831,
  "clients": 1,
  "max_clients": 16,
  "adapters": 2,
  "healthy_adapters": 2,
  "idempotency_entries": 0,
  "active_tasks": 0,
  "execution_locks": 0,
  "pending_confirmations": 0,
  "subscriptions": 0,
  "max_message_bytes": 8388608,
  "default_timeout_ms": 30000,
  "enable_remote_shutdown": false,
  "audit_log": "/path/to/audit.jsonl"
}
```

不包含 `auth_token` 等秘密。

### `list` 返回的 `data`

```json
{
  "adapters": [
    {
      "id": "echo",
      "name": "Built-in echo adapter",
      "version": "1.0.0",
      "kind": "builtin",
      "registration_id": "builtin-echo",
      "healthy": true,
      "capabilities": [
        { "name": "echo.echo", "risk": "low", "description": "...", "params_schema": { "type": "object" } }
      ]
    }
  ]
}
```

### `shutdown`

- `enable_remote_shutdown` 默认 `false`：返回 `REMOTE_SHUTDOWN_DISABLED`，连接继续可用。
- 开启后：先回 `result ok {shutting_down:true}`，再触发优雅关闭（停止接新连接、取消任务、停止适配器、删除状态文件）。

## 9. 标准错误码（13 个）

与 `ErrorCatalog` 和 `contracts/error-codes.json` 严格一致（`--verify` 第 1 项校验）。

| 错误码 | 阶段 | 可重试 | 含义 |
|---|---|---|---|
| `UNAUTHORIZED` | handshake | 否 | 鉴权失败：`auth_token` 无效或缺失 |
| `INCOMPATIBLE_PROTOCOL` | handshake | 否 | 协议主版本不兼容 |
| `BAD_REQUEST` | validation | 否 | 消息结构或必填字段非法 |
| `UNKNOWN_ADAPTER` | routing | 否 | 未找到 `adapter_id` 对应的适配器 |
| `UNKNOWN_CAPABILITY` | routing | 否 | 适配器不存在该能力 |
| `POLICY_DENIED` | policy | 否 | 策略禁止该调用 |
| `CONFIRMATION_TIMEOUT` | policy | 否 | 等待人工确认超时 |
| `CONFIRMATION_DENIED` | policy | 否 | 人工确认被拒绝 |
| `TIMEOUT` | execution | 是 | 任务执行超时 |
| `CANCELLED` | execution | 否 | 任务被显式取消 |
| `ADAPTER_ERROR` | execution | 是 | 适配器执行失败（含外部适配器不健康/崩溃） |
| `INTERNAL_ERROR` | execution | 是 | Bridge 内部错误 |
| `REMOTE_SHUTDOWN_DISABLED` | control | 否 | 远程关闭未启用 |

客户端**只重试 `retryable=true` 的错误**，并携带同一 `idempotency_key`。

## 10. Bridge ↔ AdapterHost 行协议

`AdapterHost.exe --adapter <DLL绝对路径>` 通过 stdin/stdout 逐行 JSON（UTF-8，`\n` 分隔）与 Bridge 通信，日志只写 stderr。

| 方向 | 消息 | 说明 |
|---|---|---|
| Host → Bridge | `{"type":"hello","protocol":"1.0","manifest":{...}}` | 加载适配器 DLL 后第一条 |
| Bridge → Host | `{"type":"invoke","request_id","task_id","capability","params","session_id","window_id","idempotency_key"}` | 调用能力 |
| Host → Bridge | `{"type":"result","request_id","status":"ok|error","data":{}, "error":null}` | 对应一次 invoke |
| Host → Bridge | `{"type":"event","event":{...}}` | 适配器经 `EmitEventAsync` 发出的单路事件 |
| Bridge → Host | `{"type":"cancel","request_id"}` | 取消指定调用 |
| Bridge → Host | `{"type":"shutdown","request_id"}` | 优雅退出 |
| Bridge → Host | `{"type":"ping","request_id"}` / Host → Bridge `{"type":"pong","request_id"}` | 心跳 |

- AdapterHost 反射加载 DLL，寻找**第一个**带公共无参构造函数的 `IAdapter` 实现。
- 每个 `invoke` 在 Host 内以独立任务运行，`cancel` 取消对应 `CancellationToken`。
- 事件只经 `HostEventMessage` 单路写回，Bridge 的 `ExternalAdapterProcess` 读循环将其交给 `EventBus`。
