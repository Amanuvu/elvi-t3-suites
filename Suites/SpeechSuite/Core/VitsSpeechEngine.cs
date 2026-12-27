using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elvi.Common;
using Elvi.SpeechSuite.Config;
using Microsoft.Extensions.Logging;
using SherpaOnnx;

namespace Elvi.SpeechSuite.Core;

public sealed record VitsSynthesisResult(
    string WavPath,
    int SpeakerId,
    string SpeakerName,
    bool FromCache,
    double DurationSeconds);

public sealed record SpeakerEntry(int Id, string Name);

/// <summary>
/// 独立于 Alife 的 VITS ONNX 本地离线语音合成引擎（移植自 Alife.Function.Speech.VITS）。
/// </summary>
public sealed class VitsSpeechEngine : IAsyncDisposable
{
    private const string AlifeDefaultVitsDir = "";

    private readonly SpeechSuiteConfig _config;
    private readonly string _baseDir;
    private readonly string _cacheDir;
    private readonly ILogger<VitsSpeechEngine> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private OfflineTts? _synthesizer;
    private EngineSettings? _loadedSettings;
    private DateTime _loadedModelTime;
    private bool _disposed;
    private List<SpeakerEntry>? _cachedSpeakers;
    private string? _cachedSpeakersDir;

    private sealed record EngineSettings(string Directory, float NoiseScale, float NoiseScaleW, float LengthScale, int WorkerThreads);

    public VitsSpeechEngine(SpeechSuiteConfig config, string baseDir, ILogger<VitsSpeechEngine> logger)
    {
        _config = config;
        _baseDir = baseDir;
        _cacheDir = ElviLayout.ResolveTempDir(ElviLayout.FindElviHome(), Path.Combine(baseDir, "Storage", "cache"), "SpeechCache");
        _logger = logger;
    }

    public static bool IsModelReady(string dir) =>
        !string.IsNullOrWhiteSpace(dir) &&
        File.Exists(Path.Combine(dir, "alife-paimon.onnx")) &&
        File.Exists(Path.Combine(dir, "tokens.txt")) &&
        File.Exists(Path.Combine(dir, "lexicon.txt"));

    public string ResolveModelDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_config.Vits.ModelDirectory))
            return Path.GetFullPath(_config.Vits.ModelDirectory);

        string localModels = Path.Combine(_baseDir, "models", "VITS", "onnx");
        if (IsModelReady(localModels))
            return localModels;

        string? parent = Directory.GetParent(_baseDir)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            string sharedRuntime = Path.Combine(parent, "Runtime", "VITS", "onnx");
            if (IsModelReady(sharedRuntime))
                return sharedRuntime;
        }

        string? runtimeVits = ElviLayout.ResolveRuntimePath(ElviLayout.FindElviHome(), "VITS", "onnx");
        if (!string.IsNullOrEmpty(runtimeVits) && IsModelReady(runtimeVits))
            return runtimeVits;

        if (IsModelReady(AlifeDefaultVitsDir))
            return AlifeDefaultVitsDir;

        return localModels;
    }

    public int NumSpeakers => _synthesizer?.NumSpeakers ?? GetSpeakers().Count;

    public bool IsLoaded => _synthesizer != null;

    public IReadOnlyList<SpeakerEntry> GetSpeakers()
    {
        string dir = ResolveModelDirectory();
        if (_cachedSpeakers != null && string.Equals(_cachedSpeakersDir, dir, StringComparison.OrdinalIgnoreCase))
            return _cachedSpeakers;

        string listPath = Path.Combine(dir, "speakers_list.txt");
        List<SpeakerEntry> list = [];
        if (File.Exists(listPath))
        {
            foreach (string raw in File.ReadAllLines(listPath, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line))
                    continue;
                int colon = line.IndexOf(':');
                if (colon > 0 && int.TryParse(line[..colon].Trim(), out int id))
                    list.Add(new SpeakerEntry(id, line[(colon + 1)..].Trim()));
            }
        }
        _cachedSpeakers = list;
        _cachedSpeakersDir = dir;
        return list;
    }

    public string GetSpeakerName(int speakerId)
    {
        SpeakerEntry? match = GetSpeakers().FirstOrDefault(s => s.Id == speakerId);
        return match?.Name ?? $"Speaker#{speakerId}";
    }

    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed) return;
            await EnsureModelAsync(ct);
            EngineSettings settings = BuildSettings(null, null, null);
            FileInfo model = new(Path.Combine(settings.Directory, "alife-paimon.onnx"));
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                InitializeModel(settings, model);
            }, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VitsSynthesisResult> SynthesizeAsync(
        string text,
        int? speakerIdOverride = null,
        float? noiseScaleOverride = null,
        float? noiseScaleWOverride = null,
        float? lengthScaleOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("合成文本不能为空。", nameof(text));
        if (text.Length > 4000)
            throw new ArgumentException("合成文字不能超过 4000 字符。", nameof(text));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);

            await EnsureModelAsync(cancellationToken);
            EngineSettings settings = BuildSettings(noiseScaleOverride, noiseScaleWOverride, lengthScaleOverride);
            int speaker = speakerIdOverride ?? _config.Vits.SpeakerId;
            if (speaker < 0)
                throw new ArgumentException("说话人 ID 不能小于 0。", nameof(speakerIdOverride));

            string normalized = NormalizeText(text);
            FileInfo model = new(Path.Combine(settings.Directory, "alife-paimon.onnx"));
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                text = normalized,
                speaker,
                settings,
                model.Length,
                model.LastWriteTimeUtc,
                engine = "sherpa-onnx-1.13.5"
            }))));

            Directory.CreateDirectory(_cacheDir);
            string output = Path.Combine(_cacheDir, $"vits_onnx_{key}.wav");
            if (File.Exists(output) && new FileInfo(output).Length > 44)
            {
                return new VitsSynthesisResult(
                    output,
                    speaker,
                    GetSpeakerName(speaker),
                    FromCache: true,
                    DurationSeconds: ReadWavDurationSeconds(output));
            }

            string temporary = output + $".{Guid.NewGuid():N}.wav";
            try
            {
                await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    InitializeModel(settings, model);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (speaker >= _synthesizer!.NumSpeakers)
                        throw new ArgumentOutOfRangeException(nameof(speakerIdOverride), $"说话人 ID 应为 0–{_synthesizer.NumSpeakers - 1}。");

                    OfflineTtsGeneratedAudio audio = _synthesizer.GenerateWithCallback(
                        normalized,
                        1,
                        speaker,
                        (_, _) => cancellationToken.IsCancellationRequested ? 0 : 1);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (audio.NumSamples <= 0 || audio.SampleRate <= 0 || !audio.SaveToWaveFile(temporary))
                            throw new IOException("VITS 未生成有效音频。");
                    }
                    finally
                    {
                        audio.Dispose();
                    }
                }, CancellationToken.None);

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, output, overwrite: true);
                TrimCacheIfNeeded();

                return new VitsSynthesisResult(
                    output,
                    speaker,
                    GetSpeakerName(speaker),
                    FromCache: false,
                    DurationSeconds: ReadWavDurationSeconds(output));
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private EngineSettings BuildSettings(float? noiseScale, float? noiseScaleW, float? lengthScale)
    {
        int threads = _config.Vits.WorkerThreads > 0
            ? _config.Vits.WorkerThreads
            : Math.Max(1, Environment.ProcessorCount);

        EngineSettings settings = new(
            ResolveModelDirectory(),
            noiseScale ?? _config.Vits.NoiseScale,
            noiseScaleW ?? _config.Vits.NoiseScaleW,
            lengthScale ?? _config.Vits.LengthScale,
            threads);

        if (!float.IsFinite(settings.NoiseScale) || settings.NoiseScale < 0 ||
            !float.IsFinite(settings.NoiseScaleW) || settings.NoiseScaleW < 0 ||
            !float.IsFinite(settings.LengthScale) || settings.LengthScale <= 0 ||
            settings.WorkerThreads < 1 || _config.Vits.SpeakerId < 0)
        {
            throw new ArgumentException("VITS 合成参数无效：LengthScale 必须大于 0，NoiseScale 与 SpeakerId 不能小于 0。");
        }
        return settings;
    }

    private void InitializeModel(EngineSettings settings, FileInfo model)
    {
        if (_synthesizer != null && settings == _loadedSettings && _loadedModelTime == model.LastWriteTimeUtc)
            return;

        _synthesizer?.Dispose();
        _synthesizer = null;

        OfflineTtsConfig ttsConfig = new();
        ttsConfig.Model.Vits.Model = model.FullName;
        ttsConfig.Model.Vits.Tokens = Path.Combine(settings.Directory, "tokens.txt");
        ttsConfig.Model.Vits.Lexicon = Path.Combine(settings.Directory, "lexicon.txt");
        ttsConfig.Model.Vits.NoiseScale = settings.NoiseScale;
        ttsConfig.Model.Vits.NoiseScaleW = settings.NoiseScaleW;
        ttsConfig.Model.Vits.LengthScale = settings.LengthScale;
        ttsConfig.Model.NumThreads = settings.WorkerThreads;
        ttsConfig.Model.Provider = "cpu";
        ttsConfig.Model.Debug = 0;

        _logger.LogInformation("正在加载 VITS ONNX 模型 ({Dir})，推理线程数={Threads}", settings.Directory, settings.WorkerThreads);
        _synthesizer = new OfflineTts(ttsConfig);
        _loadedSettings = settings;
        _loadedModelTime = model.LastWriteTimeUtc;
    }

    private async Task EnsureModelAsync(CancellationToken ct)
    {
        string dir = ResolveModelDirectory();
        if (!IsModelReady(dir) && string.IsNullOrWhiteSpace(_config.Vits.ModelDirectory))
            await VitsModelDownload.EnsureAsync(dir, _logger, ct);
        if (!IsModelReady(dir))
            throw new FileNotFoundException($"VITS 模型目录不完整: {dir}（需要 alife-paimon.onnx、tokens.txt、lexicon.txt）");
    }

    private void TrimCacheIfNeeded()
    {
        int maxFiles = Math.Clamp(_config.Audio.MaxCacheFiles, 10, 2000);
        try
        {
            List<FileInfo> files = new DirectoryInfo(_cacheDir)
                .GetFiles("vits_onnx_*.wav")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            for (int i = maxFiles; i < files.Count; i++)
                try { files[i].Delete(); } catch { }
        }
        catch { }
    }

    public static string NormalizeText(string text)
    {
        string normalized = text
            .Replace('，', ',').Replace('。', '.').Replace('！', '!').Replace('？', '?')
            .Replace('；', ',').Replace('：', ',').Replace('、', ',').Replace('—', '-');
        const string digits = "零一二三四五六七八九";
        StringBuilder result = new(normalized.Length * 2);
        foreach (char c in normalized)
        {
            result.Append(c is >= '0' and <= '9' ? digits[c - '0'] : c);
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'))
                result.Append(' ');
        }
        return result.ToString();
    }

    private static double ReadWavDurationSeconds(string path)
    {
        try
        {
            using NAudio.Wave.AudioFileReader reader = new(path);
            return reader.TotalTime.TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            _synthesizer?.Dispose();
            _synthesizer = null;
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
