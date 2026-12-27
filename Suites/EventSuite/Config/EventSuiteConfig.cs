using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Elvi.EventSuite.Core;

namespace Elvi.EventSuite.Config;

public enum ScheduledTaskType
{
    Recurring = 0,
    OneTime = 1,
}

public enum TimingMode
{
    Exponential = 0,
    Fixed = 1,
    Linear = 2,
    Sequence = 3,
    DailyClock = 4,
}

public sealed class TimingSpec
{
    public TimingMode Mode { get; set; } = TimingMode.Exponential;
    public int IntervalSeconds { get; set; } = 90;
    public int RandomOffsetSeconds { get; set; } = 30;
    public int IntervalMultiplier { get; set; } = 3;
    public int MaxRetryCount { get; set; } = 4;
    public int StepSeconds { get; set; } = 30;
    public int MaxIntervalSeconds { get; set; }
    public string SequenceSeconds { get; set; } = "30,60,180,300";
    public bool SequenceLoop { get; set; }
    public string ClockTimes { get; set; } = "09:00,12:00,18:00";
    public string ActiveTimeWindow { get; set; } = "";
    public int ActiveDayBits { get; set; }
    public int MinIntervalFloor { get; set; } = 5;
}

public sealed class ScheduledTaskItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Message { get; set; } = "";
    public ScheduledTaskType Type { get; set; } = ScheduledTaskType.Recurring;
    public int RecurringDayBits { get; set; }
    public int Hour { get; set; }
    public int Minute { get; set; }
    public DateTime? TriggerTimeUtc { get; set; }
    public bool Enabled { get; set; } = true;
    public string? LastTriggerDate { get; set; }
    /// <summary>一次性任务在关机错过后，若在补偿窗（<=6h）内重启则补发一次。</summary>
    public bool FireOnBootIfMissed { get; set; } = true;
    public bool MissedFired { get; set; }
    /// <summary>Poke / QQ / Bubble / Both</summary>
    public string DispatchMode { get; set; } = "Poke";

    public bool IsDayMatched(DayOfWeek dayOfWeek) =>
        RecurringDayBits == 0 || (RecurringDayBits & (1 << (int)dayOfWeek)) != 0;

    [JsonIgnore]
    public string Display =>
        Type == ScheduledTaskType.Recurring
            ? $"{(RecurringDayBits == 0 ? "每天" : TimingEngine.FormatDayBits(RecurringDayBits))} {Hour:00}:{Minute:00} — {Name} [{DispatchMode}]"
            : $"临时 {TriggerTimeUtc?.ToLocalTime():MM-dd HH:mm} — {Name} [{DispatchMode}]";
}

public sealed class CustomReportMode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool IndependentActivity { get; set; }
    public TimingMode TimingMode { get; set; } = TimingMode.Exponential;
    public int IntervalSeconds { get; set; } = 600;
    public int RandomOffsetSeconds { get; set; } = 30;
    public int IntervalMultiplier { get; set; } = 3;
    public int MaxRetryCount { get; set; } = 4;
    public int StepSeconds { get; set; } = 30;
    public int MaxIntervalSeconds { get; set; }
    public string SequenceSeconds { get; set; } = "30,60,180,300";
    public bool SequenceLoop { get; set; }
    public string ClockTimes { get; set; } = "09:00,12:00,18:00";
    public string ActiveTimeWindow { get; set; } = "";
    public int ActiveDayBits { get; set; }
    public bool? ResetOnInteraction { get; set; }

    public TimingSpec ToTimingSpec(int minFloor = 5) => new()
    {
        Mode = TimingMode,
        IntervalSeconds = IntervalSeconds,
        RandomOffsetSeconds = RandomOffsetSeconds,
        IntervalMultiplier = IntervalMultiplier,
        MaxRetryCount = MaxRetryCount,
        StepSeconds = StepSeconds,
        MaxIntervalSeconds = MaxIntervalSeconds,
        SequenceSeconds = SequenceSeconds,
        SequenceLoop = SequenceLoop,
        ClockTimes = ClockTimes,
        ActiveTimeWindow = ActiveTimeWindow,
        ActiveDayBits = ActiveDayBits,
        MinIntervalFloor = minFloor,
    };
}

public sealed class TrackBTaskItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string? BoundReportModeName { get; set; }
    public bool FollowBoundTiming { get; set; } = true;
    /// <summary>Silent / Bubble / QQ / Poke</summary>
    public string TriggerMode { get; set; } = "Poke";
    public bool AutoLoop { get; set; } = true;
    public int MaxTimes { get; set; }

    public TimingMode TimingMode { get; set; } = TimingMode.Fixed;
    public int IntervalSeconds { get; set; } = 900;
    public int RandomOffsetSeconds { get; set; }
    public int IntervalMultiplier { get; set; } = 2;
    public int MaxRetryCount { get; set; } = 4;
    public int StepSeconds { get; set; } = 60;
    public int MaxIntervalSeconds { get; set; }
    public string SequenceSeconds { get; set; } = "300,600,900,1800";
    public bool SequenceLoop { get; set; }
    public string ClockTimes { get; set; } = "10:00,15:00,20:00";
    public string ActiveTimeWindow { get; set; } = "";
    public int ActiveDayBits { get; set; }
    public bool ResetOnInteraction { get; set; }

    public TimingSpec ToTimingSpec(int minFloor = 5) => new()
    {
        Mode = TimingMode,
        IntervalSeconds = IntervalSeconds,
        RandomOffsetSeconds = RandomOffsetSeconds,
        IntervalMultiplier = IntervalMultiplier,
        MaxRetryCount = MaxRetryCount,
        StepSeconds = StepSeconds,
        MaxIntervalSeconds = MaxIntervalSeconds,
        SequenceSeconds = SequenceSeconds,
        SequenceLoop = SequenceLoop,
        ClockTimes = ClockTimes,
        ActiveTimeWindow = ActiveTimeWindow,
        ActiveDayBits = ActiveDayBits,
        MinIntervalFloor = minFloor,
    };
}

public sealed class EventSuiteConfig
{
    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18772;
    public int EventInboxMaxSize { get; set; } = 200;

    // 跨套件派发与聚合目标
    public long OwnerId { get; set; } = 0;
    public string QQSuiteUrl { get; set; } = "http://127.0.0.1:18769";
    public string WeatherSuiteUrl { get; set; } = "http://127.0.0.1:18771";
    public string BlackBoxSuiteUrl { get; set; } = "http://127.0.0.1:18773";
    public string PetSuiteUrl { get; set; } = "http://127.0.0.1:18775";
    public string DeskPetBridgePath { get; set; } = "";
    public string WebhookUrl { get; set; } = "";

    // 周期巡检 / 主动报点（独立环境默认关闭，按需启用避免无意义唤醒消耗 Token）
    public bool EnablePeriodicReport { get; set; } = false;
    public string UpdatePrompt { get; set; } =
        "(系统周期报点：检查手头工程/定时待办或环境状态；若无待办则静默退回即可。)";
    public TimingMode UpdateTimingMode { get; set; } = TimingMode.Exponential;
    public int UpdateInterval { get; set; } = 600;
    public int UpdateRandomOffset { get; set; } = 30;
    public int UpdateIntervalMultiplier { get; set; } = 3;
    public int UpdateMaxRetryCount { get; set; } = 4;
    public int UpdateStepSeconds { get; set; } = 30;
    public int UpdateMaxIntervalSeconds { get; set; } = 3600;
    public string UpdateSequenceSeconds { get; set; } = "60,180,300,600";
    public bool UpdateSequenceLoop { get; set; } = false;
    public string UpdateClockTimes { get; set; } = "09:00,12:00,18:00";
    public string UpdateActiveTimeWindow { get; set; } = "";
    public int UpdateActiveDayBits { get; set; } = 0;
    public bool ResetCountdownOnInteraction { get; set; } = true;
    public string ActiveReportModeName { get; set; } = "巡检";
    public List<CustomReportMode> CustomReportModes { get; set; } = [];

    // 定时任务总控
    public bool MasterScheduledTask { get; set; } = true;
    public List<ScheduledTaskItem> ScheduledTasks { get; set; } = [];

    // Track B 第二主轨
    public bool MasterTrackBMode { get; set; } = true;
    public bool TrackBEnabled { get; set; } = false;
    public string? ActiveTrackBTaskName { get; set; }
    public string? TrackBBoundReportModeName { get; set; }
    public bool TrackBFollowBoundTiming { get; set; } = true;
    public string TrackBTaskName { get; set; } = "提醒喝水休息";
    public string TrackBTriggerMode { get; set; } = "Poke";
    public bool TrackBAutoLoop { get; set; } = true;
    public int TrackBMaxTimes { get; set; } = 0;
    public string TrackBPrompt { get; set; } = "[系统] 第二主轨事件「{task}」触发：请轻量关注或向用户提醒。";
    public TimingMode TrackBTimingMode { get; set; } = TimingMode.Fixed;
    public int TrackBIntervalSeconds { get; set; } = 900;
    public int TrackBRandomOffsetSeconds { get; set; } = 0;
    public int TrackBIntervalMultiplier { get; set; } = 2;
    public int TrackBMaxRetryCount { get; set; } = 4;
    public int TrackBStepSeconds { get; set; } = 60;
    public int TrackBMaxIntervalSeconds { get; set; } = 0;
    public string TrackBSequenceSeconds { get; set; } = "300,600,900,1800";
    public bool TrackBSequenceLoop { get; set; } = false;
    public string TrackBClockTimes { get; set; } = "10:00,15:00,20:00";
    public string TrackBActiveTimeWindow { get; set; } = "";
    public int TrackBActiveDayBits { get; set; } = 0;
    public bool TrackBResetOnInteraction { get; set; } = false;
    public List<TrackBTaskItem> TrackBTasks { get; set; } = [];

    // Bombard 连环催办轰炸
    public bool MasterBombardMode { get; set; } = true;
    public int BombardDefaultIntervalSeconds { get; set; } = 30;
    public int BombardDefaultMaxRounds { get; set; } = 5;
    public int BombardDefaultEscalateRound { get; set; } = 3;

    // 专注学习（45+10 黄金节律）
    public bool MasterStudyMode { get; set; } = true;
    public bool StudyModeEnabled { get; set; } = false;
    public int StudyBaseIntervalSeconds { get; set; } = 30;
    public int StudyStepSeconds { get; set; } = 50;
    public int StudyMaxIntervalSeconds { get; set; } = 230;
    public int StudySessionMinutes { get; set; } = 45;
    public int StudyBreakMinutes { get; set; } = 10;
    public int StudyBreakIntervalSeconds { get; set; } = 180;
    public string StudyPrompt { get; set; } =
        "【专注督导】核查当前状态；专心则保持静默，若分心/切游戏可提醒收心并调用 event_study reset_focus 重置紧逼阶梯。";

    // 睡眠模式
    public bool MasterSleepMode { get; set; } = true;
    public int SleepDefaultHours { get; set; } = 8;
    public int SleepDefaultMinutes { get; set; } = 0;
    public string SleepWakePrompt { get; set; } = "(睡眠定时已到，恢复主动事件调度)";

    // Windows 键鼠空闲与用户在场感知（来自 SystemEventService）
    public bool EnablePresenceEvents { get; set; } = false;
    public int AwayThresholdSeconds { get; set; } = 120;
    public bool PausePeriodicReportWhenAway { get; set; } = true;
    /// <summary>离席多久才播报一条（秒，迟滞）：短暂离开不打扰，0 表示沿用 AwayThresholdSeconds。</summary>
    public int PresenceNotifyMinAwaySeconds { get; set; } = 300;
    /// <summary>两次离席播报的最小间隔（秒），避免来回切换刷屏。</summary>
    public int PresenceNotifyCooldownSeconds { get; set; } = 600;

    // 勿扰模式（对应 Alife SystemEventBoost 的 MasterDndMode）
    /// <summary>勿扰：主动派发全部静默，只在内存里计数，关闭时给一条汇总。</summary>
    public bool MasterDndMode { get; set; }

    // 启停提示（对应 Alife SystemEventBoost 的 StartPrompt / DestroyPrompt）
    /// <summary>启动时是否派发 system_start 事件唤醒 AI；默认 false（彻底静默，仅记日志）。</summary>
    public bool EmitStartPrompt { get; set; } = false;
    public string StartPrompt { get; set; } = "(系统状态已重置，可以正常调度)";
    public string DestroyPrompt { get; set; } = "(系统正在关闭，不要执行强功能指令)";

    // 启停提示节流：批量重启/重新部署时不往会话里刷屏
    /// <summary>距上次播报启动不足该秒数则跳过，0 表示每次启动都播报。</summary>
    public int StartPromptCooldownSeconds { get; set; } = 600;
    /// <summary>进程存活不足该秒数就退出时视为重启，不播报关闭提示，0 表示总是播报。</summary>
    public int StopPromptMinUptimeSeconds { get; set; } = 120;

    // 暂停状态持久化：重启后仍保持暂停，不会被开机自启悄悄恢复
    public bool Paused { get; set; }
    public string PauseReason { get; set; } = "";

    // 自主心声与轻回访（默认关闭，按需开启）
    public AutonomyConfig Autonomy { get; set; } = new();

    private static readonly JsonSerializerOptions SaveJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static EventSuiteConfig LoadOrCreate(string path)
    {
        EventSuiteConfig cfg;
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            cfg = JsonSerializer.Deserialize<EventSuiteConfig>(json) ?? new EventSuiteConfig();
            cfg.Normalize();
            return cfg;
        }

        cfg = new EventSuiteConfig();
        cfg.Normalize();
        cfg.EnsureDefaultCustomModes();
        cfg.Save(path);
        return cfg;
    }

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(ListenHost)) ListenHost = "127.0.0.1";
        if (HttpPort <= 0 || HttpPort > 65535) HttpPort = 18772;
        EventInboxMaxSize = Math.Clamp(EventInboxMaxSize, 20, 2000);
        if (OwnerId < 0) OwnerId = 0;
        if (string.IsNullOrWhiteSpace(QQSuiteUrl)) QQSuiteUrl = "http://127.0.0.1:18769";
        QQSuiteUrl = QQSuiteUrl.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(WeatherSuiteUrl)) WeatherSuiteUrl = "http://127.0.0.1:18771";
        WeatherSuiteUrl = WeatherSuiteUrl.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(BlackBoxSuiteUrl)) BlackBoxSuiteUrl = "http://127.0.0.1:18773";
        BlackBoxSuiteUrl = BlackBoxSuiteUrl.TrimEnd('/');
        AwayThresholdSeconds = Math.Clamp(AwayThresholdSeconds, 15, 7200);
        PresenceNotifyMinAwaySeconds = Math.Clamp(PresenceNotifyMinAwaySeconds, 0, 7200);
        PresenceNotifyCooldownSeconds = Math.Clamp(PresenceNotifyCooldownSeconds, 0, 86400);
        StartPromptCooldownSeconds = Math.Clamp(StartPromptCooldownSeconds, 0, 86400);
        StopPromptMinUptimeSeconds = Math.Clamp(StopPromptMinUptimeSeconds, 0, 3600);
        StudyBaseIntervalSeconds = Math.Clamp(StudyBaseIntervalSeconds, 10, 3600);
        StudyStepSeconds = Math.Clamp(StudyStepSeconds, 1, 600);
        StudyMaxIntervalSeconds = Math.Max(StudyBaseIntervalSeconds, StudyMaxIntervalSeconds);
        StudySessionMinutes = Math.Clamp(StudySessionMinutes, 5, 180);
        StudyBreakMinutes = Math.Clamp(StudyBreakMinutes, 1, 60);
        StudyBreakIntervalSeconds = Math.Clamp(StudyBreakIntervalSeconds, 30, 1800);
        BombardDefaultIntervalSeconds = Math.Clamp(BombardDefaultIntervalSeconds, 5, 3600);
        BombardDefaultMaxRounds = Math.Clamp(BombardDefaultMaxRounds, 0, 100);
        BombardDefaultEscalateRound = Math.Clamp(BombardDefaultEscalateRound, 0, 100);
        CustomReportModes ??= [];
        ScheduledTasks ??= [];
        TrackBTasks ??= [];
        Autonomy ??= new AutonomyConfig();
        Autonomy.DailySoftMax = Math.Clamp(Autonomy.DailySoftMax, 1, 30);
        Autonomy.MinGapMinutes = Math.Clamp(Autonomy.MinGapMinutes, 5, 480);
        Autonomy.AfterUserReplyCooldownMinutes = Math.Clamp(Autonomy.AfterUserReplyCooldownMinutes, 0, 240);
        Autonomy.MaxUnansweredStreak = Math.Clamp(Autonomy.MaxUnansweredStreak, 1, 10);
        Autonomy.CheckIntervalSeconds = Math.Clamp(Autonomy.CheckIntervalSeconds, 15, 600);
        Autonomy.ThoughtWindowSeconds = Math.Clamp(Autonomy.ThoughtWindowSeconds, 30, 1800);
    }

    public void EnsureDefaultCustomModes()
    {
        if (CustomReportModes.Count == 0)
        {
            CustomReportModes.Add(new CustomReportMode
            {
                Name = "巡检",
                Prompt = "(巡检：若当前有待办任务则推进执行；若无待办保持静默待命。)",
                Enabled = true,
                TimingMode = TimingMode.Exponential,
                IntervalSeconds = 600,
            });
        }
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, SaveJsonOpts), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class AutonomyConfig
{
    public bool Enabled { get; set; } = false;
    public int DailySoftMax { get; set; } = 5;
    public int MinGapMinutes { get; set; } = 45;
    public int AfterUserReplyCooldownMinutes { get; set; } = 30;
    public int MaxUnansweredStreak { get; set; } = 3;
    public int QuietStartHour { get; set; } = 23;
    public int QuietEndHour { get; set; } = 9;
    public int CheckIntervalSeconds { get; set; } = 60;
    public int ThoughtWindowSeconds { get; set; } = 600;
    /// <summary>是否拦截全屏应用（如游戏）；默认 false（打游戏不拦念头）</summary>
    public bool RespectFullscreen { get; set; } = false;
}
