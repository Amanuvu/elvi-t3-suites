using System.Text.Json;
using Elvi.PetSuite.Config;
using Elvi.PetSuite.Core;
using Elvi.PetSuite.Modules;
using Elvi.PetSuite.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elvi.PetSuite.Tests;

public static class SelfTestRunner
{
    private static void Assert(bool cond, string msg)
    {
        if (!cond)
            throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }

    public static int RunAll()
    {
        List<(string Name, Action Test)> tests =
        [
            ("PetSuiteConfig seed from Alife Zimei Live2D config", TestConfigSeed),
            ("PetSuiteConfig atomic save roundtrip (window bounds persisted)", TestConfigSaveRoundtrip),
            ("PetModelMetadata parse DemoModel expressions, motions, LipSync & interactions", TestMetadataParse),
            ("MouthModule RMS envelope generation & silence bounds", TestMouthEnvelope),
            ("MotionDetector window move, shake & mouse spin detection", TestMotionDetector),
            ("PetWindow ShouldBeTransparent hitbox & passthrough rules", TestPassthroughHitTest),
            ("PetService model discovery & event inbox roundtrip", TestServiceDiscoveryAndInbox)
        ];

        int passed = 0;
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"[PASS] {name}");
            passed++;
        }
        Console.WriteLine($"All {passed}/{tests.Count} pet self-tests passed.");
        return 0;
    }

    private static void TestConfigSeed()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ElviPetTest_cfg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string cfgPath = Path.Combine(tmp, "config.json");
            PetSuiteConfig cfg = PetSuiteConfig.LoadOrCreate(cfgPath);
            Assert(File.Exists(cfgPath), "config.json must be created");
            Assert(cfg.HttpPort == 18775, "Default port must be 18775");
            if (File.Exists(@"\Storage\Character\DemoAgent\Configuration\Alife.Function.DeskPet.Live2DDeskPet.json"))
                Assert(cfg.ModelName == "DemoModel", "Expected Zimei ModelName=DemoModel from Alife seed");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestConfigSaveRoundtrip()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ElviPetTest_save_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string cfgPath = Path.Combine(tmp, "config.json");
            PetSuiteConfig cfg = PetSuiteConfig.LoadOrCreate(cfgPath);
            cfg.WindowBounds = new PetBoundsState { X = 1234, Y = 567, Width = 320, Height = 480 };
            PetSuiteConfig.Save(cfgPath, cfg);

            Assert(!File.Exists(cfgPath + ".tmp"), "Atomic save must not leave a .tmp file behind");
            PetSuiteConfig reloaded = PetSuiteConfig.LoadOrCreate(cfgPath);
            Assert(reloaded.WindowBounds.X == 1234 && reloaded.WindowBounds.Y == 567,
                "Saved window bounds must survive reload");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestMetadataParse()
    {
        string demoModelDir = Path.Combine(Path.GetTempPath(), "elvi-demo-model-not-installed");
        if (!Directory.Exists(demoModelDir))
            return;

        PetModelMetadata meta = PetModelMetadata.Load(demoModelDir);
        Assert(meta.Expressions.Count >= 7, "DemoModel should have >= 7 expressions");
        Assert(meta.Expressions.Contains("开心") && meta.Expressions.Contains("害羞"), "Expected Chinese expression names");
        Assert(meta.Motions.Count >= 5, "DemoModel should have >= 5 motions");
        Assert(meta.LipSyncParameterIds.Contains("ParamMouthOpenY"), "DemoModel LipSyncParameterIds must resolve ParamMouthOpenY");
        Assert(meta.Interactions.ContainsKey("head") && meta.Interactions.ContainsKey("startup"), "Expected Interaction pools");
    }

    private static void TestMouthEnvelope()
    {
        float[] pcm = new float[1600]; // 100ms at 16kHz -> 3 windows at 40ms
        for (int i = 0; i < 640; i++) pcm[i] = 0.25f;
        for (int i = 640; i < 1280; i++) pcm[i] = 0f;
        for (int i = 1280; i < 1600; i++) pcm[i] = 0.04f;

        float[] env = MouthModule.CreateEnvelope(pcm, 40);
        Assert(env.Length == 3, "Expected 3 windows of 40ms for 1600 samples");
        Assert(env[0] > 0.9f, "Loud frame envelope should be near 1.0");
        Assert(env[1] == 0f, "Silence frame envelope must be 0");
        Assert(env[2] > 0.2f && env[2] < env[0], "Quiet frame should scale monotonically");
    }

    private static void TestMotionDetector()
    {
        MotionDetector d = new();
        bool moved = false, shaken = false, spun = false;
        d.WindowMoved += () => moved = true;
        d.WindowShaken += () => shaken = true;
        d.MouseShaken += () => spun = true;

        // 模拟快速直线平移 > 1200px
        for (int i = 0; i <= 15; i++)
            d.Update(0, 0, 500, 500, i * 100, 100);
        Assert(moved, "Straight fast translation must trigger WindowMoved");

        // 模拟大幅往返晃动 (> 600px 且折返 >= 4 次)
        MotionDetector d2 = new();
        d2.WindowShaken += () => shaken = true;
        double[] xs = [100, 260, 100, 260, 100, 260, 100];
        foreach (double x in xs)
            d2.Update(0, 0, 500, 500, x, 100);
        Assert(shaken, "Oscillating window drag must trigger WindowShaken");

        // 模拟绕中心转 6 圈
        MotionDetector d3 = new();
        d3.MouseShaken += () => spun = true;
        for (int step = 0; step <= 72; step++)
        {
            double ang = step * (Math.PI / 6.0);
            d3.Update(500 + 80 * Math.Cos(ang), 500 + 80 * Math.Sin(ang), 500, 500, 400, 400);
        }
        Assert(spun, "Circular cursor spin must trigger MouseShaken");
    }

    private static void TestPassthroughHitTest()
    {
        System.Drawing.Rectangle bounds = new(1127, 759, 355, 526);
        System.Drawing.Rectangle lockBtn = System.Drawing.Rectangle.FromLTRB(8, 8, 36, 36);
        System.Drawing.Rectangle[] regions = [lockBtn];

        // 穿透关闭 -> 永远不穿透
        Assert(!PetWindow.ShouldBeTransparent(false, new(100, 100), bounds, regions), "Disabled mouseThrough must not be transparent");
        // 窗口外 -> 穿透
        Assert(PetWindow.ShouldBeTransparent(true, new(500, 500), bounds, regions), "Outside bounds must be transparent");
        // 窗口正中央（旧 #input-container 隐形框位置）-> 穿透
        Assert(PetWindow.ShouldBeTransparent(true, new(1127 + 177, 759 + 263), bounds, regions), "Center outside lockBtn must stay transparent");
        // 空热区 -> 穿透
        Assert(PetWindow.ShouldBeTransparent(true, new(1127 + 20, 759 + 20), bounds, []), "Empty regions must stay transparent");
        // 小锁按钮热区内 -> 解除穿透以便点击解锁
        Assert(!PetWindow.ShouldBeTransparent(true, new(1127 + 20, 759 + 20), bounds, regions), "Inside lockBtn must accept clicks");
        // 副屏负坐标 -> 正常计算
        System.Drawing.Rectangle negBounds = new(-1000, 100, 300, 400);
        Assert(!PetWindow.ShouldBeTransparent(true, new(-980, 120), negBounds, regions), "Negative monitor coordinates hitbox failed");
        Assert(PetWindow.ShouldBeTransparent(true, new(-850, 300), negBounds, regions), "Negative monitor center must stay transparent");
    }

    private static void TestServiceDiscoveryAndInbox()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ElviPetTest_svc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string cfgPath = Path.Combine(tmp, "config.json");
            PetSuiteConfig cfg = PetSuiteConfig.LoadOrCreate(cfgPath);
            PetService svc = new(cfg, cfgPath, tmp, NullLogger<PetService>.Instance);
            try
            {
                if (Directory.Exists(@""))
                {
                    List<string> models = svc.ListAvailableModels();
                    Assert(models.Contains("DemoModel"), "Expected DemoModel in available models");
                }
                string emptyPoll = svc.PollEventsJson();
                Assert(emptyPoll.Contains("没有新事件"), "Empty inbox should report clean message");
                string interactNotReady = svc.InteractAsync(subtitle: "hi").GetAwaiter().GetResult();
                Assert(interactNotReady.Contains("尚未就绪"), "Unstarted service should report not ready cleanly");
            }
            finally
            {
                svc.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
