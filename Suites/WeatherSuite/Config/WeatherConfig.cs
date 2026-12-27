using System.Text.Json;
using Elvi.WeatherSuite.Core;

namespace Elvi.WeatherSuite.Config;

public sealed class WeatherRule
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string City { get; set; } = "";
    public string Window { get; set; } = "now";
    public string Metric { get; set; } = "temp";
    public string Op { get; set; } = ">";
    public double Threshold { get; set; }
    public int CooldownHours { get; set; } = 24;
    public string Level { get; set; } = "push";
    public string MessageTemplate { get; set; } = "";
    public bool IsBuiltin { get; set; }

    public static readonly string[] ValidWindows = ["now", "today", "tomorrow", "intraday", "day_over_day", "hourly_today"];
    public static readonly string[] ValidMetrics = ["temp", "feels_like", "temp_max", "temp_min", "humidity", "wind_speed", "uv", "precip_mm", "precip_prob", "thunder_prob", "weather_code", "aqi"];
    public static readonly string[] ValidOps = [">", ">=", "<", "<=", "==", "changed"];

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "规则名不能为空";
        if (Array.IndexOf(ValidWindows, Window) < 0) return $"不支持的数据窗口：{Window}";
        if (Array.IndexOf(ValidMetrics, Metric) < 0) return $"不支持的指标：{Metric}";
        if (Array.IndexOf(ValidOps, Op) < 0) return $"不支持的操作符：{Op}";
        if (Op == "changed" && Window == "now") return "now 窗口没有对比基准，不能用 changed（渐变对比请用 intraday）";
        if (Op == "changed" && (Window == "today" || Window == "hourly_today"))
            return "该窗口没有对比基准，不能用 changed（今天对比昨天请用 day_over_day 窗口）";
        if (CooldownHours < 0) return "冷却时间不能为负";
        if (Level != "push" && Level != "silent") return $"分发级别只能是 push/silent，当前：{Level}";
        return null;
    }

    public string Render(string city, double value, double? prev, string time)
    {
        string metricCn = WeatherTexts.MetricCn(Metric);
        bool isCode = Metric == "weather_code";
        string valStr = isCode ? WeatherTexts.CodeCnOf((int)value) : FormatNum(value);
        string prevStr = prev.HasValue
            ? (isCode ? WeatherTexts.CodeCnOf((int)prev.Value) : FormatNum(prev.Value))
            : "未知";

        if (!string.IsNullOrWhiteSpace(MessageTemplate))
        {
            return MessageTemplate
                .Replace("{city}", city).Replace("{metric}", metricCn)
                .Replace("{value}", valStr).Replace("{prev}", prevStr)
                .Replace("{threshold}", FormatNum(Threshold)).Replace("{time}", time);
        }
        if (Op == "changed")
        {
            return prev.HasValue
                ? $"{metricCn}发生明显变化：{prevStr} → {valStr}（变化 {FormatNum(Math.Abs(value - prev.Value))}，阈值 {FormatNum(Threshold)}）"
                : $"{metricCn}变化达到阈值（{FormatNum(Threshold)}），当前 {valStr}";
        }
        return $"{metricCn}当前 {valStr}，触发条件：{Op} {FormatNum(Threshold)}";
    }

    static string FormatNum(double v) => Math.Abs(v - Math.Round(v)) < 0.05 ? Math.Round(v).ToString("0") : v.ToString("0.#");

    public string Summary()
    {
        string win = Window switch
        {
            "now" => "实况",
            "today" => "今日",
            "tomorrow" => "明日",
            "intraday" => "实况较当日基线",
            "day_over_day" => "今日较昨日",
            "hourly_today" => "今日逐时段",
            _ => Window
        };
        string op = Op switch
        {
            ">" => ">", ">=" => "≥", "<" => "<", "<=" => "≤", "==" => "=",
            "changed" => "变化≥",
            _ => Op
        };
        return $"{win} · {WeatherTexts.MetricCn(Metric)} {op} {Threshold:0.#}{(Metric.Contains("temp") ? "°C" : "")}";
    }
}

public sealed class WeatherConfig
{
    public string QuerySource { get; set; } = "wttr";
    public string WarningSource { get; set; } = "nmc";
    public string QWeatherApiKey { get; set; } = "";
    public string QWeatherApiHost { get; set; } = "https://devapi.qweather.com";
    public string QWeatherApiVersion { get; set; } = "v1";
    public bool EnableAirQuality { get; set; } = true;
    public bool EnableIndices { get; set; } = true;
    public bool EnableRainNowcast { get; set; } = true;
    public string DefaultCity { get; set; } = "北京";
    public string WatchCities { get; set; } = "";
    public bool EnableWarningMonitor { get; set; } = true;
    public int PollIntervalMinutes { get; set; } = 10;
    public bool EnableChangeMonitor { get; set; } = true;
    public int ChangeCheckIntervalMinutes { get; set; } = 60;
    public bool DailyBriefEnabled { get; set; } = false;
    public string DailyBriefTime { get; set; } = "07:30";
    public bool AnnounceOnStart { get; set; } = false;
    public bool NotifyOnClear { get; set; } = true;
    public bool SuppressMarineWarningPush { get; set; } = true;
    public List<string> MarineWarningKeywords { get; set; } = ["海上", "海域", "海洋中心气象台", "锚地", "港口", "航运", "海洋预报"];
    public List<string> LocalWarningKeywords { get; set; } = ["陆地", "全市", "城区"];
    public string QuietHours { get; set; } = "23:00-07:00";
    public List<WeatherRule> Rules { get; set; } = [];
    public bool RulesSeeded { get; set; }

    // MCP 守护、收件箱与跨套件主动触达
    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18771;
    public int EventInboxMaxSize { get; set; } = 100;
    public bool ForwardToEventHub { get; set; } = true;
    public string EventHubUrl { get; set; } = "http://127.0.0.1:18772/api/emit";
    public string QQSuiteUrl { get; set; } = "http://127.0.0.1:18769";
    public long DirectPushOwnerId { get; set; } = 0;
    /// <summary>off / offline_p0 / p0 / all</summary>
    public string DirectPushQQMode { get; set; } = "offline_p0";
    public string WebhookUrl { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public void Normalize()
    {
        QuerySource = QuerySource?.Trim().ToLowerInvariant() == "qweather" ? "qweather" : "wttr";
        string ws = WarningSource?.Trim().ToLowerInvariant() ?? "nmc";
        WarningSource = ws is "nmc" or "qweather" or "off" ? ws : "nmc";
        QWeatherApiHost = string.IsNullOrWhiteSpace(QWeatherApiHost) ? "https://devapi.qweather.com" : QWeatherApiHost.Trim().TrimEnd('/');
        QWeatherApiVersion = QWeatherApiVersion?.Trim().ToLowerInvariant() == "v7" ? "v7" : "v1";
        QWeatherApiKey ??= "";
        if (string.IsNullOrWhiteSpace(DefaultCity)) DefaultCity = "北京";
        else DefaultCity = DefaultCity.Trim();
        WatchCities ??= "";
        PollIntervalMinutes = Math.Max(5, PollIntervalMinutes);
        ChangeCheckIntervalMinutes = Math.Max(30, ChangeCheckIntervalMinutes);
        if (string.IsNullOrWhiteSpace(DailyBriefTime)) DailyBriefTime = "07:30";
        QuietHours ??= "";
        Rules ??= [];
        MarineWarningKeywords = (MarineWarningKeywords is { Count: > 0 }
            ? MarineWarningKeywords
            : ["海上", "海域", "海洋中心气象台", "锚地", "港口", "航运", "海洋预报"])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        LocalWarningKeywords = (LocalWarningKeywords is { Count: > 0 }
            ? LocalWarningKeywords
            : ["陆地", "全市", "城区"])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrWhiteSpace(ListenHost)) ListenHost = "127.0.0.1";
        if (HttpPort <= 0 || HttpPort > 65535) HttpPort = 18771;
        EventInboxMaxSize = Math.Clamp(EventInboxMaxSize, 20, 500);
        if (string.IsNullOrWhiteSpace(EventHubUrl)) EventHubUrl = "http://127.0.0.1:18772/api/emit";
        EventHubUrl = EventHubUrl.Trim();
        if (string.IsNullOrWhiteSpace(QQSuiteUrl)) QQSuiteUrl = "http://127.0.0.1:18769";
        QQSuiteUrl = QQSuiteUrl.Trim().TrimEnd('/');
        if (DirectPushOwnerId < 0) DirectPushOwnerId = 0;
        string qqMode = DirectPushQQMode?.Trim().ToLowerInvariant() ?? "offline_p0";
        DirectPushQQMode = qqMode is "off" or "offline_p0" or "p0" or "all" ? qqMode : "offline_p0";
        WebhookUrl = WebhookUrl?.Trim() ?? "";
    }

    public bool SeedAndValidateRules()
    {
        bool changed = false;
        foreach (WeatherRule d in DefaultRules.Create())
        {
            if (!Rules.Any(r => r.Name == d.Name))
            {
                Rules.Add(d);
                changed = true;
            }
        }
        if (!RulesSeeded)
        {
            RulesSeeded = true;
            changed = true;
        }
        foreach (WeatherRule rule in Rules.Where(r => r.Validate() != null).ToList())
        {
            if (rule.Enabled)
            {
                rule.Enabled = false;
                changed = true;
            }
        }
        return changed;
    }

    public static WeatherConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path);
            WeatherConfig? loaded = JsonSerializer.Deserialize<WeatherConfig>(json, JsonOptions);
            if (loaded != null)
            {
                loaded.Normalize();
                if (loaded.SeedAndValidateRules())
                    loaded.Save(path);
                return loaded;
            }
        }

        WeatherConfig defaults = new();
        defaults.Normalize();
        defaults.SeedAndValidateRules();
        defaults.Save(path);
        return defaults;
    }

    public void Save(string path)
    {
        Normalize();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public static string MaskKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "(未配置)";
        string k = key.Trim();
        if (k.Length <= 8) return new string('*', k.Length);
        return $"{k[..4]}****{k[^4..]}";
    }

    public object ToMaskedView() => new
    {
        QuerySource,
        WarningSource,
        QWeatherApiKey = MaskKey(QWeatherApiKey),
        QWeatherApiHost,
        QWeatherApiVersion,
        EnableAirQuality,
        EnableIndices,
        EnableRainNowcast,
        DefaultCity,
        WatchCities,
        EnableWarningMonitor,
        PollIntervalMinutes,
        EnableChangeMonitor,
        ChangeCheckIntervalMinutes,
        DailyBriefEnabled,
        DailyBriefTime,
        AnnounceOnStart,
        NotifyOnClear,
        SuppressMarineWarningPush,
        MarineWarningKeywords,
        LocalWarningKeywords,
        QuietHours,
        RulesCount = Rules.Count,
        RulesEnabledCount = Rules.Count(r => r.Enabled),
        ListenHost,
        HttpPort,
        EventInboxMaxSize,
        ForwardToEventHub,
        EventHubUrl,
        QQSuiteUrl,
        DirectPushOwnerId,
        DirectPushQQMode,
        WebhookUrl
    };
}
