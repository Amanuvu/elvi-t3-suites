using System.Text.Json;
using Elvi.BlackBoxSuite.Config;
using Elvi.BlackBoxSuite.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elvi.BlackBoxSuite.Tests;

public static class SelfTestRunner
{
    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new InvalidOperationException("ASSERTION FAILED: " + message);
    }

    public static int RunAll()
    {
        List<(string Name, Action Test)> tests =
        [
            ("BlackBoxStorage clipboard sanitization, pagination & screenshot path rewrite", TestStorageAndRewrite),
            ("BlackBoxService Trigger condition parser (numeric, duration/grace, contains)", TestTriggerParser),
            ("TriggerRule lifecycle (Once/Count/Daily) & TriggerRuleStore persistence", TestTriggerRuleStore),
            ("BlackBoxSuiteHostConfig Alife seed & EnableCameraSense=false override", TestHostConfigSeed),
            ("BlackBoxService signal list & event queue ordering", TestServiceSignalsAndQueue),
            ("Camera capture storage: archive, query, long-term retention & prune", TestCameraCaptureStorage),
            ("BlackBoxFaceRecognizer cosine similarity & normalized mean vector", TestFaceRecognizerMath),
            ("KeyWatch ignore processes & key-repeat suppression defaults", TestKeyWatchNoiseReduction)
        ];

        int passed = 0;
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"[PASS] {name}");
            passed++;
        }
        Console.WriteLine($"All {passed}/{tests.Count} blackbox self-tests passed.");
        return 0;
    }

    private static void TestKeyWatchNoiseReduction()
    {
        BlackBoxConfig cfg = new();
        Assert(!cfg.WatchedKeysSpec.Contains("Back", StringComparison.OrdinalIgnoreCase),
            "Default WatchedKeysSpec should not include high-frequency Back key");
        Assert(cfg.KeyWatchCooldownSeconds >= 300,
            "Default KeyWatchCooldownSeconds should be >= 300s");
        Assert(cfg.KeyWatchIgnoreKeyRepeat,
            "Default KeyWatchIgnoreKeyRepeat should be true");
        Assert(BlackBoxEngine.ShouldSkipKeyWatch("java", cfg.KeyWatchIgnoreProcesses, true, false),
            "java should be ignored by default");
        Assert(BlackBoxEngine.ShouldSkipKeyWatch("javaw.exe", cfg.KeyWatchIgnoreProcesses, true, false),
            "javaw.exe should be ignored by default");
        Assert(BlackBoxEngine.ShouldSkipKeyWatch("Code", cfg.KeyWatchIgnoreProcesses, true, true),
            "Repeated keydown should be skipped when ignoreKeyRepeat=true");
        Assert(!BlackBoxEngine.ShouldSkipKeyWatch("Code", cfg.KeyWatchIgnoreProcesses, true, false),
            "Fresh keydown in Code should NOT be skipped");
        Assert(!BlackBoxEngine.ShouldSkipKeyWatch("java", "", false, true),
            "Empty ignore list with repeat allowed should NOT skip");
    }

    private static void TestStorageAndRewrite()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviBBTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string fakeClipboardJson = JsonSerializer.Serialize(new[]
            {
                new ClipboardItem
                {
                    Id = 1,
                    Time = DateTime.Now,
                    Category = "Image",
                    Length = 42,
                    ImagePath = @"\Storage\BlackBox\Screenshots\2026-12\shot_test.jpg",
                    Summary = "test shot"
                }
            });
            File.WriteAllText(Path.Combine(tempDir, "clipboard_store.json"), fakeClipboardJson);

            BlackBoxStorage storage = new(tempDir);
            ClipboardItem? img = storage.GetClipboardById(1);
            Assert(img != null && img.ImagePath.StartsWith(storage.ScreenshotRootDir, StringComparison.OrdinalIgnoreCase),
                $"Screenshot ImagePath not rewritten: {img?.ImagePath}");

            BlackBoxConfig cfg = new() { ClipboardFilterSensitive = true, ClipboardMinLength = 2 };
            string fakeGhToken = "ghp" + "_1234567890abcdef" + "1234567890abcdef1234";
            ClipboardItem? secretItem = storage.AddClipboard($"token {fakeGhToken}", cfg, "powershell");
            Assert(secretItem != null && !secretItem.Content.Contains("1234567890abcdef"),
                "Sensitive token was not masked");

            var (items, total, pages) = storage.QueryClipboard(1, 10, "All", "shot");
            Assert(total == 1 && pages == 1 && items[0].Id == 1, "Clipboard keyword query failed");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestTriggerParser()
    {
        Assert(BlackBoxService.TryParseConditions("IdleSeconds>=300;IsFullscreen==0 at 30s grace 5s", out var c1, out _),
            "Failed to parse valid numeric+duration conditions");
        Assert(c1.Count == 2 && c1[1].DurationSeconds == 30 && c1[1].GraceSeconds == 5, "Duration/grace values wrong");

        Assert(BlackBoxService.TryParseConditions("ForegroundTitle包含B站", out var c2, out _),
            "Failed to parse Chinese contains operator");
        Assert(c2[0].Operator == "Contains" && c2[0].TextValue == "B站", "Contains text mismatch");

        Assert(!BlackBoxService.TryParseConditions("IdleSeconds 包含 100", out _, out _),
            "Numeric signal must reject Contains operator");
        Assert(!BlackBoxService.TryParseConditions("NonExistentSignal==1", out _, out _),
            "Unknown signal must fail parsing");
    }

    private static void TestTriggerRuleStore()
    {
        string prevOverride = BlackBoxStorage.StorageRootOverride;
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviBBTrig_" + Guid.NewGuid().ToString("N"));
        try
        {
            BlackBoxStorage.StorageRootOverride = tempDir;
            TriggerRule rule = new()
            {
                Id = "abcd1234",
                Name = "测试计数规则",
                OwnerRole = "TestRole",
                Lifecycle = "Count",
                MaxTimes = 2,
                RemainingTimes = 2,
                DailyMaxTimes = 1,
                Enabled = true
            };
            Assert(TriggerRuleStore.SaveRole("TestRole", [rule]), "SaveRole failed");
            List<TriggerRule> loaded = TriggerRuleStore.LoadRole("TestRole");
            Assert(loaded.Count == 1 && loaded[0].Id == "abcd1234", "LoadRole mismatch");

            DateTime day1 = new(2026, 12, 16, 9, 0, 0);
            Assert(loaded[0].IsAlive(day1), "Rule should be alive on day1");
            loaded[0].ConsumeOnce(day1);
            Assert(!loaded[0].IsAlive(day1.AddMinutes(10)), "DailyMaxTimes=1 should block second fire same day");
            Assert(loaded[0].IsAlive(day1.AddDays(1)), "Rule should reset daily counter next day");
            loaded[0].ConsumeOnce(day1.AddDays(1));
            Assert(!loaded[0].Enabled && loaded[0].RemainingTimes == 0, "Count=2 should disable after 2nd fire");
        }
        finally
        {
            BlackBoxStorage.StorageRootOverride = prevOverride;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestHostConfigSeed()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviBBCfg_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            BlackBoxSuiteHostConfig hostCfg = BlackBoxSuiteHostConfig.LoadOrCreate(cfgPath);
            Assert(!hostCfg.BlackBox.EnableCameraSense, "EnableCameraSense must default false");
            Assert(hostCfg.BlackBox.EnableFilePulseWatch && hostCfg.BlackBox.WatchedDirectoriesCsv == "", "FilePulse default mismatch");
            Assert(hostCfg.DirectPushOwnerId == 0, "DirectPushOwnerId must default 0");
            Assert(hostCfg.HttpPort == 18773, "HttpPort must be 18773");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestFaceRecognizerMath()
    {
        float[] a = [1f, 0f, 0f];
        float[] b = [1f, 0f, 0f];
        float[] c = [0f, 1f, 0f];
        Assert(Math.Abs(BlackBoxFaceRecognizer.ComputeCosine(a, b) - 1.0) < 1e-6, "Identical vectors should have cosine 1");
        Assert(Math.Abs(BlackBoxFaceRecognizer.ComputeCosine(a, c)) < 1e-6, "Orthogonal vectors should have cosine 0");

        float[] mean = BlackBoxFaceRecognizer.ComputeNormalizedMean([a, c]);
        double norm = Math.Sqrt(mean.Sum(x => (double)x * x));
        Assert(Math.Abs(norm - 1.0) < 1e-5, "Mean vector should be unit normalized");
        Assert(BlackBoxFaceRecognizer.ComputeCosine(mean, a) > 0.7, "Mean of orthogonal unit vectors should align > 0.7");
    }

    private static void TestCameraCaptureStorage()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviBBCam_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            BlackBoxStorage storage = new(tempDir);
            string photoA = Path.Combine(tempDir, "a.jpg");
            string photoB = Path.Combine(tempDir, "b.jpg");
            File.WriteAllBytes(photoA, [0xFF, 0xD8, 0xFF, 0xD9]);
            File.WriteAllBytes(photoB, [0xFF, 0xD8, 0xFF, 0xD9]);

            CameraCaptureInfo infoA = new(photoA, DateTime.Now, 640, 480, 4, 42.5, "on-demand", "Code.exe - main.cs", 1);
            CameraCaptureInfo infoB = new(photoB, DateTime.Now.AddMinutes(1), 640, 480, 4, 38.1, "live-buffer", "chrome.exe - 文档", 1);

            CameraCaptureItem? itemA = storage.AddCameraCapture(infoA, "图书馆工位");
            CameraCaptureItem? itemB = storage.AddCameraCapture(infoB, "看看戴没戴眼镜");
            Assert(itemA != null && itemB != null, "camera capture should be archived");
            Assert(itemA!.Id == 1 && itemB!.Id == 2, "camera ids should increment");

            var (page1, total, pages) = storage.QueryCameraCaptures("", "", 1, 10);
            Assert(total == 2 && pages == 1 && page1.Count == 2, $"camera query mismatch total={total}");
            Assert(page1[0].Id == 2, "camera history should be newest first");

            var (byKeyword, kwTotal, _) = storage.QueryCameraCaptures("", "眼镜", 1, 10);
            Assert(kwTotal == 1 && byKeyword[0].Id == 2, "camera keyword filter failed");

            var (byDate, dateTotal, _) = storage.QueryCameraCaptures("today", "", 1, 10);
            Assert(dateTotal == 2, "camera date filter failed");

            // 长期保留：重开存储仍在（落盘生效）
            BlackBoxStorage reopened = new(tempDir);
            Assert(reopened.QueryCameraCaptures("", "", 1, 10).TotalMatches == 2, "camera index should persist across reload");

            // 只删图留元数据
            int removed = storage.PruneCameraCaptures("all", keepMetadataOnly: true);
            Assert(removed == 2 && !File.Exists(photoA) && !File.Exists(photoB), "prune metadata-only should delete files");
            Assert(storage.QueryCameraCaptures("", "", 1, 10).TotalMatches == 2, "metadata should survive metadata-only prune");

            // 全删
            storage.PruneCameraCaptures("all", keepMetadataOnly: false);
            Assert(storage.QueryCameraCaptures("", "", 1, 10).TotalMatches == 0, "full prune should clear records");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestServiceSignalsAndQueue()
    {
        string signals = BlackBoxService.ListSignals();
        Assert(signals.Contains("IdleSeconds") && signals.Contains("AudioEndpointChanged"), "Signal list missing entries");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("耳机 (小爱音箱-9116)"), "XiaoAi speaker must not be treated as headphone");
        Assert(DeviceDetectorNative.IsSpeakerLikeDevice("耳机 (小爱音箱-9116)"), "XiaoAi speaker must be speaker-like");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("小爱音箱-9116"), "XiaoAi speaker plain must not be headphone");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("扬声器 (Realtek(R) Audio)"), "Realtek speaker must not be treated as headphone");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("扬声器 (High Definition Audio Device)"), "HDA speaker must not be headphone");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("显示器 (HDMI Audio)"), "Display HDMI audio must not be headphone");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("耳机 (%1%0\r\n)"), "Corrupted placeholder %1%0 must fail-closed to false");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice(""), "Empty endpoint must fail-closed to false");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("耳机 ()"), "Empty paren label must fail-closed to false");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("耳机 (\uFFFD\uFFFD)"), "Replacement char label must fail-closed to false");
        Assert(!DeviceDetectorNative.IsHeadphoneDevice("耳机 (123)"), "Digits-only paren label must fail-closed to false");
        Assert(DeviceDetectorNative.IsHeadphoneDevice("耳机 (WH-1000XM5)"), "WH-1000XM5 should be headphone");
        Assert(DeviceDetectorNative.IsHeadphoneDevice("耳机 (StarRing Ultra_BLE)"), "StarRing Ultra_BLE should be headphone");
        Assert(DeviceDetectorNative.IsHeadphoneDevice("耳机 (DemoUser)"), "Owner headphone (DemoUser) should be headphone");
        Assert(DeviceDetectorNative.EvaluateHeadphoneDevice("耳机 (StarRing Ultra 2026\r\n)", out string normSr, out _)
               && normSr == "耳机 (StarRing Ultra 2026)", $"Normalized endpoint mismatch: [{normSr}]");
        Assert(DeviceDetectorNative.NormalizeAudioEndpointName("耳机 (%1%0\r\n)") == "耳机 (%1%0)", "CRLF must be stripped");

        // 2a: 蓝牙音频设备与 AudioEndpoint 归一化合并测试
        string audioNorm = BlackBoxEngine.NormalizeBtAudioName("耳机 (StarRing Ultra_BLE)");
        Assert(BlackBoxEngine.IsSameBtAudioDevice("StarRing Ultra 2026", audioNorm), "StarRing Ultra 2026 should match StarRing Ultra_BLE");
        Assert(!BlackBoxEngine.IsSameBtAudioDevice("Keychron K2 Keyboard", audioNorm), "Ordinary Bluetooth keyboard must not match headphone");

        // 3b: Return 短离/长离标签测试
        Assert(BlackBoxService.FormatReturnDurationPrefix("检测到桌面在离开 18 分钟后恢复", 30).StartsWith("[短离 · 18m]"), "Short away label missing");
        Assert(BlackBoxService.FormatReturnDurationPrefix("检测到桌面在离开 42 分钟后恢复", 30).StartsWith("[长离 · 42m]"), "Long away label missing");

        BlackBoxSuiteHostConfig cfg = new();
        using Microsoft.Extensions.Logging.ILoggerFactory lf = NullLoggerFactory.Instance;
        BlackBoxService svc = new(cfg, Path.Combine(Path.GetTempPath(), "unused_cfg.json"), NullLogger.Instance);
        Assert(svc.PollEvents(10, consume: true).Count == 0, "Empty queue expected");
        svc.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
