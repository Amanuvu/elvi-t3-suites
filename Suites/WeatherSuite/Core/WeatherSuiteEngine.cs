using System.Net;
using System.Text;
using System.Text.Json;
using Elvi.WeatherSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.WeatherSuite.Core;

public sealed class WeatherSuiteEngine : IAsyncDisposable
{
    private readonly string _configPath;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly object _cfgLock = new();

    private WttrClient? _wttr;
    private NmcAlarmClient? _nmc;
    private QWeatherClient? _qweather;
    private CancellationTokenSource? _cts;
    private Task? _heartbeatTask;

    private volatile bool _started;
    private DateTime _nextWarning = DateTime.MinValue;
    private DateTime _nextChange = DateTime.MinValue;
    private DateTime _nextBrief = DateTime.MinValue;
    private int _warningBusy;
    private int _changeBusy;
    private int _briefBusy;

    public WeatherConfig Config { get; private set; }
    public WeatherRuleEngine RuleEngine { get; } = new();
    public WeatherMonitor Monitor { get; }

    public WttrClient Wttr => _wttr ??= new(_http);
    public NmcAlarmClient Nmc => _nmc ??= new(_http);
    public QWeatherClient QWeather
    {
        get
        {
            lock (_cfgLock)
                return _qweather ??= new(_http, Config.QWeatherApiHost, Config.QWeatherApiKey, Config.QWeatherApiVersion);
        }
    }

    public WeatherSuiteEngine(WeatherConfig config, string configPath, string statePath, ILogger logger)
    {
        Config = config;
        _configPath = configPath;
        _logger = logger;
        _http = CreateHttp();
        Monitor = new WeatherMonitor(this, statePath, logger);
        Monitor.LoadState();
    }

    private static HttpClient CreateHttp()
    {
        HttpClientHandler handler = new()
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        HttpClient client = new(handler);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "chuxin-weather-plugin/1.0 (Elvi.WeatherSuite)");
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        _cts = new CancellationTokenSource();
        CancellationToken loopCt = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Monitor.WarningCycleAsync(baselineMode: !Config.AnnounceOnStart, loopCt);
                await Monitor.TryInjectContextLineAsync(loopCt);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogWarning(ex, "天气守护启动初始化失败（不影响查询）"); }
            finally
            {
                _nextWarning = DateTime.Now.AddMinutes(Math.Max(5, Config.PollIntervalMinutes));
                _nextChange = DateTime.Now.AddMinutes(2);
                _started = true;
            }
        }, loopCt);

        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(loopCt), loopCt);
        return Task.CompletedTask;
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    if (!_started) continue;
                    Monitor.FlushPendingIfDue();
                    DateTime now = DateTime.Now;
                    if (Config.EnableWarningMonitor && Config.WarningSource != "off"
                        && now >= _nextWarning && Interlocked.CompareExchange(ref _warningBusy, 1, 0) == 0)
                    {
                        _nextWarning = now.AddMinutes(Math.Max(5, Config.PollIntervalMinutes));
                        _ = RunGuardedAsync(c => Monitor.WarningCycleAsync(false, c), () => Interlocked.Exchange(ref _warningBusy, 0), "预警轮询", ct);
                    }
                    if (Config.EnableChangeMonitor
                        && now >= _nextChange && Interlocked.CompareExchange(ref _changeBusy, 1, 0) == 0)
                    {
                        _nextChange = now.AddMinutes(Math.Max(30, Config.ChangeCheckIntervalMinutes));
                        _ = RunGuardedAsync(Monitor.ChangeCycleAsync, () => Interlocked.Exchange(ref _changeBusy, 0), "变化检测", ct);
                    }
                    if (Config.DailyBriefEnabled && now >= _nextBrief
                        && TimeSpan.TryParse(Config.DailyBriefTime, out TimeSpan briefAt) && now.TimeOfDay >= briefAt
                        && Interlocked.CompareExchange(ref _briefBusy, 1, 0) == 0)
                    {
                        _nextBrief = now.AddMinutes(10);
                        _ = RunGuardedAsync(Monitor.BriefAsync, () => Interlocked.Exchange(ref _briefBusy, 0), "晨报", ct);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _logger.LogWarning(ex, "天气心跳单次检查异常（循环继续）"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunGuardedAsync(Func<CancellationToken, Task> work, Action release, string name, CancellationToken hostCt)
    {
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
            cts.CancelAfter(TimeSpan.FromMinutes(5));
            await work(cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning(ex, "{Name} 执行失败", name); }
        finally { release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts != null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
            _cts = null;
        }
        if (_heartbeatTask != null)
        {
            try { await _heartbeatTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _heartbeatTask = null;
        }
        _http.Dispose();
    }

    private string CityOrDefault(string? city) => string.IsNullOrWhiteSpace(city) ? Config.DefaultCity : city.Trim();

    private async Task<WeatherData?> SafeWeatherAsync(string city, CancellationToken ct, int forecastDays = 3)
    {
        try { return await Monitor.GetWeatherAsync(city, ct, forecastDays); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "天气数据获取失败：{City}", city);
            return null;
        }
    }

    public async Task<string> QueryWeatherAsync(string? city, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        WeatherData? data = await SafeWeatherAsync(c, ct);
        if (data == null)
            return $"暂时无法获取「{c}」的天气（数据源不可用或城市名无法识别），请稍后再试或换个写法。";

        if (Config.QuerySource == "qweather" && Config.EnableAirQuality && data.Air == null)
        {
            try { data.Air = await QWeather.GetAirAsync(c, ct, CacheHub.QueryTtl); }
            catch { }
        }

        int localWarnCount = 0;
        int marineWarnCount = 0;
        try
        {
            List<NmcAlarm> al = await Monitor.GetAlarmsForCityAsync(c, ct);
            localWarnCount = al.Count(a => !a.LowPriority);
            marineWarnCount = al.Count(a => a.LowPriority);
        }
        catch { }

        string text = WeatherTexts.FormatCurrent(data, localWarnCount, marineWarnCount);
        if (Config.QuerySource == "qweather" && Config.EnableRainNowcast && data.Now.PrecipMm <= 0.05)
        {
            try
            {
                MinutelyInfo? mi = await QWeather.GetMinutelyAsync(c, ct, CacheHub.QueryTtl);
                MinutelyPoint? first = mi is { Supported: true } ? mi.Items.FirstOrDefault(p => p.Precip > 0) : null;
                if (first != null)
                {
                    int mins = Math.Max(1, (int)Math.Round((first.FxTime - DateTime.Now).TotalMinutes));
                    text += $"\n预计 {mins} 分钟后开始{(first.Type == "snow" ? "下雪" : "下雨")}。";
                }
            }
            catch { }
        }
        return text;
    }

    public async Task<string> QueryForecastAsync(string? city, int days, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        int max = Config.QuerySource == "qweather" ? 10 : 3;
        days = Math.Clamp(days, 1, max);
        WeatherData? data = await SafeWeatherAsync(c, ct, days);
        return data == null ? $"暂时无法获取「{c}」的预报，请稍后再试。" : WeatherTexts.FormatForecast(data, days);
    }

    public async Task<string> QueryHourlyAsync(string? city, int hours, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        if (Config.QuerySource != "qweather")
        {
            WeatherData? data = await SafeWeatherAsync(c, ct, 1);
            List<HourPoint>? hs = data?.Days.FirstOrDefault()?.Hourly;
            if (hs is not { Count: > 0 })
                return $"暂时无法获取「{c}」的逐小时预报。";
            return WeatherTexts.FormatHourly(c, hs.Where(h => h.Time >= DateTime.Now.Hour).Take(Math.Clamp(hours, 1, 24)).ToList());
        }
        List<HourPoint>? pts = await QWeather.GetHourlyFlatAsync(c, hours, ct);
        return pts == null || pts.Count == 0 ? $"暂时无法获取「{c}」的逐小时预报，请稍后再试。" : WeatherTexts.FormatHourly(c, pts);
    }

    public async Task<string> QueryRainAsync(string? city, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        if (Config.QuerySource != "qweather")
            return "当前查询源为 wttr，不支持分钟级降水；切换到和风天气源后可用。";
        MinutelyInfo? mi = await QWeather.GetMinutelyAsync(c, ct, CacheHub.QueryTtl);
        return mi == null ? $"暂时无法获取「{c}」的分钟级降水数据，请稍后再试。" : WeatherTexts.FormatRain(mi, c);
    }

    public async Task<string> QueryAirAsync(string? city, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        if (Config.QuerySource != "qweather")
            return "当前查询源为 wttr，不支持空气质量查询；切换到和风天气源后可用。";
        AirInfo? air = await QWeather.GetAirAsync(c, ct, CacheHub.QueryTtl);
        return air == null || air.Aqi < 0 ? $"暂时无法获取「{c}」的空气质量数据，请稍后再试。" : WeatherTexts.FormatAir(air, c);
    }

    public async Task<string> QueryIndicesAsync(string? city, string? type, int days, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        if (Config.QuerySource != "qweather")
            return "当前查询源为 wttr，不支持生活指数；切换到和风天气源后可用。";
        List<IndexItem>? items = await QWeather.GetIndicesAsync(c, string.IsNullOrWhiteSpace(type) ? "1,2,3,8" : type.Trim(), days, ct);
        return items == null || items.Count == 0 ? $"暂时无法获取「{c}」的生活指数，请稍后再试。" : WeatherTexts.FormatIndices(items, c);
    }

    public async Task<string> QueryAstroAsync(string? city, int days, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        days = Math.Clamp(days, 1, 10);
        List<AstroDay> list = [];
        WeatherData? data = await SafeWeatherAsync(c, ct, Math.Min(days, 3));
        if (data != null)
        {
            foreach (DayForecast d in data.Days.Take(3))
            {
                list.Add(new AstroDay
                {
                    Date = d.Date, Sunrise = d.Sunrise, Sunset = d.Sunset,
                    CivilDawn = d.CivilDawn, CivilDusk = d.CivilDusk,
                    Moonrise = d.Moonrise, Moonset = d.Moonset, MoonPhase = d.MoonPhase,
                });
            }
        }
        if (Config.QuerySource == "qweather")
        {
            for (int i = 3; i < days; i++)
            {
                AstroDay? ad = await QWeather.GetAstroAsync(c, DateTime.Today.AddDays(i), ct);
                if (ad != null) list.Add(ad);
            }
        }
        return list.Count == 0 ? $"暂时无法获取「{c}」的天文数据，请稍后再试。" : WeatherTexts.FormatAstro(list.OrderBy(a => a.Date).ToList(), c);
    }

    public async Task<string> QueryHistoryAsync(string? city, int days, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        if (Config.QuerySource != "qweather")
            return "当前查询源为 wttr，不支持历史天气查询；切换到和风天气源后可用。";
        days = Math.Clamp(days, 1, 10);
        List<HistoryDay> list = [];
        for (int i = 1; i <= days; i++)
        {
            HistoryDay? h = await QWeather.GetHistoryAsync(c, DateTime.Today.AddDays(-i), ct);
            if (h != null && h.TempMax > -900) list.Add(h);
        }
        return list.Count == 0 ? $"暂时无法获取「{c}」的历史天气，请稍后再试。" : WeatherTexts.FormatHistory(list, c);
    }

    public async Task<string> QueryWarningAsync(string? city, CancellationToken ct)
    {
        string c = CityOrDefault(city);
        List<NmcAlarm> alarms = (await Monitor.GetAlarmsForCityAsync(c, ct))
            .Where(a => a.EndTime == null || a.EndTime > DateTime.Now)
            .ToList();
        if (Config.WarningSource == "nmc")
            await Nmc.EnrichDetailsAsync(alarms, ct);
        Monitor.ClassifyAlarms(alarms);
        return WeatherTexts.FormatWarnings(c, alarms);
    }

    public async Task<string> SetDefaultCityAsync(string city, CancellationToken ct)
    {
        city = (city ?? "").Trim();
        if (city.Length == 0) return "城市名不能为空。";
        WeatherData? probe = await SafeWeatherAsync(city, ct);
        if (probe == null)
            return $"无法识别城市「{city}」（数据源查无此地或暂时不可用），默认城市未修改。";

        lock (_cfgLock)
        {
            Config.DefaultCity = city;
            Config.Save(_configPath);
        }
        try { await Monitor.ResetCityBaselineAsync(city, ct); } catch { }
        try { await Monitor.TryInjectContextLineAsync(ct); } catch { }
        return $"默认城市已切换为「{city}」并纳入天气监控，之后的天气查询与预警推送都会以它为准。";
    }

    public string GetStatusText()
    {
        var (warnCycle, changeCycle, briefDate, pendingCount) = Monitor.GetCycleInfo();
        StringBuilder sb = new();
        sb.AppendLine("=== Elvi.WeatherSuite 状态 ===");
        sb.AppendLine($"- 查询源: {Config.QuerySource} | 预警源: {Config.WarningSource} | 和风版本: {Config.QWeatherApiVersion} | Key: {WeatherConfig.MaskKey(Config.QWeatherApiKey)}");
        sb.AppendLine($"- 默认城市: {Config.DefaultCity} | 监控范围: {string.Join(", ", Monitor.MonitoredCities)}");
        sb.AppendLine($"- 预警监控: {(Config.EnableWarningMonitor ? "开" : "关")}({Config.PollIntervalMinutes}m) | 变化检测: {(Config.EnableChangeMonitor ? "开" : "关")}({Config.ChangeCheckIntervalMinutes}m)");
        sb.AppendLine($"- 每日晨报: {(Config.DailyBriefEnabled ? $"开({Config.DailyBriefTime}, 今日已报={briefDate})" : "关")} | 静默时段: {(string.IsNullOrWhiteSpace(Config.QuietHours) ? "无" : Config.QuietHours)}");
        sb.AppendLine($"- 规则数: {Config.Rules.Count(r => r.Enabled)}/{Config.Rules.Count} | 静默暂存: {pendingCount} | 收件箱未读事件: {Monitor.InboxCount}");
        sb.AppendLine($"- 主动触达: EventHub={(Config.ForwardToEventHub ? Config.EventHubUrl : "关")} | QQ直推={Config.DirectPushQQMode} (Owner={Config.DirectPushOwnerId}) | Webhook={(string.IsNullOrWhiteSpace(Config.WebhookUrl) ? "无" : "已配")}");
        sb.AppendLine($"- 上次预警巡检: {warnCycle ?? "尚未运行"} | 上次变化检测: {changeCycle ?? "尚未运行"}");

        Dictionary<string, int> byDomain = CacheHub.MonthByDomain();
        sb.AppendLine($"- 本月 CacheHub 实测上游请求: {CacheHub.MonthRequests()} 次" +
                      (byDomain.Count > 0 ? $" ({string.Join(", ", byDomain.Select(kv => $"{kv.Key}:{kv.Value}"))})" : ""));
        sb.AppendLine($"- P1 常驻天气行: {Monitor.LastContextLine ?? "(尚未生成)"}");
        return sb.ToString().TrimEnd();
    }

    public string PollEventsJson(int maxCount, bool consume)
    {
        List<WeatherEventItem> events = Monitor.PollEvents(maxCount, consume);
        if (events.Count == 0)
            return "当前天气事件收件箱没有新推送。";
        return JsonSerializer.Serialize(events, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public string Configure(
        string? defaultCity = null,
        string? watchCities = null,
        string? querySource = null,
        string? warningSource = null,
        string? qweatherApiHost = null,
        string? qweatherApiKey = null,
        string? qweatherApiVersion = null,
        bool? enableWarningMonitor = null,
        int? pollIntervalMinutes = null,
        bool? enableChangeMonitor = null,
        int? changeCheckIntervalMinutes = null,
        bool? dailyBriefEnabled = null,
        string? dailyBriefTime = null,
        string? quietHours = null,
        bool? enableAirQuality = null,
        bool? enableIndices = null,
        bool? enableRainNowcast = null,
        bool? forwardToEventHub = null,
        string? eventHubUrl = null,
        string? qqSuiteUrl = null,
        long? directPushOwnerId = null,
        string? directPushQQMode = null,
        string? webhookUrl = null)
    {
        lock (_cfgLock)
        {
            if (defaultCity != null) Config.DefaultCity = defaultCity;
            if (watchCities != null) Config.WatchCities = watchCities;
            if (querySource != null) Config.QuerySource = querySource;
            if (warningSource != null) Config.WarningSource = warningSource;
            if (qweatherApiHost != null) Config.QWeatherApiHost = qweatherApiHost;
            if (qweatherApiKey != null) Config.QWeatherApiKey = qweatherApiKey;
            if (qweatherApiVersion != null) Config.QWeatherApiVersion = qweatherApiVersion;
            if (enableWarningMonitor.HasValue) Config.EnableWarningMonitor = enableWarningMonitor.Value;
            if (pollIntervalMinutes.HasValue) Config.PollIntervalMinutes = pollIntervalMinutes.Value;
            if (enableChangeMonitor.HasValue) Config.EnableChangeMonitor = enableChangeMonitor.Value;
            if (changeCheckIntervalMinutes.HasValue) Config.ChangeCheckIntervalMinutes = changeCheckIntervalMinutes.Value;
            if (dailyBriefEnabled.HasValue) Config.DailyBriefEnabled = dailyBriefEnabled.Value;
            if (dailyBriefTime != null) Config.DailyBriefTime = dailyBriefTime;
            if (quietHours != null) Config.QuietHours = quietHours;
            if (enableAirQuality.HasValue) Config.EnableAirQuality = enableAirQuality.Value;
            if (enableIndices.HasValue) Config.EnableIndices = enableIndices.Value;
            if (enableRainNowcast.HasValue) Config.EnableRainNowcast = enableRainNowcast.Value;
            if (forwardToEventHub.HasValue) Config.ForwardToEventHub = forwardToEventHub.Value;
            if (eventHubUrl != null) Config.EventHubUrl = eventHubUrl;
            if (qqSuiteUrl != null) Config.QQSuiteUrl = qqSuiteUrl;
            if (directPushOwnerId.HasValue) Config.DirectPushOwnerId = directPushOwnerId.Value;
            if (directPushQQMode != null) Config.DirectPushQQMode = directPushQQMode;
            if (webhookUrl != null) Config.WebhookUrl = webhookUrl;

            _qweather = null;
            Config.Save(_configPath);
        }

        return JsonSerializer.Serialize(Config.ToMaskedView(), new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public async Task<string> ManageRulesAsync(
        string action,
        string? name = null,
        bool? enabled = null,
        string? city = null,
        string? window = null,
        string? metric = null,
        string? op = null,
        double? threshold = null,
        int? cooldownHours = null,
        string? level = null,
        string? messageTemplate = null,
        CancellationToken ct = default)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        if (act == "list")
        {
            if (Config.Rules.Count == 0) return "当前没有配置任何推送规则。";
            StringBuilder sb = new($"=== 天气推送规则（共 {Config.Rules.Count} 条）===\n");
            foreach (WeatherRule r in Config.Rules)
            {
                sb.AppendLine($"- [{(r.Enabled ? "启用" : "停用")}{(r.IsBuiltin ? "·默认" : "·自定义")}] {r.Name}: {r.Summary()} | 城市={(string.IsNullOrEmpty(r.City) ? "全部监控" : r.City)} | 级别={r.Level} | 冷却={r.CooldownHours}h");
            }
            return sb.ToString().TrimEnd();
        }

        if (act == "reset")
        {
            lock (_cfgLock)
            {
                Config.Rules = DefaultRules.Create();
                Config.RulesSeeded = true;
                Config.Save(_configPath);
            }
            return $"已恢复默认规则集（{Config.Rules.Count} 条）。";
        }

        if (string.IsNullOrWhiteSpace(name))
            return "请提供规则名称 name。";
        string ruleName = name.Trim();

        if (act == "delete")
        {
            int removed;
            lock (_cfgLock)
            {
                removed = Config.Rules.RemoveAll(r => r.Name == ruleName);
                if (removed > 0) Config.Save(_configPath);
            }
            return removed > 0 ? $"已删除规则「{ruleName}」。" : $"未找到规则「{ruleName}」。";
        }

        if (act == "test")
        {
            WeatherRule? existing = Config.Rules.FirstOrDefault(r => r.Name == ruleName);
            if (existing == null && (window == null || metric == null || op == null || !threshold.HasValue))
                return $"未找到规则「{ruleName}」，测试临时规则请传 window/metric/op/threshold。";
            WeatherRule toTest = existing ?? new WeatherRule
            {
                Name = ruleName,
                Enabled = enabled ?? true,
                City = city ?? "",
                Window = window!,
                Metric = metric!,
                Op = op!,
                Threshold = threshold!.Value,
                CooldownHours = cooldownHours ?? 24,
                Level = level ?? "push",
                MessageTemplate = messageTemplate ?? ""
            };
            return await Monitor.TestRuleAsync(toTest, ct);
        }

        if (act == "upsert")
        {
            WeatherRule candidate;
            lock (_cfgLock)
            {
                WeatherRule? cur = Config.Rules.FirstOrDefault(r => r.Name == ruleName);
                candidate = cur == null
                    ? new WeatherRule
                    {
                        Name = ruleName,
                        Enabled = enabled ?? true,
                        City = city ?? "",
                        Window = window ?? "now",
                        Metric = metric ?? "temp",
                        Op = op ?? ">",
                        Threshold = threshold ?? 35,
                        CooldownHours = cooldownHours ?? 24,
                        Level = level ?? "push",
                        MessageTemplate = messageTemplate ?? "",
                        IsBuiltin = false
                    }
                    : new WeatherRule
                    {
                        Name = cur.Name,
                        Enabled = enabled ?? cur.Enabled,
                        City = city ?? cur.City,
                        Window = window ?? cur.Window,
                        Metric = metric ?? cur.Metric,
                        Op = op ?? cur.Op,
                        Threshold = threshold ?? cur.Threshold,
                        CooldownHours = cooldownHours ?? cur.CooldownHours,
                        Level = level ?? cur.Level,
                        MessageTemplate = messageTemplate ?? cur.MessageTemplate,
                        IsBuiltin = cur.IsBuiltin
                    };

                string? err = candidate.Validate();
                if (err != null) return $"规则校验失败：{err}";

                if (!string.IsNullOrWhiteSpace(candidate.City) &&
                    !Monitor.MonitoredCities.Contains(candidate.City, StringComparer.OrdinalIgnoreCase))
                    return $"规则城市「{candidate.City}」不在监控范围内（当前监控：{string.Join(", ", Monitor.MonitoredCities)}），请先加入 WatchCities 或设为默认城市。";

                int idx = Config.Rules.FindIndex(r => r.Name == ruleName);
                if (idx >= 0) Config.Rules[idx] = candidate;
                else Config.Rules.Add(candidate);
                Config.Save(_configPath);
            }
            return $"规则「{candidate.Name}」已保存：{candidate.Summary()}（启用={candidate.Enabled}, 级别={candidate.Level}）";
        }

        return $"未知操作 action={action}，支持 list / upsert / delete / test / reset。";
    }
}
