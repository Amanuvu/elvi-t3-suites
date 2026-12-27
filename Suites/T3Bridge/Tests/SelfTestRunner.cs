using System.Text.Json.Nodes;
using Elvi.Common;
using Elvi.T3Bridge.Config;
using Elvi.T3Bridge.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elvi.T3Bridge.Tests;

public static class SelfTestRunner
{
    public static int RunAll()
    {
        TestDefaultConfig();
        TestSelectBestThreadId();
        TestFormatInboundPushMessage();
        TestInterruptPolicy();
        TestBusyStatusDetection();
        TestRollingFileLogger();
        TestProviderProcessParsingAndContextLine();
        TestMcpHttpStatusParsing();
        Console.WriteLine("[Elvi.T3Bridge] All self-tests passed.");
        return 0;
    }

    private static void TestDefaultConfig()
    {
        T3BridgeConfig cfg = T3BridgeConfig.CreateDefault();
        Assert(cfg.HttpPort == 18776, "Default HttpPort should be 18776");
        Assert(cfg.Routes.Count == 2, "Default Routes count should be 2");
        Assert(cfg.Routes.Any(r => r.Name == "assistant-qq" && r.SourceUrl.EndsWith(":18767")), "assistant-qq route missing");
        Assert(cfg.Routes.Any(r => r.Name == "assistant-event" && r.SourceUrl.EndsWith(":18772")), "assistant-event route missing");
    }

    private static void TestSelectBestThreadId()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<T3ThreadInfo> threads =
        [
            new("sub-1", "DemoWorker", "running", false, false, "parent-1", "subagent", now, now),
            new("old-settled", "DemoWorker", "completed", false, true, null, "agent", now.AddMinutes(5), now),
            new("archived-1", "DemoWorker", "idle", true, false, null, "agent", now.AddMinutes(6), now),
            new("other-title", "测试会话", "running", false, false, null, "user", now.AddMinutes(3), now),
            new("active-zero", "DemoWorker", "running", false, false, null, "agent", now.AddMinutes(1), now)
        ];

        string? picked = T3CliClient.SelectBestThreadId(threads, "DemoWorker");
        Assert(picked == "active-zero", $"Expected active-zero, got {picked}");
    }

    private static void TestFormatInboundPushMessage()
    {
        BridgeRouteConfig qqRoute = new() { Name = "zero-qq", SourceKind = "qq" };
        JsonArray qqEvents =
        [
            new JsonObject { ["content"] = "[私聊消息(100000001,DemoUser)] 测试一下" }
        ];
        string qqMsg = BridgeEngine.FormatInboundPushMessage(qqRoute, qqEvents);
        Assert(qqMsg.Contains("测试一下"), "QQ message formatting failed");
        Assert(!qqMsg.Contains("实时事件推送"), "QQ push must not carry the route banner (keep it compact)");

        BridgeRouteConfig evRoute = new() { Name = "zimei-event", SourceKind = "event" };
        JsonArray evEvents =
        [
            new JsonObject
            {
                ["source"] = "scheduled",
                ["priority"] = "P1",
                ["title"] = "喝水提醒",
                ["content"] = "该喝水啦"
            }
        ];
        string evMsg = BridgeEngine.FormatInboundPushMessage(evRoute, evEvents);
        Assert(evMsg.Contains("[scheduled/P1 · 喝水提醒] 该喝水啦"), "Event message formatting failed");
    }

    private static void TestRollingFileLogger()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "elvi_t3bridge_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            using RollingFileLoggerProvider provider = new(tmpDir, "test.log", maxBytes: 64 * 1024);
            var logger = provider.CreateLogger("Elvi.T3Bridge.Test");
            logger.LogInformation("hello rolling log");
            Assert(File.Exists(provider.LogFilePath), "Rolling log file should exist");
            string text = File.ReadAllText(provider.LogFilePath);
            Assert(text.Contains("hello rolling log"), "Rolling log content mismatch");
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static void TestInterruptPolicy()
    {
        T3BridgeConfig cfg = T3BridgeConfig.CreateDefault();
        string credPath = Path.Combine(Path.GetTempPath(), "elvi_t3bridge_cred_test.json");
        TurnInterrupter interrupter = new(cfg, new T3CliClient(cfg), credPath, NullLogger.Instance);

        Assert(interrupter.ShouldInterrupt(new BridgeRouteConfig { Name = "q", SourceKind = "qq" }),
            "QQ routes should interrupt by default");
        Assert(interrupter.ShouldInterrupt(new BridgeRouteConfig { Name = "e", SourceKind = "event" }),
            "Event routes should interrupt by default in global mode");
        Assert(!interrupter.ShouldInterrupt(new BridgeRouteConfig { Name = "q", SourceKind = "qq", InterruptWhenBusy = false }),
            "Route-level override should disable interrupt");

        // RouteRuntimeStatus exposes InterruptWhenBusy for GET /api/routes audit
        RouteRuntimeStatus status = new() { Name = "zimei-qq", Enabled = true, InterruptWhenBusy = true };
        Assert(status.InterruptWhenBusy == true, "RouteRuntimeStatus must retain InterruptWhenBusy");

        cfg.AutoInterruptBusyTurn = false;
        TurnInterrupter off = new(cfg, new T3CliClient(cfg), credPath, NullLogger.Instance);
        Assert(!off.ShouldInterrupt(new BridgeRouteConfig { Name = "q", SourceKind = "qq" }),
            "Global switch must disable interrupt everywhere");
    }

    private static void TestBusyStatusDetection()
    {
        Assert(TurnInterrupter.IsBusyStatus("running"), "running should count as busy");
        Assert(TurnInterrupter.IsBusyStatus(" Running "), "status match should ignore case and spaces");
        Assert(!TurnInterrupter.IsBusyStatus("idle"), "idle must not count as busy");
        Assert(!TurnInterrupter.IsBusyStatus("waiting"), "waiting on a question must not count as busy");
        Assert(!TurnInterrupter.IsBusyStatus(null), "null status must not count as busy");
    }

    private static void TestProviderProcessParsingAndContextLine()
    {
        HashSet<string> names = McpCredentialRefresher.ParseProviderProcessNames("vibe-acp, agy.exe; codex");
        Assert(names.Contains("vibe-acp") && names.Contains("agy") && names.Contains("codex"),
            "Multi-provider process name parsing failed");

        JsonObject weather = new()
        {
            ["contextLine"] = "[当前天气] 北京：晴 2.8°C（体感 -2.3°C），湿度 35%。明日：多云。"
        };
        JsonObject blackBox = new()
        {
            ["cameraEnabled"] = true,
            ["cameraHasFace"] = true,
            ["idleSeconds"] = 12.4,
            ["foregroundApp"] = "T3 Code (Beta) - QwQ / DemoAgent (全屏)",
            ["audioDevice"] = "耳机 (小爱音箱-9116)",
            ["audioIsHeadphone"] = true
        };
        JsonObject ev = new()
        {
            ["sleeping"] = false,
            ["studyModeActive"] = true,
            ["studyPhase"] = "focus"
        };

        DateTimeOffset now = new(2026, 12, 23, 9, 50, 0, TimeSpan.FromHours(8));
        string? line = ContextLineProvider.FormatLine(now, weather, blackBox, ev, out string sig);
        Assert(line != null && line.StartsWith("[状态 | ", StringComparison.Ordinal), $"Unexpected status prefix: {line}");
        Assert(line != null && !line.Contains("09:50", StringComparison.Ordinal), $"Status line should omit timestamp: {line}");
        Assert(line != null && line.Contains("天气:晴 2.8°C(体感-2.3°C)"), $"Unexpected weather part: {line}");
        Assert(line != null && line.Contains("在座:是 空闲:12s"), $"Unexpected presence part: {line}");
        Assert(line != null && line.Contains("前台:T3 Code (Beta)"), $"Unexpected foreground part: {line}");
        Assert(line != null && line.Contains("音频:外放(小爱)"), $"Unexpected audio part: {line}");
        Assert(line != null && line.Contains("专注:学习"), $"Unexpected study part: {line}");

        JsonObject evOff = new()
        {
            ["sleeping"] = false,
            ["studyModeActive"] = false,
            ["studyPhase"] = "off"
        };
        string? lineOff = ContextLineProvider.FormatLine(now, weather, blackBox, evOff, out _);
        Assert(lineOff != null && !lineOff.Contains("专注:", StringComparison.Ordinal), $"Off study mode should be omitted: {lineOff}");

        JsonObject evBreak = new()
        {
            ["sleeping"] = false,
            ["studyModeActive"] = true,
            ["studyPhase"] = "break"
        };
        string? lineBreak = ContextLineProvider.FormatLine(now, weather, blackBox, evBreak, out _);
        Assert(lineBreak != null && lineBreak.Contains("专注:放风"), $"Break phase label failed: {lineBreak}");

        Assert(ContextLineProvider.FormatAudio(new JsonObject { ["audioDevice"] = "扬声器 (Realtek(R) Audio)" }) == "外放", "Realtek speaker failed");
        Assert(ContextLineProvider.FormatAudio(new JsonObject { ["audioDevice"] = "耳机 (WH-1000XM5)", ["audioIsHeadphone"] = true }) == "耳机", "Headphone label failed");
        Assert(ContextLineProvider.FormatAudio(new JsonObject { ["audioDevice"] = "蓝牙音箱 (JBL-1234)" }) == "外放(JBL)", "Generic speaker label failed");

        ContextLineProvider provider = new();
        Assert(provider.ShouldEmit("zimei-qq", "onChange", sig, now), "First onChange emit should pass");
        Assert(!provider.ShouldEmit("zimei-qq", "onChange", sig, now.AddSeconds(30)), "Duplicate onChange emit within 10m should suppress");
        Assert(provider.ShouldEmit("zimei-qq", "onChange", sig, now.AddMinutes(11)), "onChange emit after 10m fallback should pass");
        Assert(provider.ShouldEmit("zimei-qq", "always", sig, now.AddMinutes(11).AddSeconds(1)), "always mode must emit every time");

        // 4b: 首回合备忘（待办 + 核心事实速览，限长 <= 280）
        JsonObject memoEv = new()
        {
            ["pendingTodosCount"] = 1,
            ["pendingTodosSummary"] = new JsonArray("08:00 早起打卡")
        };
        JsonObject memoQq = new()
        {
            ["factDigest"] = "称呼:DemoUser；导师:张老师"
        };
        string? memo = ContextLineProvider.BuildMemoLine(memoEv, memoQq, out string memoSig);
        Assert(memo != null && memo.Contains("待办(1): 08:00 早起打卡") && memo.Contains("事实: 称呼:DemoUser") && memo.Length <= 280 && !string.IsNullOrEmpty(memoSig),
            $"Unexpected memo line: {memo}");
    }

    private static void TestMcpHttpStatusParsing()
    {
        string sse = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"isError\":false,\"structuredContent\":{\"thread\":{\"status\":\"running\"}}}}\n";
        Assert(T3McpHttpClient.ParseThreadStatusFromToolResponse(sse) == "running", "Should parse SSE structuredContent.thread.status");

        string plain = "{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{\"isError\":false,\"content\":[{\"type\":\"text\",\"text\":\"{\\\"thread\\\":{\\\"status\\\":\\\"completed\\\"}}\"}]}}";
        Assert(T3McpHttpClient.ParseThreadStatusFromToolResponse(plain) == "completed", "Should parse text JSON fallback status");

        string err = "{\"jsonrpc\":\"2.0\",\"id\":4,\"result\":{\"isError\":true,\"structuredContent\":{\"thread\":{\"status\":\"running\"}}}}";
        Assert(T3McpHttpClient.ParseThreadStatusFromToolResponse(err) == null, "Error result must return null status");

        string qqTagged = TurnInterrupter.BuildTaggedMessage("qq", "hello");
        Assert(qqTagged.StartsWith("[T3Bridge · QQ]") && qqTagged.EndsWith("hello"), "QQ tag formatting failed");
        string evTagged = TurnInterrupter.BuildTaggedMessage("event", "ping");
        Assert(evTagged.StartsWith("[T3Bridge · Event]") && evTagged.EndsWith("ping"), "Event tag formatting failed");
        string petTagged = TurnInterrupter.BuildTaggedMessage("pet", "摸头");
        Assert(petTagged.StartsWith("[T3Bridge · Pet]") && petTagged.EndsWith("摸头"), "Pet tag formatting failed");
        string steerTagged = TurnInterrupter.BuildTaggedMessage("qq", "先停一下", isSteerPause: true);
        Assert(steerTagged.Contains("[暂停先回]") && steerTagged.EndsWith("先停一下"), "Steer pause tag formatting failed");
        string mergeTagged = TurnInterrupter.BuildTaggedMessage("qq", "第二句", isSteerPause: true, isMergeBurst: true, mergeCount: 2);
        Assert(mergeTagged.Contains("[暂停合并重答]") && mergeTagged.Contains("共 2 条") && mergeTagged.EndsWith("第二句"), "Merge burst tag formatting failed");

        DateTimeOffset t0 = new(2026, 12, 24, 11, 30, 0, TimeSpan.FromHours(8));
        List<(DateTimeOffset At, string Body)> burst =
        [
            (t0.AddSeconds(-200), "过期消息"),
            (t0.AddSeconds(-30), "已回复消息"),
            (t0.AddSeconds(-10), "未回复第一句")
        ];
        long outboundMs = t0.AddSeconds(-20).ToUnixTimeMilliseconds();
        BridgeEngine.PruneAndAppendBurst(burst, t0, outboundMs, "补发第二句", TimeSpan.FromSeconds(180), 10);
        Assert(burst.Count == 2 && burst[0].Body == "未回复第一句" && burst[1].Body == "补发第二句", $"Unexpected burst prune result: {burst.Count}");

        string mergedRestart = BridgeEngine.BuildMergedRestartBody("[状态 | 晴]", burst);
        Assert(mergedRestart.StartsWith("[状态 | 晴]", StringComparison.Ordinal) && mergedRestart.Contains("[1] 未回复第一句") && mergedRestart.Contains("[2] 补发第二句"), $"Unexpected merged restart body: {mergedRestart}");

        List<(DateTimeOffset At, string Body)> capTest = [];
        for (int i = 0; i < 12; i++)
            BridgeEngine.PruneAndAppendBurst(capTest, t0.AddSeconds(i), 0, $"m{i}", TimeSpan.FromSeconds(180), 10);
        Assert(capTest.Count == 10 && capTest[0].Body == "m2" && capTest[^1].Body == "m11", "Burst cap 10 failed");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"SelfTest failed: {message}");
    }
}
