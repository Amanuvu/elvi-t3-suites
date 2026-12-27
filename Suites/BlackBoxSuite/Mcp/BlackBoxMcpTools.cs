using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Elvi.BlackBoxSuite.Mcp;

[McpServerToolType]
public sealed class BlackBoxMcpTools(IBlackBoxBackend backend)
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

    [McpServerTool(Name = "black_box_current_activity")]
    [Description("直读独立全息感知黑盒的实时体征切片：前台应用与驻留、同屏伴读、击键/滚轮/鼠标动力学、空闲与摄像头在座、声卡与媒体、蓝牙外设、最近剪贴板/截图/文件脉搏。")]
    public Task<string> BlackBoxCurrentActivity(
        [Description("板块选择，默认全部。可选：全部、焦点(foreground)、输入(input)、空闲(idle)、音频(audio)、外设(device)、剪贴板(capture)、摄像头(camera)；可逗号分隔多个")] string section = "全部",
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxCurrentActivity", BuildArgs(("section", section)), ct);

    [McpServerTool(Name = "black_box_clipboard_history")]
    [Description("分页查阅黑盒长期剪贴板知识库与截图视觉闪存库大纲。注意：结果可能包含隐私，切勿外泄敏感凭证。")]
    public Task<string> BlackBoxClipboardHistory(
        [Description("页码，从 1 开始")] int page = 1,
        [Description("每页条数（1~50）")] int pageSize = 10,
        [Description("分类过滤：All/URL/Code/Article/Text/Image")] string category = "All",
        [Description("关键词模糊搜索，留空不限")] string keyword = "",
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxClipboardHistory", BuildArgs(
            ("page", page), ("pageSize", pageSize), ("category", category), ("keyword", keyword)), ct);

    [McpServerTool(Name = "black_box_clipboard_detail")]
    [Description("根据编号 ID 直读单条黑盒剪贴板原文或截图本地路径与上下文。")]
    public Task<string> BlackBoxClipboardDetail(
        [Description("记录 ID（取自 black_box_clipboard_history 返回的 #ID）")] int id,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxClipboardDetail", BuildArgs(("id", id)), ct);

    [McpServerTool(Name = "black_box_daily_focus")]
    [Description("查阅某一天的黑盒每日应用与专注画像（活跃时长、全屏沉浸率、同屏伴读、Ctrl+S 产出、应用排行）。")]
    public Task<string> BlackBoxDailyFocus(
        [Description("日期：'today'、'yesterday' 或 'yyyy-MM-dd'")] string date = "today",
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxDailyFocus", BuildArgs(("date", date)), ct);

    [McpServerTool(Name = "black_box_focus_trend")]
    [Description("查阅最近 N 天（1~60）的黑盒专注与产出趋势。")]
    public Task<string> BlackBoxFocusTrend(
        [Description("天数，默认 7")] int days = 7,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxFocusTrend", BuildArgs(("days", days)), ct);

    [McpServerTool(Name = "black_box_timeline")]
    [Description("查阅过去若干分钟的黑盒瞬态离散事件时间线（App/Keyboard/MouseWheel/MouseKinematics/Idle/Power/Session/Audio/AudioEndpoint/Media/Device/Clipboard/Screenshot/FilePulse）。")]
    public Task<string> BlackBoxTimeline(
        [Description("过去多少分钟，默认 60")] int minutes = 60,
        [Description("过滤分类，默认 All")] string category = "All",
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxTimeline", BuildArgs(("minutes", minutes), ("category", category)), ct);

    [McpServerTool(Name = "black_box_status")]
    [Description("查看独立 Elvi.BlackBoxSuite 全息黑盒运行状态（存储路径、各感知开关、YuNet 摄像头在座状态、主动提醒门禁与 EventHub 转发配置）。")]
    public Task<string> BlackBoxStatus(CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxStatus", [], ct);

    [McpServerTool(Name = "black_box_poll_events")]
    [Description("拉取或查看黑盒主动通知收件箱（包含归座/离席、耳机插拔、甩鼠、久坐、深夜、在座静止及自定义规则触发记录）。")]
    public Task<string> BlackBoxPollEvents(
        [Description("最多返回条数（1-200，默认 20）")] int maxCount = 20,
        [Description("true=取出并消费（默认）；false=仅查看不移除")] bool consume = true,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxPollEvents", BuildArgs(("maxCount", maxCount), ("consume", consume)), ct);

    [McpServerTool(Name = "black_box_configure")]
    [Description("调整全息黑盒的配置开关与阈限（包含 YuNet 摄像头感知 enableCamera、真离席静默 enableAwaySilence、文件脉搏 watchedDirsCsv、剪贴板脱敏及主动提醒开关）。")]
    public Task<string> BlackBoxConfigure(
        [Description("是否启用应用时间线")] bool? enableWindow = null,
        [Description("窗口有效驻留阈限(秒)")] int? dwellSeconds = null,
        [Description("是否启用同屏伴读监测")] bool? enableCoRead = null,
        [Description("同屏伴读未遮挡比例门槛(0.25~0.95)")] double? coReadRatio = null,
        [Description("是否启用键盘打字节拍")] bool? enableKeyboard = null,
        [Description("是否启用鼠标滚轮翻页监测")] bool? enableMouseWheel = null,
        [Description("是否启用鼠标动力学监测")] bool? enableMouseKinematics = null,
        [Description("暴躁甩鼠方向反转次数门槛")] int? rageShakeThreshold = null,
        [Description("是否启用空闲离席检测")] bool? enableIdle = null,
        [Description("常规空闲阈值(秒)")] int? idleSeconds = null,
        [Description("全屏静止阈值(秒)")] int? fullscreenIdleSeconds = null,
        [Description("是否启用声卡监测")] bool? enableAudio = null,
        [Description("是否启用媒体监测")] bool? enableMedia = null,
        [Description("是否启用外设监测")] bool? enableDevice = null,
        [Description("外设变动提醒开关")] bool? deviceNotify = null,
        [Description("耳机/音频切换提醒开关")] bool? audioEndpointNotify = null,
        [Description("归座唤醒提醒开关")] bool? enableReturnNotify = null,
        [Description("真离席提醒开关")] bool? enableIdleNotify = null,
        [Description("暴躁甩鼠提醒开关")] bool? rageShakeNotify = null,
        [Description("指定应用切入提醒开关")] bool? enableAppOpenNotify = null,
        [Description("监控提醒应用名单(逗号分隔)")] string? watchedAppsCsv = null,
        [Description("自定义按键监测提醒开关")] bool? enableKeyWatchNotify = null,
        [Description("监测按键格式(如 Back:20,Ctrl+Z:8)")] string? watchedKeysSpec = null,
        [Description("连续久坐提醒开关")] bool? enableContinuousWorkNotify = null,
        [Description("连续久坐分钟数")] int? continuousWorkMinutes = null,
        [Description("深夜哄睡提醒开关")] bool? enableLateNightNotify = null,
        [Description("深夜哄睡时间(如 01:00)")] string? lateNightTime = null,
        [Description("是否启用剪贴板长期记忆")] bool? enableClipboard = null,
        [Description("剪贴板Token/密钥是否自动脱敏")] bool? clipboardFilterSensitive = null,
        [Description("是否启用上下文截图视觉闪存")] bool? enableScreenshotFlash = null,
        [Description("是否启用文件脉搏监听")] bool? enableFilePulse = null,
        [Description("文件脉搏监听目录列表(逗号分隔)")] string? watchedDirsCsv = null,
        [Description("是否开启 YuNet 摄像头在座感知(默认关，开启后可与 cam_suite 零冲突共享帧)")] bool? enableCamera = null,
        [Description("摄像头设备序号(默认 0)")] int? cameraDeviceIndex = null,
        [Description("摄像头帧率(1~10，默认 3)")] int? cameraFps = null,
        [Description("真离席自动静默开关")] bool? enableAwaySilence = null,
        [Description("在座不动久坐提醒开关")] bool? enableSeatedIdleNotify = null,
        [Description("在座静止分钟数")] int? seatedIdleMinutes = null,
        [Description("是否把主动提醒同步转发至 EventSuite(18772)")] bool? forwardToEventHub = null,
        [Description("QQ直推策略：off / offline / all")] string? directPushQQMode = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxConfigure", BuildArgs(
            ("enableWindow", enableWindow), ("dwellSeconds", dwellSeconds),
            ("enableCoRead", enableCoRead), ("coReadRatio", coReadRatio),
            ("enableKeyboard", enableKeyboard), ("enableMouseWheel", enableMouseWheel),
            ("enableMouseKinematics", enableMouseKinematics), ("rageShakeThreshold", rageShakeThreshold),
            ("enableIdle", enableIdle), ("idleSeconds", idleSeconds), ("fullscreenIdleSeconds", fullscreenIdleSeconds),
            ("enableAudio", enableAudio), ("enableMedia", enableMedia), ("enableDevice", enableDevice),
            ("deviceNotify", deviceNotify), ("audioEndpointNotify", audioEndpointNotify),
            ("enableReturnNotify", enableReturnNotify), ("enableIdleNotify", enableIdleNotify),
            ("rageShakeNotify", rageShakeNotify), ("enableAppOpenNotify", enableAppOpenNotify),
            ("watchedAppsCsv", watchedAppsCsv), ("enableKeyWatchNotify", enableKeyWatchNotify),
            ("watchedKeysSpec", watchedKeysSpec), ("enableContinuousWorkNotify", enableContinuousWorkNotify),
            ("continuousWorkMinutes", continuousWorkMinutes), ("enableLateNightNotify", enableLateNightNotify),
            ("lateNightTime", lateNightTime), ("enableClipboard", enableClipboard),
            ("clipboardFilterSensitive", clipboardFilterSensitive), ("enableScreenshotFlash", enableScreenshotFlash),
            ("enableFilePulse", enableFilePulse), ("watchedDirsCsv", watchedDirsCsv),
            ("enableCamera", enableCamera), ("cameraDeviceIndex", cameraDeviceIndex), ("cameraFps", cameraFps),
            ("enableAwaySilence", enableAwaySilence), ("enableSeatedIdleNotify", enableSeatedIdleNotify),
            ("seatedIdleMinutes", seatedIdleMinutes), ("forwardToEventHub", forwardToEventHub),
            ("directPushQQMode", directPushQQMode)), ct);

    [McpServerTool(Name = "black_box_add_trigger")]
    [Description("新增自定义黑盒体征触发规则。条件格式「信号 运算符 值」，多条分号分隔，支持持续时间(at Xs grace Ys)与文本包含(contains/包含)。建议先传 dryRun=true 预演。")]
    public Task<string> BlackBoxAddTrigger(
        [Description("规则名称")] string name,
        [Description("条件文本，如 IdleSeconds>=300;IsFullscreen==0")] string conditions,
        [Description("满足时播报内容，支持宏置换 {IdleSeconds}/{ContinuousWorkMinutes}/{ProcessName}/{WindowTitle} 等")] string prompt,
        [Description("生命周期：Once / Count / Daily / Permanent，默认 Once")] string lifecycle = "Once",
        [Description("Count 模式最大次数，默认 1")] int maxTimes = 1,
        [Description("冷却秒数，默认 300")] int cooldownSeconds = 300,
        [Description("优先级，默认 0")] int priority = 0,
        [Description("派发方式：Poke / Chat")] string dispatchMode = "Poke",
        [Description("每日上限(0=不限)")] int dailyMaxTimes = 0,
        [Description("true=仅预演不落库")] bool dryRun = false,
        [Description("可选规则域角色名，留空使用默认配置")] string? roleName = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxAddTrigger", BuildArgs(
            ("name", name), ("conditions", conditions), ("prompt", prompt),
            ("lifecycle", lifecycle), ("maxTimes", maxTimes), ("cooldownSeconds", cooldownSeconds),
            ("priority", priority), ("dispatchMode", dispatchMode), ("dailyMaxTimes", dailyMaxTimes),
            ("dryRun", dryRun), ("roleName", roleName)), ct);

    [McpServerTool(Name = "black_box_list_triggers")]
    [Description("列出当前自定义黑盒触发规则。")]
    public Task<string> BlackBoxListTriggers(
        [Description("可选规则域角色名")] string? roleName = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxListTriggers", BuildArgs(("roleName", roleName)), ct);

    [McpServerTool(Name = "black_box_remove_trigger")]
    [Description("按编号删除一条自定义触发规则，或 all=true 清空全部。")]
    public Task<string> BlackBoxRemoveTrigger(
        [Description("规则 ID")] string id = "",
        [Description("true=清空全部")] bool all = false,
        [Description("可选规则域角色名")] string? roleName = null,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxRemoveTrigger", BuildArgs(("id", id), ("all", all), ("roleName", roleName)), ct);

    [McpServerTool(Name = "black_box_list_signals")]
    [Description("查看自定义触发规则支持的所有数值型、文本型与事件型体征信号清单。")]
    public Task<string> BlackBoxListSignals(CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxListSignals", [], ct);

    [McpServerTool(Name = "black_box_camera_capture")]
    [Description("用黑盒独占的摄像头抓一张照片并归档到黑盒相机库（长期保留），默认直接调用 DS 无思考快速识图返回画面描述（约 3s），并返回文件绝对路径、分辨率、大小、平均亮度、当时前台应用。常驻在座感知开着时直接复用已有帧，不额外占设备。")]
    public Task<string> BlackBoxCameraCapture(
        [Description("可选备注/观察问题，比如「图书馆工位」「看看我戴没戴眼镜」")] string note = "",
        [Description("可选：是否调用 DS 无思考快速识图（留空按全局 DsVision.json 默认 true）")] bool? withDsVision = null,
        [Description("可选：若 YuNet 未检测到人脸在座则跳过 DS 识图直接快速返回（适合仅确认是否在座的场景），默认 false")] bool skipVisionIfEmpty = false,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxCameraCapture", BuildArgs(("note", note), ("withDsVision", withDsVision), ("skipVisionIfEmpty", skipVisionIfEmpty)), ct);

    [McpServerTool(Name = "black_box_camera_history")]
    [Description("分页翻阅黑盒相机抓拍历史（长期保留）：可按日期或关键词过滤，返回编号、时间、分辨率、大小、亮度、来源、备注、当时前台与图片路径。")] 
    public Task<string> BlackBoxCameraHistory(
        [Description("日期：today、yesterday 或 yyyy-MM-dd；留空表示全部日期")] string date = "",
        [Description("关键词模糊匹配备注、前台应用或路径，留空不限")] string keyword = "",
        [Description("页码，从 1 开始")] int page = 1,
        [Description("每页条数，1~200，默认 10")] int pageSize = 10,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxCameraHistory", BuildArgs(("date", date), ("keyword", keyword), ("page", page), ("pageSize", pageSize)), ct);

    [McpServerTool(Name = "black_box_camera_prune")]
    [Description("手动清理黑盒相机抓拍：按日期删，或留空/all 删全部；keepMetadataOnly=true 只删图片文件、保留时间与元数据记录。默认什么都不删，是你要删才删。")]
    public Task<string> BlackBoxCameraPrune(
        [Description("日期：today、yesterday 或 yyyy-MM-dd；留空或 all 表示全部")] string date = "",
        [Description("true=只删图片保留元数据，false=图和记录一起删")] bool keepMetadataOnly = false,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxCameraPrune", BuildArgs(("date", date), ("keepMetadataOnly", keepMetadataOnly)), ct);

    [McpServerTool(Name = "black_box_enroll_face")]
    [Description("从一张或多张本地照片（分号分隔绝对路径）提取本地 YuNet+SFace 人脸特征并录入本人人脸特征模板库。")]
    public Task<string> BlackBoxEnrollFace(
        [Description("本地图片绝对路径，多张用英文分号 ; 分隔")] string paths,
        [Description("是否先清空旧模板再录入，默认 false")] bool reset = false,
        [Description("可选覆盖余弦相似度阈值（<=0 则用配置默认值）")] double threshold = 0,
        CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxEnrollFace", BuildArgs(("paths", paths), ("reset", reset), ("threshold", threshold)), ct);

    [McpServerTool(Name = "black_box_reset_face")]
    [Description("清空本地 YuNet+SFace 人脸特征模板库。")]
    public Task<string> BlackBoxResetFace(CancellationToken ct = default)
        => backend.InvokeAsync("BlackBoxResetFace", [], ct);
}
