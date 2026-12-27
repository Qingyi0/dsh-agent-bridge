using System.Diagnostics;
using System.Text.Json;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Agent;

/// <summary>Ten business self-checks covering the full happy path and core policies.</summary>
public static class SelfTestRunner
{
    public static async Task<int> RunAsync(string? outputPath)
    {
        var suite = new SuiteRunner();
        await using var bridge = await TestBridge.StartAsync();
        await using var client = await bridge.ConnectAsync(clientId: "selftest");

        await suite.RunAsync("1. ping/pong", async () =>
        {
            var pong = await client.PingAsync().WaitAsync(TimeSpan.FromSeconds(5));
            SuiteRunner.Equal("pong", pong.Type, "pong type");
            SuiteRunner.Assert(pong.Timestamp > 0, "pong timestamp must be set.");
        });

        await suite.RunAsync("2. adapter registry lists builtin and external adapters", async () =>
        {
            var data = TestHelpers.Data(await client.ListAsync(), "list");
            var adapters = data.GetProperty("adapters").EnumerateArray().ToList();
            var echo = adapters.FirstOrDefault(a => a.GetProperty("id").GetString() == "echo");
            var sample = adapters.FirstOrDefault(a => a.GetProperty("id").GetString() == "sample-adapter");
            SuiteRunner.Assert(echo.ValueKind == JsonValueKind.Object, "echo adapter missing");
            SuiteRunner.Assert(sample.ValueKind == JsonValueKind.Object, "sample-adapter missing");
            var echoCaps = echo.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
            SuiteRunner.Assert(echoCaps.Contains("echo.echo"), "echo.echo capability missing");
            var sampleCaps = sample.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
            SuiteRunner.Assert(sampleCaps.Contains("sample.echo"), "sample.echo capability missing");
            SuiteRunner.Assert(sample.GetProperty("healthy").GetBoolean(), "sample-adapter should be healthy");
        });

        await suite.RunAsync("3. builtin adapter echo.echo", async () =>
        {
            var result = await client.InvokeAsync("echo", "echo.echo", BridgeJson.ToElement(new { text = "builtin-hello" }));
            var data = TestHelpers.Data(result, "echo.echo");
            SuiteRunner.Equal("builtin-hello", TestHelpers.Text(data), "echo data.text");
            SuiteRunner.Assert(result.TaskId is not null && result.TaskId.StartsWith("task-", StringComparison.Ordinal), "task_id missing");
        });

        await suite.RunAsync("4. external adapter sample.echo", async () =>
        {
            var result = await client.InvokeAsync("sample-adapter", "sample.echo", BridgeJson.ToElement(new { text = "external-hello" }));
            var data = TestHelpers.Data(result, "sample.echo");
            SuiteRunner.Equal("external-hello", TestHelpers.Text(data), "sample data.text");
            SuiteRunner.Equal("sample-adapter", TestHelpers.Text(data, "adapter"), "sample adapter field");
        });

        await suite.RunAsync("5. async event forwarding (sample.progress)", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "selftest-events");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var result = await eventClient.InvokeAsync("sample-adapter", "sample.progress", BridgeJson.ToElement(new { text = "progress" }));
            TestHelpers.Ok(result, "sample.progress");
            var progress = await inbox.NextAsync(e => e.EventType == EventType.TaskProgress && e.AdapterId == "sample-adapter", 5_000);
            SuiteRunner.Equal(result.TaskId, progress.TaskId, "event task_id");
            SuiteRunner.Equal("half", progress.Payload.GetProperty("stage").GetString(), "event payload.stage");
            SuiteRunner.Equal(50, progress.Payload.GetProperty("percent").GetInt32(), "event payload.percent");
        });

        await suite.RunAsync("6. high-risk confirmation (approved)", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "selftest-confirm");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var invokeTask = eventClient.InvokeAsync("echo", "echo.high", BridgeJson.ToElement(new { text = "needs-confirm" }));
            var required = await inbox.NextAsync(
                e => e.EventType == EventType.ConfirmationRequired
                    && e.Payload.TryGetProperty("capability", out var cap)
                    && cap.GetString() == "echo.high",
                5_000);
            var confirmationId = required.Payload.GetProperty("confirmation_id").GetString();
            SuiteRunner.Assert(!string.IsNullOrWhiteSpace(confirmationId), "confirmation_id missing");
            TestHelpers.Ok(await eventClient.ConfirmAsync(confirmationId!, true), "confirm approve");
            var result = await invokeTask.WaitAsync(TimeSpan.FromSeconds(5));
            var data = TestHelpers.Data(result, "echo.high");
            SuiteRunner.Assert(data.GetProperty("approved").GetBoolean(), "echo.high data.approved must be true");
            SuiteRunner.Equal("needs-confirm", TestHelpers.Text(data), "echo.high data.text");
        });

        await suite.RunAsync("7. task cancellation", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "selftest-cancel");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var invokeTask = eventClient.InvokeAsync("echo", "echo.slow", BridgeJson.ToElement(new { delay_ms = 10_000, text = "cancel-me" }));
            var started = await inbox.NextAsync(
                e => e.EventType == EventType.TaskStarted
                    && e.Payload.TryGetProperty("capability", out var cap)
                    && cap.GetString() == "echo.slow",
                5_000);
            SuiteRunner.Assert(!string.IsNullOrWhiteSpace(started.TaskId), "task.started task_id missing");
            var cancel = await eventClient.CancelAsync(started.TaskId!);
            var cancelData = TestHelpers.Data(cancel, "cancel");
            SuiteRunner.Assert(cancelData.GetProperty("cancelled").GetBoolean(), "cancel should report cancelled=true");
            var result = await invokeTask.WaitAsync(TimeSpan.FromSeconds(5));
            TestHelpers.Error(result, ErrorCode.Cancelled, "cancelled task");
        });

        await suite.RunAsync("8. task timeout", async () =>
        {
            var watch = Stopwatch.StartNew();
            var result = await client.InvokeAsync(
                "echo",
                "echo.slow",
                BridgeJson.ToElement(new { delay_ms = 5_000, text = "timeout-me" }),
                timeoutMs: 150);
            watch.Stop();
            TestHelpers.Error(result, ErrorCode.Timeout, "timed out task");
            SuiteRunner.Assert(result.Error!.Retryable, "TIMEOUT must be retryable");
            SuiteRunner.Assert(watch.ElapsedMilliseconds < 3_000, $"timeout took too long: {watch.ElapsedMilliseconds} ms");
        });

        await suite.RunAsync("9. idempotency control (same key -> same task_id)", async () =>
        {
            var parameters = BridgeJson.ToElement(new { text = "idem" });
            var first = await client.InvokeAsync("echo", "echo.echo", parameters, idempotencyKey: "selftest-idem-1");
            var second = await client.InvokeAsync("echo", "echo.echo", parameters, idempotencyKey: "selftest-idem-1");
            TestHelpers.Ok(first, "first idempotent call");
            TestHelpers.Ok(second, "second idempotent call");
            SuiteRunner.Equal(first.TaskId, second.TaskId, "idempotent task_id");
            var status = TestHelpers.Data(await client.StatusAsync(), "status");
            SuiteRunner.Assert(status.GetProperty("idempotency_entries").GetInt32() >= 1, "idempotency_entries must be visible");
        });

        await suite.RunAsync("10. status query", async () =>
        {
            var status = TestHelpers.Data(await client.StatusAsync(), "status");
            SuiteRunner.Equal("test-bridge", status.GetProperty("bridge_id").GetString(), "bridge_id");
            SuiteRunner.Assert(!string.IsNullOrWhiteSpace(status.GetProperty("version").GetString()), "version missing");
            SuiteRunner.Assert(status.GetProperty("clients").GetInt32() >= 1, "clients count");
            SuiteRunner.Assert(status.GetProperty("adapters").GetInt32() >= 2, "adapter count");
            SuiteRunner.Assert(status.GetProperty("healthy_adapters").GetInt32() >= 2, "healthy adapter count");
            SuiteRunner.Assert(status.TryGetProperty("idempotency_entries", out _), "idempotency_entries missing");
            SuiteRunner.Equal(0, status.GetProperty("execution_locks").GetInt32(), "execution_locks after idle");
            SuiteRunner.Equal(0, status.GetProperty("active_tasks").GetInt32(), "active_tasks after idle");
        });

        if (suite.Failed == 0)
        {
            suite.Add($"SELFTEST SUMMARY: {suite.Passed} passed, 0 failed");
            suite.Add("SELFTEST PASS");
        }
        else
        {
            suite.Add($"SELFTEST SUMMARY: {suite.Passed} passed, {suite.Failed} failed");
            suite.Add("SELFTEST FAIL");
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            suite.WriteLog(outputPath);
        }

        return suite.Failed == 0 ? 0 : 1;
    }
}
