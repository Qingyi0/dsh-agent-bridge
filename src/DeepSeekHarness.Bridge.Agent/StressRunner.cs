using System.Text;
using DeepSeekHarness.Bridge.Contracts;

namespace DeepSeekHarness.Bridge.Agent;

/// <summary>Eight concurrency stress checks for idempotency, session locks, malformed input and cache bounds.</summary>
public static class StressRunner
{
    public static async Task<int> RunAsync(string? outputPath)
    {
        var suite = new SuiteRunner();
        await using var bridge = await TestBridge.StartAsync(includeExternal: false);
        await using var client = await bridge.ConnectAsync(clientId: "stress");

        await suite.RunAsync("1. idempotent concurrency executes once (12 callers -> 1 task)", async () =>
        {
            await using var eventClient = await bridge.ConnectAsync(clientId: "stress-idem");
            using var inbox = new EventInbox(eventClient);
            TestHelpers.Ok(await eventClient.SubscribeAsync(["*"]), "subscribe");
            var parameters = BridgeJson.ToElement(new { delay_ms = 100, text = "same" });
            var calls = Enumerable.Range(0, 12)
                .Select(_ => eventClient.InvokeAsync("echo", "echo.slow", parameters, idempotencyKey: "stress-idem-key"))
                .ToArray();
            var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));
            SuiteRunner.Assert(results.All(r => r.IsOk), "all 12 idempotent calls must succeed");
            var ids = results.Select(r => r.TaskId).Distinct().ToList();
            SuiteRunner.Equal(1, ids.Count, "distinct task_id count");
            await Task.Delay(100);
            var started = inbox.Count(e => e.EventType == EventType.TaskStarted
                && e.Payload.TryGetProperty("idempotency_key", out var key)
                && key.GetString() == "stress-idem-key");
            SuiteRunner.Equal(1, started, "task.started count for shared key");
            var status = TestHelpers.Data(await eventClient.StatusAsync(), "status");
            SuiteRunner.Equal(1, status.GetProperty("idempotency_entries").GetInt32(), "idempotency cache size after single-flight");
        });

        await suite.RunAsync("2. 60 concurrent calls have no cross-talk", async () =>
        {
            var calls = Enumerable.Range(0, 60)
                .Select(index =>
                {
                    var text = $"msg-{index:D2}";
                    return (Index: index, Text: text, Task: client.InvokeAsync("echo", "echo.echo", BridgeJson.ToElement(new { text })));
                })
                .ToArray();
            var results = await Task.WhenAll(calls.Select(call => call.Task)).WaitAsync(TimeSpan.FromSeconds(15));
            for (var i = 0; i < calls.Length; i++)
            {
                TestHelpers.Ok(results[i], $"concurrent call {i}");
                SuiteRunner.Equal(calls[i].Text, TestHelpers.Text(TestHelpers.Data(results[i], $"call {i}")), $"response text for call {i}");
            }

            var distinctTaskIds = results.Select(r => r.TaskId).Distinct().Count();
            SuiteRunner.Equal(60, distinctTaskIds, "distinct task ids for 60 concurrent calls");
        });

        await suite.RunAsync("3. per-window execution lock does not leak", async () =>
        {
            var calls = Enumerable.Range(0, 40)
                .Select(index => client.InvokeAsync(
                    "echo",
                    "echo.echo",
                    BridgeJson.ToElement(new { text = $"lock-{index}" }),
                    windowId: "shared-window"))
                .ToArray();
            var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));
            SuiteRunner.Assert(results.All(r => r.IsOk), "all window-serialized calls must succeed");
            await Task.Delay(100);
            var status = TestHelpers.Data(await client.StatusAsync(), "status");
            SuiteRunner.Equal(0, status.GetProperty("execution_locks").GetInt32(), "execution_locks after lock storm");
            SuiteRunner.Equal(0, status.GetProperty("active_tasks").GetInt32(), "active_tasks after lock storm");
        });

        await suite.RunAsync("4. structured errors keep shape and retryability", async () =>
        {
            var unknown = await client.InvokeAsync("nope", "echo.echo", BridgeJson.EmptyObject());
            TestHelpers.Error(unknown, ErrorCode.UnknownAdapter, "unknown adapter");
            SuiteRunner.Assert(!unknown.Error!.Retryable, "UNKNOWN_ADAPTER must not be retryable");
            SuiteRunner.Assert(!string.IsNullOrWhiteSpace(unknown.Error.Message), "UNKNOWN_ADAPTER message missing");
            var adapterError = await client.InvokeAsync("echo", "echo.fail", BridgeJson.EmptyObject());
            TestHelpers.Error(adapterError, ErrorCode.AdapterError, "echo.fail");
            SuiteRunner.Assert(adapterError.Error!.Retryable, "ADAPTER_ERROR must be retryable");
        });

        await suite.RunAsync("5. cancelling a nonexistent task is safe", async () =>
        {
            var result = await client.CancelAsync("task-never-existed");
            var data = TestHelpers.Data(result, "cancel unknown");
            SuiteRunner.Assert(!data.GetProperty("cancelled").GetBoolean(), "cancelled must be false");
            var pong = await client.PingAsync();
            SuiteRunner.Equal("pong", pong.Type, "ping after unknown cancel");
        });

        await suite.RunAsync("6. malformed input is tolerated without killing the service", async () =>
        {
            await using var raw = await RawPipeClient.ConnectAndHelloAsync(bridge.PipeName, bridge.AuthToken);
            await raw.SendRawFrameAsync(Encoding.UTF8.GetBytes("{broken"));
            var error = await raw.ReadAsync();
            SuiteRunner.Equal("BAD_REQUEST", error.GetProperty("error").GetProperty("code").GetString(), "malformed frame error code");
            await raw.SendAsync(new PingMessage { Id = "stress-raw-ping" });
            var pong = await raw.ReadAsync();
            SuiteRunner.Equal("pong", pong.GetProperty("type").GetString(), "raw ping after malformed frame");
            await raw.SendAsync(new InvokeMessage
            {
                Id = "stress-bad-params",
                Target = new TargetRef { AdapterId = "echo" },
                Capability = "echo.echo",
                Params = BridgeJson.ToElement("not-an-object"),
            });
            var badParams = await raw.ReadAsync();
            SuiteRunner.Equal("BAD_REQUEST", badParams.GetProperty("error").GetProperty("code").GetString(), "non-object params error code");
            var ping = await client.PingAsync();
            SuiteRunner.Equal("pong", ping.Type, "main client ping after malformed inputs");
        });

        await suite.RunAsync("7. mixed 40-way workload settles cleanly", async () =>
        {
            var tasks = new List<Task>();
            for (var i = 0; i < 20; i++)
            {
                var text = $"mix-{i}";
                tasks.Add(Task.Run(async () =>
                {
                    var result = await client.InvokeAsync("echo", "echo.echo", BridgeJson.ToElement(new { text }));
                    TestHelpers.Ok(result, "mixed echo");
                    SuiteRunner.Equal(text, TestHelpers.Text(TestHelpers.Data(result, "mixed echo")), "mixed echo text");
                }));
            }

            for (var i = 0; i < 10; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    var result = await client.InvokeAsync("echo", "echo.slow", BridgeJson.ToElement(new { delay_ms = 20, text = "slow" }));
                    TestHelpers.Ok(result, "mixed slow");
                }));
            }

            for (var i = 0; i < 5; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    var result = await client.CancelAsync("task-missing-mix");
                    SuiteRunner.Assert(TestHelpers.Data(result, "mixed cancel").GetProperty("cancelled").GetBoolean() == false, "mixed cancel expected false");
                }));
            }

            for (var i = 0; i < 5; i++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    var result = await client.StatusAsync();
                    TestHelpers.Ok(result, "mixed status");
                }));
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(100);
            var status = TestHelpers.Data(await client.StatusAsync(), "status after mixed");
            SuiteRunner.Equal(0, status.GetProperty("active_tasks").GetInt32(), "active_tasks after mixed workload");
            SuiteRunner.Equal(0, status.GetProperty("execution_locks").GetInt32(), "execution_locks after mixed workload");
            var pong = await client.PingAsync();
            SuiteRunner.Equal("pong", pong.Type, "ping after mixed workload");
        });

        await suite.RunAsync("8. idempotency cache is bounded at 1000 entries and service stays alive", async () =>
        {
            const int total = 1_005;
            for (var start = 0; start < total; start += 40)
            {
                var batch = Enumerable.Range(start, Math.Min(40, total - start))
                    .Select(index => client.InvokeAsync(
                        "echo",
                        "echo.echo",
                        BridgeJson.ToElement(new { text = $"cap-{index}" }),
                        idempotencyKey: $"stress-cap-{index}"))
                    .ToArray();
                var results = await Task.WhenAll(batch).WaitAsync(TimeSpan.FromSeconds(20));
                SuiteRunner.Assert(results.All(r => r.IsOk), $"idempotency batch at {start} failed");
            }

            var status = TestHelpers.Data(await client.StatusAsync(), "status after cap storm");
            var count = status.GetProperty("idempotency_entries").GetInt32();
            SuiteRunner.Assert(count <= 1_000, $"idempotency cache exceeded cap: {count}");
            SuiteRunner.Assert(count >= 900, $"idempotency cache unexpectedly small: {count}");
            SuiteRunner.Equal(0, status.GetProperty("active_tasks").GetInt32(), "active_tasks after cap storm");
            SuiteRunner.Equal(0, status.GetProperty("execution_locks").GetInt32(), "execution_locks after cap storm");
            var pong = await client.PingAsync();
            SuiteRunner.Equal("pong", pong.Type, "ping after cap storm");
        });

        if (suite.Failed == 0)
        {
            suite.Add($"STRESS SUMMARY: {suite.Passed} passed, 0 failed");
        }
        else
        {
            suite.Add($"STRESS SUMMARY: {suite.Passed} passed, {suite.Failed} failed");
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            suite.WriteLog(outputPath);
        }

        return suite.Failed == 0 ? 0 : 1;
    }
}
