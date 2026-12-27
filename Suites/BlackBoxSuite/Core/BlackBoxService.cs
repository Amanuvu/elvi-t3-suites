using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elvi.BlackBoxSuite.Config;
using Elvi.Common;
using Microsoft.Extensions.Logging;

namespace Elvi.BlackBoxSuite.Core;

public sealed record BlackBoxEventInboxItem(
    long Sequence,
    string Type,
    string DispatchMode,
    string Content,
    DateTime Timestamp);

public sealed class BlackBoxService : IAsyncDisposable
{
    private const int MaxRulesPerRole = 30;
    private static readonly HashSet<string> TriggerTextSignals = new(StringComparer.OrdinalIgnoreCase)
    {
        "ForegroundApp", "ForegroundTitle", "AudioProcess", "MediaTitle",
        "ClipboardText", "LastFileName", "LastFileExt"
    };

    private readonly string _configPath;
    private readonly ILogger _logger;
    private readonly object _cfgLock = new();
    private readonly ConcurrentQueue<BlackBoxEventInboxItem> _inbox = new();
    private readonly HttpClient _pushHttp = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly DsVisionClient _dsVision = new();
    private readonly BlackBoxFaceRecognizer _faceRecognizer;

    private BlackBoxEngine? _engine;
    private bool _awaySilenced;
    private long _eventSeq;
    private long _lastListenerPollTicks;

    public BlackBoxSuiteHostConfig HostConfig { get; }
    public BlackBoxConfig Cfg => HostConfig.BlackBox;
    public int InboxCount => _inbox.Count;
    public event Action<BlackBoxEventInboxItem>? EventEmitted;

    public bool IsListenerActive
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastListenerPollTicks);
            if (ticks <= 0) return false;
            return (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds <= 15;
        }
    }

    public BlackBoxService(BlackBoxSuiteHostConfig config, string configPath, ILogger logger)
    {
        HostConfig = config;
        _configPath = configPath;
        _logger = logger;
        _faceRecognizer = new BlackBoxFaceRecognizer(BlackBoxStorage.EffectiveStorageDir);
    }

    public void Start()
    {
        BlackBoxEngine.OnActiveNotificationTyped += OnActiveNotifyTyped;
        BlackBoxEngine.OnCustomTriggerDispatch += OnCustomTriggerDispatch;
        _engine = BlackBoxEngine.Acquire(HostConfig.BlackBox);
        _ = _dsVision.WarmUpAsync();
    }

    public ValueTask DisposeAsync()
    {
        BlackBoxEngine.OnActiveNotificationTyped -= OnActiveNotifyTyped;
        BlackBoxEngine.OnCustomTriggerDispatch -= OnCustomTriggerDispatch;
        if (_engine != null)
        {
            BlackBoxEngine.Release();
            _engine = null;
        }
        _pushHttp.Dispose();
        _faceRecognizer.Dispose();
        return ValueTask.CompletedTask;
    }

    public void TouchListenerActivity()
        => Interlocked.Exchange(ref _lastListenerPollTicks, DateTime.UtcNow.Ticks);

    // ==================== 主动通知与跨套件总线转发 ====================

    private bool CheckAwaySilence()
    {
        try
        {
            BlackBoxCameraMonitor? cam = _engine?.CameraMonitor;
            if (cam == null || !cam.Available) return false;

            double absent = cam.AbsentSeconds();
            int silenceSec = Math.Clamp(Cfg.AwaySilenceSeconds, 10, 600);
            int resumeSec = Math.Clamp(Cfg.AwayResumeSeconds, 1, 60);

            if (absent >= silenceSec) _awaySilenced = true;
            else if (absent <= resumeSec) _awaySilenced = false;
            return _awaySilenced;
        }
        catch { return false; }
    }

    private void OnActiveNotifyTyped(string prompt, string mode, BlackBoxNotificationType type)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;

        bool allowed = type switch
        {
            BlackBoxNotificationType.RageShake => Cfg.EnableRageShakeNotifyPrompt,
            BlackBoxNotificationType.Return => Cfg.EnableReturnNotifyPrompt,
            BlackBoxNotificationType.Idle => Cfg.EnableIdleNotifyPrompt,
            BlackBoxNotificationType.AudioEndpoint => Cfg.EnableAudioEndpointNotifyPrompt,
            BlackBoxNotificationType.Device => Cfg.DeviceNotifyPrompt,
            BlackBoxNotificationType.AppOpen => Cfg.EnableAppOpenNotifyPrompt,
            BlackBoxNotificationType.KeyWatch => Cfg.EnableKeyWatchNotifyPrompt,
            BlackBoxNotificationType.ContinuousWork => Cfg.EnableContinuousWorkNotifyPrompt,
            BlackBoxNotificationType.SeatedIdle => Cfg.EnableSeatedIdleNotify,
            BlackBoxNotificationType.LateNight => Cfg.EnableLateNightNotifyPrompt,
            BlackBoxNotificationType.Custom => Cfg.EnableCustomTriggerNotifyPrompt,
            _ => true
        };
        if (!allowed) return;
        if (Cfg.EnableAwaySilence && CheckAwaySilence()) return;

        if (type == BlackBoxNotificationType.Return)
        {
            if (Cfg.EnableReturnPreVerify)
            {
                _ = Task.Run(() => HandleReturnPreVerifyAndForwardAsync(prompt, mode));
                return;
            }
            _ = Task.Run(async () =>
            {
                if (await ShouldSuppressReturnForRecentChatAsync()) return;
                _engine?.ConfirmReturnDispatched(DateTime.Now);
                EnqueueAndForward("Return", mode, FormatReturnDurationPrefix(prompt, Cfg.ReturnLongAwayLabelMinutes));
            });
            return;
        }

        EnqueueAndForward(type.ToString(), mode, prompt);
    }

    private async Task<bool> ShouldSuppressReturnForRecentChatAsync()
    {
        int suppressMins = Math.Max(0, Cfg.ReturnRecentChatSuppressMinutes);
        if (suppressMins <= 0 || string.IsNullOrWhiteSpace(HostConfig.QQSuiteUrl))
            return false;

        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(400));
            string raw = await _pushHttp.GetStringAsync($"{HostConfig.QQSuiteUrl.TrimEnd('/')}/health", cts.Token);
            JsonNode? node = JsonNode.Parse(raw);
            long outMs = node?["lastOwnerOutboundAtMs"]?.GetValue<long>() ?? 0;
            long inMs = node?["lastOwnerInboundAtMs"]?.GetValue<long>() ?? 0;
            long latestMs = Math.Max(outMs, inMs);
            if (latestMs <= 0) return false;

            double ageMins = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - latestMs) / 60000.0;
            if (ageMins >= 0 && ageMins <= suppressMins)
            {
                _logger.LogInformation("Return 已静默跳过：距上次主人 QQ 互动仅 {Age:F1}m (<= {Win}m)，不刷新冷却且跳过 on-return",
                    ageMins, suppressMins);
                return true;
            }
        }
        catch { /* fail-open */ }
        return false;
    }

    public static string FormatReturnDurationPrefix(string prompt, int longAwayMinutes)
    {
        int thresh = Math.Max(5, longAwayMinutes);
        var m = System.Text.RegularExpressions.Regex.Match(prompt ?? "", @"离开\s*(\d+)\s*分钟");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int mins))
            return prompt ?? "";
        string tag = mins >= thresh ? $"[长离 · {mins}m]" : $"[短离 · {mins}m]";
        return $"{tag} {prompt}";
    }

    private async Task HandleReturnPreVerifyAndForwardAsync(string prompt, string mode)
    {
        if (await ShouldSuppressReturnForRecentChatAsync())
            return;

        _engine?.ConfirmReturnDispatched(DateTime.Now);
        string prefixedPrompt = FormatReturnDurationPrefix(prompt, Cfg.ReturnLongAwayLabelMinutes);
        string enriched = prefixedPrompt;
        try
        {
            string foreground = _engine?.CurrentForegroundApp ?? "";
            CameraCaptureInfo? info = BlackBoxCameraCapture.Capture(
                Cfg, BlackBoxStorage.Instance.StorageDir, foreground, out string? error);

            if (info == null)
            {
                enriched = $"{prefixedPrompt}\n【归座预检失败】抓拍失败：{error ?? "未知原因"}（请酌情补拍兜底）";
            }
            else
            {
                CameraCaptureItem? item = BlackBoxStorage.Instance.AddCameraCapture(info, "归座预检");
                string idLabel = item != null ? $"#{item.Id}" : "(未入库)";
                FaceVerifyResult fv = _faceRecognizer.VerifyFile(info.Path, Cfg.ReturnFaceThreshold);

                if (fv.ModelAvailable && fv.HasTemplates && !fv.HasFace)
                {
                    enriched = $"{prefixedPrompt}\n【归座预检·未见人脸】抓拍 {idLabel} | 路径: {info.Path} | YuNet 未检测到人脸 ({fv.ElapsedMs:F0}ms) | 若疑为遮挡或俯身可再补拍";
                }
                else if (fv.ModelAvailable && fv.HasTemplates && fv.HasFace && fv.IsOwner)
                {
                    enriched = $"{prefixedPrompt}\n【归座预检·本人】抓拍 {idLabel} | 路径: {info.Path} | SFace 相似度={fv.Score:F3} (均值 {fv.MeanScore:F3}，模板 {fv.BestTemplate}) | 耗时 {fv.ElapsedMs:F0}ms | 已确认本人，无需再调抓拍工具";
                }
                else
                {
                    string sfaceNote = fv.ModelAvailable && fv.HasTemplates
                        ? $"SFace 未达阈值(score={fv.Score:F3}<{Cfg.ReturnFaceThreshold:F2}, {fv.ElapsedMs:F0}ms)"
                        : $"SFace 不可用({fv.Error ?? "未初始化"})";

                    DsVisionConfig dsCfg = _dsVision.GetConfig();
                    DsVisionResult vr = await _dsVision.DescribeImageAsync(
                        info.Path,
                        Cfg.ReturnDsPrompt,
                        maxChars: 30,
                        maxDimensionOverride: dsCfg.CameraMaxDimension,
                        jpegQualityOverride: dsCfg.CameraJpegQuality,
                        maxTokensOverride: Cfg.ReturnDsMaxTokens,
                        timeoutSecondsOverride: Cfg.ReturnDsTimeoutSeconds);

                    if (vr.Ok)
                    {
                        enriched = $"{prefixedPrompt}\n【归座预检·DS兜底】抓拍 {idLabel} | 路径: {info.Path} | {sfaceNote} | DS({vr.ElapsedSeconds:F2}s, {vr.PromptTokens}+{vr.CompletionTokens} tok): {vr.Text}";
                    }
                    else
                    {
                        enriched = $"{prefixedPrompt}\n【归座预检·DS兜底失败】抓拍 {idLabel} | 路径: {info.Path} | {sfaceNote} | {vr.Error ?? "失败"}（请酌情 read_file 或补拍）";
                    }
                }
            }
        }
        catch (Exception ex)
        {
            enriched = $"{prefixedPrompt}\n【归座预检异常】{ex.Message}（请酌情补拍兜底）";
        }

        EnqueueAndForward("Return", mode, enriched);
    }

    public string EnrollOwnerFace(IEnumerable<string> paths, bool reset = false, double threshold = 0)
    {
        double th = threshold > 0 ? threshold : Cfg.ReturnFaceThreshold;
        _faceRecognizer.EnrollFromFiles(paths, reset, th, out string summary);
        return summary;
    }

    public string ResetOwnerFace() => _faceRecognizer.ResetTemplates();

    public string VerifyOwnerFace(string path)
    {
        FaceVerifyResult fv = _faceRecognizer.VerifyFile(path, Cfg.ReturnFaceThreshold);
        return $"path={path} | model={fv.ModelAvailable} | templates={fv.HasTemplates} | hasFace={fv.HasFace} | faces={fv.FaceCount} | isOwner={fv.IsOwner} | score={fv.Score:F4} | mean={fv.MeanScore:F4} | best={fv.BestTemplate} | elapsed={fv.ElapsedMs:F1}ms | err={fv.Error}";
    }

    private void OnCustomTriggerDispatch(string roleName, string prompt, string mode)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        if (!string.Equals(HostConfig.RoleName, roleName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(TriggerRuleStore.SanitizeRoleName(HostConfig.RoleName), TriggerRuleStore.SanitizeRoleName(roleName), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!Cfg.EnableCustomTriggerNotifyPrompt) return;
        if (Cfg.EnableAwaySilence && CheckAwaySilence()) return;

        EnqueueAndForward("CustomTrigger", mode, prompt);
    }

    private void EnqueueAndForward(string type, string mode, string content)
    {
        BlackBoxEventInboxItem item = new(
            Interlocked.Increment(ref _eventSeq),
            type,
            string.IsNullOrWhiteSpace(mode) ? "Poke" : mode,
            content,
            DateTime.Now);

        _inbox.Enqueue(item);
        int max = Math.Max(20, HostConfig.EventInboxMaxSize);
        while (_inbox.Count > max)
            _inbox.TryDequeue(out _);

        EventEmitted?.Invoke(item);
        _ = ForwardProactiveAsync(item);
    }

    private async Task ForwardProactiveAsync(BlackBoxEventInboxItem item)
    {
        string priority = item.DispatchMode.Equals("Chat", StringComparison.OrdinalIgnoreCase) ? "P1" : "P2";
        bool hubListening = false;

        if (HostConfig.ForwardToEventHub && !string.IsNullOrWhiteSpace(HostConfig.EventHubUrl))
        {
            try
            {
                Uri hubUri = new(HostConfig.EventHubUrl);
                string healthUrl = $"{hubUri.Scheme}://{hubUri.Authority}/health";
                using (HttpResponseMessage hResp = await _pushHttp.GetAsync(healthUrl))
                {
                    if (hResp.IsSuccessStatusCode)
                    {
                        JsonNode? node = JsonNode.Parse(await hResp.Content.ReadAsStringAsync());
                        hubListening = node?["listenerActive"]?.GetValue<bool>() ?? false;
                    }
                }

                await _pushHttp.PostAsJsonAsync(HostConfig.EventHubUrl, new
                {
                    source = "blackbox",
                    kind = item.Type,
                    priority,
                    title = $"黑盒感知({item.Type})",
                    content = item.Content,
                    directQQ = false
                });

                if (item.Type.Equals("Return", StringComparison.OrdinalIgnoreCase))
                {
                    string onReturnUrl = $"{hubUri.Scheme}://{hubUri.Authority}/api/autonomy/on-return";
                    _ = Task.Run(async () =>
                    {
                        try { await _pushHttp.PostAsJsonAsync(onReturnUrl, new { }); }
                        catch { }
                    });
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(HostConfig.WebhookUrl))
        {
            try { await _pushHttp.PostAsJsonAsync(HostConfig.WebhookUrl, item); }
            catch (Exception ex) { _logger.LogWarning(ex, "BlackBoxSuite 推送 Webhook 失败"); }
        }

        bool shouldQQ = HostConfig.DirectPushQQMode switch
        {
            "all" => true,
            "offline" => !IsListenerActive && !hubListening,
            _ => false
        };
        if (shouldQQ && !string.IsNullOrWhiteSpace(HostConfig.QQSuiteUrl) && HostConfig.DirectPushOwnerId > 0)
        {
            try
            {
                await _pushHttp.PostAsJsonAsync($"{HostConfig.QQSuiteUrl}/api/invoke", new
                {
                    Tool = "QChat",
                    Args = new
                    {
                        type = "private",
                        targetId = HostConfig.DirectPushOwnerId,
                        message = item.Content
                    }
                });
            }
            catch (Exception ex) { _logger.LogWarning(ex, "BlackBoxSuite 直推 QQ 失败"); }
        }
    }

    public List<BlackBoxEventInboxItem> PollEvents(int maxCount = 20, bool consume = true)
    {
        maxCount = Math.Clamp(maxCount, 1, 200);
        if (!consume) return _inbox.TakeLast(maxCount).ToList();

        List<BlackBoxEventInboxItem> taken = [];
        while (taken.Count < maxCount && _inbox.TryDequeue(out BlackBoxEventInboxItem? item))
            taken.Add(item);
        return taken;
    }

    public string PollEventsJson(int maxCount = 20, bool consume = true)
    {
        List<BlackBoxEventInboxItem> events = PollEvents(maxCount, consume);
        if (events.Count == 0) return "当前黑盒事件收件箱没有新推送。";
        return JsonSerializer.Serialize(events, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public async Task<bool> WaitForEventAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        TouchListenerActivity();
        if (!_inbox.IsEmpty) return true;

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(BlackBoxEventInboxItem _) => tcs.TrySetResult(true);

        EventEmitted += Handler;
        try
        {
            if (!_inbox.IsEmpty) return true;
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => tcs.TrySetResult(false));
            return await tcs.Task;
        }
        finally
        {
            EventEmitted -= Handler;
            TouchListenerActivity();
        }
    }

    // ==================== 6 项核心查询工具（兼容替换 elvi-bridge） ====================

    public string QueryCurrentActivity(string section = "全部")
    {
        BlackBoxEngine? engine = _engine ?? BlackBoxEngine.Instance;
        if (engine == null)
            return "全息感知黑盒引擎（BlackBoxEngine）尚未就绪。";

        string sec = (section ?? "").Trim().ToLowerInvariant();
        bool wantAll = sec.Length == 0 || sec.Contains("全部") || sec.Contains("all");
        bool wantFocus = wantAll || sec.Contains("焦点") || sec.Contains("focus") || sec.Contains("foreground");
        bool wantInput = wantAll || sec.Contains("输入") || sec.Contains("input");
        bool wantIdle = wantAll || sec.Contains("空闲") || sec.Contains("idle");
        bool wantAudio = wantAll || sec.Contains("音频") || sec.Contains("audio");
        bool wantDevice = wantAll || sec.Contains("外设") || sec.Contains("device");
        bool wantClip = wantAll || sec.Contains("剪贴板") || sec.Contains("clip") || sec.Contains("capture");
        bool wantCam = wantAll || sec.Contains("摄像头") || sec.Contains("camera") || sec.Contains("在座");

        if (!wantFocus && !wantInput && !wantIdle && !wantAudio && !wantDevice && !wantClip && !wantCam)
        {
            return $"无法识别的板块「{section}」。可选板块：全部、焦点(foreground)、输入(input)、空闲(idle)、音频(audio)、外设(device)、剪贴板(capture)、摄像头(camera)；支持逗号组合如 焦点,输入。";
        }

        StringBuilder sb = new();
        sb.AppendLine("=== 当前系统实时行为切片 (BlackBox) ===");

        if (wantFocus)
        {
            double dwell = engine.CurrentForegroundDwellSeconds;
            string dwellStr = dwell < 60 ? $"{dwell:F0}秒" : $"{dwell / 60:F1}分钟";
            sb.AppendLine($"- 当前前台应用: {engine.CurrentForegroundApp}");
            sb.AppendLine($"- 当前驻留时长: {dwellStr}");
            sb.AppendLine($"- 同屏伴读窗口: {engine.CurrentCoReadingSummary}");
        }

        if (wantInput)
        {
            sb.AppendLine($"- 键盘当前分钟敲击: {engine.CurrentMinuteKeystrokes} 次 (退格: {engine.CurrentMinuteBackspaces} 次)");
            sb.AppendLine($"- 鼠标滚轮当前翻页: {engine.CurrentMinuteWheelClicks} 次 (滚动强度: {engine.CurrentMinuteWheelDelta})");
            sb.AppendLine($"- 鼠标动力学体征: {engine.CurrentMouseKinematicsSummary}");
        }

        if (wantIdle)
        {
            sb.AppendLine($"- 系统物理空闲状态: {engine.CurrentIdleStatusSummary}");
        }

        if (wantCam)
        {
            BlackBoxCameraMonitor? cam = engine.CameraMonitor;
            if (cam != null && cam.Available)
            {
                sb.AppendLine($"- 摄像头视觉在座检测: 可用 | 人脸在座={cam.HasFace}(人数={cam.FaceCount}) | 偏航={cam.Yaw:F2} 俯仰={cam.Pitch:F2} | 距离上次见到人: {cam.AbsentSeconds():F1} 秒");
            }
            else
            {
                sb.AppendLine($"- 摄像头视觉在座检测: {(Cfg.EnableCameraSense ? "已启用但摄像头不可用" : "未开启（可通过 black_box_configure enableCamera=true 动态开启）")}");
            }

            List<CameraCaptureItem> recentShots = BlackBoxStorage.Instance.RecentCameraCaptures(3);
            if (recentShots.Count == 0)
            {
                sb.AppendLine("- 最近抓拍: 无（需要时用 black_box_camera_capture 抓一张）");
            }
            else
            {
                sb.AppendLine($"- 最近抓拍: 共 {recentShots.Count} 张最近记录，最新一张 {recentShots[0].Time:MM-dd HH:mm:ss}（{recentShots[0].SizeText} {recentShots[0].BytesText} 亮度 {recentShots[0].MeanLuma:F1}）");
                foreach (CameraCaptureItem shot in recentShots)
                    sb.AppendLine($"    #{shot.Id} {shot.Time:yyyy-MM-dd HH:mm:ss} {shot.SizeText} {shot.BytesText} 亮度={shot.MeanLuma:F1} {(string.IsNullOrWhiteSpace(shot.Note) ? "" : "备注=" + shot.Note)} 路径={shot.Path}");
            }
        }

        if (wantAudio)
        {
            sb.AppendLine($"- 声卡音频状态: {(engine.IsAudioPlaying ? "正在发声" : "静音中")} (主峰值: {engine.CurrentAudioPeak:F2} | 发声进程: {engine.ActiveAudioProcessesSummary})");
            sb.AppendLine($"- 默认音频输出端点: {(string.IsNullOrEmpty(engine.CurrentAudioDeviceFriendlyName) ? "检测中..." : engine.CurrentAudioDeviceFriendlyName)}");
            sb.AppendLine($"- 正在播放媒体: {(string.IsNullOrEmpty(engine.CurrentMediaTitle) ? "无媒体标题" : engine.CurrentMediaTitle)}");
        }

        if (wantDevice)
        {
            sb.AppendLine($"- 已连接蓝牙外设: {engine.ConnectedBluetoothDevicesSummary}");
        }

        if (wantClip)
        {
            sb.AppendLine($"- 最近剪贴板文本: {engine.CurrentLastClipboardSummary}");
            sb.AppendLine($"- 最近视觉闪存截图: {engine.CurrentLastScreenshotSummary}");
            sb.AppendLine($"- 最近文件落盘/保存: {engine.CurrentLastFilePulseSummary}");
        }

        return sb.ToString().TrimEnd();
    }

    public string QueryClipboardHistory(int page = 1, int pageSize = 10, string category = "All", string keyword = "")
    {
        var (items, totalMatches, totalPages) = BlackBoxStorage.Instance.QueryClipboard(page, pageSize, category, keyword);
        if (items.Count == 0)
            return $"未找到匹配的剪贴板或截图闪存记录（category={category}, keyword={keyword}）。";

        StringBuilder sb = new();
        sb.AppendLine($"=== 剪贴板与视觉闪存库 (第 {page}/{totalPages} 页，匹配共 {totalMatches} 条) ===");
        foreach (ClipboardItem item in items)
            sb.AppendLine(item.ToString());
        if (page < totalPages)
            sb.AppendLine($"--- 提示：更早历史请传 page={page + 1} ---");
        return sb.ToString().TrimEnd();
    }

    public string GetClipboardDetail(int id)
    {
        ClipboardItem? item = BlackBoxStorage.Instance.GetClipboardById(id);
        if (item == null)
            return $"未找到编号为 #{id} 的剪贴板记录。";

        StringBuilder sb = new();
        sb.AppendLine($"=== 剪贴板/闪存记录详情 [#{item.Id}] ===");
        sb.AppendLine($"- 记录时间: {item.Time:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 智能分类: [{item.Category}]");
        if (!string.IsNullOrEmpty(item.SourceContext))
            sb.AppendLine($"- 捕获窗口上下文: {item.SourceContext}");
        if (item.Category.Equals("Image", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"- 图像体积: {item.Length} KB");
            sb.AppendLine($"- 本地图像路径: {item.ImagePath}");
        }
        else
        {
            sb.AppendLine($"- 文本字数: {item.Length} 字符");
            sb.AppendLine("--- 原始正文内容 ---");
            sb.AppendLine(item.Content);
        }
        return sb.ToString().TrimEnd();
    }

    public string QueryDailyFocus(string date = "today")
    {
        (_engine ?? BlackBoxEngine.Instance)?.FlushCurrentActiveWindowSegment();
        DailyFocusProfile? profile = BlackBoxStorage.Instance.GetDailyProfile(date, Cfg.ProfileIgnoreProcesses);
        if (profile == null)
            return $"未找到日期 [{date}] 的专注画像记录。";

        StringBuilder sb = new();
        sb.AppendLine($"=== 每日应用与专注画像 [{profile.Date}] ===");
        sb.AppendLine($"- 全天有效活跃时长: {BlackBoxEvent.FormatDuration(profile.TotalActiveSeconds)}");
        sb.AppendLine($"- 全屏沉浸专注时长: {BlackBoxEvent.FormatDuration(profile.TotalFullscreenSeconds)} (专注沉浸率: {profile.FullscreenRatio * 100:F1}%)");
        sb.AppendLine($"- 同屏伴读累计时长: {BlackBoxEvent.FormatDuration(profile.TotalCoReadSeconds)}");
        sb.AppendLine($"- 工作区保存产出(Ctrl+S): {profile.FileSavePulseCount} 次 | 新落盘文件: {profile.NewDownloadFileCount} 个");
        if (profile.FirstActiveTime != DateTime.MinValue)
            sb.AppendLine($"- 作息活跃时段: {profile.FirstActiveTime:HH:mm:ss} ~ {profile.LastActiveTime:HH:mm:ss}");
        if (profile.RecentLandedFiles is { Count: > 0 })
            sb.AppendLine($"- 当日新落盘文件: {string.Join(", ", profile.RecentLandedFiles.TakeLast(10))}");

        if (profile.Apps.Count > 0)
        {
            sb.AppendLine("--- 软件使用、全屏与同屏伴读明细排行 ---");
            int rank = 1;
            foreach (DailyAppUsage app in profile.Apps.Values.OrderByDescending(a => a.TotalActiveSeconds + a.CoReadSeconds))
            {
                string fullStr = app.FullscreenSeconds > 0 ? $" (全屏: {BlackBoxEvent.FormatDuration(app.FullscreenSeconds)}, {app.FullscreenRatio * 100:F0}%)" : "";
                string coReadStr = app.CoReadSeconds > 0 ? $" [同屏伴读: {BlackBoxEvent.FormatDuration(app.CoReadSeconds)}]" : "";
                string titleStr = !string.IsNullOrEmpty(app.LastWindowTitle) ? $" | 标题: {app.LastWindowTitle}" : "";
                sb.AppendLine($"{rank++}. [{app.ProcessName}]: 主焦点 {BlackBoxEvent.FormatDuration(app.TotalActiveSeconds)}{fullStr}{coReadStr}, 会话: {app.SessionCount}次{titleStr}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public string QueryFocusTrend(int days = 7)
    {
        days = Math.Clamp(days, 1, 60);
        List<DailyFocusProfile> list = BlackBoxStorage.Instance.GetRecentDailyProfiles(days);
        if (list.Count == 0)
            return $"暂无最近 {days} 天的每日专注画像记录。";

        StringBuilder sb = new();
        sb.AppendLine($"=== 最近 {list.Count} 天专注与产出趋势 ===");
        foreach (DailyFocusProfile p in list)
        {
            sb.AppendLine($"[{p.Date}] 活跃: {BlackBoxEvent.FormatDuration(p.TotalActiveSeconds),-8} | 全屏: {BlackBoxEvent.FormatDuration(p.TotalFullscreenSeconds),-8} | 伴读: {BlackBoxEvent.FormatDuration(p.TotalCoReadSeconds),-8} | Ctrl+S: {p.FileSavePulseCount}次 | 新文件: {p.NewDownloadFileCount}个");
        }
        return sb.ToString().TrimEnd();
    }

    public string QueryTimeline(int minutes = 60, string category = "All")
    {
        List<BlackBoxEvent> events = BlackBoxStorage.Instance.QueryTransientEvents(minutes, category);
        if (events.Count == 0)
            return $"过去 {minutes} 分钟内无匹配的瞬态黑盒事件（分类: {category}）。";

        StringBuilder sb = new();
        sb.AppendLine($"=== 近期瞬态行为时间线 (过去 {minutes} 分钟，分类: {category}，共 {events.Count} 条) ===");
        foreach (BlackBoxEvent ev in events)
            sb.AppendLine(ev.ToString());
        return sb.ToString().TrimEnd();
    }

    // ==================== 状态、配置与自定义触发规则 ====================

    public string GetStatusText()
    {
        BlackBoxEngine? engine = _engine ?? BlackBoxEngine.Instance;
        BlackBoxCameraMonitor? cam = engine?.CameraMonitor;
        int roleRules = engine?.GetRoleRules(HostConfig.RoleName).Count ?? TriggerRuleStore.LoadRole(HostConfig.RoleName).Count;

        StringBuilder sb = new();
        sb.AppendLine("=== Elvi.BlackBoxSuite 全息感知黑盒状态 ===");
        sb.AppendLine($"- 存储目录: {BlackBoxStorage.EffectiveStorageDir}");
        sb.AppendLine($"- 绑定角色规则域: {HostConfig.RoleName} (自定义规则 {roleRules} 条)");
        sb.AppendLine($"- 感知维度: 窗口={Cfg.EnableWindowTimeline}(伴读={Cfg.EnableCoReadingWatch}) | 键盘={Cfg.EnableKeyboardWatch} | 滚轮={Cfg.EnableMouseWheelWatch} | 鼠标动力学={Cfg.EnableMouseKinematicsWatch} | 空闲={Cfg.EnableIdleWatch} | 声卡={Cfg.EnableAudioWatch} | 媒体={Cfg.EnableMediaWatch} | 外设={Cfg.EnableDeviceWatch}");
        sb.AppendLine($"- 记忆与脉搏: 剪贴板={Cfg.EnableClipboardWatch}(脱敏={Cfg.ClipboardFilterSensitive}) | 截图闪存={Cfg.EnableScreenshotFlashWatch} | 每日画像={Cfg.EnableDailyFocusProfile} | 文件脉搏={Cfg.EnableFilePulseWatch}({Cfg.WatchedDirectoriesCsv})");
        sb.AppendLine($"- 摄像头 YuNet 在座感知: {(Cfg.EnableCameraSense ? $"开 (可用={cam?.Available ?? false}, 在座={cam?.HasFace ?? false}, AwaySilence={Cfg.EnableAwaySilence})" : "关 (按需可通过 black_box_configure enableCamera=true 开启)")}");
        sb.AppendLine($"- 主动事件开关: 归座={Cfg.EnableReturnNotifyPrompt} | 离席={Cfg.EnableIdleNotifyPrompt} | 耳机={Cfg.EnableAudioEndpointNotifyPrompt} | 甩鼠={Cfg.EnableRageShakeNotifyPrompt} | 应用切入={Cfg.EnableAppOpenNotifyPrompt} | 按键监测={Cfg.EnableKeyWatchNotifyPrompt} | 久坐={Cfg.EnableContinuousWorkNotifyPrompt} | 深夜={Cfg.EnableLateNightNotifyPrompt} | 在座静止={Cfg.EnableSeatedIdleNotify} | 自定义规则={Cfg.EnableCustomTriggerNotifyPrompt}");
        sb.AppendLine($"- 跨套件触达: EventHub={(HostConfig.ForwardToEventHub ? HostConfig.EventHubUrl : "关")} | QQ直推={HostConfig.DirectPushQQMode} | 收件箱未读={InboxCount}");
        return sb.ToString().TrimEnd();
    }

    public object GetHealthSnapshot()
    {
        BlackBoxEngine? engine = _engine ?? BlackBoxEngine.Instance;
        BlackBoxCameraMonitor? cam = engine?.CameraMonitor;
        string audioDevice = DeviceDetectorNative.NormalizeAudioEndpointName(engine?.CurrentAudioDeviceFriendlyName);
        bool audioIsHeadphone = DeviceDetectorNative.EvaluateHeadphoneDevice(audioDevice, out audioDevice, out string audioReason);
        if (audioReason is "corrupted_or_placeholder" or "suspicious_headphone_label")
            _logger.LogWarning("BlackBox 音频端点 fail-closed 拦截: device={Device} reason={Reason}", audioDevice, audioReason);
        return new
        {
            ok = true,
            service = "Elvi.BlackBoxSuite",
            inboxEvents = InboxCount,
            roleName = HostConfig.RoleName,
            foregroundApp = engine?.CurrentForegroundApp ?? "",
            isFullscreen = engine?.CurrentForegroundIsFullscreen ?? false,
            idleSeconds = Math.Round(engine?.CurrentIdleSeconds ?? 0, 1),
            cameraEnabled = Cfg.EnableCameraSense,
            cameraAvailable = cam?.Available ?? false,
            cameraHasFace = cam?.HasFace ?? false,
            cameraFrameAvailable = BlackBoxCameraMonitor.IsFrameAvailable,
            audioDevice,
            audioIsHeadphone,
            awaySilenced = _awaySilenced,
            listenerActive = IsListenerActive
        };
    }

    public byte[]? TryGetCameraFrameJpeg(int quality = 85)
    {
        if (!Cfg.EnableCameraSense || _engine?.CameraMonitor is not { Available: true })
            return null;
        return BlackBoxCameraMonitor.GetLatestFrameJpeg(quality);
    }

    #region 摄像头抓拍（融合进黑盒，长期保留）

    /// <summary>抓一张照片并归档进黑盒相机库，返回路径、元数据及可选 DS 无思考识图结果。</summary>
    public Task<string> CaptureCameraAsync(string note = "", bool? withDsVision = null, bool skipVisionIfEmpty = false, CancellationToken ct = default)
        => CaptureCameraInternalAsync(note, withDsVision, skipVisionIfEmpty, ct);

    /// <summary>抓一张照片并归档进黑盒相机库，返回路径与元数据（同步兼容入口）。</summary>
    public string CaptureCamera(string note = "")
        => CaptureCameraInternalAsync(note, withDsVision: false, skipVisionIfEmpty: false, CancellationToken.None).GetAwaiter().GetResult();

    private async Task<string> CaptureCameraInternalAsync(string note, bool? withDsVision, bool skipVisionIfEmpty, CancellationToken ct)
    {
        string foreground = _engine?.CurrentForegroundApp ?? "";
        CameraCaptureInfo? info = BlackBoxCameraCapture.Capture(
            Cfg, BlackBoxStorage.Instance.StorageDir, foreground, out string? error);

        if (info == null)
            return $"抓拍失败：{error ?? "未知原因"}";

        CameraCaptureItem? item = BlackBoxStorage.Instance.AddCameraCapture(info, note);
        if (item == null)
            return $"照片已生成但入库失败：{info.Path}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"已抓拍并归档 #{item.Id}");
        sb.AppendLine($"- 路径: {info.Path}");
        string lumaPart = info.MeanLuma >= 0 ? $" | 平均亮度: {info.MeanLuma:F1}" : "";
        sb.AppendLine($"- 分辨率: {info.Width}x{info.Height} | 大小: {item.BytesText}{lumaPart}");
        sb.AppendLine($"- 来源: {(info.Source == "live-buffer" ? "复用常驻在座感知帧（未额外占用设备）" : $"按需开设备抓拍，尝试 {info.Attempts} 次")}");
        sb.AppendLine($"- 当时前台: {(string.IsNullOrWhiteSpace(info.Foreground) ? "未知" : info.Foreground)}");
        if (!string.IsNullOrWhiteSpace(note)) sb.AppendLine($"- 备注: {note}");
        if (!Cfg.CameraCaptureKeepForever)
            sb.AppendLine("- 提示: 当前未开启「抓拍长期保留」，但本工具不会自动删除，需要时用 black_box_camera_prune");

        bool hasFace = _engine?.CameraMonitor is not { Available: true } cam || cam.HasFace;
        if (_faceRecognizer.GetTemplateCount() > 0)
        {
            FaceVerifyResult fv = _faceRecognizer.VerifyFile(info.Path, Cfg.ReturnFaceThreshold);
            if (fv.ModelAvailable && fv.HasTemplates && fv.HasFace)
                sb.AppendLine($"- SFace: {(fv.IsOwner ? "本人" : "未达阈值")} (score={fv.Score:F3}, mean={fv.MeanScore:F3}, {fv.ElapsedMs:F0}ms, 模板={fv.BestTemplate})");
            else if (fv.ModelAvailable && fv.HasTemplates && !fv.HasFace)
                sb.AppendLine($"- SFace: 未检测到人脸 ({fv.ElapsedMs:F0}ms)");
        }
        bool useDs = withDsVision ?? _dsVision.IsEnabled;
        if (useDs && skipVisionIfEmpty && Cfg.EnableCameraSense && !hasFace)
        {
            sb.AppendLine("- 【短路】YuNet 未检测到人脸在座，已跳过 DS 识图（省 ~2s）");
        }
        else if (useDs)
        {
            DsVisionConfig dsCfg = _dsVision.GetConfig();
            DsVisionResult vision = await _dsVision.DescribeImageAsync(
                info.Path,
                string.IsNullOrWhiteSpace(note) ? null : note,
                maxChars: 100,
                maxDimensionOverride: dsCfg.CameraMaxDimension,
                jpegQualityOverride: dsCfg.CameraJpegQuality,
                cancellationToken: ct);
            sb.AppendLine(vision.FormatReport());
            if (vision.Ok)
                sb.AppendLine("- 以上描述已由 DS 无思考识图生成（如需核对原图细节再 read_file 上述路径）");
        }
        else
        {
            sb.AppendLine("- 需要我描述画面内容的话，直接把上面路径读进来即可");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>按日期或关键词翻相机历史。</summary>
    public string QueryCameraHistory(string date = "", string keyword = "", int page = 1, int pageSize = 10)
    {
        var (items, total, totalPages) = BlackBoxStorage.Instance.QueryCameraCaptures(date, keyword, page, pageSize);
        var sb = new System.Text.StringBuilder();
        string scope = string.IsNullOrWhiteSpace(date) ? "全部日期" : date;
        sb.AppendLine($"=== 黑盒相机历史（{scope}{(string.IsNullOrWhiteSpace(keyword) ? "" : " 关键词=" + keyword)}）第 {page}/{totalPages} 页，共 {total} 条 ===");

        if (items.Count == 0)
        {
            sb.AppendLine("- 没有符合条件的抓拍记录");
            return sb.ToString().TrimEnd();
        }

        foreach (CameraCaptureItem item in items)
        {
            string lumaHist = item.MeanLuma >= 0 ? $" | 亮度 {item.MeanLuma:F1}" : "";
            sb.AppendLine($"#{item.Id} {item.Time:yyyy-MM-dd HH:mm:ss} | {item.SizeText} {item.BytesText}{lumaHist} | 来源 {item.Source}");
            if (!string.IsNullOrWhiteSpace(item.Note)) sb.AppendLine($"    备注: {item.Note}");
            if (!string.IsNullOrWhiteSpace(item.Foreground)) sb.AppendLine($"    前台: {item.Foreground}");
            sb.AppendLine($"    路径: {(string.IsNullOrWhiteSpace(item.Path) ? "(图片已清理，仅存元数据)" : item.Path)}");
        }

        if (page < totalPages) sb.AppendLine($"(还有 {total - page * pageSize} 条，可用 page={page + 1} 继续翻页)");
        return sb.ToString().TrimEnd();
    }

    /// <summary>清理抓拍图片。date 留空或 all 表示全部；keepMetadataOnly 为真只删图留记录。</summary>
    public string PruneCameraHistory(string date = "", bool keepMetadataOnly = false)
    {
        int removed = BlackBoxStorage.Instance.PruneCameraCaptures(date, keepMetadataOnly);
        if (removed < 0) return "日期格式无法识别，请用 today / yesterday / yyyy-MM-dd，或者留空表示全部";
        string scope = string.IsNullOrWhiteSpace(date) || date.Equals("all", StringComparison.OrdinalIgnoreCase) ? "全部" : date;
        return keepMetadataOnly
            ? $"已删除 {scope} 的 {removed} 张图片文件，索引记录保留（路径字段已清空）"
            : $"已删除 {scope} 的 {removed} 张图片文件与对应索引记录";
    }

    #endregion

    public string Configure(Dictionary<string, JsonElement> args)
    {
        static bool? OptBool(Dictionary<string, JsonElement> a, string k)
            => a.TryGetValue(k, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;
        static int? OptInt(Dictionary<string, JsonElement> a, string k)
            => a.TryGetValue(k, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;
        static double? OptDbl(Dictionary<string, JsonElement> a, string k)
            => a.TryGetValue(k, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v) ? v : null;
        static string? OptStr(Dictionary<string, JsonElement> a, string k)
            => a.TryGetValue(k, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        lock (_cfgLock)
        {
            if (OptBool(args, "enableWindow") is { } ew) Cfg.EnableWindowTimeline = ew;
            if (OptInt(args, "dwellSeconds") is { } ds) Cfg.WindowDwellThresholdSeconds = Math.Max(1, ds);
            if (OptBool(args, "enableCoRead") is { } ecr) Cfg.EnableCoReadingWatch = ecr;
            if (OptDbl(args, "coReadRatio") is { } crr) Cfg.CoReadingUnoccludedRatio = Math.Clamp(crr, 0.25, 0.95);
            if (OptBool(args, "enableKeyboard") is { } ek) Cfg.EnableKeyboardWatch = ek;
            if (OptInt(args, "keyboardSliceSeconds") is { } kss) Cfg.KeyboardSliceSeconds = Math.Max(10, kss);
            if (OptBool(args, "enableMouseWheel") is { } emw) Cfg.EnableMouseWheelWatch = emw;
            if (OptInt(args, "mouseWheelSliceSeconds") is { } mwss) Cfg.MouseWheelSliceSeconds = Math.Max(10, mwss);
            if (OptInt(args, "mouseWheelIntense") is { } mwi) Cfg.MouseWheelIntenseThreshold = Math.Max(5, mwi);
            if (OptBool(args, "mouseWheelAntiIdle") is { } mwai) Cfg.EnableMouseWheelAntiIdle = mwai;
            if (OptBool(args, "enableMouseKinematics") is { } emk) Cfg.EnableMouseKinematicsWatch = emk;
            if (OptInt(args, "rageShakeThreshold") is { } rst) Cfg.RageShakeReversalThreshold = Math.Max(3, rst);
            if (OptBool(args, "enableIdle") is { } ei) Cfg.EnableIdleWatch = ei;
            if (OptInt(args, "idleSeconds") is { } ids) Cfg.IdleThresholdSeconds = Math.Max(30, ids);
            if (OptInt(args, "fullscreenIdleSeconds") is { } fids) Cfg.FullscreenIdleThresholdSeconds = Math.Max(60, fids);
            if (OptBool(args, "audioAntiIdle") is { } aai) Cfg.EnableAudioAntiIdle = aai;
            if (OptBool(args, "lockWatch") is { } lw) Cfg.EnableSessionLockWatch = lw;
            if (OptBool(args, "suspendWatch") is { } sw) Cfg.EnablePowerSuspendWatch = sw;
            if (OptBool(args, "enableAudio") is { } ea) Cfg.EnableAudioWatch = ea;
            if (OptInt(args, "audioFilterSeconds") is { } afs) Cfg.AudioFilterDurationSeconds = Math.Max(1, afs);
            if (OptBool(args, "enableMedia") is { } em) Cfg.EnableMediaWatch = em;
            if (OptBool(args, "enableDevice") is { } ed) Cfg.EnableDeviceWatch = ed;
            if (OptBool(args, "deviceNotify") is { } dn) Cfg.DeviceNotifyPrompt = dn;
            if (OptBool(args, "audioEndpointNotify") is { } aen) Cfg.EnableAudioEndpointNotifyPrompt = aen;
            if (OptBool(args, "enableReturnNotify") is { } ern) Cfg.EnableReturnNotifyPrompt = ern;
            if (OptBool(args, "enableIdleNotify") is { } ein) Cfg.EnableIdleNotifyPrompt = ein;
            if (OptBool(args, "rageShakeNotify") is { } rsn) Cfg.EnableRageShakeNotifyPrompt = rsn;
            if (OptBool(args, "enableAppOpenNotify") is { } eaon) Cfg.EnableAppOpenNotifyPrompt = eaon;
            if (OptStr(args, "watchedAppsCsv") is { } wac) Cfg.WatchedAppsCsv = wac;
            if (OptBool(args, "enableKeyWatchNotify") is { } ekwn) Cfg.EnableKeyWatchNotifyPrompt = ekwn;
            if (OptStr(args, "watchedKeysSpec") is { } wks) Cfg.WatchedKeysSpec = wks;
            if (OptBool(args, "enableContinuousWorkNotify") is { } ecwn) Cfg.EnableContinuousWorkNotifyPrompt = ecwn;
            if (OptInt(args, "continuousWorkMinutes") is { } cwm) Cfg.ContinuousWorkThresholdMinutes = Math.Max(5, cwm);
            if (OptBool(args, "enableLateNightNotify") is { } elnn) Cfg.EnableLateNightNotifyPrompt = elnn;
            if (OptStr(args, "lateNightTime") is { } lnt) Cfg.LateNightTriggerTime = lnt.Trim();
            if (OptBool(args, "deferWhenFullscreen") is { } dwf) Cfg.DeferNotifyWhenFullscreen = dwf;
            if (OptBool(args, "enableClipboard") is { } ec) Cfg.EnableClipboardWatch = ec;
            if (OptInt(args, "clipboardMinLen") is { } cml) Cfg.ClipboardMinLength = Math.Max(1, cml);
            if (OptBool(args, "clipboardFilterSensitive") is { } cfs) Cfg.ClipboardFilterSensitive = cfs;
            if (OptBool(args, "clipboardDedup") is { } cd) Cfg.ClipboardDedup = cd;
            if (OptBool(args, "enableScreenshotFlash") is { } esf) Cfg.EnableScreenshotFlashWatch = esf;
            if (OptInt(args, "screenshotQuality") is { } sq) Cfg.ScreenshotJpegQuality = Math.Clamp(sq, 10, 100);
            if (OptBool(args, "enableDailyProfile") is { } edp) Cfg.EnableDailyFocusProfile = edp;
            if (OptStr(args, "profileIgnoreProcesses") is { } pip) Cfg.ProfileIgnoreProcesses = pip;
            if (OptBool(args, "enableFilePulse") is { } efp) Cfg.EnableFilePulseWatch = efp;
            if (OptStr(args, "watchedDirsCsv") is { } wdc) Cfg.WatchedDirectoriesCsv = wdc;
            if (OptBool(args, "enableCamera") is { } ecam)
            {
                Cfg.EnableCameraSense = ecam;
                _engine?.RefreshCameraMonitor(); // 立刻生效，不用重启黑盒
            }
            if (OptInt(args, "cameraDeviceIndex") is { } cdi) Cfg.CameraDeviceIndex = Math.Max(0, cdi);
            if (OptInt(args, "cameraFps") is { } cfps) Cfg.CameraFps = Math.Clamp(cfps, 1, 10);
            if (OptDbl(args, "cameraFaceScore") is { } cfs2) Cfg.CameraFaceScoreThreshold = Math.Clamp(cfs2, 0.1, 0.99);
            if (OptDbl(args, "cameraYawThreshold") is { } cyt) Cfg.CameraYawThreshold = cyt;
            if (OptInt(args, "cameraLeaveGrace") is { } clg) Cfg.CameraLeaveGraceSeconds = Math.Max(0, clg);
            if (OptBool(args, "enableAwaySilence") is { } eas) Cfg.EnableAwaySilence = eas;
            if (OptInt(args, "awaySilenceSeconds") is { } ass) Cfg.AwaySilenceSeconds = Math.Clamp(ass, 10, 600);
            if (OptInt(args, "awayResumeSeconds") is { } ars) Cfg.AwayResumeSeconds = Math.Clamp(ars, 1, 60);
            if (OptBool(args, "enableSeatedIdleNotify") is { } esin) Cfg.EnableSeatedIdleNotify = esin;
            if (OptInt(args, "seatedIdleMinutes") is { } sim) Cfg.SeatedIdleMinutes = Math.Clamp(sim, 5, 180);

            if (OptBool(args, "forwardToEventHub") is { } feh) HostConfig.ForwardToEventHub = feh;
            if (OptStr(args, "eventHubUrl") is { } ehu) HostConfig.EventHubUrl = ehu;
            if (OptStr(args, "directPushQQMode") is { } dqqm) HostConfig.DirectPushQQMode = dqqm;
            if (OptStr(args, "roleName") is { } rn && !string.IsNullOrWhiteSpace(rn)) HostConfig.RoleName = rn.Trim();

            HostConfig.Save(_configPath);
        }

        _engine?.UpdateConfig(Cfg);
        _engine?.RefreshWatchersIfNeeded();
        return GetStatusText();
    }

    public static bool TryParseConditions(string text, out List<TriggerCondition> list, out string error)
    {
        list = [];
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "条件不能为空";
            return false;
        }

        string[] parts = text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in parts)
        {
            string part = raw.Trim();
            if (part.Length == 0) continue;

            double durationSeconds = 0;
            double graceSeconds = 0;
            Match dm = Regex.Match(part, @"\s+at\s+([0-9]+(?:\.[0-9]+)?)s(?:\s+grace\s+([0-9]+(?:\.[0-9]+)?)s)?$", RegexOptions.IgnoreCase);
            if (dm.Success)
            {
                double.TryParse(dm.Groups[1].Value, out durationSeconds);
                if (dm.Groups[2].Success) double.TryParse(dm.Groups[2].Value, out graceSeconds);
                part = part[..dm.Index].Trim();
                if (part.Length == 0) { error = "条件缺少主体：" + raw.Trim(); return false; }
                if (durationSeconds <= 0) { error = "持续时长必须大于零：" + raw.Trim(); return false; }
                if (graceSeconds <= 0) graceSeconds = 3;
            }

            string opText = "";
            string[] ops = [">=", "<=", "!=", "==", "包含", "contains", ">", "<"];
            int opIndex = -1;
            foreach (string op in ops)
            {
                opIndex = part.IndexOf(op, StringComparison.OrdinalIgnoreCase);
                if (opIndex > 0) { opText = op; break; }
            }
            if (opIndex <= 0) { error = "条件格式错误，缺少比较符：" + part; return false; }

            string signalText = part[..opIndex].Trim();
            string valueText = part[(opIndex + opText.Length)..].Trim();

            BlackBoxSignalRegistry.Entry? dynDef = null;
            TriggerSignal signal = default;
            bool isDynamic = false;
            if (!Enum.TryParse(signalText, true, out signal))
            {
                if (BlackBoxSignalRegistry.TryGet(signalText, out dynDef)) isDynamic = true;
                else { error = "未知信号：" + signalText + "。可先调用 black_box_list_signals 查看全部可用信号。"; return false; }
            }

            TriggerOperator op2 = opText.ToLowerInvariant() switch
            {
                ">=" => TriggerOperator.GreaterOrEqual,
                "<=" => TriggerOperator.LessOrEqual,
                "!=" => TriggerOperator.NotEqual,
                "==" => TriggerOperator.Equal,
                ">" => TriggerOperator.Greater,
                "<" => TriggerOperator.Less,
                "包含" or "contains" => TriggerOperator.Contains,
                _ => TriggerOperator.Equal
            };

            if (valueText.Length == 0) { error = "条件缺少比较值：" + part; return false; }

            TriggerCondition cond = new()
            {
                Signal = isDynamic ? dynDef!.Name : signal.ToString(),
                Operator = op2.ToString(),
                DurationSeconds = durationSeconds,
                GraceSeconds = durationSeconds > 0 ? graceSeconds : 0
            };

            bool treatAsText = isDynamic
                ? dynDef!.Kind == BlackBoxSignalRegistry.SignalKind.Text
                : TriggerTextSignals.Contains(signal.ToString());
            if (treatAsText)
            {
                cond.Value = 0;
                cond.TextValue = valueText;
            }
            else
            {
                if (op2 == TriggerOperator.Contains) { error = "包含运算符只能用于文本型信号：" + part; return false; }
                if (!double.TryParse(valueText, out double num)) { error = "数值型信号的值必须是数字：" + part; return false; }
                cond.Value = num;
                cond.TextValue = null;
            }
            list.Add(cond);
        }

        if (list.Count == 0) { error = "没有解析到任何有效条件"; return false; }
        return true;
    }

    public string AddTrigger(string name, string conditions, string prompt, string lifecycle = "Once",
        int maxTimes = 1, int cooldownSeconds = 300, int priority = 0, string dispatchMode = "Poke",
        int dailyMaxTimes = 0, bool dryRun = false, string? roleName = null)
    {
        BlackBoxEngine? engine = _engine ?? BlackBoxEngine.Instance;
        if (engine == null) return "小黑盒引擎尚未就绪。";

        string role = string.IsNullOrWhiteSpace(roleName) ? HostConfig.RoleName : roleName.Trim();
        if (!TryParseConditions(conditions, out List<TriggerCondition> condList, out string err))
            return "条件解析失败：" + err;
        if (string.IsNullOrWhiteSpace(prompt))
            return "播报提示词不能为空。";

        if (!Enum.TryParse(lifecycle, true, out TriggerLifecycle life))
            life = TriggerLifecycle.Once;

        TriggerRule rule = new()
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = string.IsNullOrWhiteSpace(name) ? "未命名规则" : name.Trim(),
            OwnerRole = role,
            Conditions = condList,
            Prompt = prompt,
            DispatchMode = string.IsNullOrWhiteSpace(dispatchMode) ? "Poke" : dispatchMode,
            Lifecycle = life.ToString(),
            MaxTimes = Math.Max(1, maxTimes),
            RemainingTimes = Math.Max(1, maxTimes),
            CooldownSeconds = Math.Max(0, cooldownSeconds),
            Priority = priority,
            Enabled = true,
            Paused = false,
            CreatedBy = "AI",
            CreatedAt = DateTime.Now,
            DailyMaxTimes = Math.Max(0, dailyMaxTimes)
        };

        if (dryRun)
        {
            DateTime now = DateTime.Now;
            TriggerSignalSnapshot snap = engine.CollectSnapshot(now);
            TriggerEvalResult res = engine.EvaluateRule(rule, snap, now, out string detail);
            return $"预演结果：{res}\n条件明细：{detail}\n当前快照：{BlackBoxEngine.SummarizeSnapshot(snap)}";
        }

        List<TriggerRule> rules = engine.GetRoleRules(role);
        if (rules.Count(r => r.Enabled) >= MaxRulesPerRole)
            return $"当前角色启用中的自定义规则已达上限 {MaxRulesPerRole} 条，请先清理旧规则。";

        rules.Add(rule);
        if (!engine.SetRoleRules(role, rules))
            return "规则落盘失败，请检查存储目录权限。";

        string dailyTip = rule.DailyMaxTimes > 0 ? $"，每日上限 {rule.DailyMaxTimes} 次" : "";
        return $"已创建规则 [{rule.Id}] {rule.Name} (域={role})，条件：{conditions}，生命周期：{life}{dailyTip}";
    }

    public string ListTriggers(string? roleName = null)
    {
        BlackBoxEngine? engine = _engine ?? BlackBoxEngine.Instance;
        string role = string.IsNullOrWhiteSpace(roleName) ? HostConfig.RoleName : roleName.Trim();
        List<TriggerRule> rules = engine?.GetRoleRules(role) ?? TriggerRuleStore.LoadRole(role);
        if (rules.Count == 0)
            return $"规则域 [{role}] 当前没有任何自定义触发规则。";

        StringBuilder sb = new();
        sb.AppendLine($"自定义触发规则 [{role}] 共 {rules.Count} 条：");
        foreach (TriggerRule r in rules)
        {
            string cond = string.Join(" 且 ", r.Conditions.Select(c =>
            {
                string opSym = c.Operator switch
                {
                    "Greater" => ">", "Less" => "<", "GreaterOrEqual" => ">=",
                    "LessOrEqual" => "<=", "Equal" => "==", "NotEqual" => "!=",
                    "Contains" => "包含", _ => c.Operator
                };
                string v = c.TextValue ?? c.Value.ToString("F0");
                return c.Signal + opSym + v + (c.DurationSeconds > 0 ? $" 持续 {c.DurationSeconds:F0} 秒" : "");
            }));
            sb.Append($"[{r.Id}] {r.Name} | 条件：{cond} | 周期：{r.Lifecycle}");
            if (r.Lifecycle.Equals("Count", StringComparison.OrdinalIgnoreCase))
                sb.Append($" 剩余 {r.RemainingTimes}/{r.MaxTimes}");
            sb.Append($" | 冷却 {r.CooldownSeconds} 秒 | 优先级 {r.Priority} | 已触发 {r.FireCount} 次");
            if (r.DailyMaxTimes > 0)
            {
                int todayCount = string.Equals(r.TodayDateKey, DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.Ordinal) ? r.TodayFireCount : 0;
                sb.Append($" | 今日 {todayCount}/{r.DailyMaxTimes}");
            }
            if (r.Paused) sb.Append(" | 已暂停");
            if (!r.Enabled) sb.Append(" | 已停用");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    public string RemoveTrigger(string id = "", bool all = false, string? roleName = null)
    {
        BlackBoxEngine? engine = _engine ?? BlackBoxEngine.Instance;
        string role = string.IsNullOrWhiteSpace(roleName) ? HostConfig.RoleName : roleName.Trim();
        List<TriggerRule> rules = engine?.GetRoleRules(role) ?? TriggerRuleStore.LoadRole(role);

        if (all)
        {
            if (rules.Count == 0) return $"规则域 [{role}] 没有可删除的规则。";
            int n = rules.Count;
            if (engine != null) engine.SetRoleRules(role, []);
            else TriggerRuleStore.SaveRole(role, []);
            return $"已清空 [{role}] 全部 {n} 条自定义触发规则。";
        }

        if (string.IsNullOrWhiteSpace(id))
            return "请提供要删除的规则编号，或将 all 设为 true 清空全部。";

        TriggerRule? target = rules.FirstOrDefault(r => string.Equals(r.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target == null)
            return $"未找到编号为 {id} 的规则。";

        rules.Remove(target);
        if (engine != null) engine.SetRoleRules(role, rules);
        else TriggerRuleStore.SaveRole(role, rules);
        return $"已删除规则 [{target.Id}] {target.Name}";
    }

    public static string ListSignals()
    {
        StringBuilder sb = new();
        sb.AppendLine("自定义触发可用信号清单：");
        sb.AppendLine("数值型（写法：信号名 运算符 数字，支持 > < >= <= == !=）：");
        sb.AppendLine("IdleSeconds 系统空闲秒数 | ForegroundDwellSeconds 前台窗口驻留秒数 | IsFullscreen 是否全屏(1/0)");
        sb.AppendLine("KeystrokesPerMinute 每分钟击键 | BackspacePerMinute 每分钟退格 | WheelPerMinute 每分钟滚轮格数");
        sb.AppendLine("MousePixelsPerMinute 每分钟鼠标移动像素 | ClickBurstCount 连点次数 | RageShakeCount 暴躁甩鼠次数");
        sb.AppendLine("AudioPeak 音频峰值(0~1) | IsAudioPlaying 是否在发声(1/0) | IsHeadphone 是否耳机输出(1/0)");
        sb.AppendLine("TodayActiveMinutes 今日累计活跃分钟 | TodayFullscreenMinutes 今日全屏分钟 | ContinuousWorkMinutes 连续工作分钟");
        sb.AppendLine("ClipboardLength 剪贴板字数 | MinuteOfDay 当天第几分钟(0~1439) | DayOfWeek 星期几(1~7)");
        sb.AppendLine("CamPresent 摄像头检测到人(1/0) | CamFaceCount 人脸数 | CamYaw 偏航 | CamPitch 俯仰 | CamAbsentSeconds 离席秒数 | CamAvailable 摄像头可用(1/0)");
        sb.AppendLine("文本型（支持 == != 包含 contains）：");
        sb.AppendLine("ForegroundApp, ForegroundTitle, AudioProcess, MediaTitle, ClipboardText, LastFileName, LastFileExt");
        sb.AppendLine("事件型（写法：信号名 == 1）：");
        sb.AppendLine("AppOpened, AppClosed, FileDropped, ClipboardChanged, ScreenLocked, ScreenUnlocked, SystemResumed, SystemSuspending, DeviceAttached, DeviceDetached, AudioEndpointChanged");
        sb.AppendLine("条件修饰示例：IdleSeconds>=300;IsFullscreen==0 或 IdleSeconds>=300 at 30s grace 5s");
        return sb.ToString().TrimEnd();
    }
}
