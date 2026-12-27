using Elvi.SpeechSuite.Config;
using Elvi.SpeechSuite.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Wave;

namespace Elvi.SpeechSuite.Tests;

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
            ("SpeechSuiteConfig seed from Alife Zimei config", TestConfigSeed),
            ("VitsSpeechEngine text normalization & speaker lookup", TestNormalizationAndSpeakers),
            ("SpeechSilenceTrimmer silence removal, volume & 16k resampler", TestSilenceTrimmerAndResampler),
            ("VitsSpeechEngine offline ONNX synthesis & SHA256 cache hit", TestOfflineSynthesisAndCache),
            ("SpeechService configure validation & safe speak guard", TestServiceConfigureAndExports)
        ];

        int passed = 0;
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"[PASS] {name}");
            passed++;
        }
        Console.WriteLine($"All {passed}/{tests.Count} speech self-tests passed.");
        return 0;
    }

    private static void TestConfigSeed()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ElviSpeechTest_cfg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string cfgPath = Path.Combine(tmp, "config.json");
            SpeechSuiteConfig cfg = SpeechSuiteConfig.LoadOrCreate(cfgPath);
            Assert(File.Exists(cfgPath), "config.json must be created");
            Assert(cfg.HttpPort == 18774, "Default port must be 18774");
            if (File.Exists(@"\Storage\Character\DemoAgent\Configuration\Alife.Function.Speech.VITS.VitsSpeechModel.json"))
            {
                Assert(cfg.Vits.SpeakerId == 119, "Expected Zimei SpeakerId=119 from Alife seed");
                Assert(Math.Abs(cfg.Vits.LengthScale - 0.9f) < 0.01f, "Expected LengthScale=0.9");
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestNormalizationAndSpeakers()
    {
        string norm = VitsSpeechEngine.NormalizeText("测试123，Hello！");
        Assert(norm.Contains("一二三"), "Digits must map to Chinese numerals");
        Assert(norm.Contains("H e l l o "), "ASCII letters must be space-separated");
        Assert(norm.Contains(',') && norm.Contains('!'), "Full-width punctuation must normalize");

        string tmp = Path.Combine(Path.GetTempPath(), "ElviSpeechTest_spk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        VitsSpeechEngine engine = new(new SpeechSuiteConfig(), tmp, NullLogger<VitsSpeechEngine>.Instance);
        try
        {
            if (VitsSpeechEngine.IsModelReady(engine.ResolveModelDirectory()))
            {
                IReadOnlyList<SpeakerEntry> list = engine.GetSpeakers();
                Assert(list.Count > 100, "Speakers list should contain >100 entries");
                Assert(engine.GetSpeakerName(119).Contains("胡桃"), "Speaker 119 should be 胡桃");
            }
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestSilenceTrimmerAndResampler()
    {
        // 生成 48kHz 双声道合成波：前后 0.1s 静音，中间 0.2s 440Hz 正弦波
        WaveFormat wf = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        int silenceFrames = 4800;
        int toneFrames = 9600;
        float[] raw = new float[(silenceFrames * 2 + toneFrames) * 2];
        for (int i = 0; i < toneFrames; i++)
        {
            float val = 0.4f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
            int idx = (silenceFrames + i) * 2;
            raw[idx] = val;
            raw[idx + 1] = val;
        }

        ArraySampleProvider src = new(wf, raw);
        SpeechSilenceTrimmer trimmer = new(src, threshold: 0.01f, volume: 0.5f, trim: true);
        Assert(trimmer.SampleCount > 0 && trimmer.SampleCount < raw.Length, "Silence trimmer should strip leading/trailing silence");
        Assert(trimmer.DurationSeconds is > 0.15 and < 0.25, "Trimmed duration should be ~0.2s");

        float[] pcm16k = trimmer.GetMono16KPcm();
        Assert(pcm16k.Length is > 2500 and < 4000, "16kHz mono PCM length should be ~3200 samples");

        // 5a: preset 解析不修改全局配置音量
        SpeechSuiteConfig presetCfg = new();
        float origVol = presetCfg.Audio.Volume;
        var soft = SpeechService.ResolvePreset(presetCfg, "soft_night", null, null);
        Assert(soft.VolumeScale < 0.8f && soft.LengthScale > presetCfg.Vits.LengthScale && presetCfg.Audio.Volume == origVol, "soft_night preset invalid");
        var brisk = SpeechService.ResolvePreset(presetCfg, "brisk", null, null);
        Assert(brisk.LengthScale < presetCfg.Vits.LengthScale && presetCfg.Audio.Volume == origVol, "brisk preset invalid");
    }

    private static void TestOfflineSynthesisAndCache()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ElviSpeechTest_syn_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        SpeechSuiteConfig cfg = new();
        VitsSpeechEngine engine = new(cfg, tmp, NullLogger<VitsSpeechEngine>.Instance);
        try
        {
            if (!VitsSpeechEngine.IsModelReady(engine.ResolveModelDirectory()))
                return;

            VitsSynthesisResult r1 = engine.SynthesizeAsync("系统自检通过。").GetAwaiter().GetResult();
            Assert(File.Exists(r1.WavPath), "Synthesized WAV must exist");
            Assert(new FileInfo(r1.WavPath).Length > 1000, "Synthesized WAV must contain audio frames");
            Assert(!r1.FromCache, "First run should not hit cache");
            Assert(r1.DurationSeconds > 0.2, "Synthesized WAV duration should be > 0.2s");

            VitsSynthesisResult r2 = engine.SynthesizeAsync("系统自检通过。").GetAwaiter().GetResult();
            Assert(r2.FromCache, "Second identical synthesis must hit SHA256 cache");
            Assert(r2.WavPath == r1.WavPath, "Cache hit must return identical WAV path");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static void TestServiceConfigureAndExports()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ElviSpeechTest_svc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        string cfgPath = Path.Combine(tmp, "config.json");
        SpeechSuiteConfig cfg = SpeechSuiteConfig.LoadOrCreate(cfgPath);
        VitsSpeechEngine engine = new(cfg, tmp, NullLogger<VitsSpeechEngine>.Instance);
        SpeechService svc = new(cfg, cfgPath, tmp, engine, NullLogger<SpeechService>.Instance);
        try
        {
            string bad = svc.Configure(new() { ["speakerId"] = System.Text.Json.JsonSerializer.SerializeToElement(-1) });
            Assert(bad.Contains("超出范围"), "Negative speakerId must be rejected");
            Assert(SpeechService.IsSpeakerDeviceName("耳机 (小爱音箱-9116)"), "XiaoAi must be blocked as speaker");
            Assert(SpeechService.IsSpeakerDeviceName("小爱音箱-9116"), "XiaoAi plain must be blocked");
            Assert(SpeechService.IsSpeakerDeviceName("扬声器 (Realtek(R) Audio)"), "Realtek speaker must be blocked");
            Assert(SpeechService.IsSpeakerDeviceName("扬声器 (High Definition Audio Device)"), "HDA speaker must be blocked");
            Assert(SpeechService.IsSpeakerDeviceName("耳机 (%1%0\r\n)"), "Corrupted %1%0 must be blocked");
            Assert(SpeechService.IsSpeakerDeviceName(""), "Empty endpoint must be blocked");
            Assert(SpeechService.IsSpeakerDeviceName("显示器 (HDMI Audio)"), "Display audio must be blocked");
            Assert(!SpeechService.IsSafeHeadphoneEndpoint("耳机 (%1%0\r\n)", out _, out _), "Corrupted endpoint must not pass safe headphone guard");
            Assert(!SpeechService.IsSafeHeadphoneEndpoint("耳机 ()", out _, out _), "Empty paren label must not pass safe headphone guard");
            Assert(SpeechService.IsSafeHeadphoneEndpoint("耳机 (StarRing Ultra_BLE)", out _, out _), "StarRing Ultra_BLE must pass safe headphone guard");
            Assert(SpeechService.IsSafeHeadphoneEndpoint("耳机 (DemoUser)", out _, out _), "Owner headphone must pass safe headphone guard");
            Assert(!SpeechService.IsSpeakerDeviceName("耳机 (WH-1000XM5)"), "True headphone must be allowed");
            float[]? env = SpeechService.ComputeMouthEnvelope(true, new float[1600]);
            Assert(env != null && env.Length == 3 && env.All(v => v == 0f), "Silent envelope shape mismatch");
            Assert(SpeechService.ComputeMouthEnvelope(false, new float[1600]) == null, "Off envelope must be null");

            // 分句流水线切分边界测试
            List<string> shortRes = SpeechService.SplitIntoClauses("晚上好呀，吃饭了吗？");
            Assert(shortRes.Count == 1, "Short text must not be split");
            List<string> longRes = SpeechService.SplitIntoClauses("DemoUser前辈晚上好呀！今天外面气温有点低，记得多穿一点外套别吹风，早点喝口热水暖暖身子。");
            Assert(longRes.Count >= 2 && longRes[0].Contains("晚上好呀！") && longRes[0].Length <= 24, $"Unexpected first clause split: {string.Join(" | ", longRes)}");
            Assert(string.Concat(longRes).Replace(" ", "") == "DemoUser前辈晚上好呀！今天外面气温有点低，记得多穿一点外套别吹风，早点喝口热水暖暖身子。", "Split must preserve full text");
            List<string> numRes = SpeechService.SplitIntoClauses("版本号已经更新到 5.8.0 了，现在第一句可以先合成播报出来，后面的句子会在后台提前准备好无缝衔接。");
            Assert(numRes.Count >= 2 && numRes.Any(c => c.Contains("5.8.0")), "Decimal version must not be broken");
            List<string> tailRes = SpeechService.SplitIntoClauses("第一句稍微长一点点足够触发切分逻辑了，第二句也非常完整清晰流畅。好。");
            Assert(tailRes[^1].Length > 2, $"Tiny tail should merge into previous clause: {string.Join(" | ", tailRes)}");

            string spkList = svc.ListSpeakers("胡桃", 1, 10);
            if (VitsSpeechEngine.IsModelReady(engine.ResolveModelDirectory()))
                Assert(spkList.Contains("119"), "Speaker search should locate 119 胡桃");

            string exported = Path.Combine(tmp, "out", "hello.wav");
            if (VitsSpeechEngine.IsModelReady(engine.ResolveModelDirectory()))
            {
                string res = svc.SpeakAsync("语音套件就绪", playAudio: false, outputWavPath: exported).GetAwaiter().GetResult();
                Assert(res.Contains(exported), "Should mention exported WAV path");
                Assert(File.Exists(exported) && new FileInfo(exported).Length > 1000, "Exported trimmed WAV must exist");
            }
        }
        finally
        {
            svc.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private sealed class ArraySampleProvider(WaveFormat wf, float[] data) : ISampleProvider
    {
        private int _pos;
        public WaveFormat WaveFormat => wf;
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, data.Length - _pos);
            if (n > 0)
            {
                Array.Copy(data, _pos, buffer, offset, n);
                _pos += n;
            }
            return n;
        }
    }
}
