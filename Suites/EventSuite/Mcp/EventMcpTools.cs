using System.ComponentModel;
using System.Text.Json;
using Elvi.EventSuite.Mcp;
using ModelContextProtocol.Server;

namespace Elvi.EventSuite.Mcp;

[McpServerToolType]
public sealed class EventMcpTools(IEventBackend backend)
{
    private static Dictionary<string, JsonElement> BuildArgs(params (string Key, object? Val)[] pairs)
    {
        Dictionary<string, JsonElement> d = [];
        foreach (var (k, v) in pairs)
        {
            if (v != null)
                d[k] = JsonSerializer.SerializeToElement(v);
        }
        return d;
    }

    [McpServerTool(Name = "event_poll_events")]
    [Description("拉取或查看主动事件汇总收件箱（涵盖定时任务、Track B、连环催办、学习监督、在场变化及 WeatherSuite 转发的天气预警/突变/晨报）。")]
    public Task<string> EventPollEvents(
        [Description("最多返回条数（1-200，默认 20）")] int maxCount = 20,
        [Description("true=取出并消费（默认）；false=仅查看不移除")] bool consume = true,
        [Description("可选按来源过滤：scheduled / trackb / bombard / study / sleep / presence / report / weather / manual")] string? sourceFilter = null,
        [Description("可选按事件类型过滤")] string? kindFilter = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventPollEvents", BuildArgs(
            ("maxCount", maxCount), ("consume", consume),
            ("sourceFilter", sourceFilter), ("kindFilter", kindFilter)), ct);

    [McpServerTool(Name = "event_status")]
    [Description("查看 Elvi.EventSuite 运行状态（睡眠、专注学习、Track B 倒计时、连环催办、定时任务、Windows 键鼠空闲与在场、跨套件通道与聚合未读事件）。")]
    public Task<string> EventStatus(
        [Description("是否附带探测 QQ(18769) / Weather(18771) 在线与未读汇总，默认 true")] bool includeEcosystem = true,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventStatus", BuildArgs(("includeEcosystem", includeEcosystem)), ct);

    [McpServerTool(Name = "event_manage_scheduled")]
    [Description("管理定时任务与定点 Awake 报时。action=list/add_recurring/add_once/remove/awake；dispatchMode=Poke/QQ/Bubble/Both。")]
    public Task<string> EventManageScheduled(
        [Description("操作：list / add_recurring / add_once / remove / awake")] string action = "list",
        [Description("任务名称（add_*/remove 时使用）")] string? name = null,
        [Description("触发内容/备注")] string? message = null,
        [Description("循环任务小时（0-23）")] int? hour = null,
        [Description("循环任务分钟（0-59）")] int? minute = null,
        [Description("循环星期（如 1,2,3,4,5 或 周一,周三；留空=每天）")] string? daysOfWeek = null,
        [Description("一次性任务延迟分钟数（add_once 时使用）")] int? afterMinutes = null,
        [Description("派发通道：Poke(默认入站唤醒) / QQ(直推私聊) / Bubble(桌宠气泡) / Both")] string? dispatchMode = null,
        [Description("Awake 报时时间（如 \"07:30\"、\"30m\"、\"2h\" 或 ISO-8601）")] string? awakeTime = null,
        [Description("一次性任务目标时刻（add_once 优先于 afterMinutes；如 \"08:00\" 已过则顺延明日，或完整 \"yyyy-MM-dd HH:mm\"/ISO-8601）")] string? atTime = null,
        [Description("一次性任务关机错过后是否重启补发（<=6h 窗内补一次，默认 true）")] bool? fireOnBootIfMissed = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventManageScheduled", BuildArgs(
            ("action", action), ("name", name), ("message", message),
            ("hour", hour), ("minute", minute), ("daysOfWeek", daysOfWeek),
            ("afterMinutes", afterMinutes), ("dispatchMode", dispatchMode), ("awakeTime", awakeTime),
            ("atTime", atTime), ("fireOnBootIfMissed", fireOnBootIfMissed)), ct);

    [McpServerTool(Name = "event_track_b")]
    [Description("管理 Track B 第二主轨并行主动事件：支持自建任务或绑定主报点/学习模式、5 种计时策略及 Silent/Bubble/QQ/Poke 通道。")]
    public Task<string> EventTrackB(
        [Description("操作：list / create / start / switch / snooze / complete / remove")] string action = "list",
        [Description("任务名或要切换的多开模式名（默认 / 学习模式 / 自定义模式名）")] string? name = null,
        [Description("多开绑定模式名（__DEFAULT__ / __STUDY__ / 自定义报点名）")] string? bindReportMode = null,
        [Description("提醒文本（支持 {task} 占位）")] string? prompt = null,
        [Description("触发通道：Poke / QQ / Bubble / Silent")] string? triggerMode = null,
        [Description("计时策略：Fixed / Exponential / Linear / Sequence / DailyClock")] string? timingMode = null,
        [Description("基础间隔秒数")] int? intervalSeconds = null,
        [Description("线性步进秒数")] int? stepSeconds = null,
        [Description("最大间隔封顶秒数")] int? maxIntervalSeconds = null,
        [Description("自定义时间序列（如 \"1m,5m,15m\"）")] string? sequenceSeconds = null,
        [Description("定点时刻表（如 \"09:00,14:00\" 或 \":00,:30\"）")] string? clockTimes = null,
        [Description("活跃时段窗（如 \"08:00-23:00\"）")] string? activeTimeWindow = null,
        [Description("最大触发次数（0=不限）")] int? maxTimes = null,
        [Description("是否自动循环")] bool? autoLoop = null,
        [Description("绑定主模式时是否沿用其计时策略")] bool? followBoundTiming = null,
        [Description("snooze 延迟分钟数")] int? snoozeMinutes = null,
        [Description("用户互动时是否重置 Track B 计数")] bool? resetOnInteraction = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventTrackB", BuildArgs(
            ("action", action), ("name", name), ("bindReportMode", bindReportMode),
            ("prompt", prompt), ("triggerMode", triggerMode), ("timingMode", timingMode),
            ("intervalSeconds", intervalSeconds), ("stepSeconds", stepSeconds),
            ("maxIntervalSeconds", maxIntervalSeconds), ("sequenceSeconds", sequenceSeconds),
            ("clockTimes", clockTimes), ("activeTimeWindow", activeTimeWindow),
            ("maxTimes", maxTimes), ("autoLoop", autoLoop), ("followBoundTiming", followBoundTiming),
            ("snoozeMinutes", snoozeMinutes), ("resetOnInteraction", resetOnInteraction)), ct);

    [McpServerTool(Name = "event_bombard")]
    [Description("连环催办轰炸：短间隔连续催办，达 escalateRound 自动升级 QQ 私聊 + 桌宠双轨直推，直到 stop/clear。")]
    public Task<string> EventBombard(
        [Description("操作：list / start / stop / clear")] string action = "list",
        [Description("催办任务名称或关键词")] string? task = null,
        [Description("每轮催促文案（可选）")] string? prompt = null,
        [Description("间隔秒数（5-3600，默认 30）")] int? intervalSeconds = null,
        [Description("最大轮数（0=无限，默认 5）")] int? maxRounds = null,
        [Description("第几轮起升级 QQ 私聊 + 桌宠气泡（0=不升级，默认 3）")] int? escalateRound = null,
        [Description("stop 时优先按任务 ID 精确停止")] string? taskId = null,
        [Description("停止原因备注")] string? reason = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventBombard", BuildArgs(
            ("action", action), ("task", task), ("prompt", prompt),
            ("intervalSeconds", intervalSeconds), ("maxRounds", maxRounds),
            ("escalateRound", escalateRound), ("taskId", taskId), ("reason", reason)), ct);

    [McpServerTool(Name = "event_study")]
    [Description("专注学习模式（45+10 黄金节律与专注阶梯自适应退避）。支持 status / enter / break / session / reset_focus / exit。")]
    public Task<string> EventStudy(
        [Description("操作：status / enter / break / session / reset_focus / exit")] string action = "status",
        [Description("初始巡检间隔（秒，默认 30）")] int? baseInterval = null,
        [Description("每轮递增（秒，默认 50）")] int? stepSeconds = null,
        [Description("封顶间隔（秒，默认 230）")] int? maxInterval = null,
        [Description("单轮专注时长（分钟，默认 45）")] int? sessionMinutes = null,
        [Description("放风时长（分钟，默认 10）")] int? breakMinutes = null,
        [Description("reset_focus 原因")] string? reason = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventStudy", BuildArgs(
            ("action", action), ("baseInterval", baseInterval), ("stepSeconds", stepSeconds),
            ("maxInterval", maxInterval), ("sessionMinutes", sessionMinutes),
            ("breakMinutes", breakMinutes), ("reason", reason)), ct);

    [McpServerTool(Name = "event_sleep")]
    [Description("睡眠与唤醒管理：设定睡眠期间暂停非紧急主动推送，到点或用户互动自动唤醒。")]
    public Task<string> EventSleep(
        [Description("操作：sleep / wake")] string action = "sleep",
        [Description("唤醒时间：\"07:30\"、\"90m\"、\"2h\" 或 ISO-8601")] string? wakeupTime = null,
        [Description("睡眠时长（分钟）")] int? durationMinutes = null,
        [Description("true=一直睡到用户互动唤醒（仅未传时间和时长时生效）")] bool? waitForUser = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventSleep", BuildArgs(
            ("action", action), ("wakeupTime", wakeupTime),
            ("durationMinutes", durationMinutes), ("waitForUser", waitForUser)), ct);

    [McpServerTool(Name = "event_report_mode")]
    [Description("管理周期主动报点模式及 5 种灵活计时策略（list / switch / upsert / remove）。")]
    public Task<string> EventReportMode(
        [Description("操作：list / switch / upsert / remove")] string action = "list",
        [Description("模式名称")] string? name = null,
        [Description("提示词")] string? prompt = null,
        [Description("switch 时是否开启周期主动报点总开关（默认关闭避免盲唤醒）")] bool? enablePeriodicReport = null,
        [Description("计时策略：Exponential / Fixed / Linear / Sequence / DailyClock")] string? timingMode = null,
        [Description("基础间隔（秒）")] int? intervalSeconds = null,
        [Description("线性步进（秒）")] int? stepSeconds = null,
        [Description("封顶间隔（秒）")] int? maxIntervalSeconds = null,
        [Description("自定义逗号序列")] string? sequenceSeconds = null,
        [Description("定点时刻表")] string? clockTimes = null,
        [Description("活跃时段窗（如 \"08:00-23:00\"）")] string? activeTimeWindow = null,
        [Description("互动时是否重置倒计时")] bool? resetOnInteraction = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventReportMode", BuildArgs(
            ("action", action), ("name", name), ("prompt", prompt),
            ("enablePeriodicReport", enablePeriodicReport), ("timingMode", timingMode),
            ("intervalSeconds", intervalSeconds), ("stepSeconds", stepSeconds),
            ("maxIntervalSeconds", maxIntervalSeconds), ("sequenceSeconds", sequenceSeconds),
            ("clockTimes", clockTimes), ("activeTimeWindow", activeTimeWindow),
            ("resetOnInteraction", resetOnInteraction)), ct);

    [McpServerTool(Name = "event_control")]
    [Description("全局暂停/恢复、通知用户互动、手动注入事件或更新跨套件参数（pause / resume / notify_interaction / emit / configure / status）。")]
    public Task<string> EventControl(
        [Description("操作：status / pause / resume / notify_interaction / emit / configure")] string action = "status",
        [Description("pause 原因")] string? reason = null,
        [Description("是否开启周期主动报点")] bool? enablePeriodicReport = null,
        [Description("是否开启 Windows 离席/回归在场通知")] bool? enablePresenceEvents = null,
        [Description("离席空闲阈值秒数（15-7200）")] int? awayThresholdSeconds = null,
        [Description("QQ 私聊直推目标 OwnerId")] long? ownerId = null,
        [Description("QQ 套件 HTTP 基址（默认 http://127.0.0.1:18769）")] string? qqSuiteUrl = null,
        [Description("天气套件 HTTP 基址（默认 http://127.0.0.1:18771）")] string? weatherSuiteUrl = null,
        [Description("可选桌宠 bridge.json 绝对路径")] string? deskPetBridgePath = null,
        [Description("可选外部/T3 Webhook 推送 URL")] string? webhookUrl = null,
        [Description("emit 时注入的事件文本")] string? emitContent = null,
        [Description("emit 来源标签")] string? emitSource = null,
        [Description("emit 优先级（P0/P1/P2）")] string? emitPriority = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventControl", BuildArgs(
            ("action", action), ("reason", reason),
            ("enablePeriodicReport", enablePeriodicReport), ("enablePresenceEvents", enablePresenceEvents),
            ("awayThresholdSeconds", awayThresholdSeconds), ("ownerId", ownerId),
            ("qqSuiteUrl", qqSuiteUrl), ("weatherSuiteUrl", weatherSuiteUrl),
            ("deskPetBridgePath", deskPetBridgePath), ("webhookUrl", webhookUrl),
            ("emitContent", emitContent), ("emitSource", emitSource), ("emitPriority", emitPriority)), ct);

    [McpServerTool(Name = "event_todo")]
    [Description("轻量待办小本本（持久化到角色目录 todo.json）。action=list / add / done / undone / remove / clear_done。")]
    public Task<string> EventTodo(
        [Description("操作：list / add / done / undone / remove / clear_done")] string action = "list",
        [Description("待办编号 #ID（done/undone/remove 优先按 ID）")] int? id = null,
        [Description("待办标题（add 必填；done/undone/remove 可作关键词匹配）")] string? title = null,
        [Description("备注（add 可选）")] string? note = null,
        [Description("截止时间/日期文本（add 可选）")] string? due = null,
        [Description("list 时是否包含已完成条目，默认 false")] bool includeDone = false,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventTodo", BuildArgs(
            ("action", action), ("id", id), ("title", title),
            ("note", note), ("due", due), ("includeDone", includeDone)), ct);

    [McpServerTool(Name = "event_thought")]
    [Description("自主心声/轻回访池（持久化至 autonomy.json，统一 5 道门禁与未回退避，自动记账免手动 record_sent）。action=add / list / resolve / remove / status。")]
    public Task<string> EventThought(
        [Description("操作：add / list / resolve / remove / status")] string action = "list",
        [Description("念头编号 #ID（resolve/remove 可选）")] int? id = null,
        [Description("类型：followup（回访）/ hunch（预感）/ care（轻关心）")] string? kind = null,
        [Description("简短主题（add 必填，如「打球回来」）")] string? topic = null,
        [Description("内部心声备注（add 必填）")] string? note = null,
        [Description("触发方式：time（到点）/ on_return（归座）/ either（谁先到算谁）")] string? triggerType = null,
        [Description("多少分钟后触发（time/either 可选，默认 60）")] int? afterMinutes = null,
        [Description("指定触发 ISO 时间（可选）")] string? triggerAt = null,
        [Description("过期小时数（默认 24）")] int? expireHours = null,
        [Description("list 时是否包含历史项")] bool includeHistory = false,
        CancellationToken ct = default)
        => backend.InvokeAsync("EventThought", BuildArgs(
            ("action", action), ("id", id), ("kind", kind), ("topic", topic),
            ("note", note), ("triggerType", triggerType), ("afterMinutes", afterMinutes),
            ("triggerAt", triggerAt), ("expireHours", expireHours), ("includeHistory", includeHistory)), ct);
}
