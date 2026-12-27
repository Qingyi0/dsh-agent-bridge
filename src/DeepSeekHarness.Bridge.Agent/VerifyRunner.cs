using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;
using DeepSeekHarness.Bridge.Core;

namespace DeepSeekHarness.Bridge.Agent;

/// <summary>Twenty contract, auth, policy and event verification checks.</summary>
public static class VerifyRunner
{
    public static async Task<int> RunAsync(string? outputPath)
    {
        var suite = new SuiteRunner();
        await using var bridge = await TestBridge.StartAsync(config =>
        {
            config.Policy.DeniedCapabilities = ["echo.blocked"];
            config.Policy.ConfirmationTimeoutMs = 1_000;
        });
        await using var client = await bridge.ConnectAsync(clientId: "verify");

        await suite.RunAsync("1. error catalog matches contracts/error-codes.json", async () =>
        {
            var path = Path.Combine(RepoPaths.ContractsDirectory, "error-codes.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var entries = document.RootElement.EnumerateArray().ToList();
            SuiteRunner.Equal(13, entries.Count, "error-codes.json entry count");
            SuiteRunner.Equal(13, ErrorCatalog.All.Count, "ErrorCatalog count");
            foreach (var entry in entries)
            {
                var code = entry.GetProperty("code").GetString();
                SuiteRunner.Assert(ErrorCatalog.TryParse(code, out var parsed), $"unknown error code in catalog: {code}");
                var descriptor = ErrorCatalog.Get(parsed);
                SuiteRunner.Equal(descriptor.Stage, entry.GetProperty("stage").GetString(), $"stage for {code}");
                SuiteRunner.Equal(descriptor.Retryable, entry.GetProperty("retryable").GetBoolean(), $"retryable for {code}");
                SuiteRunner.Equal(descriptor.DefaultMessage, entry.GetProperty("message").GetString(), $"message for {code}");
            }
        });

        await suite.RunAsync("2. ProtocolContract validates all 13 examples.jsonl messages", async () =>
        {
            var path = Path.Combine(RepoPaths.ContractsDirectory, "examples.jsonl");
            var lines = (await File.ReadAllLinesAsync(path)).Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
            SuiteRunner.Equal(13, lines.Count, "examples.jsonl line count");
            var types = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                var violation = ProtocolContract.ValidateJson(line, out var message);
                SuiteRunner.Assert(violation is null, $"example rejected: {violation?.Message} :: {line}");
                types.Add(message.GetProperty("type").GetString()!);
            }

            foreach (var type in MessageTypes.All)
            {
                SuiteRunner.Assert(types.Contains(type), $"examples.jsonl misses message type {type}");
            }
        });

        await suite.RunAsync("3. bridge.schema.json is draft 2020-12 and defines 13 message defs", async () =>
        {
            var path = Path.Combine(RepoPaths.ContractsDirectory, "bridge.schema.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var root = document.RootElement;
            var schema = root.GetProperty("$schema").GetString() ?? string.Empty;
            SuiteRunner.Assert(schema.Contains("2020-12/schema", StringComparison.Ordinal), "schema must declare draft 2020-12");
            var defs = root.GetProperty("$defs");
            foreach (var type in MessageTypes.All)
            {
                SuiteRunner.Assert(defs.TryGetProperty(type, out _), $"$defs missing {type}");
            }
        });

        await suite.RunAsync("4. version negotiation returns protocol 1.0 and session id", async () =>
        {
            await Task.CompletedTask;
            SuiteRunner.Assert(client.Handshake is not null, "handshake missing");
            SuiteRunner.Equal("1.0", client.Handshake!.Protocol, "negotiated protocol");
            SuiteRunner.Assert(!string.IsNullOrWhiteSpace(client.SessionId), "session_id missing");
            SuiteRunner.Assert(client.Handshake.Capabilities.Contains("invoke"), "server capability invoke missing");
        });

        await suite.RunAsync("5. incompatible protocol major version is rejected", async () =>
        {
            BridgeClientException? caught = null;
            try
            {
                await using var bad = await BridgeClient.ConnectAsync(bridge.PipeName, bridge.AuthToken, protocol: "2.0");
            }
            catch (BridgeClientException error)
            {
                caught = error;
            }

            SuiteRunner.Assert(caught?.Error is not null, "expected BridgeClientException with structured error");
            SuiteRunner.Equal(ErrorCode.IncompatibleProtocol, caught!.Error!.Code, "incompatible protocol error code");
        });

        await suite.RunAsync("6. invalid auth_token is rejected as UNAUTHORIZED", async () =>
        {
            BridgeClientException? caught = null;
            try
            {
                await using var bad = await BridgeClient.ConnectAsync(bridge.PipeName, "definitely-wrong-token");
            }
            catch (BridgeClientException error)
            {
                caught = error;
            }

            SuiteRunner.Assert(caught?.Error is not null, "expected BridgeClientException with structured error");
            SuiteRunner.Equal(ErrorCode.Unauthorized, caught!.Error!.Code, "auth error code");
        });

        await suite.RunAsync("7. malformed JSON returns BAD_REQUEST and connection stays usable", async () =>
        {
            await using var raw = await RawPipeClient.ConnectAndHelloAsync(bridge.PipeName, bridge.AuthToken);
            await raw.SendRawFrameAsync(Encoding.UTF8.GetBytes("{not-json"));
            var error = await raw.ReadAsync();
            SuiteRunner.Equal("result", error.GetProperty("type").GetString(), "malformed response type");
            SuiteRunner.Equal("error", error.GetProperty("status").GetString(), "malformed response status");
            SuiteRunner.Equal("BAD_REQUEST", error.GetProperty("error").GetProperty("code").GetString(), "malformed error code");
            await raw.SendAsync(new PingMessage { Id = "raw-ping-after-bad-json" });
            var pong = await raw.ReadAsync();
            SuiteRunner.Equal("pong", pong.GetProperty("type").GetString(), "pong after malformed frame");
            SuiteRunner.Equal("raw-ping-after-bad-json", pong.GetProperty("id").GetString(), "pong id");
        });

        await suite.RunAsync("8. unknown message type returns BAD_REQUEST", async () =>
        {
            var response = await client.RequestAsync(new { type = "bogus", id = "unknown-type-1", protocol = "1.0" });
            var result = response.Deserialize<ResultMessage>(BridgeJson.Options)!;
            TestHelpers.Error(result, ErrorCode.BadRequest, "unknown message type");
        });

        await suite.RunAsync("9. missing required field (capability) returns BAD_REQUEST", async () =>
        {
            var response = await client.RequestAsync(new
            {
                type = "invoke",
                id = "missing-capability-1",
                protocol = "1.0",
                target = new { adapter_id = "echo" },
            });
            var result = response.Deserialize<ResultMessage>(BridgeJson.Options)!;
            TestHelpers.Error(result, ErrorCode.BadRequest, "missing capability");
        });

        await suite.RunAsync("10. unknown adapter returns UNKNOWN_ADAPTER", async () =>
        {
            var result = await client.InvokeAsync("missing-adapter", "echo.echo", BridgeJson.EmptyObject());
            TestHelpers.Error(result, ErrorCode.UnknownAdapter, "unknown adapter");
        });

        await suite.RunAsync("11. unknown capability returns UNKNOWN_CAPABILITY", async () =>
        {
            var result = await client.InvokeAsync("echo", "echo.does-not-exist", BridgeJson.EmptyObject());
            TestHelpers.Error(result, ErrorCode.UnknownCapability, "unknown capability");
        });

        await suite.RunAsync("12. denied capability returns POLICY_DENIED", async () =>
        {
            var result = await client.InvokeAsync("echo", "echo.blocked", BridgeJson.ToElement(new { text = "deny" }));
            TestHelpers.Error(result, ErrorCode.PolicyDenied, "policy denied");
        });

        await suite.RunAsync("13. denied confirmation returns CONFIRMATION_DENIED", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "verify-confirm-deny");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var invokeTask = eventClient.InvokeAsync("echo", "echo.high", BridgeJson.ToElement(new { text = "deny-me" }));
            var required = await inbox.NextAsync(
                e => e.EventType == EventType.ConfirmationRequired && e.Payload.GetProperty("capability").GetString() == "echo.high");
            var cid = required.Payload.GetProperty("confirmation_id").GetString()!;
            TestHelpers.Ok(await eventClient.ConfirmAsync(cid, false, "not allowed"), "confirm deny");
            var result = await invokeTask.WaitAsync(TimeSpan.FromSeconds(5));
            TestHelpers.Error(result, ErrorCode.ConfirmationDenied, "confirmation denied");
        });

        await suite.RunAsync("14. confirmation timeout returns CONFIRMATION_TIMEOUT", async () =>
        {
            var watch = Stopwatch.StartNew();
            var result = await client.InvokeAsync("echo", "echo.high", BridgeJson.ToElement(new { text = "timeout-confirm" }));
            watch.Stop();
            TestHelpers.Error(result, ErrorCode.ConfirmationTimeout, "confirmation timeout");
            SuiteRunner.Assert(watch.ElapsedMilliseconds >= 700, $"confirmation timeout fired too early: {watch.ElapsedMilliseconds} ms");
            SuiteRunner.Assert(watch.ElapsedMilliseconds < 4_000, $"confirmation timeout took too long: {watch.ElapsedMilliseconds} ms");
            var status = TestHelpers.Data(await client.StatusAsync(), "status");
            SuiteRunner.Equal(0, status.GetProperty("pending_confirmations").GetInt32(), "pending_confirmations after timeout");
        });

        await suite.RunAsync("15. external adapter event is forwarded exactly once", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "verify-events");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var result = await eventClient.InvokeAsync("sample-adapter", "sample.progress", BridgeJson.ToElement(new { text = "once" }));
            TestHelpers.Ok(result, "sample.progress");
            var progress = await inbox.NextAsync(e => e.EventType == EventType.TaskProgress && e.TaskId == result.TaskId);
            SuiteRunner.Equal("half", progress.Payload.GetProperty("stage").GetString(), "progress stage");
            await Task.Delay(150);
            var count = inbox.Count(e => e.EventType == EventType.TaskProgress && e.TaskId == result.TaskId);
            SuiteRunner.Equal(1, count, "task.progress count for task");
        });

        await suite.RunAsync("16. result.events stays empty (single event path)", async () =>
        {
            var result = await client.InvokeAsync("sample-adapter", "sample.progress", BridgeJson.ToElement(new { text = "no-echo-events" }));
            TestHelpers.Ok(result, "sample.progress");
            SuiteRunner.Equal(0, result.Events.Count, "result.events count");
        });

        await suite.RunAsync("17. concurrent same idempotency key executes once", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "verify-idem");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var parameters = BridgeJson.ToElement(new { delay_ms = 120, text = "idem-concurrent" });
            var calls = Enumerable.Range(0, 12)
                .Select(_ => eventClient.InvokeAsync("echo", "echo.slow", parameters, idempotencyKey: "verify-idem-key"))
                .ToArray();
            var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));
            SuiteRunner.Assert(results.All(r => r.IsOk), "all idempotent calls must succeed");
            var taskIds = results.Select(r => r.TaskId).Distinct().ToList();
            SuiteRunner.Equal(1, taskIds.Count, "distinct task_id count for same key");
            await Task.Delay(150);
            var startedCount = inbox.Count(e => e.EventType == EventType.TaskStarted
                && e.Payload.TryGetProperty("idempotency_key", out var key)
                && key.GetString() == "verify-idem-key");
            SuiteRunner.Equal(1, startedCount, "task.started count for same key");
            var status = TestHelpers.Data(await eventClient.StatusAsync(), "status");
            SuiteRunner.Assert(status.GetProperty("idempotency_entries").GetInt32() >= 1, "idempotency cache entry missing");
        });

        await suite.RunAsync("18. shutdown is rejected while disabled", async () =>
        {
            var result = await client.ShutdownAsync();
            TestHelpers.Error(result, ErrorCode.RemoteShutdownDisabled, "shutdown disabled");
            var pong = await client.PingAsync();
            SuiteRunner.Equal("pong", pong.Type, "connection survives rejected shutdown");
        });

        await suite.RunAsync("19. cancelling a nonexistent task is a structured no-op", async () =>
        {
            var result = await client.CancelAsync("task-does-not-exist");
            var data = TestHelpers.Data(result, "cancel nonexistent");
            SuiteRunner.Equal("task-does-not-exist", data.GetProperty("task_id").GetString(), "cancel task_id");
            SuiteRunner.Assert(!data.GetProperty("cancelled").GetBoolean(), "nonexistent cancel must report cancelled=false");
        });

        await suite.RunAsync("20. adapter failure is structured and service stays alive", async () =>
        {
            var result = await client.InvokeAsync("echo", "echo.fail", BridgeJson.ToElement(new { text = "fail" }));
            TestHelpers.Error(result, ErrorCode.AdapterError, "echo.fail");
            SuiteRunner.Assert(result.Error!.Retryable, "ADAPTER_ERROR must be retryable");
            SuiteRunner.Assert(!string.IsNullOrWhiteSpace(result.Error.Message), "error message missing");
            var pong = await client.PingAsync();
            SuiteRunner.Equal("pong", pong.Type, "ping after adapter failure");
        });

        if (suite.Failed == 0)
        {
            suite.Add($"VERIFY SUMMARY: {suite.Passed} passed, 0 failed");
        }
        else
        {
            suite.Add($"VERIFY SUMMARY: {suite.Passed} passed, {suite.Failed} failed");
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            suite.WriteLog(outputPath);
        }

        return suite.Failed == 0 ? 0 : 1;
    }
}
