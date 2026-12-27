# 扩展开发（DEVELOPMENT_GUIDE）

本文件覆盖两类扩展：

- **L1 · Harness 插件接入**：把 DeepSeekHarness 的工具调用接到 Bridge。
- **L3 · 应用适配器开发**：为某个 Windows 软件实现 `IAdapter`。

新增一个软件只需新增一个 L3 适配器 DLL 并在 `config/bridge.json` 注册，**不改 Bridge 核心，也不改 L1 插件**。

---

## 1. L1 · Harness 插件接入

### 1.1 连接信息

统一从状态文件读取：

- Windows：`%LOCALAPPDATA%\DeepSeekHarnessBridge\bridge.json`
- Linux/macOS：`$XDG_DATA_HOME/DeepSeekHarnessBridge/bridge.json` 或 `~/.local/share/DeepSeekHarnessBridge/bridge.json`

字段：

```json
{
  "bridge_id": "deepseek-harness-bridge",
  "pipe_name": "deepseek-harness-bridge-<user>",
  "auth_token": "...",
  "pid": 1234,
  "version": "1.0.0",
  "started_at": 1798364236000
}
```

Windows 连接路径为 `\\.\pipe\<pipe_name>`。

### 1.2 四种接入方式

| 方案 | 适用 | 改动量 | 事件/确认 |
|---|---|---|---|
| A. 拉起 CLI | 最快跑通；能执行本地进程 | 最小 | 弱（逐次连接，不适合 `subscribe`） |
| B. Python 原生客户端 | 插件是 Python | 中 | 完整 |
| C. Node/TS 原生客户端 | 插件是 TypeScript | 中 | 完整 |
| D. C# 引用 Contracts.dll | 插件是 .NET | 最小 | 完整 |

#### A · CLI

```sh
DeepSeekHarness.Cli.exe --pipe <pipe_name> --token <auth_token> status
DeepSeekHarness.Cli.exe --pipe <pipe_name> --token <auth_token> list
DeepSeekHarness.Cli.exe --pipe <pipe_name> --token <auth_token> invoke --adapter echo --capability echo.echo --params '{"text":"hello"}' --timeout 10000 --idempotency-key task-001-step-03
```

局限：每次调用新建连接；`subscribe` 长连接事件不适合逐次拉起。需要事件/确认时用 B/C/D。

#### B · Python 客户端骨架（分帧 / 握手 / 关联 / 事件 / 确认）

> Windows 上 `open(r"\\.\pipe\<pipe_name>", "r+b", buffering=0)` 可读写命名管道；Linux 仅用于参考（实现使用 .NET 命名管道 Unix socket，路径不同）。

```python
import json, struct, threading, uuid

MAX_FRAME = 8 * 1024 * 1024

class BridgeClient:
    def __init__(self, pipe_path, token, client_id="harness-plugin"):
        self.pipe = open(pipe_path, "r+b", buffering=0)
        self.pending = {}  # id -> [Event, result]
        self.on_event = lambda e: None
        self.lock = threading.Lock()
        threading.Thread(target=self._read_loop, daemon=True).start()
        ack = self.send({"type": "hello", "client_id": client_id,
                         "client_version": "1.0.0", "auth_token": token, "protocol": "1.0",
                         "capabilities": ["invoke", "cancel", "subscribe", "confirm", "status", "list"]})
        if ack.get("type") != "hello_ack" or ack.get("status") != "ok":
            raise RuntimeError(f"握手失败: {ack}")

    def send(self, message, timeout=30):
        mid = message.get("id") or f"{message['type']}-{uuid.uuid4().hex}"
        message["id"] = mid
        ev = threading.Event()
        with self.lock:
            self.pending[mid] = [ev, None]
        self._write(message)
        if not ev.wait(timeout):
            raise TimeoutError(mid)
        with self.lock:
            _, result = self.pending.pop(mid, [None, None])
        return result

    def _write(self, message):
        data = json.dumps(message, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        self.pipe.write(struct.pack("<i", len(data)) + data)  # 小端 4 字节长度
        self.pipe.flush()

    def _read_exact(self, n):
        buf = b""
        while len(buf) < n:
            chunk = self.pipe.read(n - len(buf))
            if not chunk:
                raise EOFError("pipe closed")
            buf += chunk
        return buf

    def _read_loop(self):
        while True:
            length = struct.unpack("<i", self._read_exact(4))[0]
            if length <= 0 or length > MAX_FRAME:
                raise ValueError("非法帧长度")
            msg = json.loads(self._read_exact(length).decode("utf-8"))
            if msg.get("type") == "event":
                self.on_event(msg)
                continue
            with self.lock:
                slot = self.pending.get(msg.get("id"))
            if slot:
                slot[1] = msg
                slot[0].set()
```

使用：

```python
client = BridgeClient(r"\\.\pipe\<pipe_name>", "<auth_token>")
client.on_event = lambda e: print("事件:", e["event_type"])
client.send({"type": "subscribe", "event_types": ["*"]})
result = client.send({"type": "invoke", "target": {"adapter_id": "echo"},
                      "capability": "echo.echo", "params": {"text": "hello"},
                      "options": {"timeout_ms": 10000}, "idempotency_key": "task-001-step-01"})
assert result["status"] == "ok", result.get("error")
```

#### C · Node/TS 客户端要点

- 用 `net.connect(pipePath)` 连接 `\\.\pipe\<pipe_name>`，**自维护缓冲区**处理黏包/半包：先读 4 字节小端长度，再读长度字节 UTF-8 JSON；上限 8 MiB。
- 发送：`Buffer.from(JSON.stringify(msg), "utf8")` + `header.writeInt32LE(payload.length, 0)`。
- 握手后 `pending` 用 `Map<id, resolve>` 关联，`type === "event"` 走 `onEvent`；超时用 `setTimeout` 清理 pending。
- 收到 `confirmation.required` 时把 `payload.confirmation_id` 展示给用户，再发送 `{"type":"confirm","confirmation_id":..., "approved":true|false}`。

#### D · C# 直接复用 BridgeClient

L1 插件若为 .NET，引用 `DeepSeekHarness.Bridge.Contracts.dll` 后可直接使用 `BridgeClient`：

```csharp
await using var client = await BridgeClient.ConnectAsync(pipeName, authToken);
await client.SubscribeAsync(["*"]);
client.EventReceived += evt =>
{
    if (evt.EventType == EventType.ConfirmationRequired)
    {
        var cid = evt.Payload.GetProperty("confirmation_id").GetString();
        // 生产环境应展示给用户确认，不要静默批准
        _ = client.ConfirmAsync(cid!, true);
    }
};
var result = await client.InvokeAsync(
    "notepad-uia",
    "text.set",
    BridgeJson.ToElement(new { text = "hello" }),
    timeoutMs: 10000,
    idempotencyKey: "task-001-step-01");
```

可用方法：`ConnectAsync` / `RequestAsync` / `InvokeAsync` / `SubscribeAsync` / `StatusAsync` / `ListAsync` / `CancelAsync` / `ConfirmAsync` / `PingAsync` / `ShutdownAsync`。

### 1.3 Harness 工具映射建议

| Harness 工具 | 映射到 Bridge | 说明 |
|---|---|---|
| `app.list` | `list` | 返回已注册适配器与能力 |
| `ui.snapshot` | `invoke` → `<adapter>.snapshot` | 带 `snapshot_id`，后续操作校验版本 |
| `ui.invoke` | `invoke` | 传 `adapter_id` / `capability` / `params` / 幂等键 |
| `task.cancel` | `cancel` | 传 `task_id` |

- **参数校验前置**：用 manifest 的 `params_schema` 在插件侧先校验（`list` 返回的 `capabilities[].params_schema`）。
- **幂等键由插件生成**：格式 `<task_id>-<step_index>`，重试复用同一键。
- **确认不要静默批准**：`confirmation.required` 应落到用户可见界面。
- **快照版本**：界面变化后 Bridge 拒绝旧快照动作，插件应重新 snapshot 而不是盲目重试。
- 订阅事件放在 `subscribe` 之后、`invoke` 之前；事件可能先于 `result` 到达，按 `task_id` 关联缓冲。

---

## 2. L3 · 应用适配器开发

### 2.1 内置 vs 外部

| 类型 | 运行方式 | 适用 |
|---|---|---|
| 内置 | Bridge 进程内 | 无外部依赖、轻量、随 Bridge 发布（如 `EchoAdapter`） |
| 外部 | `AdapterHost.exe` 独立进程 | 特定运行时、崩溃隔离、第三方提供（**推荐**） |

连接真实 Windows 软件一律建议外部适配器：崩溃不拖垮 Bridge，且可配置自动重启（`restart_on_crash` / `max_restarts`）。

### 2.2 manifest 与 config 分工

- **能力声明**：在适配器的 `Manifest.Capabilities`，随 `hello` 消息上报。
- **config 只注册进程**：`id` / `host_path` / `adapter_path` / `enabled` / `restart_on_crash` / `max_restarts`。
- 一个 DLL 建议只放一个适配器类（AdapterHost 取第一个可实例化的 `IAdapter`）。

### 2.3 `IAdapter` 实现模板

```csharp
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

public sealed class NotepadAdapter : IAdapter
{
    public AdapterManifest Manifest { get; } = new()
    {
        Id = "notepad-uia",
        Name = "记事本 UIA 适配器",
        Version = "1.0.0",
        Kind = "external",
        Capabilities =
        [
            new CapabilityDescriptor
            {
                Name = "notepad.text.set",
                Risk = RiskLevel.Medium,
                Description = "设置编辑器文本",
                ParamsSchema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    required = new[] { "text" },
                    properties = new { text = new { type = "string" } },
                }, BridgeJson.Options),
            },
            new CapabilityDescriptor
            {
                Name = "notepad.file.save",
                Risk = RiskLevel.High,
                Description = "保存文件（需人工确认）",
            },
        ],
    };

    public async Task<AdapterInvokeResult> InvokeAsync(AdapterInvocation invocation, CancellationToken ct)
    {
        switch (invocation.Capability.ToLowerInvariant())
        {
            case "notepad.text.set":
                await invocation.EmitEventAsync(new BridgeEvent
                {
                    EventType = EventType.TaskProgress,
                    TaskId = invocation.TaskId,
                    Payload = BridgeJson.ToElement(new { stage = "set-text", percent = 50 }),
                }).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { ok = true }));

            case "notepad.file.save":
                ct.ThrowIfCancellationRequested();
                return AdapterInvokeResult.Ok(BridgeJson.ToElement(new { saved = true }));

            default:
                return AdapterInvokeResult.Fail(BridgeError.Create(
                    ErrorCode.UnknownCapability,
                    $"未知能力：{invocation.Capability}"));
        }
    }
}
```

> 模板里的 `System.Text.Json` 用法与 `BridgeJson.Options` 对齐协议 `snake_case`。不能直接使用默认 `JsonSerializerOptions`（输出 PascalCase 会与协议不一致）。

### 2.4 必须遵守的规则

1. **无参构造函数**：AdapterHost 反射创建 `IAdapter` 实现。
2. **能力名命名空间化**：`<namespace>.<action>`，如 `notepad.text.set`。
3. **声明 risk**：保存/删除/发送/付款标 `high` 或 `critical`。
4. **结构化失败**：用 `AdapterInvokeResult.Fail(BridgeError.Create(...))`，不要直接抛异常（AdapterHost 会把未处理异常转为 `ADAPTER_ERROR`，但丢失域语义）。
5. **事件单路**：只走 `invocation.EmitEventAsync(...)`，不要同时在 `AdapterInvokeResult.Ok(data, events)` 携带同一批事件（Bridge 不会重发 `result.events`）。
6. **响应取消**：所有等待/IO 观察传入的 `CancellationToken`；被取消时抛出 `OperationCanceledException`，由 AdapterHost/Bridge 归类 `CANCELLED`。
7. **序列化统一**：使用 `BridgeJson.Options`（`snake_case`），否则字段对不上协议。

### 2.5 AdapterHost 机制

```text
AdapterHost.exe --adapter <DLL绝对路径>
  → 反射加载 DLL
  → 找第一个带无参构造的 IAdapter
  → StartAsync
  → stdout 先发 hello（含 manifest）
  → 循环：invoke / cancel / ping / shutdown
     每个 invoke 起后台任务（可被 cancel 按 request_id 取消）
     EmitEventAsync → stdout 写 event 行
```

### 2.6 开发步骤

1. 新建类库项目，引用 `src/DeepSeekHarness.Bridge.Contracts/DeepSeekHarness.Bridge.Contracts.csproj`（或已发布的 `DeepSeekHarness.Bridge.Contracts.dll`）。
2. 实现 `IAdapter`（`Manifest` + `InvokeAsync`，可选 `StartAsync` / `StopAsync`）。
3. 构建 DLL：`dotnet build -c Release`。
4. 在 `config/bridge.json` 的 `external_adapters` 添加一条，路径建议绝对路径。
5. 启动 Bridge → `list` 查看 `healthy: true` 与能力；`invoke` 测试正常路径、取消、超时与拒绝确认。
6. 高风险能力走确认流程；确保 `confirmation.required` 载荷中 `confirmation_id` 被保留。

### 2.7 自检建议

- 能力清单能被 `list` 正确返回且 `risk` 正确。
- 正常、失败（`Fail`）、取消（`OperationCanceledException`）三种路径返回结构化结果。
- `sample.progress` 式事件只到达一次；`result.events` 为空。
- 适配器进程被杀后 Bridge 能发 `adapter.unhealthy`，并按配置重启后发 `adapter.recovered`。
