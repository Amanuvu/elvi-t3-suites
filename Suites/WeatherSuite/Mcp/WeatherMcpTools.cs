using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Elvi.WeatherSuite.Mcp;

[McpServerToolType]
public sealed class WeatherMcpTools(IWeatherBackend backend)
{
    private static Dictionary<string, JsonElement> Pack(params (string key, object? value)[] pairs)
    {
        Dictionary<string, JsonElement> dict = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
        {
            if (value != null)
                dict[key] = JsonSerializer.SerializeToElement(value);
        }
        return dict;
    }

    [McpServerTool]
    [Description("查询实时天气全套（现象/温度/体感/湿度/风速风向/紫外线/气压/能见度/空气质量简报/未来降水）。city 可省略（用默认城市）。")]
    public Task<string> WeatherQueryCurrent(
        [Description("城市名（支持中文/拼音/英文，或地区/高校名），可省略")] string? city = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryCurrent", Pack(("city", city)), ct);

    [McpServerTool]
    [Description("查询未来多日天气预报（昼夜现象/温度极值/降水概率与雨量/紫外线/日出日落/月相）。和风源最多 10 天，wttr 源 3 天。")]
    public Task<string> WeatherQueryForecast(
        [Description("城市名，可省略")] string? city = null,
        [Description("预报天数 1-10，默认 3")] int days = 3,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryForecast", Pack(("city", city), ("days", days)), ct);

    [McpServerTool]
    [Description("查询逐小时预报（1-240 小时，适合回答明天下午几点下雨/今晚几点降温）。和风源支持 240h，wttr 源降级为今日时段。")]
    public Task<string> WeatherQueryHourly(
        [Description("城市名，可省略")] string? city = null,
        [Description("小时数 1-240，默认 72")] int hours = 72,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryHourly", Pack(("city", city), ("hours", hours)), ct);

    [McpServerTool]
    [Description("查询未来两小时分钟级降水（约几分钟开始下雨/雪、持续时长；仅中国城市且需和风源）。")]
    public Task<string> WeatherQueryRain(
        [Description("城市名，可省略")] string? city = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryRain", Pack(("city", city)), ct);

    [McpServerTool]
    [Description("查询空气质量详情（国标/美标 AQI、首要污染物、PM2.5 等污染物浓度与健康建议；需和风源）。")]
    public Task<string> WeatherQueryAir(
        [Description("城市名，可省略")] string? city = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryAir", Pack(("city", city)), ct);

    [McpServerTool]
    [Description("查询生活指数（1=运动 2=洗车 3=穿衣 5=紫外线 8=舒适度等；需和风源）。")]
    public Task<string> WeatherQueryIndices(
        [Description("城市名，可省略")] string? city = null,
        [Description("指数类型编号逗号分隔，默认 1,2,3,8")] string? type = null,
        [Description("天数 1-3，默认 1")] int days = 1,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryIndices", Pack(("city", city), ("type", type), ("days", days)), ct);

    [McpServerTool]
    [Description("查询天文信息（日出日落/天亮天黑民用晨昏蒙影/月出月落/月相），默认 3 天、最多 10 天。")]
    public Task<string> WeatherQueryAstro(
        [Description("城市名，可省略")] string? city = null,
        [Description("天数 1-10，默认 3")] int days = 3,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryAstro", Pack(("city", city), ("days", days)), ct);

    [McpServerTool]
    [Description("查询过去 N 天历史天气回顾（逐日温度极值/降水/湿度/现象，最多 10 天；需和风源）。")]
    public Task<string> WeatherQueryHistory(
        [Description("城市名，可省略")] string? city = null,
        [Description("回看天数 1-10，默认 3")] int days = 3,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryHistory", Pack(("city", city), ("days", days)), ct);

    [McpServerTool]
    [Description("查询当前生效的官方灾害预警（含正文与防御指南）。")]
    public Task<string> WeatherQueryWarning(
        [Description("城市名，可省略")] string? city = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherQueryWarning", Pack(("city", city)), ct);

    [McpServerTool]
    [Description("修改默认天气城市并自动纳入监控（切换后重置预警基线并刷新常驻天气行）。")]
    public Task<string> WeatherSetDefaultCity(
        [Description("新的默认城市名")] string city,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherSetDefaultCity", Pack(("city", city)), ct);

    [McpServerTool]
    [Description("查看 Elvi.WeatherSuite 运行状态、P1 常驻天气行、监控城市、CacheHub 本月实测请求量（自动脱敏 Key）。")]
    public Task<string> WeatherStatus(CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherStatus", Pack(), ct);

    [McpServerTool]
    [Description("拉取或查看天气后台监控推送事件收件箱（P0 预警/临近降雨/强变化规则命中、P2 每日晨报）。")]
    public Task<string> WeatherPollEvents(
        [Description("最多返回条数 1-100，默认 20")] int maxCount = 20,
        [Description("true=取出并消费，false=仅查看")] bool consume = true,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherPollEvents", Pack(("maxCount", maxCount), ("consume", consume)), ct);

    [McpServerTool]
    [Description("管理天气提醒规则（action=list/upsert/delete/test/reset；替代原规则管理 UI，支持自定义指标阈值与模拟试跑）。")]
    public Task<string> WeatherManageRules(
        [Description("操作：list / upsert / delete / test / reset")] string action = "list",
        [Description("规则名称（upsert/delete/test 时必填）")] string? name = null,
        [Description("是否启用")] bool? enabled = null,
        [Description("作用城市，空表示全部监控城市")] string? city = null,
        [Description("数据窗口：now / today / tomorrow / intraday / day_over_day / hourly_today")] string? window = null,
        [Description("指标：temp/feels_like/temp_max/temp_min/humidity/wind_speed/uv/precip_mm/precip_prob/thunder_prob/weather_code/aqi")] string? metric = null,
        [Description("操作符：> / >= / < / <= / == / changed")] string? op = null,
        [Description("阈值")] double? threshold = null,
        [Description("冷却小时数，默认 24")] int? cooldownHours = null,
        [Description("级别：push(进收件箱唤醒) / silent(仅附入常驻天气行)")] string? level = null,
        [Description("可选文案模板，支持 {city} {metric} {value} {prev} {threshold} {time}")] string? messageTemplate = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherManageRules", Pack(
            ("action", action), ("name", name), ("enabled", enabled), ("city", city),
            ("window", window), ("metric", metric), ("op", op), ("threshold", threshold),
            ("cooldownHours", cooldownHours), ("level", level), ("messageTemplate", messageTemplate)), ct);

    [McpServerTool]
    [Description("查看或持久化更新天气服务配置（默认城市/监控城市/数据源/和风Host与Key/静默时段/晨报等；返回脱敏视图）。")]
    public Task<string> WeatherConfigure(
        [Description("默认城市")] string? defaultCity = null,
        [Description("逗号分隔的监控城市列表")] string? watchCities = null,
        [Description("查询源：wttr / qweather")] string? querySource = null,
        [Description("预警源：nmc / qweather / off")] string? warningSource = null,
        [Description("和风天气 API Host")] string? qweatherApiHost = null,
        [Description("和风天气 API Key")] string? qweatherApiKey = null,
        [Description("和风接口版本：v1 / v7")] string? qweatherApiVersion = null,
        [Description("是否启用预警监控")] bool? enableWarningMonitor = null,
        [Description("预警轮询间隔分钟数(下限5)")] int? pollIntervalMinutes = null,
        [Description("是否启用变化检测")] bool? enableChangeMonitor = null,
        [Description("变化检测间隔分钟数(下限30)")] int? changeCheckIntervalMinutes = null,
        [Description("是否启用每日晨报")] bool? dailyBriefEnabled = null,
        [Description("每日晨报时间 HH:mm")] string? dailyBriefTime = null,
        [Description("静默时段如 23:00-07:00，空串关闭")] string? quietHours = null,
        [Description("启用空气质量")] bool? enableAirQuality = null,
        [Description("启用生活指数")] bool? enableIndices = null,
        [Description("启用临近降雨触发")] bool? enableRainNowcast = null,
        [Description("是否把推送事件同时转发至 EventSuite 总线")] bool? forwardToEventHub = null,
        [Description("EventSuite emit 接口地址")] string? eventHubUrl = null,
        [Description("QQ 套件 HTTP 基址")] string? qqSuiteUrl = null,
        [Description("QQ 直推目标 OwnerId")] long? directPushOwnerId = null,
        [Description("QQ 直推策略：off / offline_p0(默认) / p0 / all")] string? directPushQQMode = null,
        [Description("可选 Webhook URL")] string? webhookUrl = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("WeatherConfigure", Pack(
            ("defaultCity", defaultCity), ("watchCities", watchCities),
            ("querySource", querySource), ("warningSource", warningSource),
            ("qweatherApiHost", qweatherApiHost), ("qweatherApiKey", qweatherApiKey),
            ("qweatherApiVersion", qweatherApiVersion), ("enableWarningMonitor", enableWarningMonitor),
            ("pollIntervalMinutes", pollIntervalMinutes), ("enableChangeMonitor", enableChangeMonitor),
            ("changeCheckIntervalMinutes", changeCheckIntervalMinutes), ("dailyBriefEnabled", dailyBriefEnabled),
            ("dailyBriefTime", dailyBriefTime), ("quietHours", quietHours),
            ("enableAirQuality", enableAirQuality), ("enableIndices", enableIndices),
            ("enableRainNowcast", enableRainNowcast), ("forwardToEventHub", forwardToEventHub),
            ("eventHubUrl", eventHubUrl), ("qqSuiteUrl", qqSuiteUrl),
            ("directPushOwnerId", directPushOwnerId), ("directPushQQMode", directPushQQMode),
            ("webhookUrl", webhookUrl)), ct);
}
