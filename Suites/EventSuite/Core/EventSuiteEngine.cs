using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elvi.EventSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.EventSuite.Core;

public sealed class EventSuiteEngine : IAsyncDisposable
{
    private readonly string _configPath;
    private readonly string _baseDir;
    private readonly ILogger _logger;
    private readonly object _cfgLock = new();
    private readonly object _bombardLock = new();
    private readonly object _trackBLock = new();

    private readonly List<BombardTaskItem> _bombardTasks = [];
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private DateTime? _startedAtUtc;

    private bool _paused;
    private string _pauseReason = "";

    private DateTime? _sleepUntil;
    private bool _sleepWaitForUser;
    private bool _sleepWakePending;
    private int _silencedSkips;
    private bool _presenceAwayNotified;
    private DateTime? _lastPresenceNotifyAt;

    private DateTime? _awakeTime;
    private string _awakeRemark = "";

    private bool _isStudyBreak;
    private DateTime? _studyPhaseStart;
    private int _studyFocusLevel;

    private DateTime _nextReportTime = DateTime.Now;
    private int _continuousReportCount;
    private DateTime _lastInteractionTime = DateTime.Now;

    public DateTime? TrackBNextTriggerAt { get; private set; }
    public int TrackBTriggeredCount { get; private set; }
    public DateTime? TrackBLastFiredAt { get; private set; }
    public string TrackBCurrentTask { get; private set; } = "";

    public EventSuiteConfig Config { get; }
    public EventDispatcher Dispatcher { get; }
    public UserPresenceMonitor Presence { get; }
    public TodoStore Todos { get; }
    public AutonomyStore Autonomy { get; }
    private DateTimeOffset _lastAutonomyCheckAt = DateTimeOffset.MinValue;
    private static readonly HttpClient AutonomyHttp = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
    {
        Timeout = TimeSpan.FromMilliseconds(800)
    };

    private string BombardStatePath => Path.Combine(_baseDir, "bombard_state.json");
    private string TrackBStatePath => Path.Combine(_baseDir, "trackb_state.json");

    public bool IsSleeping => _sleepWaitForUser || (_sleepUntil != null && _sleepUntil > DateTime.Now);
    public bool IsSilenced => Config.MasterDndMode;
    public int SilencedSkips => _silencedSkips;
    public bool IsStudyModeActive => Config.MasterStudyMode && Config.StudyModeEnabled;
    public bool IsPaused => _paused;

    public EventSuiteEngine(
        EventSuiteConfig config,
        string configPath,
        string baseDir,
        ILogger logger,
        Func<double>? idleProvider = null)
    {
        Config = config;
        _configPath = configPath;
        _baseDir = baseDir;
        _logger = logger;
        string todoDir = Path.GetDirectoryName(configPath) ?? baseDir;
        Todos = new TodoStore(Path.Combine(todoDir, "todo.json"));
        Autonomy = new AutonomyStore(Path.Combine(todoDir, "autonomy.json"), config.Autonomy);
        Dispatcher = new EventDispatcher(config, logger);
        Presence = new UserPresenceMonitor(idleProvider);
        _paused = config.Paused;
        _pauseReason = config.PauseReason;

        LoadBombardState();
        LoadTrackBState();
        ResetPeriodicSchedule();
    }

    public Task StartAsync()
    {
        if (_cts != null) return Task.CompletedTask;
        _startedAtUtc = DateTime.UtcNow;
        Presence.Prime(Config.AwayThresholdSeconds);
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
        if (Config.EmitStartPrompt && !string.IsNullOrWhiteSpace(Config.StartPrompt) && ShouldAnnounceStart())
            _ = Dispatcher.DispatchAsync("system", "system_start", "P3", "系统启动", Config.StartPrompt);
        else
            _logger.LogInformation("EventSuite 已就绪（EmitStartPrompt={Emit}，跳过启动唤醒）", Config.EmitStartPrompt);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 批量重启/重新部署时抑制重复的启动播报：距上次播报不足
    /// <see cref="EventSuiteConfig.StartPromptCooldownSeconds"/> 秒则跳过，冷却内不覆盖时间戳。
    /// </summary>
    private bool ShouldAnnounceStart()
    {
        if (Config.StartPromptCooldownSeconds <= 0) return true;
        try
        {
            string marker = Path.Combine(
                Path.GetDirectoryName(_configPath) ?? _baseDir, ".last_start_announce");
            if (File.Exists(marker)
                && DateTime.TryParse(File.ReadAllText(marker).Trim(), null,
                    DateTimeStyles.RoundtripKind, out DateTime last))
            {
                double elapsed = (DateTime.UtcNow - last.ToUniversalTime()).TotalSeconds;
                if (elapsed >= 0 && elapsed < Config.StartPromptCooldownSeconds)
                {
                    _logger.LogInformation(
                        "[StartAsync] 距上次启动播报 {Elapsed:F0}s < 冷却 {Cooldown}s，跳过重复播报",
                        elapsed, Config.StartPromptCooldownSeconds);
                    return false;
                }
            }
            File.WriteAllText(marker, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[StartAsync] 启动播报节流标记读写失败，按需播报");
            return true;
        }
    }

    /// <summary>重启不算关闭：存活时间不足时吞掉关闭提示。</summary>
    private bool ShouldAnnounceStop()
    {
        if (Config.StopPromptMinUptimeSeconds <= 0) return true;
        if (_startedAtUtc is null) return true;
        double uptime = (DateTime.UtcNow - _startedAtUtc.Value).TotalSeconds;
        if (uptime < Config.StopPromptMinUptimeSeconds)
        {
            _logger.LogInformation(
                "[DisposeAsync] 存活仅 {Uptime:F0}s < {Min}s，视为重启，跳过关闭播报",
                uptime, Config.StopPromptMinUptimeSeconds);
            return false;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(Config.DestroyPrompt) && ShouldAnnounceStop())
        {
            try
            {
                using CancellationTokenSource shutdownCts = new(TimeSpan.FromSeconds(2));
                await Dispatcher.DispatchAsync("system", "system_stop", "P3", "系统关闭", Config.DestroyPrompt)
                    .WaitAsync(shutdownCts.Token);
            }
            catch { }
        }
        if (_cts != null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
            _cts = null;
        }
        if (_loopTask != null)
        {
            try { await _loopTask; } catch { }
            _loopTask = null;
        }
        Dispatcher.Dispose();
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await TickOnceAsync(DateTime.Now, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "EventSuite 单次心跳巡检异常（循环继续）");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>单步调度核心（公开便于离线自测推进确定性逻辑）</summary>
    public async Task TickOnceAsync(DateTime now, CancellationToken ct = default)
    {
        // 1. 键鼠空闲与在场感知（迟滞 + 冷却：短暂离开和来回小幅切换都不播报）
        var (presenceChanged, nowPresent, idleSec) = Presence.Sample(Config.AwayThresholdSeconds);
        if (presenceChanged && nowPresent && Config.ResetCountdownOnInteraction)
            NotifyInteraction(resetStudy: false, now);

        if (Config.EnablePresenceEvents && !IsSleeping)
        {
            if (!nowPresent)
            {
                int minAway = Math.Max(Config.AwayThresholdSeconds, Config.PresenceNotifyMinAwaySeconds);
                bool cooldownOk = _lastPresenceNotifyAt is null
                    || (now - _lastPresenceNotifyAt.Value).TotalSeconds >= Config.PresenceNotifyCooldownSeconds;
                if (!_presenceAwayNotified && idleSec >= minAway && cooldownOk)
                {
                    _presenceAwayNotified = true;
                    _lastPresenceNotifyAt = now;
                    await Dispatcher.DispatchAsync("presence", "user_away", "P2", "在场状态变化",
                        $"[在场感知] 键鼠空闲已 {idleSec / 60:0} 分钟，进入离席静默，期间不打扰。");
                }
            }
            else if (_presenceAwayNotified)
            {
                _presenceAwayNotified = false;
                _lastPresenceNotifyAt = now;
                await Dispatcher.DispatchAsync("presence", "user_back", "P2", "在场状态变化",
                    "[在场感知] 回到键鼠前，恢复主动事件。");
            }
        }

        // 2. 睡眠自然醒检查
        if (_sleepUntil != null && now >= _sleepUntil.Value)
        {
            _sleepUntil = null;
            _sleepWaitForUser = false;
            _sleepWakePending = true;
            _continuousReportCount = 0;
            _nextReportTime = now;
        }

        if (_sleepWakePending)
        {
            _sleepWakePending = false;
            await Dispatcher.DispatchAsync("sleep", "sleep_wake", "P1", "睡眠唤醒", Config.SleepWakePrompt);
        }

        if (_paused || IsSleeping)
            return;

        // 勿扰模式：完全静默，只在内存里累计次数，关闭模式时汇总一条
        if (IsSilenced)
        {
            _silencedSkips++;
            return;
        }

        // 3. 定点 Awake 提醒
        if (_awakeTime != null && now >= _awakeTime.Value)
        {
            string remark = _awakeRemark;
            _awakeTime = null;
            _awakeRemark = "";
            ResetPeriodicSchedule(now);
            await Dispatcher.DispatchAsync("awake", "awake_alarm", "P1", "定点报时",
                string.IsNullOrWhiteSpace(remark) ? "[定点报时] 预设时间已到" : $"[定点报时] {remark}");
        }

        // 4. 定时任务（循环 + 一次性）
        if (Config.MasterScheduledTask)
            await TickScheduledTasksAsync(now);

        // 5. 连环催办轰炸
        if (Config.MasterBombardMode)
            await TickBombardAsync(now);

        // 6. 第二主轨 Track B
        if (Config.MasterTrackBMode && Config.TrackBEnabled)
            await TickTrackBAsync(now);

        // 7. 专注学习 45+10 或周期巡检
        if (IsStudyModeActive)
            await TickStudyModeAsync(now);
        else if (Config.EnablePeriodicReport)
            await TickPeriodicReportAsync(now);

        // 8. 自主心声与轻回访（仅 Enabled 时按 CheckIntervalSeconds 扫一次）
        if (Config.Autonomy.Enabled)
        {
            DateTimeOffset nowDto = new(now);
            if ((nowDto - _lastAutonomyCheckAt).TotalSeconds >= Math.Max(15, Config.Autonomy.CheckIntervalSeconds))
            {
                _lastAutonomyCheckAt = nowDto;
                await TryTickAutonomyAsync(nowDto, isReturnEvent: false);
            }
        }
    }

    public async Task<bool> TryTickAutonomyAsync(DateTimeOffset now, bool isReturnEvent)
    {
        bool studyFocus = IsStudyModeActive && !_isStudyBreak;
        bool isFullscreen = await IsBlackBoxFullscreenAsync();
        if (!Autonomy.TryPickDueThought(now, IsSleeping, studyFocus, isFullscreen, isReturnEvent, out _, out string cleanLine, out _))
            return false;

        await Dispatcher.DispatchAsync("autonomy", "thought", "P3", "念头", cleanLine, "Poke");
        return true;
    }

    public async Task<bool> IsBlackBoxFullscreenAsync()
    {
        if (string.IsNullOrWhiteSpace(Config.BlackBoxSuiteUrl))
            return false;
        try
        {
            string raw = await AutonomyHttp.GetStringAsync($"{Config.BlackBoxSuiteUrl.TrimEnd('/')}/health");
            using JsonDocument doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("isFullscreen", out JsonElement el) && el.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    public bool IsStudyFocusPhaseActive() => IsStudyModeActive && !_isStudyBreak;

    private async Task TickScheduledTasksAsync(DateTime now)
    {
        bool dirty = false;
        List<(ScheduledTaskItem Task, bool OneTime)> dueList = [];
        List<ScheduledTaskItem> toRemove = [];

        lock (_cfgLock)
        {
            string todayKey = now.ToString("yyyyMMdd");
            foreach (ScheduledTaskItem task in Config.ScheduledTasks)
            {
                if (!task.Enabled) continue;
                if (task.Type == ScheduledTaskType.Recurring)
                {
                    if (task.LastTriggerDate == todayKey || !task.IsDayMatched(now.DayOfWeek))
                        continue;

                    DateTime scheduled = now.Date.AddHours(task.Hour).AddMinutes(task.Minute);
                    if (now >= scheduled && now < scheduled.AddMinutes(30))
                    {
                        task.LastTriggerDate = todayKey;
                        dueList.Add((task, false));
                        dirty = true;
                    }
                    else if (now >= scheduled.AddMinutes(30))
                    {
                        task.LastTriggerDate = todayKey;
                        dirty = true;
                    }
                }
                else if (task.TriggerTimeUtc != null && now.ToUniversalTime() >= task.TriggerTimeUtc.Value)
                {
                    TimeSpan overdue = now.ToUniversalTime() - task.TriggerTimeUtc.Value;
                    // 启动或唤醒后发现的逾期一次性任务：<=6h 补发一次并标明原定时刻，>6h 或关闭补偿则安静清理
                    if (overdue > TimeSpan.FromMinutes(2))
                    {
                        if (task.FireOnBootIfMissed && !task.MissedFired && overdue <= TimeSpan.FromHours(6))
                        {
                            task.MissedFired = true;
                            dueList.Add((task, true));
                        }
                        else
                        {
                            _logger.LogInformation("一次性定时任务「{Name}」已逾期 {Hours:F1}h（FireOnBoot={Flag}），安静清理",
                                task.Name, overdue.TotalHours, task.FireOnBootIfMissed);
                        }
                    }
                    else
                    {
                        dueList.Add((task, true));
                    }
                    toRemove.Add(task);
                    dirty = true;
                }
            }

            foreach (ScheduledTaskItem rem in toRemove)
                Config.ScheduledTasks.Remove(rem);
            if (dirty) SaveConfigLocked();
        }

        foreach (var (task, oneTime) in dueList)
        {
            string missedTag = task.MissedFired && task.TriggerTimeUtc.HasValue
                ? $"[补提醒·原定 {task.TriggerTimeUtc.Value.ToLocalTime():HH:mm}] "
                : "";
            string msg = oneTime
                ? $"{missedTag}[定时任务:{task.Name}] {task.Message}\n（一次性任务已触发并自动清理）"
                : $"[定时任务:{task.Name}] {task.Message}";
            string userMsg = string.IsNullOrWhiteSpace(task.Message)
                ? $"{missedTag}{task.Name}"
                : $"{missedTag}{task.Message.Trim()}";
            Autonomy.RecordScheduledDispatch(new DateTimeOffset(now));
            await Dispatcher.DispatchAsync("scheduled", oneTime ? "scheduled_once" : "scheduled_recurring",
                "P1", task.Name, msg, task.DispatchMode, userContent: userMsg);
        }
    }

    private async Task TickBombardAsync(DateTime now)
    {
        List<BombardTaskItem> due = [];
        lock (_bombardLock)
        {
            foreach (BombardTaskItem item in _bombardTasks)
            {
                if (item.Status is not (BombardTaskStatus.Bombarding or BombardTaskStatus.Pending))
                    continue;
                if (now >= item.NextTriggerAt)
                    due.Add(item);
            }
        }
        if (due.Count == 0) return;

        foreach (BombardTaskItem item in due)
        {
            bool escalated;
            bool finished;
            int curRound;
            int maxRounds;
            string taskName;
            string customPrompt;

            lock (_bombardLock)
            {
                item.Status = BombardTaskStatus.Bombarding;
                item.CurrentRound++;
                item.LastTriggeredAt = now;
                curRound = item.CurrentRound;
                maxRounds = item.MaxRounds;
                taskName = item.TaskName;
                customPrompt = string.IsNullOrWhiteSpace(item.Prompt) ? item.TaskName : item.Prompt!;
                escalated = item.EscalateRound > 0 && curRound >= item.EscalateRound;
                finished = maxRounds > 0 && curRound >= maxRounds;

                if (finished) item.Status = BombardTaskStatus.Exhausted;
                else item.NextTriggerAt = now.AddSeconds(Math.Clamp(item.IntervalSeconds, 5, 3600));
            }

            string badge = maxRounds > 0 ? $"第 {curRound}/{maxRounds} 轮" : $"第 {curRound} 轮";
            string tail = finished ? "（已达最大轮数并自动结束）" : $"（完成后请调用 event_bombard stop id={item.Id}）";

            if (escalated)
            {
                await Dispatcher.TryShowDeskPetBubbleAsync($"[紧急催办 {badge}] {taskName}", "angry");
                await Dispatcher.TrySendQQAsync($"[连环催办升级] ({badge}) {customPrompt}");
            }
            else
            {
                await Dispatcher.TryShowDeskPetBubbleAsync($"[催办 {badge}] {taskName}");
            }

            await Dispatcher.DispatchAsync("bombard", escalated ? "bombard_escalated" : "bombard_tick",
                escalated ? "P0" : "P1", taskName,
                $"[连环催办轰炸{(escalated ? "·双轨升级" : "")} | ID:{item.Id} | {badge}] 目标：{taskName}\n提示：{customPrompt}\n{tail}");
        }
        SaveBombardState();
    }

    private async Task TickTrackBAsync(DateTime now)
    {
        TrackBResolved eff = ResolveTrackBEffective();
        TrackBCurrentTask = eff.TaskName;

        if (TrackBNextTriggerAt == null)
        {
            (_, DateTime initNext) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount, now);
            TrackBNextTriggerAt = initNext;
            SaveTrackBState();
            return;
        }

        if (now < TrackBNextTriggerAt.Value)
            return;

        TrackBTriggeredCount++;
        TrackBLastFiredAt = now;

        bool reachedMax = eff.MaxTimes > 0 && TrackBTriggeredCount >= eff.MaxTimes;
        bool shouldStop = !eff.AutoLoop || reachedMax;

        lock (_cfgLock)
        {
            if (shouldStop)
            {
                Config.TrackBEnabled = false;
                TrackBNextTriggerAt = null;
                SaveConfigLocked();
            }
            else
            {
                (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, TrackBTriggeredCount, now);
                TrackBNextTriggerAt = nextAt;
            }
        }
        SaveTrackBState();

        string countTag = eff.MaxTimes > 0
            ? $"（{TrackBTriggeredCount}/{eff.MaxTimes}）"
            : (TrackBTriggeredCount > 1 ? $"（第{TrackBTriggeredCount}次）" : "");
        string endTag = shouldStop ? " · 已完结" : "";
        string msg = eff.Prompt.Replace("{task}", eff.TaskName) + countTag + endTag;
        if (!string.IsNullOrWhiteSpace(eff.BoundMode) && !msg.Contains(eff.SourceLabel))
            msg = $"[{eff.SourceLabel}] {msg}";

        await Dispatcher.DispatchAsync("trackb", $"trackb_{eff.TriggerMode.ToLowerInvariant()}",
            "P1", eff.TaskName, msg, eff.TriggerMode);
    }

    private async Task TickStudyModeAsync(DateTime now)
    {
        _studyPhaseStart ??= now;
        if (now < _nextReportTime)
            return;

        int sessionMin = Math.Max(5, Config.StudySessionMinutes);
        int breakMin = Math.Max(1, Config.StudyBreakMinutes);
        double elapsedMin = (now - _studyPhaseStart.Value).TotalMinutes;

        if (_isStudyBreak)
        {
            int breakInterval = Math.Max(30, Config.StudyBreakIntervalSeconds);
            string msg = elapsedMin >= breakMin
                ? $"【放风结束】{breakMin} 分钟放风已满，请提醒用户收尾归座，归座后调用 event_study session 开启新一轮专注。"
                : $"【学习放风中】已放风 {(int)elapsedMin}/{breakMin} 分钟；保持温和守护，若已提前归座可调用 event_study session。";
            _nextReportTime = now.AddSeconds(breakInterval);
            await Dispatcher.DispatchAsync("study", "study_break", "P2", "放风巡检", msg);
            return;
        }

        int baseSec = Math.Max(10, Config.StudyBaseIntervalSeconds);
        int step = Math.Max(1, Config.StudyStepSeconds);
        int maxSec = Math.Max(baseSec, Config.StudyMaxIntervalSeconds);
        int intervalSec = Math.Min(maxSec, baseSec + _studyFocusLevel * step);
        _studyFocusLevel++;
        _nextReportTime = now.AddSeconds(intervalSec);

        string focusMsg = elapsedMin >= sessionMin
            ? $"【专注目标达成】本轮已连续专注 {(int)elapsedMin} 分钟（达成 {sessionMin}m 目标）！请肯定用户并提醒进入 {breakMin} 分钟放风，同时调用 event_study break 转入放风阶段。"
            : $"{Config.StudyPrompt} (专注节律: {(int)elapsedMin}/{sessionMin}m, 阶梯 Lv.{_studyFocusLevel}, 巡检 {intervalSec}s)";

        await Dispatcher.DispatchAsync("study", "study_focus", "P2", "专注督导", focusMsg);
    }

    private async Task TickPeriodicReportAsync(DateTime now)
    {
        if (Config.PausePeriodicReportWhenAway && !Presence.IsPresent)
            return;
        if (now < _nextReportTime)
            return;

        (TimingSpec spec, string prompt, _) = ResolveActiveReport();
        (_, DateTime nextAt) = TimingEngine.ComputeNext(spec, _continuousReportCount, now);
        _continuousReportCount++;
        _nextReportTime = nextAt;

        await Dispatcher.DispatchAsync("report", "periodic_report", "P2", Config.ActiveReportModeName,
            $"[周期报点:{Config.ActiveReportModeName}] {prompt}");
    }

    public void NotifyInteraction(bool resetStudy = false, DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        _lastInteractionTime = now;

        if (_sleepWaitForUser)
        {
            _sleepWaitForUser = false;
            _sleepUntil = null;
            _sleepWakePending = false;
        }

        var (_, _, resetOnInteraction) = ResolveActiveReport();
        if (resetOnInteraction)
            ResetPeriodicSchedule(now);

        if (Config.MasterTrackBMode && Config.TrackBEnabled)
        {
            TrackBResolved eff = ResolveTrackBEffective();
            if (eff.ResetOnInteraction)
            {
                TrackBTriggeredCount = 0;
                (_, DateTime nextB) = TimingEngine.ComputeNext(eff.Timing, 0, now);
                TrackBNextTriggerAt = nextB;
                SaveTrackBState();
            }
        }

        if (resetStudy && IsStudyModeActive && !_isStudyBreak)
            _studyFocusLevel = 0;
    }

    public void ResetPeriodicSchedule(DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        _continuousReportCount = 0;
        if (IsStudyModeActive)
        {
            _nextReportTime = now.AddSeconds(Math.Max(10, Config.StudyBaseIntervalSeconds));
            return;
        }
        (TimingSpec spec, _, _) = ResolveActiveReport();
        (_, DateTime nextAt) = TimingEngine.ComputeNext(spec, 0, now);
        _nextReportTime = nextAt;
    }

    // ==================== 对外控制 API ====================

    public string GetStatusText()
    {
        StringBuilder sb = new();
        sb.AppendLine("=== Elvi.EventSuite 主动事件状态 ===");
        sb.AppendLine($"- 运行状态: {(_paused ? $"已暂停({_pauseReason})" : IsSleeping ? $"睡眠中(至 {(_sleepWaitForUser ? "用户发消息唤醒" : _sleepUntil?.ToString("MM-dd HH:mm"))})" : "运行中")}");
        sb.AppendLine($"- 在场感知: {(Presence.IsPresent ? "在座活跃" : "离席")} (空闲 {Presence.LastIdleSeconds:0}s / 阈值 {Config.AwayThresholdSeconds}s / 播报下限 {Config.PresenceNotifyMinAwaySeconds}s | 进出通知={(Config.EnablePresenceEvents ? "开" : "关")})");
        sb.AppendLine($"- 专注学习: {(IsStudyModeActive ? $"{(_isStudyBreak ? "放风" : "专注")} Lv.{_studyFocusLevel}" : "关")} (节律 {Config.StudySessionMinutes}+{Config.StudyBreakMinutes}m)");

        if (Config.TrackBEnabled && Config.MasterTrackBMode)
        {
            string rem = TrackBNextTriggerAt != null ? $"{Math.Max(0, (TrackBNextTriggerAt.Value - DateTime.Now).TotalSeconds):0}s后" : "待排期";
            TrackBResolved eff = ResolveTrackBEffective();
            sb.AppendLine($"- Track B: 开 | {eff.TaskName} ({eff.SourceLabel}) | 通道={eff.TriggerMode} | 次数={TrackBTriggeredCount}/{(eff.MaxTimes > 0 ? eff.MaxTimes.ToString() : "∞")} | 下次={rem}");
        }
        else
        {
            sb.AppendLine("- Track B: 关");
        }

        int activeBombards;
        lock (_bombardLock)
            activeBombards = _bombardTasks.Count(b => b.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending);
        sb.AppendLine($"- 连环催办: {activeBombards} 项进行中");

        lock (_cfgLock)
        {
            int rec = Config.ScheduledTasks.Count(t => t.Enabled && t.Type == ScheduledTaskType.Recurring);
            int one = Config.ScheduledTasks.Count(t => t.Enabled && t.Type == ScheduledTaskType.OneTime);
            sb.AppendLine($"- 定时任务: {rec} 循环 + {one} 临时");
        }

        (TimingSpec repSpec, _, _) = ResolveActiveReport();
        sb.AppendLine($"- 周期报点: {(Config.EnablePeriodicReport ? $"开 ({Config.ActiveReportModeName} | {TimingEngine.FormatSummary(repSpec)})" : $"关 ({Config.ActiveReportModeName} 待命)")}");
        sb.AppendLine($"- 勿扰模式: {(IsSilenced ? $"开｜已跳过 {_silencedSkips} 次调度" : "关")}");
        sb.AppendLine($"- 定点 Awake: {(_awakeTime != null ? $"{_awakeTime:MM-dd HH:mm:ss} ({_awakeRemark})" : "未设")}");
        string deskPetLabel = !string.IsNullOrWhiteSpace(Config.PetSuiteUrl)
            ? Config.PetSuiteUrl
            : (!string.IsNullOrWhiteSpace(Config.DeskPetBridgePath) ? "Bridge" : "未配");
        sb.AppendLine($"- 跨套件通道: QQ={Config.QQSuiteUrl} (Owner={Config.OwnerId}) | Weather={Config.WeatherSuiteUrl} | DeskPet={deskPetLabel} | Webhook={(string.IsNullOrWhiteSpace(Config.WebhookUrl) ? "未配" : "已配")}");
        sb.AppendLine($"- 本机收件箱未读事件: {Dispatcher.InboxCount}");
        return sb.ToString().TrimEnd();
    }

    public object GetHealthSnapshot()
    {
        var (todoCount, todoTop) = Todos.GetPendingDigest(3);
        return new
        {
            ok = true,
            service = "Elvi.EventSuite",
            inboxEvents = Dispatcher.InboxCount,
            paused = _paused,
            sleeping = IsSleeping,
            sleepUntil = _sleepUntil?.ToString("yyyy-MM-dd HH:mm:ss"),
            studyModeActive = IsStudyModeActive,
            studyPhase = IsStudyModeActive ? (_isStudyBreak ? "break" : "focus") : "off",
            studyFocusLevel = _studyFocusLevel,
            trackBEnabled = Config.MasterTrackBMode && Config.TrackBEnabled,
            trackBTask = TrackBCurrentTask,
            trackBNextInSeconds = TrackBNextTriggerAt != null ? Math.Max(0, (int)(TrackBNextTriggerAt.Value - DateTime.Now).TotalSeconds) : (int?)null,
            activeBombards = GetActiveBombardCount(),
            scheduledTasks = GetScheduledCount(),
            pendingTodosCount = todoCount,
            pendingTodosSummary = todoTop,
            userPresent = Presence.IsPresent,
            userIdleSeconds = (int)Presence.LastIdleSeconds,
            nextReportInSeconds = Config.EnablePeriodicReport
                ? Math.Max(0, (int)(_nextReportTime - DateTime.Now).TotalSeconds)
                : (int?)null,
            silenced = IsSilenced,
            silencedSkips = _silencedSkips,
            listenerActive = Dispatcher.IsListenerActive
        };
    }

    private int GetActiveBombardCount()
    {
        lock (_bombardLock) return _bombardTasks.Count(b => b.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending);
    }

    private int GetScheduledCount()
    {
        lock (_cfgLock) return Config.ScheduledTasks.Count(t => t.Enabled);
    }

    public string PollEventsJson(int maxCount = 20, bool consume = true, string? sourceFilter = null, string? kindFilter = null)
    {
        List<EventInboxItem> items = Dispatcher.PollEvents(maxCount, consume, sourceFilter, kindFilter);
        if (items.Count == 0) return "当前主动事件收件箱没有新推送。";
        return JsonSerializer.Serialize(items, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public string ManageScheduled(string action, string? name, string? message, int? hour, int? minute,
        string? daysOfWeek, int? afterMinutes, string? dispatchMode, string? awakeTime,
        string? atTime = null, bool? fireOnBootIfMissed = null)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        if (act == "list")
        {
            lock (_cfgLock)
            {
                if (Config.ScheduledTasks.Count == 0) return "当前没有定时任务。";
                StringBuilder sb = new($"=== 定时任务（共 {Config.ScheduledTasks.Count} 项）===\n");
                foreach (ScheduledTaskItem t in Config.ScheduledTasks)
                    sb.AppendLine($"- [{(t.Enabled ? "启用" : "停用")}] {t.Display} | 内容: {t.Message}");
                return sb.ToString().TrimEnd();
            }
        }

        if (act == "awake")
        {
            DateTime? parsed = TimingEngine.ParseWakeupTime(awakeTime);
            if (parsed == null)
                return $"无法解析报时时间「{awakeTime}」，示例：\"07:30\"、\"30m\"、\"2h\" 或 ISO-8601。";
            _awakeTime = parsed;
            _awakeRemark = message?.Trim() ?? name?.Trim() ?? "";
            ResetPeriodicSchedule();
            return $"已设置定点 Awake 报时：{_awakeTime:yyyy-MM-dd HH:mm:ss}（备注：{_awakeRemark}）。";
        }

        if (act == "add_recurring")
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(message))
                return "创建循环定时任务需要提供 name 和 message。";
            int h = Math.Clamp(hour ?? 9, 0, 23);
            int m = Math.Clamp(minute ?? 0, 0, 59);
            int bits = TimingEngine.ParseDaysOfWeek(daysOfWeek);
            string mode = EventDispatcher.NormalizeMode(dispatchMode);

            lock (_cfgLock)
            {
                Config.ScheduledTasks.RemoveAll(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
                ScheduledTaskItem item = new()
                {
                    Name = name.Trim(),
                    Message = message.Trim(),
                    Type = ScheduledTaskType.Recurring,
                    RecurringDayBits = bits,
                    Hour = h,
                    Minute = m,
                    Enabled = true,
                    DispatchMode = mode
                };
                Config.ScheduledTasks.Add(item);
                SaveConfigLocked();
                return $"已保存循环定时任务：{item.Display}";
            }
        }

        if (act == "add_once")
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(message))
                return "创建一次性定时任务需要提供 name 和 message。";

            DateTime dueUtc;
            string triggerDesc;
            if (!string.IsNullOrWhiteSpace(atTime))
            {
                if (!TryParseOneTimeTarget(atTime.Trim(), DateTime.Now, out DateTime targetLocal, out string? err))
                    return err ?? $"无法解析 atTime「{atTime}」，示例：\"08:00\" 或 \"2026-12-25 08:00\"。";
                dueUtc = targetLocal.ToUniversalTime();
                triggerDesc = $"将于 {targetLocal:yyyy-MM-dd HH:mm} 触发";
            }
            else
            {
                int mins = Math.Clamp(afterMinutes ?? 10, 1, 10080);
                dueUtc = DateTime.UtcNow.AddMinutes(mins);
                triggerDesc = $"{mins} 分钟后触发";
            }

            string mode = EventDispatcher.NormalizeMode(dispatchMode);
            bool bootComp = fireOnBootIfMissed ?? true;

            lock (_cfgLock)
            {
                ScheduledTaskItem item = new()
                {
                    Name = name.Trim(),
                    Message = message.Trim(),
                    Type = ScheduledTaskType.OneTime,
                    TriggerTimeUtc = dueUtc,
                    Enabled = true,
                    FireOnBootIfMissed = bootComp,
                    DispatchMode = mode
                };
                Config.ScheduledTasks.Add(item);
                SaveConfigLocked();
                return $"已创建一次性定时任务：{item.Display}（{triggerDesc}，错过补发={(bootComp ? "开" : "关")}）";
            }
        }

        if (act == "remove")
        {
            if (string.IsNullOrWhiteSpace(name)) return "删除定时任务请提供 name。";
            lock (_cfgLock)
            {
                int n = Config.ScheduledTasks.RemoveAll(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (n > 0) SaveConfigLocked();
                return n > 0 ? $"已删除定时任务「{name.Trim()}」" : $"未找到定时任务「{name.Trim()}」";
            }
        }

        return $"未知操作 action={action}，支持 list / add_recurring / add_once / remove / awake。";
    }

    public static bool TryParseOneTimeTarget(string raw, DateTime nowLocal, out DateTime targetLocal, out string? error)
    {
        targetLocal = default;
        error = null;
        string s = raw.Trim();
        if (string.IsNullOrEmpty(s))
        {
            error = "atTime 不能为空。";
            return false;
        }

        // 纯 HH:mm：今日未过取今日，已过自动顺延明日
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{1,2}:\d{2}(:\d{2})?$"))
        {
            if (!TimeSpan.TryParse(s, out TimeSpan tod) || tod.TotalHours >= 24 || tod < TimeSpan.Zero)
            {
                error = $"无效时刻「{s}」，示例：\"08:00\"。";
                return false;
            }
            targetLocal = nowLocal.Date.Add(tod);
            if (targetLocal <= nowLocal)
                targetLocal = targetLocal.AddDays(1);
            return true;
        }

        // 带日期的完整时间（如 "2026-12-25 08:00" 或 ISO-8601）：已过期直接拒绝防误建
        if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out DateTimeOffset dto))
        {
            targetLocal = dto.LocalDateTime;
            if (targetLocal <= nowLocal)
            {
                error = $"atTime「{s}」已过期（当前 {nowLocal:yyyy-MM-dd HH:mm}），已拒绝创建以防误触发补提醒。";
                return false;
            }
            return true;
        }

        error = $"无法解析 atTime「{s}」，示例：\"08:00\" 或 \"2026-12-25 08:00\"。";
        return false;
    }

    public string ManageTrackB(string action, string? name, string? bindReportMode, string? prompt,
        string? triggerMode, string? timingMode, int? intervalSeconds, int? stepSeconds,
        int? maxIntervalSeconds, string? sequenceSeconds, string? clockTimes, string? activeTimeWindow,
        int? maxTimes, bool? autoLoop, bool? followBoundTiming, int? snoozeMinutes, bool? resetOnInteraction)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        if (act == "list")
        {
            TrackBResolved eff = ResolveTrackBEffective();
            StringBuilder sb = new($"=== Track B 第二主轨 ({(Config.TrackBEnabled ? $"运行中: {eff.TaskName} / {eff.TriggerMode}" : "未开启")}) ===\n");
            lock (_cfgLock)
            {
                if (Config.TrackBTasks.Count == 0)
                    sb.AppendLine("（自建任务库为空，可直接用 start/create 新建，或 switch 绑定「默认」「学习模式」或自定义报点模式）");
                foreach (TrackBTaskItem t in Config.TrackBTasks)
                    sb.AppendLine($"- {t.Name} | 通道={t.TriggerMode} | {TimingEngine.FormatSummary(t.ToTimingSpec())} | 绑定={t.BoundReportModeName ?? "自建"}");
            }
            return sb.ToString().TrimEnd();
        }

        if (act == "create" || act == "start")
        {
            string taskName = (name ?? Config.TrackBTaskName).Trim();
            if (string.IsNullOrWhiteSpace(taskName)) return "Track B 任务名不能为空。";
            string? bound = NormalizeBoundModeName(bindReportMode);
            string mode = EventDispatcher.NormalizeMode(triggerMode ?? Config.TrackBTriggerMode);
            TimingMode tm = TimingEngine.ParseTimingMode(timingMode, TimingMode.Fixed);
            int iv = Math.Clamp(intervalSeconds ?? Config.TrackBIntervalSeconds, 5, 86400);

            lock (_cfgLock)
            {
                TrackBTaskItem item = Config.TrackBTasks.FirstOrDefault(t => t.Name.Equals(taskName, StringComparison.OrdinalIgnoreCase))
                    ?? new TrackBTaskItem { Name = taskName };
                item.Prompt = string.IsNullOrWhiteSpace(prompt) ? Config.TrackBPrompt : prompt.Trim();
                item.BoundReportModeName = bound;
                item.FollowBoundTiming = followBoundTiming ?? true;
                item.TriggerMode = mode;
                item.TimingMode = tm;
                item.IntervalSeconds = iv;
                if (stepSeconds != null) item.StepSeconds = Math.Max(0, stepSeconds.Value);
                if (maxIntervalSeconds != null) item.MaxIntervalSeconds = Math.Max(0, maxIntervalSeconds.Value);
                if (!string.IsNullOrWhiteSpace(sequenceSeconds)) item.SequenceSeconds = sequenceSeconds.Trim();
                if (!string.IsNullOrWhiteSpace(clockTimes)) item.ClockTimes = clockTimes.Trim();
                if (activeTimeWindow != null) item.ActiveTimeWindow = activeTimeWindow.Trim();
                if (maxTimes != null) item.MaxTimes = Math.Max(0, maxTimes.Value);
                if (autoLoop != null) item.AutoLoop = autoLoop.Value;
                if (resetOnInteraction != null) item.ResetOnInteraction = resetOnInteraction.Value;

                if (!Config.TrackBTasks.Contains(item))
                    Config.TrackBTasks.Add(item);

                if (act == "start")
                {
                    Config.MasterTrackBMode = true;
                    Config.TrackBEnabled = true;
                    Config.ActiveTrackBTaskName = item.Name;
                    TrackBTriggeredCount = 0;
                    TrackBResolved eff = ResolveTrackBEffective();
                    TrackBCurrentTask = eff.TaskName;
                    (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
                    TrackBNextTriggerAt = nextAt;
                    SaveTrackBState();
                }
                SaveConfigLocked();
                return act == "start"
                    ? $"已启动 Track B【{item.Name}】通道={item.TriggerMode}，节奏={TimingEngine.FormatSummary(item.ToTimingSpec())}，下次={TrackBNextTriggerAt:HH:mm:ss}"
                    : $"已保存 Track B 任务【{item.Name}】通道={item.TriggerMode}";
            }
        }

        if (act == "switch")
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim() is "关闭" or "off")
            {
                lock (_cfgLock) { Config.TrackBEnabled = false; TrackBNextTriggerAt = null; SaveConfigLocked(); }
                SaveTrackBState();
                return "已停用 Track B 第二主轨。";
            }

            string target = name.Trim();
            lock (_cfgLock)
            {
                Config.MasterTrackBMode = true;
                Config.TrackBEnabled = true;
                TrackBTaskItem? found = Config.TrackBTasks.FirstOrDefault(t => t.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                {
                    Config.ActiveTrackBTaskName = found.Name;
                    Config.TrackBBoundReportModeName = null;
                }
                else
                {
                    Config.ActiveTrackBTaskName = null;
                    Config.TrackBBoundReportModeName = NormalizeBoundModeName(target);
                }
                TrackBTriggeredCount = 0;
                TrackBResolved eff = ResolveTrackBEffective();
                TrackBCurrentTask = eff.TaskName;
                (_, DateTime nextAt) = TimingEngine.ComputeNext(eff.Timing, 0);
                TrackBNextTriggerAt = nextAt;
                SaveConfigLocked();
                SaveTrackBState();
                return $"已切换并启动 Track B【{eff.TaskName}】({eff.SourceLabel}) 通道={eff.TriggerMode}，下次={nextAt:HH:mm:ss}";
            }
        }

        if (act == "snooze")
        {
            if (!Config.TrackBEnabled) return "Track B 未开启。";
            int mins = Math.Clamp(snoozeMinutes ?? 10, 1, 1440);
            TrackBNextTriggerAt = DateTime.Now.AddMinutes(mins);
            SaveTrackBState();
            return $"已推迟 Track B【{TrackBCurrentTask}】{mins} 分钟（下次 {TrackBNextTriggerAt:HH:mm:ss}）。";
        }

        if (act == "complete")
        {
            lock (_cfgLock) { Config.TrackBEnabled = false; TrackBNextTriggerAt = null; SaveConfigLocked(); }
            SaveTrackBState();
            return $"Track B【{TrackBCurrentTask}】已标记完成并关闭。";
        }

        if (act == "remove")
        {
            if (string.IsNullOrWhiteSpace(name)) return "请提供要删除的 Track B 任务名称 name。";
            lock (_cfgLock)
            {
                int n = Config.TrackBTasks.RemoveAll(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (n > 0) SaveConfigLocked();
                return n > 0 ? $"已删除 Track B 任务「{name.Trim()}」" : $"未找到任务「{name.Trim()}」";
            }
        }

        return $"未知 Track B 操作 action={action}，支持 list / create / start / switch / snooze / complete / remove。";
    }

    public string ManageBombard(string action, string? task, string? prompt, int? intervalSeconds,
        int? maxRounds, int? escalateRound, string? taskId, string? reason)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        if (act == "list")
        {
            lock (_bombardLock)
            {
                var actives = _bombardTasks.Where(t => t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending).ToList();
                if (actives.Count == 0) return "当前没有进行中的连环催办轰炸任务。";
                StringBuilder sb = new($"=== 进行中的连环催办（{actives.Count} 项）===\n");
                foreach (BombardTaskItem t in actives)
                {
                    double rem = Math.Max(0, (t.NextTriggerAt - DateTime.Now).TotalSeconds);
                    sb.AppendLine($"- [{t.Id}] {t.TaskName} | 轮次 {t.CurrentRound}/{(t.MaxRounds > 0 ? t.MaxRounds.ToString() : "∞")} | 每{t.IntervalSeconds}s | 下轮 {rem:0}s 后");
                }
                return sb.ToString().TrimEnd();
            }
        }

        if (act == "start")
        {
            if (string.IsNullOrWhiteSpace(task)) return "启动连环催办需要提供 task。";
            int iv = Math.Clamp(intervalSeconds ?? Config.BombardDefaultIntervalSeconds, 5, 3600);
            int mr = Math.Max(0, maxRounds ?? Config.BombardDefaultMaxRounds);
            int er = Math.Max(0, escalateRound ?? Config.BombardDefaultEscalateRound);

            BombardTaskItem item = new()
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                TaskName = task.Trim(),
                Prompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim(),
                IntervalSeconds = iv,
                MaxRounds = mr,
                EscalateRound = er,
                CurrentRound = 0,
                Status = BombardTaskStatus.Bombarding,
                CreatedAt = DateTime.Now,
                NextTriggerAt = DateTime.Now.AddSeconds(iv),
            };
            lock (_bombardLock) _bombardTasks.Insert(0, item);
            SaveBombardState();
            return $"已启动连环催办 [ID:{item.Id}]「{item.TaskName}」每 {iv}s 一轮，上限 {(mr > 0 ? mr + "轮" : "无限")}，第 {er} 轮升级 QQ+桌宠。";
        }

        if (act == "stop")
        {
            int stopped = 0;
            List<string> names = [];
            lock (_bombardLock)
            {
                var actives = _bombardTasks.Where(t => t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending).ToList();
                var hits = string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(task)
                    ? actives.Take(1)
                    : actives.Where(t =>
                        (!string.IsNullOrWhiteSpace(taskId) && t.Id.Equals(taskId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(task) && t.TaskName.Contains(task.Trim(), StringComparison.OrdinalIgnoreCase)));
                foreach (BombardTaskItem h in hits)
                {
                    h.Status = BombardTaskStatus.Resolved;
                    h.ResolveReason = string.IsNullOrWhiteSpace(reason) ? "目标达成" : reason.Trim();
                    stopped++;
                    names.Add($"{h.TaskName}({h.Id})");
                }
            }
            if (stopped > 0) SaveBombardState();
            return stopped > 0 ? $"已停止连环催办：{string.Join("、", names)}" : "未找到匹配的活跃催办任务。";
        }

        if (act == "clear")
        {
            int stopped = 0;
            lock (_bombardLock)
            {
                foreach (BombardTaskItem t in _bombardTasks)
                {
                    if (t.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending)
                    {
                        t.Status = BombardTaskStatus.Stopped;
                        t.ResolveReason = "一键全部清空";
                        stopped++;
                    }
                }
            }
            if (stopped > 0) SaveBombardState();
            return $"已全部终止 {stopped} 项活跃催办任务。";
        }

        return $"未知操作 action={action}，支持 list / start / stop / clear。";
    }

    public string ManageStudy(string action, int? baseInterval, int? stepSeconds, int? maxInterval,
        int? sessionMinutes, int? breakMinutes, string? reason)
    {
        string act = (action ?? "status").Trim().ToLowerInvariant();
        if (act == "status")
        {
            if (!IsStudyModeActive) return "当前未处于专注学习模式。";
            double elapsed = _studyPhaseStart != null ? (DateTime.Now - _studyPhaseStart.Value).TotalMinutes : 0;
            return $"专注学习模式运行中：阶段={(_isStudyBreak ? "放风" : "专注")}，已持续 {elapsed:0.0}m，专注阶梯 Lv.{_studyFocusLevel}，下次巡检 {_nextReportTime:HH:mm:ss}。";
        }

        if (act == "enter" || act == "start")
        {
            lock (_cfgLock)
            {
                Config.MasterStudyMode = true;
                Config.StudyModeEnabled = true;
                if (baseInterval != null) Config.StudyBaseIntervalSeconds = Math.Clamp(baseInterval.Value, 10, 3600);
                if (stepSeconds != null) Config.StudyStepSeconds = Math.Clamp(stepSeconds.Value, 1, 600);
                if (maxInterval != null) Config.StudyMaxIntervalSeconds = Math.Max(Config.StudyBaseIntervalSeconds, maxInterval.Value);
                if (sessionMinutes != null) Config.StudySessionMinutes = Math.Clamp(sessionMinutes.Value, 5, 180);
                if (breakMinutes != null) Config.StudyBreakMinutes = Math.Clamp(breakMinutes.Value, 1, 60);
                SaveConfigLocked();
            }
            _isStudyBreak = false;
            _studyFocusLevel = 0;
            _studyPhaseStart = DateTime.Now;
            _nextReportTime = DateTime.Now.AddSeconds(Config.StudyBaseIntervalSeconds);
            return $"已进入专注学习模式：{Config.StudySessionMinutes}+{Config.StudyBreakMinutes}m 黄金节律，阶梯 {Config.StudyBaseIntervalSeconds}s +{Config.StudyStepSeconds}s 封顶 {Config.StudyMaxIntervalSeconds}s。";
        }

        if (act == "break")
        {
            int bm = Math.Clamp(breakMinutes ?? Config.StudyBreakMinutes, 1, 60);
            lock (_cfgLock) { Config.StudyModeEnabled = true; Config.StudyBreakMinutes = bm; SaveConfigLocked(); }
            _isStudyBreak = true;
            _studyPhaseStart = DateTime.Now;
            _nextReportTime = DateTime.Now.AddSeconds(Config.StudyBreakIntervalSeconds);
            return $"已转入 {bm} 分钟放风休息阶段，放风期间免除清零紧逼。";
        }

        if (act == "session")
        {
            int sm = Math.Clamp(sessionMinutes ?? Config.StudySessionMinutes, 5, 180);
            lock (_cfgLock) { Config.StudyModeEnabled = true; Config.StudySessionMinutes = sm; SaveConfigLocked(); }
            _isStudyBreak = false;
            _studyFocusLevel = 0;
            _studyPhaseStart = DateTime.Now;
            _nextReportTime = DateTime.Now.AddSeconds(Config.StudyBaseIntervalSeconds);
            return $"已开启新一轮 {sm} 分钟专注冲刺！";
        }

        if (act == "reset_focus")
        {
            if (_isStudyBreak) return "当前正处于放风阶段，豁免专注阶梯清零。";
            _studyFocusLevel = 0;
            _nextReportTime = DateTime.Now.AddSeconds(Config.StudyBaseIntervalSeconds);
            return $"已重置专注阶梯至 Lv.0（原因：{(string.IsNullOrWhiteSpace(reason) ? "分心抓包" : reason)}），恢复 {Config.StudyBaseIntervalSeconds}s 极限巡检。";
        }

        if (act == "exit")
        {
            lock (_cfgLock) { Config.StudyModeEnabled = false; SaveConfigLocked(); }
            _isStudyBreak = false;
            _studyFocusLevel = 0;
            _studyPhaseStart = null;
            ResetPeriodicSchedule();
            return "已退出专注学习模式，恢复常规调度。";
        }

        return $"未知操作 action={action}，支持 status / enter / break / session / reset_focus / exit。";
    }

    public string ManageSleep(string action, string? wakeupTime, int? durationMinutes, bool? waitForUser)
    {
        string act = (action ?? "sleep").Trim().ToLowerInvariant();
        if (act == "wake")
        {
            _sleepUntil = null;
            _sleepWaitForUser = false;
            _sleepWakePending = false;
            ResetPeriodicSchedule();
            return "已唤醒，恢复主动事件调度。";
        }

        if (act == "sleep")
        {
            DateTime? wake = TimingEngine.ParseWakeupTime(wakeupTime);
            if (wake == null && durationMinutes is > 0)
                wake = DateTime.Now.AddMinutes(durationMinutes.Value);
            if (wake == null && waitForUser != true)
                wake = DateTime.Now.AddHours(Config.SleepDefaultHours).AddMinutes(Config.SleepDefaultMinutes);
            if (wake != null && wake.Value <= DateTime.Now)
                wake = DateTime.Now.AddSeconds(2);

            _sleepWaitForUser = wake == null;
            _sleepUntil = wake;
            _sleepWakePending = false;

            return _sleepWaitForUser
                ? "已进入睡眠模式，将保持静默直至收到用户互动唤醒。"
                : $"已进入睡眠模式，将在 {_sleepUntil:yyyy-MM-dd HH:mm} 自动醒来。";
        }

        return $"未知睡眠操作 action={action}，支持 sleep / wake。";
    }

    public string ManageReportMode(string action, string? name, string? prompt, bool? enablePeriodicReport,
        string? timingMode, int? intervalSeconds, int? stepSeconds, int? maxIntervalSeconds,
        string? sequenceSeconds, string? clockTimes, string? activeTimeWindow, bool? resetOnInteraction)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        if (act == "list")
        {
            lock (_cfgLock)
            {
                StringBuilder sb = new($"=== 周期报点模式（总开关={(Config.EnablePeriodicReport ? "开" : "关")} | 当前={Config.ActiveReportModeName}）===\n");
                foreach (CustomReportMode m in Config.CustomReportModes)
                    sb.AppendLine($"- {m.Name} | 独立={m.IndependentActivity} | {TimingEngine.FormatSummary(m.ToTimingSpec())} | {m.Prompt}");
                return sb.ToString().TrimEnd();
            }
        }

        if (act == "switch")
        {
            lock (_cfgLock)
            {
                if (!string.IsNullOrWhiteSpace(name)) Config.ActiveReportModeName = name.Trim();
                if (enablePeriodicReport != null) Config.EnablePeriodicReport = enablePeriodicReport.Value;
                SaveConfigLocked();
            }
            ResetPeriodicSchedule();
            return $"已切换周期报点为「{Config.ActiveReportModeName}」（周期主动开启={Config.EnablePeriodicReport}，下次={_nextReportTime:HH:mm:ss}）。";
        }

        if (act == "upsert")
        {
            if (string.IsNullOrWhiteSpace(name)) return "创建/修改报点模式请提供 name。";
            lock (_cfgLock)
            {
                CustomReportMode mode = Config.CustomReportModes.FirstOrDefault(m => m.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? new CustomReportMode { Name = name.Trim() };
                if (prompt != null) mode.Prompt = prompt.Trim();
                if (timingMode != null) { mode.IndependentActivity = true; mode.TimingMode = TimingEngine.ParseTimingMode(timingMode, mode.TimingMode); }
                if (intervalSeconds != null) { mode.IndependentActivity = true; mode.IntervalSeconds = Math.Clamp(intervalSeconds.Value, 10, 86400); }
                if (stepSeconds != null) mode.StepSeconds = Math.Max(0, stepSeconds.Value);
                if (maxIntervalSeconds != null) mode.MaxIntervalSeconds = Math.Max(0, maxIntervalSeconds.Value);
                if (!string.IsNullOrWhiteSpace(sequenceSeconds)) { mode.IndependentActivity = true; mode.SequenceSeconds = sequenceSeconds.Trim(); }
                if (!string.IsNullOrWhiteSpace(clockTimes)) { mode.IndependentActivity = true; mode.ClockTimes = clockTimes.Trim(); }
                if (activeTimeWindow != null) mode.ActiveTimeWindow = activeTimeWindow.Trim();
                if (resetOnInteraction != null) mode.ResetOnInteraction = resetOnInteraction;
                if (!Config.CustomReportModes.Contains(mode)) Config.CustomReportModes.Add(mode);
                SaveConfigLocked();
                return $"已保存报点模式「{mode.Name}」({TimingEngine.FormatSummary(mode.ToTimingSpec())})";
            }
        }

        if (act == "remove")
        {
            if (string.IsNullOrWhiteSpace(name)) return "请提供要删除的报点模式名称 name。";
            lock (_cfgLock)
            {
                int n = Config.CustomReportModes.RemoveAll(m => m.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (n > 0) SaveConfigLocked();
                return n > 0 ? $"已删除报点模式「{name.Trim()}」" : $"未找到报点模式「{name.Trim()}」";
            }
        }

        return $"未知操作 action={action}，支持 list / switch / upsert / remove。";
    }

    public string Control(string action, string? reason, bool? enablePeriodicReport, bool? enablePresenceEvents,
        int? awayThresholdSeconds, long? ownerId, string? qqSuiteUrl, string? weatherSuiteUrl,
        string? deskPetBridgePath, string? webhookUrl, string? emitContent, string? emitSource, string? emitPriority,
        string? sceneMode = null, bool? sceneModeEnabled = null)
    {
        string act = (action ?? "status").Trim().ToLowerInvariant();
        if (act == "scene_mode")
            return SetDndMode(sceneMode, sceneModeEnabled ?? true);
        if (act == "pause")
        {
            _paused = true;
            _pauseReason = reason?.Trim() ?? "手动暂停";
            lock (_cfgLock)
            {
                Config.Paused = true;
                Config.PauseReason = _pauseReason;
                SaveConfigLocked();
            }
            return $"已暂停全部主动事件调度（原因：{_pauseReason}）。";
        }
        if (act == "resume")
        {
            _paused = false;
            _pauseReason = "";
            lock (_cfgLock)
            {
                Config.Paused = false;
                Config.PauseReason = "";
                SaveConfigLocked();
            }
            ResetPeriodicSchedule();
            return "已恢复主动事件调度。";
        }
        if (act == "notify_interaction")
        {
            NotifyInteraction(resetStudy: true);
            return "已记录用户互动，按需重置调度计数。";
        }
        if (act == "emit")
        {
            if (string.IsNullOrWhiteSpace(emitContent)) return "手动触发事件请提供 emitContent。";
            EventInboxItem item = Dispatcher.EnqueueInbox(
                emitSource ?? "manual", "manual", emitPriority ?? "P1", "手动事件", emitContent.Trim());
            return $"已推入事件 #{item.Sequence} 到收件箱。";
        }
        if (act == "configure")
        {
            lock (_cfgLock)
            {
                if (enablePeriodicReport != null) Config.EnablePeriodicReport = enablePeriodicReport.Value;
                if (enablePresenceEvents != null) Config.EnablePresenceEvents = enablePresenceEvents.Value;
                if (awayThresholdSeconds != null) Config.AwayThresholdSeconds = awayThresholdSeconds.Value;
                if (ownerId != null) Config.OwnerId = ownerId.Value;
                if (qqSuiteUrl != null) Config.QQSuiteUrl = qqSuiteUrl.Trim();
                if (weatherSuiteUrl != null) Config.WeatherSuiteUrl = weatherSuiteUrl.Trim();
                if (deskPetBridgePath != null) Config.DeskPetBridgePath = deskPetBridgePath.Trim();
                if (webhookUrl != null) Config.WebhookUrl = webhookUrl.Trim();
                Config.Normalize();
                SaveConfigLocked();
            }
            return GetStatusText();
        }
        return GetStatusText();
    }

    // ==================== 内部解析 & 持久化 ====================

    /// <summary>勿扰开关（只保留 dnd / 勿扰 一种），关掉时补一条跳过汇总。</summary>
    private string SetDndMode(string? mode, bool enabled)
    {
        string raw = string.IsNullOrWhiteSpace(mode) ? "dnd" : mode.Trim();
        if (!raw.Equals("dnd", StringComparison.OrdinalIgnoreCase) && raw != "勿扰")
            return $"未知场景模式「{raw}」，现在只保留勿扰（dnd 或 勿扰）";

        bool wasSilenced = IsSilenced;
        lock (_cfgLock)
        {
            Config.MasterDndMode = enabled;
            SaveConfigLocked();
        }

        if (wasSilenced && !IsSilenced)
        {
            int skipped = _silencedSkips;
            _silencedSkips = 0;
            if (skipped > 0)
            {
                _ = Dispatcher.DispatchAsync("system", "silence_resume", "P2", "静默结束",
                    $"（静默期共跳过 {skipped} 次调度，现已恢复主动事件）");
            }
            return $"勿扰模式已关闭，静默期跳过 {skipped} 次调度，已恢复调度";
        }

        return $"勿扰模式已{(enabled ? "开启" : "关闭")}";
    }

    private (TimingSpec Spec, string Prompt, bool ResetOnInteraction) ResolveActiveReport()    {
        TimingSpec globalSpec = new()
        {
            Mode = Config.UpdateTimingMode,
            IntervalSeconds = Config.UpdateInterval,
            RandomOffsetSeconds = Config.UpdateRandomOffset,
            IntervalMultiplier = Config.UpdateIntervalMultiplier,
            MaxRetryCount = Config.UpdateMaxRetryCount,
            StepSeconds = Config.UpdateStepSeconds,
            MaxIntervalSeconds = Config.UpdateMaxIntervalSeconds,
            SequenceSeconds = Config.UpdateSequenceSeconds,
            SequenceLoop = Config.UpdateSequenceLoop,
            ClockTimes = Config.UpdateClockTimes,
            ActiveTimeWindow = Config.UpdateActiveTimeWindow,
            ActiveDayBits = Config.UpdateActiveDayBits,
            MinIntervalFloor = 5,
        };

        CustomReportMode? custom = Config.CustomReportModes.FirstOrDefault(
            m => m.Enabled && m.Name.Equals(Config.ActiveReportModeName, StringComparison.OrdinalIgnoreCase));
        if (custom == null)
            return (globalSpec, Config.UpdatePrompt, Config.ResetCountdownOnInteraction);

        TimingSpec spec = custom.IndependentActivity ? custom.ToTimingSpec(5) : globalSpec;
        bool reset = custom.ResetOnInteraction ?? Config.ResetCountdownOnInteraction;
        return (spec, string.IsNullOrWhiteSpace(custom.Prompt) ? Config.UpdatePrompt : custom.Prompt, reset);
    }

    private sealed record TrackBResolved(string TaskName, string? BoundMode, string SourceLabel, string Prompt,
        string TriggerMode, TimingSpec Timing, bool AutoLoop, int MaxTimes, bool ResetOnInteraction);

    private TrackBResolved ResolveTrackBEffective()
    {
        TrackBTaskItem? item = !string.IsNullOrWhiteSpace(Config.ActiveTrackBTaskName)
            ? Config.TrackBTasks.FirstOrDefault(t => t.Name.Equals(Config.ActiveTrackBTaskName, StringComparison.OrdinalIgnoreCase))
            : null;

        string? bound = item?.BoundReportModeName ?? Config.TrackBBoundReportModeName;
        bool follow = item?.FollowBoundTiming ?? Config.TrackBFollowBoundTiming;
        string mode = EventDispatcher.NormalizeMode(item?.TriggerMode ?? Config.TrackBTriggerMode);
        bool autoLoop = item?.AutoLoop ?? Config.TrackBAutoLoop;
        int maxTimes = item?.MaxTimes ?? Config.TrackBMaxTimes;
        bool reset = item?.ResetOnInteraction ?? Config.TrackBResetOnInteraction;
        TimingSpec ownSpec = item?.ToTimingSpec(5) ?? new TimingSpec
        {
            Mode = Config.TrackBTimingMode,
            IntervalSeconds = Config.TrackBIntervalSeconds,
            RandomOffsetSeconds = Config.TrackBRandomOffsetSeconds,
            IntervalMultiplier = Config.TrackBIntervalMultiplier,
            MaxRetryCount = Config.TrackBMaxRetryCount,
            StepSeconds = Config.TrackBStepSeconds,
            MaxIntervalSeconds = Config.TrackBMaxIntervalSeconds,
            SequenceSeconds = Config.TrackBSequenceSeconds,
            SequenceLoop = Config.TrackBSequenceLoop,
            ClockTimes = Config.TrackBClockTimes,
            ActiveTimeWindow = Config.TrackBActiveTimeWindow,
            ActiveDayBits = Config.TrackBActiveDayBits,
            MinIntervalFloor = 5,
        };

        if (bound == "__DEFAULT__")
        {
            var (repSpec, repPrompt, _) = ResolveActiveReport();
            return new TrackBResolved(item?.Name ?? "默认官方报点", bound, "多开·默认",
                string.IsNullOrWhiteSpace(item?.Prompt) ? repPrompt : item.Prompt,
                mode, follow ? repSpec : ownSpec, autoLoop, maxTimes, reset);
        }
        if (bound == "__STUDY__")
        {
            TimingSpec studySpec = new() { Mode = TimingMode.Fixed, IntervalSeconds = Config.StudyBaseIntervalSeconds, MinIntervalFloor = 10 };
            return new TrackBResolved(item?.Name ?? "专注学习副轨", bound, "多开·学习",
                string.IsNullOrWhiteSpace(item?.Prompt) ? Config.StudyPrompt : item.Prompt,
                mode, follow ? studySpec : ownSpec, autoLoop, maxTimes, reset);
        }
        if (!string.IsNullOrWhiteSpace(bound))
        {
            CustomReportMode? custom = Config.CustomReportModes.FirstOrDefault(m => m.Name.Equals(bound, StringComparison.OrdinalIgnoreCase));
            if (custom != null)
                return new TrackBResolved(item?.Name ?? custom.Name, bound, $"多开·{custom.Name}",
                    string.IsNullOrWhiteSpace(item?.Prompt) ? custom.Prompt : item.Prompt,
                    mode, follow ? custom.ToTimingSpec(5) : ownSpec, autoLoop, maxTimes, reset);
        }

        string tName = item?.Name ?? Config.TrackBTaskName;
        string tPrompt = !string.IsNullOrWhiteSpace(item?.Prompt) ? item.Prompt : Config.TrackBPrompt;
        return new TrackBResolved(tName, null, "自建", tPrompt, mode, ownSpec, autoLoop, maxTimes, reset);
    }

    private static string? NormalizeBoundModeName(string? bound)
    {
        if (string.IsNullOrWhiteSpace(bound)) return null;
        string s = bound.Trim();
        if (s is "__DEFAULT__" or "默认" or "官方") return "__DEFAULT__";
        if (s is "__STUDY__" or "学习模式" or "专注学习") return "__STUDY__";
        return s;
    }

    private void SaveConfigLocked() => Config.Save(_configPath);

    private void SaveBombardState()
    {
        try
        {
            List<BombardTaskItem> snap;
            lock (_bombardLock) snap = [.. _bombardTasks.Take(50)];
            Directory.CreateDirectory(Path.GetDirectoryName(BombardStatePath)!);
            string tmp = BombardStatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }), Encoding.UTF8);
            File.Move(tmp, BombardStatePath, overwrite: true);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "保存 bombard_state.json 失败"); }
    }

    private void LoadBombardState()
    {
        try
        {
            if (!File.Exists(BombardStatePath)) return;
            List<BombardTaskItem>? loaded = JsonSerializer.Deserialize<List<BombardTaskItem>>(File.ReadAllText(BombardStatePath, Encoding.UTF8));
            if (loaded == null) return;
            lock (_bombardLock)
            {
                _bombardTasks.Clear();
                foreach (BombardTaskItem item in loaded)
                {
                    if (item.Status is BombardTaskStatus.Bombarding or BombardTaskStatus.Pending && item.NextTriggerAt < DateTime.Now)
                        item.NextTriggerAt = DateTime.Now.AddSeconds(5);
                    _bombardTasks.Add(item);
                }
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "加载 bombard_state.json 失败"); }
    }

    private void SaveTrackBState()
    {
        try
        {
            lock (_trackBLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TrackBStatePath)!);
                JsonObject obj = new()
                {
                    ["Enabled"] = Config.TrackBEnabled,
                    ["ActiveTaskName"] = Config.ActiveTrackBTaskName,
                    ["TaskName"] = TrackBCurrentTask,
                    ["TriggeredCount"] = TrackBTriggeredCount,
                    ["NextTriggerAt"] = TrackBNextTriggerAt?.ToString("O"),
                    ["UpdatedAt"] = DateTime.Now.ToString("O")
                };
                string tmp = TrackBStatePath + ".tmp";
                File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }), Encoding.UTF8);
                File.Move(tmp, TrackBStatePath, overwrite: true);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "保存 trackb_state.json 失败"); }
    }

    private void LoadTrackBState()
    {
        try
        {
            TrackBResolved eff = ResolveTrackBEffective();
            TrackBCurrentTask = eff.TaskName;
            if (!File.Exists(TrackBStatePath)) return;
            JsonObject? obj = JsonNode.Parse(File.ReadAllText(TrackBStatePath, Encoding.UTF8))?.AsObject();
            if (obj == null) return;

            bool enabled = obj["Enabled"]?.GetValue<bool>() ?? false;
            TrackBTriggeredCount = Math.Max(0, obj["TriggeredCount"]?.GetValue<int>() ?? 0);
            string? nextStr = obj["NextTriggerAt"]?.GetValue<string>();
            if (enabled && Config.MasterTrackBMode)
            {
                Config.TrackBEnabled = true;
                TrackBNextTriggerAt = DateTime.TryParse(nextStr, out DateTime parsed) && parsed > DateTime.Now
                    ? parsed
                    : DateTime.Now.AddSeconds(5);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "加载 trackb_state.json 失败"); }
    }
}
