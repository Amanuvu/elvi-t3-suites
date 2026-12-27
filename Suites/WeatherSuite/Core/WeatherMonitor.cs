using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elvi.WeatherSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.WeatherSuite.Core;

public sealed class WeatherMonitor
{
    public const string ContextMarker = "[当前天气·chuxin.Weather]";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    private readonly WeatherSuiteEngine _engine;
    private readonly string _statePath;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly HashSet<string> _histTried = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<WeatherEventItem> _inbox = new();
    private readonly HttpClient _pushHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    private MonitorState _state = new();
    private string? _lastWarnLog;
    private DateTime? _briefFailUntil;
    private long _eventSeq;
    private long _lastListenerPollTicks;

    public event Action<WeatherEventItem>? EventEmitted;
    public int InboxCount => _inbox.Count;
    public bool IsListenerActive
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastListenerPollTicks);
            if (ticks <= 0) return false;
            return (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds <= 15;
        }
    }

    public void TouchListenerActivity()
        => Interlocked.Exchange(ref _lastListenerPollTicks, DateTime.UtcNow.Ticks);

    public WeatherMonitor(WeatherSuiteEngine engine, string statePath, ILogger logger)
    {
        _engine = engine;
        _statePath = statePath;
        _logger = logger;
    }

    private WeatherConfig Cfg => _engine.Config;

    public string[] MonitoredCities =>
        (new[] { Cfg.DefaultCity })
            .Concat(Cfg.WatchCities.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public string? LastContextLine
    {
        get { lock (_gate) return _state.LastContextLine; }
    }

    public (string? LastWarningCycle, string? LastChangeCycle, string? BriefDate, int PendingCount) GetCycleInfo()
    {
        lock (_gate)
            return (_state.LastWarningCycle, _state.LastChangeCycle, _state.BriefDate, _state.PendingPushes.Count);
    }

    public void LoadState(string? alifeStateSeedPath = null)
    {
        try
        {
            if (File.Exists(_statePath))
            {
                _state = JsonSerializer.Deserialize<MonitorState>(File.ReadAllText(_statePath)) ?? new();
                return;
            }
            if (!string.IsNullOrWhiteSpace(alifeStateSeedPath) && File.Exists(alifeStateSeedPath))
            {
                _state = JsonSerializer.Deserialize<MonitorState>(File.ReadAllText(alifeStateSeedPath)) ?? new();
                SaveState();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "天气状态读取失败，使用新状态");
            _state = new();
        }
    }

    private void SaveState()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            lock (_gate)
                File.WriteAllText(_statePath, JsonSerializer.Serialize(_state, JsonOpts));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "天气状态保存失败");
        }
    }

    public async Task ResetCityBaselineAsync(string city, CancellationToken ct)
    {
        List<NmcAlarm> alarms = await GetAlarmsForCityAsync(city, ct);
        lock (_gate)
            _state.Announced[city] = alarms.Select(a => a.AlertId).ToList();
        SaveState();
    }

    public bool InQuietHours() => InQuietHoursAt(DateTime.Now.TimeOfDay);

    internal bool InQuietHoursAt(TimeSpan now)
    {
        string spec = Cfg.QuietHours?.Trim() ?? "";
        if (spec.Length == 0) return false;
        string[] parts = spec.Split('-');
        if (parts.Length != 2 ||
            !TimeSpan.TryParse(parts[0].Trim(), out TimeSpan start) ||
            !TimeSpan.TryParse(parts[1].Trim(), out TimeSpan end))
            return WarnOnce($"静默时段格式非法：{spec}（应为 HH:mm-HH:mm），已忽略");

        return start <= end ? now >= start && now < end : now >= start || now < end;
    }

    private bool WarnOnce(string msg)
    {
        if (_lastWarnLog == msg) return false;
        _lastWarnLog = msg;
        _logger.LogWarning("{Msg}", msg);
        return false;
    }

    public async Task<WeatherData?> GetWeatherAsync(string city, CancellationToken ct, int forecastDays = 3) =>
        Cfg.QuerySource == "qweather"
            ? await _engine.QWeather.GetWeatherAsync(city, ct, forecastDays)
            : await _engine.Wttr.GetAsync(city, ct);

    public void ClassifyAlarms(IEnumerable<NmcAlarm> alarms)
    {
        foreach (NmcAlarm a in alarms)
            WeatherTexts.ClassifyAlarm(a, Cfg.MarineWarningKeywords, Cfg.LocalWarningKeywords);
    }

    public async Task<List<NmcAlarm>> GetAlarmsForCityAsync(string city, CancellationToken ct)
    {
        List<NmcAlarm> list = Cfg.WarningSource == "qweather" ? await _engine.QWeather.GetWarningsAsync(city, ct)
            : Cfg.WarningSource == "nmc" ? await _engine.Nmc.GetForCityAsync(city, ct)
            : [];
        ClassifyAlarms(list);
        return list;
    }

    private async Task<Dictionary<string, List<NmcAlarm>>> GetAlarmsForCitiesAsync(string[] cities, CancellationToken ct)
    {
        Dictionary<string, List<NmcAlarm>> result = new();
        if (Cfg.WarningSource == "off") return result;
        if (Cfg.WarningSource == "nmc")
        {
            List<NmcAlarm>? all = await _engine.Nmc.GetAllAsync(ct);
            if (all == null) { WarnOnce("中央气象台预警接口结构异常（可能已变更），本轮跳过推送"); return result; }
            ClassifyAlarms(all);
            foreach (string city in cities)
                result[city] = all.Where(a => a.Title.Contains(city, StringComparison.Ordinal)).ToList();
            return result;
        }
        foreach (string city in cities)
        {
            try
            {
                List<NmcAlarm> list = await _engine.QWeather.GetWarningsAsync(city, ct);
                ClassifyAlarms(list);
                result[city] = list;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { WarnOnce($"和风预警获取失败（{city}）：{ex.Message}"); }
        }
        return result;
    }

    public async Task WarningCycleAsync(bool baselineMode, CancellationToken ct)
    {
        if (!Cfg.EnableWarningMonitor || Cfg.WarningSource == "off") return;
        lock (_gate) { _state.LastWarningCycle = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); }
        string[] cities = MonitoredCities;
        Dictionary<string, List<NmcAlarm>> byCity = await GetAlarmsForCitiesAsync(cities, ct);
        string? truncation = Cfg.WarningSource == "nmc" ? _engine.Nmc.ConsumeTruncationNotice() : null;
        if (!string.IsNullOrEmpty(truncation)) WarnOnce(truncation);
        if (byCity.Count == 0) { if (baselineMode) SaveState(); return; }

        List<string> msgs = [];
        List<NmcAlarm> newAlerts = [];
        Dictionary<NmcAlarm, string> newAlertsCities = new();
        lock (_gate)
        {
            foreach (string city in cities)
            {
                if (!byCity.TryGetValue(city, out List<NmcAlarm>? alarms)) continue;
                List<string> known = _state.Announced.TryGetValue(city, out List<string>? s) ? s : [];
                DateTime now0 = DateTime.Now;

                foreach (NmcAlarm a in alarms.Where(a => a.EndTime == null || a.EndTime > now0))
                {
                    if (known.Contains(a.AlertId)) continue;
                    List<string> olds = a.Supersedes?.Where(known.Contains).ToList() ?? [];
                    foreach (string oldId in olds) known.Remove(oldId);
                    a.IsUpdate = olds.Count > 0;
                    known.Add(a.AlertId);
                    if (!baselineMode)
                    {
                        newAlerts.Add(a);
                        newAlertsCities[a] = city;
                    }
                }
                foreach (string gone in known.Where(id => alarms.All(x => x.AlertId != id)).ToList())
                {
                    known.Remove(gone);
                    bool wasSuppressedMarine = _state.SuppressedMarineAlertIds.Remove(gone);
                    if (!baselineMode && Cfg.NotifyOnClear && !(Cfg.SuppressMarineWarningPush && wasSuppressedMarine))
                        msgs.Add($"[P0·预警解除] {city}\n此前的一条预警已从生效列表中消失（可能已解除）。可再向用户提一句。");
                }
                _state.Announced[city] = known;
            }
        }

        if (newAlerts.Count > 0)
        {
            try { await _engine.Nmc.EnrichDetailsAsync(newAlerts, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "预警正文抓取失败，降级为仅标题"); }
            ClassifyAlarms(newAlerts);
            foreach (NmcAlarm a in newAlerts)
            {
                if (a.LowPriority)
                {
                    lock (_gate) _state.SuppressedMarineAlertIds.Add(a.AlertId);
                    if (Cfg.SuppressMarineWarningPush)
                    {
                        _logger.LogInformation("已抑制纯海事低优预警主动推送：{Title} ({AlertId})", a.Title, a.AlertId);
                        continue;
                    }
                }
                string city2 = newAlertsCities[a];
                string detailLine = a.Detail.Length > 0 ? $"\n正文：{WeatherTexts.Truncate(a.Detail, 200)}" : "";
                string urlLine = a.Detail.Length == 0 && a.Url.Length > 0 ? $"\n详情：https://www.nmc.cn{a.Url}" : "";
                string scopeTag = a.LowPriority ? "[海事低优]" : "";
                string head = a.IsUpdate ? "[P0·预警更新]" : "[P0·预警]";
                string sender = a.SenderName.Length > 0 ? a.SenderName + " " : "";
                msgs.Add($"{head}{scopeTag} {city2}\n{sender}{a.Title}（发布 {a.IssueTime}）{detailLine}{urlLine}\n请适时提醒用户注意安全，酌情安排出行建议。");
            }
        }
        SaveState();
        if (!baselineMode && msgs.Count > 0)
            Dispatch("warning", msgs);
    }

    public async Task ChangeCycleAsync(CancellationToken ct)
    {
        if (!Cfg.EnableChangeMonitor) return;
        lock (_gate) { _state.LastChangeCycle = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); }
        string[] cities = MonitoredCities;
        HashSet<string> noDataMetrics = new(StringComparer.OrdinalIgnoreCase);
        List<string> pushMsgs = [];
        List<string> silentNotes = [];
        WeatherData? defaultCityData = null;

        Dictionary<string, List<NmcAlarm>> alarmsByCity = await GetAlarmsForCitiesAsync(cities, ct);
        foreach (string city in cities)
        {
            ct.ThrowIfCancellationRequested();
            WeatherData? data;
            try { data = await GetWeatherAsync(city, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { WarnOnce($"天气数据获取失败（{city}）：{ex.Message}"); continue; }
            if (data == null) { WarnOnce($"天气数据获取失败（{city}），本轮跳过"); continue; }
            if (string.Equals(city, Cfg.DefaultCity, StringComparison.OrdinalIgnoreCase))
                defaultCityData = data;

            UpdateSnapshots(city, data);

            if (StateYesterday(city) == null && Cfg.QuerySource == "qweather")
                await TryFillYesterdayAsync(city, ct);
            if (Cfg.EnableAirQuality && Cfg.QuerySource == "qweather")
            {
                try { data.Air = await _engine.QWeather.GetAirAsync(city, ct); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            bool hasWarning = alarmsByCity.TryGetValue(city, out List<NmcAlarm>? al) && al.Any(a => !a.LowPriority);
            foreach (RuleHit hit in _engine.RuleEngine.Evaluate(
                         Cfg.Rules, city, data, StateBaseline(city), StateYesterday(city), noDataMetrics))
            {
                string key = $"{city}:{hit.Rule.Name}";
                lock (_gate)
                {
                    if (_state.FiredAt.TryGetValue(key, out DateTime last) &&
                        (DateTime.Now - last).TotalHours < Math.Max(0, hit.Rule.CooldownHours))
                        continue;
                    _state.FiredAt[key] = DateTime.Now;
                }

                string text = $"[P0·{hit.Rule.Name}] {city}\n{hit.Text}\n请酌情提醒用户。";
                if (hit.Rule.Metric == "precip_prob" && data.Days.FirstOrDefault()?.Hourly is { Count: > 0 } thunderHours
                    && thunderHours.Max(h => h.ThunderProb) >= 50)
                    text = text.Replace("请酌情提醒用户。", "同时雷暴概率较高，请注意。\n请酌情提醒用户。");

                bool downgraded = hasWarning && hit.Rule.IsBuiltin && hit.Rule.Metric != "weather_code";
                if (downgraded || hit.Rule.Level == "silent")
                    silentNotes.Add($"（{hit.Rule.Name}：{hit.Text}）");
                else
                    pushMsgs.Add(text);
            }

            if (Cfg.QuerySource == "qweather" && Cfg.EnableRainNowcast)
            {
                try { await CheckRainNowcastAsync(city, data, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _logger.LogWarning(ex, "临近降雨检查失败（{City}）", city); }
            }
        }
        if (noDataMetrics.Count > 0)
            WarnOnce($"以下指标在当前数据源无数据，相关规则未评价：{string.Join("、", noDataMetrics)}");

        lock (_gate)
        {
            HashSet<string> live = cities.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string staleCity in _state.Baselines.Keys.Where(c => !live.Contains(c)).ToList())
            {
                _state.Baselines.Remove(staleCity);
                _state.DayRecords.Remove(staleCity);
                _state.Yesterday.Remove(staleCity);
                _state.Announced.Remove(staleCity);
            }
        }

        if (defaultCityData != null)
        {
            List<NmcAlarm>? defAlarms = alarmsByCity.TryGetValue(Cfg.DefaultCity, out List<NmcAlarm>? al) ? al : null;
            int localWarnCount = defAlarms?.Count(a => !a.LowPriority) ?? 0;
            int marineWarnCount = defAlarms?.Count(a => a.LowPriority) ?? 0;
            UpdateContextLine(defaultCityData, localWarnCount, silentNotes, marineWarnCount);
        }
        SaveState();

        if (pushMsgs.Count > 0)
            Dispatch("rule_push", pushMsgs);
    }

    private DaySnap? StateBaseline(string city) { lock (_gate) return _state.Baselines.TryGetValue(city, out DaySnap? v) ? v : null; }
    private DaySnap? StateYesterday(string city) { lock (_gate) return _state.Yesterday.TryGetValue(city, out DaySnap? v) ? v : null; }

    private void UpdateSnapshots(string city, WeatherData data)
    {
        DayForecast? todayF = data.Days.FirstOrDefault();
        string date = todayF?.Date.ToString("yyyy-MM-dd") ?? DateTime.Now.ToString("yyyy-MM-dd");
        DaySnap snap = new()
        {
            Date = date,
            TempMax = todayF?.MaxC ?? data.Now.Temp,
            TempMin = todayF?.MinC ?? data.Now.Temp,
            TempNow = data.Now.Temp,
            Code = data.Now.Code,
            Desc = !string.IsNullOrEmpty(data.Now.Text) ? data.Now.Text : WeatherTexts.CodeCnOf(data.Now.Code),
            Uv = todayF?.Uv ?? -1,
            PrecipMm = todayF?.PrecipMm ?? -1,
        };
        lock (_gate)
        {
            if (_state.Baselines.TryGetValue(city, out DaySnap? old) && old.Date != date)
            {
                List<DaySnap>? records = _state.DayRecords.TryGetValue(city, out List<DaySnap>? r) ? r : null;
                if (records is { Count: > 0 })
                {
                    _state.Yesterday[city] = new DaySnap
                    {
                        Date = old.Date,
                        TempMax = records.Max(x => x.TempMax),
                        TempMin = records.Min(x => x.TempMin),
                        TempNow = records[^1].TempNow,
                        Code = records[records.Count / 2].Code,
                        Desc = records[records.Count / 2].Desc,
                        Uv = records.Where(x => x.Uv >= 0).Select(x => x.Uv).DefaultIfEmpty(-1).Max(),
                        PrecipMm = records[^1].PrecipMm,
                    };
                }
                _state.Baselines[city] = snap;
                _state.DayRecords[city] = [snap];
                PruneFiredKeys();
            }
            else if (!_state.Baselines.ContainsKey(city))
            {
                _state.Baselines[city] = snap;
                _state.DayRecords[city] = [snap];
            }
            else
            {
                List<DaySnap> records = _state.DayRecords.TryGetValue(city, out List<DaySnap>? r) ? r : (_state.DayRecords[city] = []);
                records.Add(snap);
                if (records.Count > 64) records.RemoveAt(0);
            }
        }
    }

    private void PruneFiredKeys()
    {
        List<string> stale = _state.FiredAt.Where(kv => (DateTime.Now - kv.Value).TotalDays > 7).Select(kv => kv.Key).ToList();
        foreach (string k in stale) _state.FiredAt.Remove(k);
    }

    private async Task TryFillYesterdayAsync(string city, CancellationToken ct)
    {
        if (!_histTried.Add(city)) return;
        try
        {
            DateTime baseDate = DateTime.TryParse(StateBaseline(city)?.Date, out DateTime bd) ? bd : DateTime.Today;
            DateTime yd = baseDate.AddDays(-1);
            if (yd < DateTime.Today.AddDays(-10)) return;
            HistoryDay? h = await _engine.QWeather.GetHistoryAsync(city, yd, ct);
            if (h == null || h.TempMax <= -900) return;
            lock (_gate)
            {
                _state.Yesterday[city] = new DaySnap
                {
                    Date = yd.ToString("yyyy-MM-dd"),
                    TempMax = h.TempMax,
                    TempMin = h.TempMin,
                    TempNow = h.TempMin,
                    Code = h.Code,
                    Desc = h.Desc,
                    PrecipMm = h.Precip,
                };
            }
            _logger.LogInformation("城市 {City} 的昨日快照由时光机历史数据补齐（{Date}）", city, yd.ToString("yyyy-MM-dd"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "历史数据补齐昨日快照失败（{City}）", city); }
    }

    private async Task CheckRainNowcastAsync(string city, WeatherData data, CancellationToken ct)
    {
        if (data.Now.PrecipMm > 0.05) return;
        List<HourPoint> window = data.HourlyFlat.Where(h => h.Ts >= DateTime.Now && h.Ts <= DateTime.Now.AddHours(3)).ToList();
        if (window.Count == 0 || window.Max(h => h.RainProb) < 50) return;

        string key = $"{city}:__rainnowcast__";
        lock (_gate)
        {
            if (_state.FiredAt.TryGetValue(key, out DateTime last) && (DateTime.Now - last).TotalHours < 12) return;
        }
        MinutelyInfo? mi = await _engine.QWeather.GetMinutelyAsync(city, ct);
        if (mi is not { Supported: true } || mi.Items.Count == 0) return;
        MinutelyPoint? first = mi.Items.FirstOrDefault(p => p.Precip > 0);
        if (first == null) return;
        lock (_gate) _state.FiredAt[key] = DateTime.Now;
        SaveState();

        int mins = Math.Max(1, (int)Math.Round((first.FxTime - DateTime.Now).TotalMinutes));
        string kind = first.Type == "snow" ? "下雪" : "下雨";
        Dispatch("rain_nowcast", [$"[P0·临近降雨] {city}\n约 {mins} 分钟后开始{kind}（未来两小时：{mi.Summary}）。\n请提醒用户带伞、调整出行安排。"]);
    }

    private void UpdateContextLine(WeatherData data, int localWarningCount, List<string> silentNotes, int marineWarningCount = 0)
    {
        DaySnap? yesterday = StateYesterday(data.City);
        string line = WeatherTexts.FormatContextLine(data, data, yesterday, localWarningCount, silentNotes, marineWarningCount);
        lock (_gate)
        {
            if (line == _state.LastContextLine) return;
            _state.LastContextLine = line;
        }
    }

    public async Task<bool> TryInjectContextLineAsync(CancellationToken ct)
    {
        try
        {
            WeatherData? data = await GetWeatherAsync(Cfg.DefaultCity, ct);
            if (data == null) return false;
            UpdateSnapshots(Cfg.DefaultCity, data);
            if (Cfg.EnableAirQuality && Cfg.QuerySource == "qweather")
            {
                try { data.Air = await _engine.QWeather.GetAirAsync(Cfg.DefaultCity, ct); }
                catch { }
            }
            List<NmcAlarm> alarms = await GetAlarmsForCityAsync(Cfg.DefaultCity, ct);
            int localCount = alarms.Count(a => !a.LowPriority);
            int marineCount = alarms.Count(a => a.LowPriority);
            UpdateContextLine(data, localCount, [], marineCount);
            SaveState();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "首次天气上下文刷新失败");
            return false;
        }
    }

    public async Task BriefAsync(CancellationToken ct)
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        lock (_gate) { if (_state.BriefDate == today) return; }
        if (_briefFailUntil.HasValue && DateTime.Now < _briefFailUntil.Value) return;
        try
        {
            WeatherData? data = await GetWeatherAsync(Cfg.DefaultCity, ct);
            if (data == null) { _briefFailUntil = DateTime.Now.AddMinutes(10); return; }
            List<NmcAlarm> alarms = await GetAlarmsForCityAsync(Cfg.DefaultCity, ct);
            StringBuilder sb = new();
            sb.Append($"[P2·晨报] 早上好，今日天气：{Cfg.DefaultCity} ");
            sb.Append(!string.IsNullOrEmpty(data.Now.Text) ? data.Now.Text : WeatherTexts.CodeCnOf(data.Now.Code));
            DayForecast? todayF = data.Days.FirstOrDefault();
            if (todayF != null && todayF.MaxC > -900) sb.Append($"，{todayF.MinC:0.#}~{todayF.MaxC:0.#}°C");
            if (StateYesterday(Cfg.DefaultCity) is { } y && todayF is { MaxC: > -900 })
            {
                double delta = todayF.MaxC - y.TempMax;
                if (Math.Abs(delta) >= 3) sb.Append($"（较昨日最高温{(delta > 0 ? "升" : "降")} {Math.Abs(delta):0.#}°C）");
            }
            if (todayF != null && todayF.Hourly.Count > 0)
            {
                int rain = todayF.Hourly.Max(h => h.RainProb);
                if (rain >= 30) sb.Append($"；今日降水概率最高 {rain}%");
                if (todayF.Sunrise != default && todayF.Sunset != default)
                    sb.Append($"；日出 {todayF.Sunrise:HH:mm}，日落 {todayF.Sunset:HH:mm}");
            }
            if (Cfg.QuerySource == "qweather")
            {
                if (Cfg.EnableAirQuality)
                {
                    AirInfo? air = await _engine.QWeather.GetAirAsync(Cfg.DefaultCity, ct);
                    if (air is { Aqi: >= 0 }) sb.Append($"；空气质量 {air.Category}（AQI {air.Aqi:0}）");
                }
                if (Cfg.EnableIndices)
                {
                    List<IndexItem>? idx = await _engine.QWeather.GetIndicesAsync(Cfg.DefaultCity, "3", 1, ct);
                    IndexItem? cloth = idx?.FirstOrDefault();
                    if (cloth != null) sb.Append($"；穿衣{cloth.Category}");
                }
                string? moon = WeatherTexts.MoonCnOf(todayF?.MoonPhase ?? "");
                if (moon != null) sb.Append($"；月相 {moon}");
            }
            List<NmcAlarm> localAlarms = alarms.Where(a => !a.LowPriority).ToList();
            List<NmcAlarm> marineAlarms = alarms.Where(a => a.LowPriority).ToList();
            if (localAlarms.Count > 0)
            {
                string marineTail = marineAlarms.Count > 0 ? $"（另含海事低优 {marineAlarms.Count} 条）" : "";
                sb.Append($"。⚠ 当前有 {localAlarms.Count} 条生效陆地预警{marineTail}：{string.Join("；", localAlarms.Take(3).Select(a => a.Title))}。请主动向用户播报。");
            }
            else if (marineAlarms.Count > 0)
            {
                sb.Append($"。生效陆地预警 0 条（另含海事低优 {marineAlarms.Count} 条，非校内陆地预警）。");
            }
            else
            {
                sb.Append("。当前无生效预警。");
            }

            EmitEvent("daily_brief", sb.ToString());
            lock (_gate) _state.BriefDate = today;
            SaveState();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "晨报生成失败");
            _briefFailUntil = DateTime.Now.AddMinutes(10);
        }
    }

    internal void Dispatch(string kind, List<string> msgs)
    {
        if (InQuietHours())
        {
            lock (_gate)
            {
                _state.PendingPushes.AddRange(msgs);
                while (_state.PendingPushes.Count > 20) _state.PendingPushes.RemoveAt(0);
            }
            SaveState();
            return;
        }
        List<string> pending;
        lock (_gate) { pending = _state.PendingPushes; _state.PendingPushes = []; }
        SaveState();
        List<string> all = pending.Concat(msgs).ToList();
        if (all.Count == 0) return;
        EmitEvent(kind, string.Join("\n\n", all));
    }

    public void FlushPendingIfDue()
    {
        if (InQuietHours()) return;
        List<string> pending;
        lock (_gate)
        {
            if (_state.PendingPushes.Count == 0) return;
            pending = _state.PendingPushes;
            _state.PendingPushes = [];
        }
        SaveState();
        EmitEvent("quiet_flush", string.Join("\n\n", pending));
    }

    private void EmitEvent(string kind, string content)
    {
        WeatherEventItem item = new(Interlocked.Increment(ref _eventSeq), kind, content, DateTime.Now);
        _inbox.Enqueue(item);
        int max = Math.Max(20, Cfg.EventInboxMaxSize);
        while (_inbox.Count > max)
            _inbox.TryDequeue(out _);
        EventEmitted?.Invoke(item);
        _ = ForwardProactiveEventAsync(item);
    }

    private async Task ForwardProactiveEventAsync(WeatherEventItem item)
    {
        string priority = item.Kind == "warning" ? "P0" : "P2";
        bool hubListening = false;

        if (Cfg.ForwardToEventHub && !string.IsNullOrWhiteSpace(Cfg.EventHubUrl))
        {
            try
            {
                Uri hubUri = new(Cfg.EventHubUrl);
                string healthUrl = $"{hubUri.Scheme}://{hubUri.Authority}/health";
                using (HttpResponseMessage hResp = await _pushHttp.GetAsync(healthUrl))
                {
                    if (hResp.IsSuccessStatusCode)
                    {
                        JsonNode? node = JsonNode.Parse(await hResp.Content.ReadAsStringAsync());
                        hubListening = node?["listenerActive"]?.GetValue<bool>() ?? false;
                    }
                }

                await _pushHttp.PostAsJsonAsync(Cfg.EventHubUrl, new
                {
                    source = "weather",
                    kind = item.Kind,
                    priority,
                    title = $"天气通知({item.Kind})",
                    content = item.Content,
                    directQQ = false
                });
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(Cfg.WebhookUrl))
        {
            try { await _pushHttp.PostAsJsonAsync(Cfg.WebhookUrl, item); }
            catch (Exception ex) { _logger.LogWarning(ex, "WeatherSuite 推送 Webhook 失败"); }
        }

        bool shouldQQ = Cfg.DirectPushQQMode switch
        {
            "all" => true,
            "p0" => priority == "P0",
            "offline_p0" => priority == "P0" && !IsListenerActive && !hubListening,
            _ => false
        };
        if (shouldQQ && !string.IsNullOrWhiteSpace(Cfg.QQSuiteUrl) && Cfg.DirectPushOwnerId > 0)
        {
            try
            {
                await _pushHttp.PostAsJsonAsync($"{Cfg.QQSuiteUrl}/api/invoke", new
                {
                    Tool = "QChat",
                    Args = new
                    {
                        type = "private",
                        targetId = Cfg.DirectPushOwnerId,
                        message = item.Content
                    }
                });
            }
            catch (Exception ex) { _logger.LogWarning(ex, "WeatherSuite 直推 QQ 失败"); }
        }
    }

    public List<WeatherEventItem> PollEvents(int maxCount = 20, bool consume = true)
    {
        maxCount = Math.Clamp(maxCount, 1, 100);
        if (!consume)
            return _inbox.TakeLast(maxCount).ToList();

        List<WeatherEventItem> taken = [];
        while (taken.Count < maxCount && _inbox.TryDequeue(out WeatherEventItem? item))
            taken.Add(item);
        return taken;
    }

    public async Task<bool> WaitForEventAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        TouchListenerActivity();
        if (!_inbox.IsEmpty)
            return true;

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(WeatherEventItem _) => tcs.TrySetResult(true);

        EventEmitted += Handler;
        try
        {
            if (!_inbox.IsEmpty)
                return true;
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

    public async Task<string> TestRuleAsync(WeatherRule rule, CancellationToken ct)
    {
        string? err = rule.Validate();
        if (err != null) return $"规则非法：{err}";
        if (!rule.Enabled) return "规则已禁用，请先启用再测试";
        string targetCity = string.IsNullOrEmpty(rule.City) ? Cfg.DefaultCity : rule.City;
        WeatherData? data = await GetWeatherAsync(targetCity, ct);
        if (data == null) return "天气数据获取失败，请稍后再试";
        if (Cfg.EnableAirQuality && Cfg.QuerySource == "qweather")
        {
            try { data.Air = await _engine.QWeather.GetAirAsync(targetCity, ct); }
            catch { }
        }
        HashSet<string> noData = new(StringComparer.OrdinalIgnoreCase);
        List<RuleHit> hits = _engine.RuleEngine.Evaluate([rule], targetCity, data, StateBaseline(targetCity), StateYesterday(targetCity), noData);
        if (noData.Count > 0) return $"该指标在当前数据源（{Cfg.QuerySource}）无数据，规则不会生效";
        if (hits.Count == 0) return "未命中：当前数据不满足规则条件（阈值合适时，真实天气变化到阈值即推送）";
        return $"✔ 命中！渲染文案：\n{hits[0].Text}";
    }
}
