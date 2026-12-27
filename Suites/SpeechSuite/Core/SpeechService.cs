using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Elvi.Common;
using Elvi.SpeechSuite.Config;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace Elvi.SpeechSuite.Core;

/// <summary>
/// 语音服务总控：串行排队播报（合成与播放流水线并行）、即时打断、静音裁剪输出、扬声器安全防误放护栏与说话人检索。
/// </summary>
public sealed class SpeechService : IAsyncDisposable
{
    private readonly SpeechSuiteConfig _config;
    private readonly string _configPath;
    private readonly string _baseDir;
    private readonly VitsSpeechEngine _vits;
    private readonly ILogger<SpeechService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private readonly object _stateLock = new();
    private CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _playbackCts;
    private Task _playAudioTask = Task.CompletedTask;
    private string? _lastText;
    private string? _lastWavPath;
    private DateTime? _lastSpeakTime;
    private int _queuedCount;

    public SpeechService(
        SpeechSuiteConfig config,
        string configPath,
        string baseDir,
        VitsSpeechEngine vits,
        ILogger<SpeechService> logger)
    {
        _config = config;
        _configPath = configPath;
        _baseDir = baseDir;
        _vits = vits;
        _logger = logger;
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_stateLock)
                return !_playAudioTask.IsCompleted;
        }
    }

    public void Start()
    {
        // 后台轻量预加载不阻塞端口监听，首次合成按需/后台完成加载
        _ = Task.Run(async () =>
        {
            try
            {
                if (VitsSpeechEngine.IsModelReady(_vits.ResolveModelDirectory()))
                    await _vits.WarmUpAsync(_lifetimeCts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "后台预热 VITS 跳过");
            }
        });
    }

    public object GetHealthSnapshot()
    {
        string modelDir = _vits.ResolveModelDirectory();
        return new
        {
            ok = true,
            service = "Elvi.SpeechSuite",
            modelReady = VitsSpeechEngine.IsModelReady(modelDir),
            modelLoaded = _vits.IsLoaded,
            speakerId = _config.Vits.SpeakerId,
            speakerName = _vits.GetSpeakerName(_config.Vits.SpeakerId),
            isSpeaking = IsSpeaking,
            queuedCount = Volatile.Read(ref _queuedCount),
            audioOutputDevices = GetOutputDeviceCount(),
            lastSpeakTime = _lastSpeakTime?.ToString("yyyy-MM-dd HH:mm:ss")
        };
    }

    public string GetStatusText()
    {
        string modelDir = _vits.ResolveModelDirectory();
        bool ready = VitsSpeechEngine.IsModelReady(modelDir);
        string speakerName = _vits.GetSpeakerName(_config.Vits.SpeakerId);
        int cacheFiles = 0;
        string cacheDir = ElviLayout.ResolveTempDir(ElviLayout.FindElviHome(), Path.Combine(_baseDir, "Storage", "cache"), "SpeechCache");
        if (Directory.Exists(cacheDir))
            cacheFiles = Directory.GetFiles(cacheDir, "vits_onnx_*.wav").Length;

        StringBuilder sb = new();
        sb.AppendLine("=== Elvi.SpeechSuite 独立语音服务状态 ===");
        sb.AppendLine($"- 模型目录: {modelDir} (就绪={ready}, 已加载={_vits.IsLoaded})");
        sb.AppendLine($"- 当前说话人: {_config.Vits.SpeakerId} ({speakerName}) | 总说话人数: {_vits.NumSpeakers}");
        sb.AppendLine($"- VITS 参数: NoiseScale={_config.Vits.NoiseScale:F2} | NoiseScaleW={_config.Vits.NoiseScaleW:F2} | LengthScale={_config.Vits.LengthScale:F2}");
        sb.AppendLine($"- 播放参数: TrimSilence={_config.Audio.TrimSilence} | Threshold={_config.Audio.SilenceThreshold:F3} | Volume={_config.Audio.Volume:F2} | 设备数={GetOutputDeviceCount()}");
        sb.AppendLine($"- 扬声器默认防护: RespectHeadphoneGuardByDefault={_config.RespectHeadphoneGuardByDefault} (BlackBox={_config.BlackBoxUrl})");
        sb.AppendLine($"- 运行状态: IsSpeaking={IsSpeaking} | 排队中={Volatile.Read(ref _queuedCount)} | WAV缓存数={cacheFiles}");
        if (!string.IsNullOrEmpty(_lastText))
            sb.AppendLine($"- 最近播报 ({_lastSpeakTime:HH:mm:ss}): {(_lastText.Length > 40 ? _lastText[..40] + "..." : _lastText)}");
        return sb.ToString().TrimEnd();
    }

    public async Task<string> SpeakAsync(
        string text,
        bool wait = false,
        int? speakerId = null,
        float? noiseScale = null,
        float? noiseScaleW = null,
        float? lengthScale = null,
        bool playAudio = true,
        string? outputWavPath = null,
        bool? respectHeadphoneGuard = null,
        CancellationToken cancellationToken = default,
        string? preset = null)
    {
        text = (text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text))
            return "朗读文本不能为空。";

        (float? effLengthScale, float? effNoiseScale, float volumeScale, string presetLabel) =
            ResolvePreset(_config, preset, lengthScale, noiseScale);

        bool checkGuard = respectHeadphoneGuard ?? _config.RespectHeadphoneGuardByDefault;
        if (playAudio && checkGuard)
        {
            (bool isSpeakerOut, string endpointDesc) = await CheckSpeakerOutputGuardAsync(cancellationToken);
            if (isSpeakerOut)
            {
                if (!string.IsNullOrWhiteSpace(outputWavPath))
                {
                    string synthOnly = await SynthesizeToFileAsync(
                        text, speakerId, effNoiseScale, noiseScaleW, effLengthScale, outputWavPath, cancellationToken);
                    return $"[已触发外放护栏：当前音频设备为 {endpointDesc}，跳过公放仅导出文件]\n{synthOnly}";
                }
                return $"[已拦截外放播报] 检测到当前音频端点为外放 ({endpointDesc})，已保护环境静默；如需强制播报请传 respectHeadphoneGuard=false。";
            }
        }

        if (!playAudio)
        {
            return await SynthesizeToFileAsync(
                text, speakerId, effNoiseScale, noiseScaleW, effLengthScale, outputWavPath, cancellationToken);
        }

        if (GetOutputDeviceCount() <= 0)
            return "当前本机未检测到可用音频输出设备，无法播放语音（可用 speech_synthesize 仅导出 WAV）。";

        if (string.IsNullOrWhiteSpace(outputWavPath))
        {
            List<string> clauses = SplitIntoClauses(text);
            if (clauses.Count >= 2)
            {
                return await SpeakClausesPipelineAsync(
                    text, clauses, wait, speakerId, effNoiseScale, noiseScaleW, effLengthScale, cancellationToken, volumeScale, presetLabel);
            }
        }

        CancellationToken lifetimeToken = _lifetimeCts.Token;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);

        // 提前触发合成任务，与前一语音播放并行流水线
        Task<VitsSynthesisResult> synthTask = _vits.SynthesizeAsync(
            text, speakerId, effNoiseScale, noiseScaleW, effLengthScale, linked.Token);

        Task prevPlay;
        CancellationTokenSource myPlayCts;
        lock (_stateLock)
        {
            prevPlay = _playAudioTask;
            _playbackCts ??= CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            myPlayCts = _playbackCts;
        }

        Interlocked.Increment(ref _queuedCount);
        try
        {
            if (!prevPlay.IsCompleted)
            {
                try
                {
                    await prevPlay;
                }
                catch (OperationCanceledException)
                {
                    linked.Cancel();
                    _ = synthTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    return "语音播报已被打断。";
                }
            }

            VitsSynthesisResult synth = await synthTask;
            if (!string.IsNullOrWhiteSpace(outputWavPath))
                ExportTrimmedOrRawWav(synth.WavPath, outputWavPath);

            Task playTask;
            lock (_stateLock)
            {
                if (_playbackCts == null || _playbackCts.IsCancellationRequested)
                    _playbackCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                myPlayCts = _playbackCts;
                playTask = PlayBufferedAudioAsync(synth.WavPath, myPlayCts.Token, volumeScale);
                _playAudioTask = playTask;
                _lastText = text;
                _lastWavPath = synth.WavPath;
                _lastSpeakTime = DateTime.Now;
            }

            if (wait)
                await playTask;

            return $"已{(wait ? "播报完成" : "开始播报")} ({synth.SpeakerId}:{synth.SpeakerName}{presetLabel}, 时长={synth.DurationSeconds:F2}s, 缓存={synth.FromCache}): {(text.Length > 36 ? text[..36] + "..." : text)}";
        }
        finally
        {
            Interlocked.Decrement(ref _queuedCount);
        }
    }

    public static (float? LengthScale, float? NoiseScale, float VolumeScale, string Label) ResolvePreset(
        SpeechSuiteConfig cfg, string? preset, float? lengthScale, float? noiseScale)
    {
        string p = (preset ?? "normal").Trim().ToLowerInvariant();
        return p switch
        {
            "soft_night" or "night" or "soft" => (
                lengthScale ?? Math.Clamp(cfg.Vits.LengthScale * 1.12f, 0.2f, 3.0f),
                noiseScale,
                0.65f,
                ", 预设=soft_night"),
            "brisk" or "fast" or "happy" => (
                lengthScale ?? Math.Clamp(cfg.Vits.LengthScale * 0.90f, 0.2f, 3.0f),
                noiseScale ?? Math.Clamp(cfg.Vits.NoiseScale * 1.05f, 0.0f, 2.0f),
                1.0f,
                ", 预设=brisk"),
            _ => (lengthScale, noiseScale, 1.0f, "")
        };
    }

    private async Task<string> SpeakClausesPipelineAsync(
        string fullText,
        List<string> clauses,
        bool wait,
        int? speakerId,
        float? noiseScale,
        float? noiseScaleW,
        float? lengthScale,
        CancellationToken cancellationToken,
        float volumeScale = 1.0f,
        string presetLabel = "")
    {
        CancellationToken lifetimeToken = _lifetimeCts.Token;
        CancellationTokenSource myPlayCts;
        Task prevPlay;
        lock (_stateLock)
        {
            prevPlay = _playAudioTask;
            if (_playbackCts == null || _playbackCts.IsCancellationRequested)
                _playbackCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            myPlayCts = _playbackCts;
        }

        using CancellationTokenSource firstSynthCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, myPlayCts.Token);
        // 立刻开始合成第 1 句，与上一条播放并行
        Task<VitsSynthesisResult> firstSynthTask = _vits.SynthesizeAsync(
            clauses[0], speakerId, noiseScale, noiseScaleW, lengthScale, firstSynthCts.Token);

        Interlocked.Increment(ref _queuedCount);
        bool ownershipTransferred = false;
        try
        {
            if (!prevPlay.IsCompleted)
            {
                try
                {
                    await prevPlay;
                }
                catch (OperationCanceledException)
                {
                    firstSynthCts.Cancel();
                    ObserveFault(firstSynthTask);
                    return "语音播报已被打断。";
                }
            }

            VitsSynthesisResult firstSynth = await firstSynthTask;
            CancellationToken playToken = myPlayCts.Token;
            if (playToken.IsCancellationRequested)
                return "语音播报已被打断。";

            Task chainTask = RunClauseChainAsync(
                clauses, firstSynth, speakerId, noiseScale, noiseScaleW, lengthScale, playToken, volumeScale);

            lock (_stateLock)
            {
                _playAudioTask = chainTask;
                _lastText = fullText;
                _lastWavPath = firstSynth.WavPath;
                _lastSpeakTime = DateTime.Now;
            }
            ownershipTransferred = true;

            if (wait)
                await chainTask;

            return $"已{(wait ? "分句流式播报完成" : "开始分句流式播报")} ({firstSynth.SpeakerId}:{firstSynth.SpeakerName}{presetLabel}, 共 {clauses.Count} 句, 首句={firstSynth.DurationSeconds:F2}s, 首句缓存={firstSynth.FromCache}): {(fullText.Length > 36 ? fullText[..36] + "..." : fullText)}";
        }
        catch (OperationCanceledException)
        {
            return "语音播报已被打断。";
        }
        finally
        {
            if (!ownershipTransferred)
                Interlocked.Decrement(ref _queuedCount);
        }
    }

    private async Task RunClauseChainAsync(
        List<string> clauses,
        VitsSynthesisResult firstSynth,
        int? speakerId,
        float? noiseScale,
        float? noiseScaleW,
        float? lengthScale,
        CancellationToken playToken,
        float volumeScale = 1.0f)
    {
        try
        {
            VitsSynthesisResult current = firstSynth;
            for (int i = 0; i < clauses.Count; i++)
            {
                if (playToken.IsCancellationRequested)
                    break;

                // 最多只预合成 ahead 1 句，避免多句并发推理抢占当前句首音 CPU
                Task<VitsSynthesisResult>? nextSynthTask = null;
                if (i + 1 < clauses.Count)
                {
                    nextSynthTask = _vits.SynthesizeAsync(
                        clauses[i + 1], speakerId, noiseScale, noiseScaleW, lengthScale, playToken);
                }

                try
                {
                    await PlayBufferedAudioAsync(current.WavPath, playToken, volumeScale);
                }
                catch (OperationCanceledException)
                {
                    if (nextSynthTask != null) ObserveFault(nextSynthTask);
                    break;
                }

                if (nextSynthTask != null)
                {
                    try
                    {
                        current = await nextSynthTask;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    lock (_stateLock)
                    {
                        _lastWavPath = current.WavPath;
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _queuedCount);
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>
    /// 分句流水线切分：短文本（<=24字）不切；长文本优先在标点处切分，首句控制在 8~24 字实现更快开口，后续句 12~42 字保持韵律。
    /// </summary>
    public static List<string> SplitIntoClauses(string text, int minClauseChars = 8, int maxFirstClauseChars = 24, int maxClauseChars = 42)
    {
        string normalized = (text ?? "").Trim();
        if (normalized.Length == 0)
            return [];
        if (normalized.Length <= maxFirstClauseChars)
            return [normalized];

        List<string> rawSegments = [];
        StringBuilder cur = new();
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c == '\r')
                continue;
            if (c == '\n')
            {
                if (cur.Length > 0)
                {
                    rawSegments.Add(cur.ToString().Trim());
                    cur.Clear();
                }
                continue;
            }

            cur.Append(c);
            bool isStrong = c is '。' or '！' or '？' or '；' or '!' or '?' or ';';
            bool isWeak = c is '，' or '、' or ',';
            bool isPeriod = c == '.' && !(i > 0 && i + 1 < normalized.Length && char.IsDigit(normalized[i - 1]) && char.IsDigit(normalized[i + 1]));
            if (isStrong || isWeak || isPeriod)
            {
                string seg = cur.ToString().Trim();
                if (seg.Length > 0)
                    rawSegments.Add(seg);
                cur.Clear();
            }
        }
        if (cur.Length > 0)
        {
            string tail = cur.ToString().Trim();
            if (tail.Length > 0)
                rawSegments.Add(tail);
        }

        if (rawSegments.Count <= 1)
            return [normalized];

        List<string> merged = [];
        StringBuilder buf = new();
        for (int i = 0; i < rawSegments.Count; i++)
        {
            string seg = rawSegments[i];
            bool isFirstTarget = merged.Count == 0;
            int softMax = isFirstTarget ? maxFirstClauseChars : maxClauseChars;

            if (buf.Length > 0 && buf.Length + seg.Length > softMax)
            {
                merged.Add(buf.ToString().Trim());
                buf.Clear();
                isFirstTarget = merged.Count == 0;
            }

            buf.Append(seg);
            char last = seg[^1];
            bool strongEnd = last is '。' or '！' or '？' or '；' or '!' or '?' or ';' or '.';
            int minLen = isFirstTarget ? minClauseChars : Math.Max(minClauseChars, 12);
            if ((strongEnd && buf.Length >= minLen) || (isFirstTarget && buf.Length >= minLen && i + 1 < rawSegments.Count && buf.Length + rawSegments[i + 1].Length > maxFirstClauseChars))
            {
                merged.Add(buf.ToString().Trim());
                buf.Clear();
            }
        }
        if (buf.Length > 0)
        {
            string tail = buf.ToString().Trim();
            if (merged.Count > 0 && CountSpeakableChars(tail) < 4)
                merged[^1] += tail;
            else
                merged.Add(tail);
        }

        // 清理纯标点碎片
        List<string> finalList = [];
        foreach (string item in merged)
        {
            if (CountSpeakableChars(item) == 0)
            {
                if (finalList.Count > 0)
                    finalList[^1] += item;
            }
            else
            {
                finalList.Add(item);
            }
        }

        return finalList.Count == 0 ? [normalized] : finalList;
    }

    private static int CountSpeakableChars(string s)
    {
        int count = 0;
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c) || c > 0x2E80)
                count++;
        }
        return count;
    }

    public async Task<string> SynthesizeToFileAsync(
        string text,
        int? speakerId = null,
        float? noiseScale = null,
        float? noiseScaleW = null,
        float? lengthScale = null,
        string? outputWavPath = null,
        CancellationToken cancellationToken = default)
    {
        text = (text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text))
            return "合成文本不能为空。";

        VitsSynthesisResult synth = await _vits.SynthesizeAsync(
            text, speakerId, noiseScale, noiseScaleW, lengthScale, cancellationToken);

        string finalPath = synth.WavPath;
        if (!string.IsNullOrWhiteSpace(outputWavPath))
        {
            finalPath = Path.GetFullPath(outputWavPath);
            ExportTrimmedOrRawWav(synth.WavPath, finalPath);
        }
        else if (_config.Audio.TrimSilence)
        {
            string trimmedDir = ElviLayout.ResolveTempDir(ElviLayout.FindElviHome(), Path.Combine(_baseDir, "Storage", "exports"), "SpeechExports");
            Directory.CreateDirectory(trimmedDir);
            finalPath = Path.Combine(trimmedDir, Path.GetFileName(synth.WavPath));
            ExportTrimmedOrRawWav(synth.WavPath, finalPath);
        }

        return $"语音合成完成: {finalPath} (说话人={synth.SpeakerId}:{synth.SpeakerName}, 时长={synth.DurationSeconds:F2}s, 缓存={synth.FromCache})";
    }

    public string Stop()
    {
        CancellationTokenSource? oldCts;
        lock (_stateLock)
        {
            oldCts = _playbackCts;
            _playbackCts = null;
        }
        oldCts?.Cancel();
        oldCts?.Dispose();
        return "已发送语音停止与队列清空信号。";
    }

    public string ListSpeakers(string? keyword = null, int page = 1, int pageSize = 25)
    {
        IReadOnlyList<SpeakerEntry> all = _vits.GetSpeakers();
        if (all.Count == 0)
            return "未找到 speakers_list.txt，模型目录中暂无说话人清单。";

        IEnumerable<SpeakerEntry> query = all;
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string kw = keyword.Trim();
            query = all.Where(s =>
                s.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                s.Id.ToString().Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        List<SpeakerEntry> matched = query.ToList();
        pageSize = Math.Clamp(pageSize, 1, 100);
        int totalPages = Math.Max(1, (int)Math.Ceiling(matched.Count / (double)pageSize));
        page = Math.Clamp(page, 1, totalPages);
        List<SpeakerEntry> slice = matched.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        StringBuilder sb = new();
        sb.AppendLine($"=== VITS 说话人列表 (第 {page}/{totalPages} 页，匹配 {matched.Count} 个，当前={_config.Vits.SpeakerId}:{_vits.GetSpeakerName(_config.Vits.SpeakerId)}) ===");
        foreach (SpeakerEntry s in slice)
            sb.AppendLine($"- {s.Id}: {s.Name}");
        return sb.ToString().TrimEnd();
    }

    public string Configure(Dictionary<string, JsonElement> args)
    {
        static bool TryInt(Dictionary<string, JsonElement> a, string k, out int v)
        {
            v = 0;
            if (!a.TryGetValue(k, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return false;
            return el.ValueKind == JsonValueKind.Number ? el.TryGetInt32(out v) : int.TryParse(el.GetString(), out v);
        }
        static bool TryFloat(Dictionary<string, JsonElement> a, string k, out float v)
        {
            v = 0;
            if (!a.TryGetValue(k, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return false;
            return el.ValueKind == JsonValueKind.Number ? el.TryGetSingle(out v) : float.TryParse(el.GetString(), out v);
        }
        static bool TryBool(Dictionary<string, JsonElement> a, string k, out bool v)
        {
            v = false;
            if (!a.TryGetValue(k, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return false;
            if (el.ValueKind == JsonValueKind.True) { v = true; return true; }
            if (el.ValueKind == JsonValueKind.False) { v = false; return true; }
            return bool.TryParse(el.GetString(), out v);
        }

        if (TryInt(args, "speakerId", out int sid))
        {
            if (sid < 0 || (_vits.NumSpeakers > 0 && sid >= _vits.NumSpeakers))
                return $"speakerId 超出范围（应为 0–{Math.Max(0, _vits.NumSpeakers - 1)}）。";
            _config.Vits.SpeakerId = sid;
        }
        if (TryFloat(args, "noiseScale", out float ns))
            _config.Vits.NoiseScale = Math.Max(0f, ns);
        if (TryFloat(args, "noiseScaleW", out float nsw))
            _config.Vits.NoiseScaleW = Math.Max(0f, nsw);
        if (TryFloat(args, "lengthScale", out float ls))
            _config.Vits.LengthScale = Math.Clamp(ls, 0.2f, 3.0f);
        if (TryFloat(args, "volume", out float vol))
            _config.Audio.Volume = Math.Clamp(vol, 0f, 1.5f);
        if (TryBool(args, "trimSilence", out bool trim))
            _config.Audio.TrimSilence = trim;
        if (TryFloat(args, "silenceThreshold", out float th))
            _config.Audio.SilenceThreshold = Math.Clamp(th, 0f, 0.2f);
        if (TryBool(args, "respectHeadphoneGuardByDefault", out bool guard))
            _config.RespectHeadphoneGuardByDefault = guard;

        SpeechSuiteConfig.Save(_configPath, _config);
        return GetStatusText();
    }

    private void ExportTrimmedOrRawWav(string sourceWav, string destWav)
    {
        string? dir = Path.GetDirectoryName(destWav);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (!_config.Audio.TrimSilence && Math.Abs(_config.Audio.Volume - 1.0f) <= 0.001f)
        {
            File.Copy(sourceWav, destWav, overwrite: true);
            return;
        }

        using AudioFileReader reader = new(sourceWav);
        SpeechSilenceTrimmer trimmer = new(
            reader,
            _config.Audio.SilenceThreshold,
            _config.Audio.Volume,
            _config.Audio.TrimSilence);

        string temp = destWav + $".{Guid.NewGuid():N}.tmp";
        try
        {
            WaveFileWriter.CreateWaveFile16(temp, trimmer);
            File.Move(temp, destWav, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private async Task PlayBufferedAudioAsync(string filePath, CancellationToken cancellationToken, float volumeScale = 1.0f)
    {
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using AudioFileReader reader = new(filePath);
        float effectiveVolume = Math.Clamp(_config.Audio.Volume * volumeScale, 0f, 1.5f);
        SpeechSilenceTrimmer trimmer = new(
            reader,
            _config.Audio.SilenceThreshold,
            effectiveVolume,
            _config.Audio.TrimSilence);

        if (trimmer.SampleCount == 0)
            return;

        float[] pcm16k = trimmer.GetMono16KPcm();
        using WaveOutEvent speaker = new();
        speaker.Init(trimmer);
        speaker.PlaybackStopped += (_, e) =>
        {
            _ = NotifyPetMouthAsync(false, null);
            if (e.Exception != null) tcs.TrySetException(e.Exception);
            else tcs.TrySetResult();
        };
        speaker.Play();
        _ = NotifyPetMouthAsync(true, pcm16k);

        await using CancellationTokenRegistration reg = cancellationToken.Register(() =>
        {
            try { speaker.Stop(); } catch { }
            _ = NotifyPetMouthAsync(false, null);
            tcs.TrySetCanceled(cancellationToken);
        });

        try
        {
            await tcs.Task;
        }
        finally
        {
            _ = NotifyPetMouthAsync(false, null);
        }
    }

    private async Task NotifyPetMouthAsync(bool on, float[]? pcm16k)
    {
        if (string.IsNullOrWhiteSpace(_config.PetSuiteUrl))
            return;

        try
        {
            float[]? envelope = ComputeMouthEnvelope(on, pcm16k);
            if (on && (envelope == null || envelope.Length == 0))
                return;

            await _http.PostAsJsonAsync(
                $"{_config.PetSuiteUrl.TrimEnd('/')}/api/mouth-envelope",
                new
                {
                    on,
                    envelope,
                    windowMs = 40,
                    startAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
        }
        catch { }
    }

    public static float[]? ComputeMouthEnvelope(bool on, float[]? pcm16k, int windowMs = 40)
    {
        if (!on || pcm16k is not { Length: > 0 })
            return null;
        int step = Math.Max(1, 16000 * windowMs / 1000);
        int count = (pcm16k.Length + step - 1) / step;
        float[] envelope = new float[count];
        for (int i = 0; i < count; i++)
        {
            int start = i * step;
            int end = Math.Min(pcm16k.Length, start + step);
            double sum = 0;
            for (int j = start; j < end; j++)
                sum += (double)pcm16k[j] * pcm16k[j];
            double rms = Math.Sqrt(sum / (end - start));
            envelope[i] = (float)Math.Min(1.0, Math.Sqrt(rms) * 2.2);
        }
        return envelope;
    }

    private static readonly System.Text.RegularExpressions.Regex UnresolvedPlaceholderRegex =
        new(@"%\d", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string NormalizeEndpointName(string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint)) return string.Empty;
        string cleaned = endpoint.Replace("\r", "").Replace("\n", "").Trim();
        if (cleaned.Length == 0) return string.Empty;
        return System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ");
    }

    public static bool IsSafeHeadphoneEndpoint(string? endpoint, out string normalized, out string reason)
    {
        normalized = NormalizeEndpointName(endpoint);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            reason = "empty";
            return false;
        }
        if (normalized.Contains('\uFFFD') || UnresolvedPlaceholderRegex.IsMatch(normalized) || normalized.Any(char.IsControl))
        {
            reason = "corrupted_or_placeholder";
            return false;
        }
        if (IsSpeakerDeviceName(normalized))
        {
            reason = "speaker_or_unsafe";
            return false;
        }
        var paren = System.Text.RegularExpressions.Regex.Match(normalized, @"[（(]([^）)]*)[）)]");
        if (paren.Success)
        {
            string inner = paren.Groups[1].Value.Trim();
            if (inner.Length < 2 || inner.Contains('%') || inner.Contains('?') || !inner.Any(c => char.IsLetter(c) || c > 0x2E80))
            {
                reason = "suspicious_headphone_label";
                return false;
            }
        }
        reason = "ok";
        return true;
    }

    public static bool IsSpeakerDeviceName(string? endpoint)
    {
        string normalized = NormalizeEndpointName(endpoint);
        if (string.IsNullOrWhiteSpace(normalized))
            return true;
        if (normalized.Contains('\uFFFD') || UnresolvedPlaceholderRegex.IsMatch(normalized) || normalized.Any(char.IsControl))
            return true;
        bool isNamedSpeaker =
            normalized.Contains("小爱", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("音箱", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("音响", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("喇叭", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("扬声器", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("显示器", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("monitor", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("hdmi", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("displayport", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("speaker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("soundbar", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("homepod", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("soundlink", StringComparison.OrdinalIgnoreCase);
        return isNamedSpeaker;
    }

    private async Task<(bool isSpeakerOut, string endpointDesc)> CheckSpeakerOutputGuardAsync(CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await _http.GetAsync(
                $"{_config.BlackBoxUrl.TrimEnd('/')}/health",
                ct);
            if (!resp.IsSuccessStatusCode)
                return (true, "BlackBox未响应(护栏保守拦截)");

            string body = await resp.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            string rawEndpoint = root.TryGetProperty("audioDevice", out JsonElement ad) ? (ad.GetString() ?? "未知") : "未知";
            bool audioIsHeadphone = root.TryGetProperty("audioIsHeadphone", out JsonElement ih) && ih.ValueKind == JsonValueKind.True;
            bool isSafe = IsSafeHeadphoneEndpoint(rawEndpoint, out string endpoint, out string reason);
            if (string.IsNullOrWhiteSpace(endpoint)) endpoint = "未知";

            bool blocked = !audioIsHeadphone || !isSafe;
            if (blocked && reason is "corrupted_or_placeholder" or "suspicious_headphone_label")
                _logger.LogWarning("SpeechSuite 耳机护栏 fail-closed 拦截异常端点: {Endpoint} reason={Reason}", endpoint, reason);
            return (blocked, reason is "corrupted_or_placeholder" or "suspicious_headphone_label" ? $"{endpoint} ({reason})" : endpoint);
        }
        catch
        {
            return (true, "未连接BlackBox(护栏保守拦截)");
        }
    }

    private static int GetOutputDeviceCount()
    {
        try { return WaveOut.DeviceCount; }
        catch { return 0; }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { await _lifetimeCts.CancelAsync(); } catch { }
        _lifetimeCts.Dispose();
        _http.Dispose();
        await _vits.DisposeAsync();
    }
}
