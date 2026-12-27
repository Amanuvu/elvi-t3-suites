using System.Drawing;
using System.Net;
using System.Text;
using System.Text.Json;
using Elvi.CamSuite.Config;
using Elvi.CamSuite.Core;
using Elvi.Common;

namespace Elvi.CamSuite.Tests;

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
            ("CameraDeviceSelection exact, index, partial name & fallback", TestDeviceSelection),
            ("CamSuiteConfig load, normalize, update & save", TestConfigPersistence),
            ("WindowsCameraCapture mean luma metrics (dark vs bright)", TestLumaMetrics),
            ("CameraObservationService observe flow & retention pruning", TestObservationAndRetention),
            ("WindowsCameraCapture frame cache freshness", TestFrameCache),
            ("DsVisionClient payload, response parsing, key extraction & report", TestDsVisionClient)
        ];

        int passed = 0;
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"[PASS] {name}");
            passed++;
        }
        Console.WriteLine($"All {passed}/{tests.Count} cam self-tests passed.");
        return 0;
    }

    private static void TestDeviceSelection()
    {
        List<CameraDeviceOption> devices =
        [
            new(@"\\?\usb#cam0", "HD Webcam"),
            new(@"\\?\usb#cam1", "USB Virtual Camera")
        ];

        Assert(CameraDeviceSelection.ResolveSelectedDeviceId(devices, null) == @"\\?\usb#cam0", "Null selector should pick first");
        Assert(CameraDeviceSelection.ResolveSelectedDeviceId(devices, @"\\?\usb#cam1") == @"\\?\usb#cam1", "Exact ID match failed");
        Assert(CameraDeviceSelection.ResolveSelectedDeviceId(devices, "1") == @"\\?\usb#cam1", "Index match failed");
        Assert(CameraDeviceSelection.ResolveSelectedDeviceId(devices, "virtual") == @"\\?\usb#cam1", "Substring name match failed");
        Assert(CameraDeviceSelection.ResolveSelectedDeviceId(devices, "missing-cam") == @"\\?\usb#cam0", "Unknown selector should fallback to first");
        Assert(CameraDeviceSelection.ResolveSelectedDeviceId([], null) == null, "Empty list must return null");
    }

    private static void TestConfigPersistence()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviCamCfg_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            CamSuiteConfig cfg = CamSuiteConfig.LoadOrCreate(cfgPath);
            Assert(File.Exists(cfgPath), "LoadOrCreate should write defaults");
            Assert(cfg.WarmupMs == 500 && cfg.ReplyLength == 64, "Default config mismatch");

            cfg.ReplyLength = -5;
            cfg.WarmupMs = 99999;
            cfg.Save(cfgPath);

            CamSuiteConfig reloaded = CamSuiteConfig.LoadOrCreate(cfgPath);
            Assert(reloaded.ReplyLength == 64, "ReplyLength normalization failed");
            Assert(reloaded.WarmupMs == 5000, "WarmupMs clamp failed");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestLumaMetrics()
    {
        using Bitmap dark = new(64, 48);
        using (Graphics g = Graphics.FromImage(dark))
            g.Clear(Color.FromArgb(2, 2, 2));
        double darkLuma = WindowsCameraCapture.ComputeMeanLuma(dark);
        Assert(darkLuma < 5.0, $"Expected dark luma < 5, got {darkLuma}");

        using Bitmap bright = new(64, 48);
        using (Graphics g = Graphics.FromImage(bright))
            g.Clear(Color.FromArgb(200, 200, 200));
        double brightLuma = WindowsCameraCapture.ComputeMeanLuma(bright);
        Assert(brightLuma > 180.0, $"Expected bright luma > 180, got {brightLuma}");
    }

    private static void TestObservationAndRetention()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviCamObs_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            CamSuiteConfig cfg = new() { MaxRetainedCaptures = 2, MinLumaThreshold = 10.0 };
            cfg.Save(cfgPath);

            FakeCameraProvider fake = new();
            DsVisionClient mockVision = new(
                overrideConfig: new DsVisionConfig { Enabled = false },
                handler: new FakeHttpHandler("""{"choices":[{"message":{"content":"ok"}}]}"""));
            CameraObservationService svc = new(fake, fake, cfg, cfgPath, tempDir, mockVision);

            for (int i = 0; i < 4; i++)
            {
                CameraObservationResult res = svc.ObserveAsync(prompt: $"测试观察{i}", replyLength: 32, withDsVision: false).GetAwaiter().GetResult();
                Assert(File.Exists(res.Capture.ImagePath), "Captured file missing");
                Assert(res.EffectivePrompt == $"测试观察{i}", "Prompt mismatch");
                Assert(res.EffectiveReplyLength == 32, "ReplyLength mismatch");
                Thread.Sleep(15);
            }

            string capDir = Path.Combine(tempDir, "captures");
            string[] remaining = Directory.GetFiles(capDir, "camera_capture_*.jpg");
            Assert(remaining.Length == 2, $"Expected 2 retained captures, got {remaining.Length}");

            string listReport = svc.ListDevicesReportAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(listReport.Contains("Fake HD Webcam"), "Device list report missing device name");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestFrameCache()
    {
        byte[] frame = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9];
        long storedAt = Environment.TickCount64;
        WindowsCameraCapture.StoreFrame(frame, 640, 480, 96.5, "Cache Cam", "cache://id");

        bool fresh = WindowsCameraCapture.TryGetFreshFrameAt(
            2, storedAt + 500, out byte[] bytes, out int w, out int h, out double luma, out string dev, out string id);
        Assert(fresh, "frame within TTL must be served from cache");
        Assert(bytes.Length == frame.Length && w == 640 && h == 480, "cached frame metadata mismatch");
        Assert(Math.Abs(luma - 96.5) < 0.01 && dev == "Cache Cam" && id == "cache://id", "cached frame fields mismatch");

        bool stale = WindowsCameraCapture.TryGetFreshFrameAt(
            2, storedAt + 9000, out _, out _, out _, out _, out _, out _);
        Assert(!stale, "frame older than TTL must not be served");

        bool disabled = WindowsCameraCapture.TryGetFreshFrameAt(
            0, storedAt + 9000, out _, out _, out _, out _, out _, out _);
        Assert(!disabled, "TTL 0 should behave as disabled for an aged frame");
    }

    private static void TestDsVisionClient()
    {
        DsVisionConfig cfg = new()
        {
            Enabled = true,
            Model = "deepseek-v4.1-flash",
            ReasoningEffort = "none",
            MaxTokens = 256,
            ApiKey = "wbk_test_key"
        };

        string reqJson = DsVisionClient.BuildRequestPayloadJson(cfg, "描述画面", "image/jpeg", "AAAA");
        using (JsonDocument doc = JsonDocument.Parse(reqJson))
        {
            Assert(doc.RootElement.GetProperty("model").GetString() == "deepseek-v4.1-flash", "DS model mismatch");
            Assert(doc.RootElement.GetProperty("reasoning_effort").GetString() == "none", "reasoning_effort must default to none");
            Assert(doc.RootElement.GetProperty("stream").GetBoolean() == false, "stream must be false");
        }

        string sampleResp = """
        {"model":"deepseek-v4.1-flash","choices":[{"message":{"content":"戴眼镜，白色耳机，低头看屏幕。"}}],"usage":{"prompt_tokens":236,"completion_tokens":18,"credit":0.01}}
        """;
        DsVisionResult parsed = DsVisionClient.ParseResponseJson(sampleResp, "deepseek-v4.1-flash", 2.85);
        Assert(parsed.Ok, "ParseResponseJson should succeed");
        Assert(parsed.Text.Contains("白色耳机"), "Parsed text mismatch");
        Assert(parsed.PromptTokens == 236 && parsed.CompletionTokens == 18, "Usage tokens mismatch");
        Assert(Math.Abs((parsed.Credit ?? 0) - 0.01) < 0.0001, "Credit mismatch");
        Assert(parsed.FormatReport().Contains("【DS 识图】"), "FormatReport missing header");

        string toml = """
        model = "deepseek-v4.1-flash"
        experimental_bearer_token = "wbk_from_toml_123"
        """;
        Assert(DsVisionClient.ExtractApiKeyFromToml(toml) == "wbk_from_toml_123", "TOML key extraction failed");

        string tempFile = Path.Combine(Path.GetTempPath(), "ElviDsVisTest_" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            using (Bitmap bmp = new(1600, 900))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.DarkSlateGray);
                bmp.Save(tempFile, System.Drawing.Imaging.ImageFormat.Jpeg);
            }

            (byte[] resizedBytes, string mime) = DsVisionClient.PrepareImagePayload(tempFile, maxDimension: 1280, jpegQuality: 85);
            Assert(mime == "image/jpeg", "Prepared mime must be image/jpeg");
            using (MemoryStream ms = new(resizedBytes))
            using (Image im = Image.FromStream(ms))
                Assert(im.Width == 1280 && im.Height == 720, $"Expected 1280x720, got {im.Width}x{im.Height}");

            DsVisionClient client = new(overrideConfig: cfg, handler: new FakeHttpHandler(sampleResp));
            DsVisionResult live = client.DescribeImageAsync(tempFile, "看看画面", 64).GetAwaiter().GetResult();
            Assert(live.Ok && live.Text.Contains("戴眼镜"), "Mocked DescribeImageAsync failed");
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private sealed class FakeHttpHandler(string responseBody, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
    }

    private sealed class FakeCameraProvider : ICameraCapture, ICameraDeviceProvider
    {
        public Task<IReadOnlyList<CameraDeviceOption>> GetDevicesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CameraDeviceOption>>([new("fake-id-0", "Fake HD Webcam")]);

        public Task<CameraCaptureOutput> CaptureAsync(
            string outputPath,
            CamSuiteConfig config,
            string? deviceSelector,
            int? warmupMsOverride,
            CancellationToken cancellationToken)
        {
            File.WriteAllBytes(outputPath, [0xFF, 0xD8, 0xFF, 0xD9]);
            return Task.FromResult(new CameraCaptureOutput(
                ImagePath: outputPath,
                DeviceName: "Fake HD Webcam",
                DeviceId: "fake-id-0",
                Source: "FakeCamera",
                Width: 640,
                Height: 480,
                Bytes: 4,
                MeanLuma: 120.5,
                IsLowLight: false));
        }
    }
}
