using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elvi.WeatherSuite.Core;

public sealed class WttrClient(HttpClient http)
{
    public Task<WeatherData?> GetAsync(string city, CancellationToken ct) =>
        CacheHub.GetOrLoadAsync($"wttr:{city}", CacheHub.QueryTtl, () => LoadAsync(city, CancellationToken.None), ct);

    private async Task<WeatherData?> LoadAsync(string city, CancellationToken ct)
    {
        try
        {
            string url = $"https://wttr.in/{Uri.EscapeDataString(city)}?format=j1";
            using HttpResponseMessage resp = await http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            JsonElement root = doc.RootElement;

            WeatherData data = new() { City = city, FetchedAt = DateTime.Now };
            if (root.TryGetProperty("current_condition", out JsonElement cc) && cc.GetArrayLength() > 0)
                data.Now = ParseCurrent(cc[0]);
            if (root.TryGetProperty("weather", out JsonElement wx))
                foreach (JsonElement day in wx.EnumerateArray())
                    data.Days.Add(ParseDay(day));

            return data.Now.Temp > -900 ? data : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static CurrentObs ParseCurrent(JsonElement e)
    {
        CurrentObs o = new()
        {
            Temp = D(e, "temp_C"),
            Feels = D(e, "FeelsLikeC"),
            Humidity = (int)D(e, "humidity"),
            WindKph = D(e, "windspeedKmph"),
            WindDir = S(e, "winddir16Point"),
            Uv = D(e, "uvIndex"),
            PrecipMm = D(e, "precipMM"),
            Code = (int)D(e, "weatherCode"),
        };
        if (S(e, "observation_time") is { Length: >= 5 } t &&
            TimeSpan.TryParseExact(t[..5], "hh\\:mm", CultureInfo.InvariantCulture, out TimeSpan ts))
            o.ObsTime = DateTime.Today.Add(ts);
        return o;
    }

    private static DayForecast ParseDay(JsonElement e)
    {
        DayForecast d = new()
        {
            Date = DateTime.TryParse(S(e, "date"), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d0) ? d0 : DateTime.Today,
            MaxC = D(e, "maxtempC"),
            MinC = D(e, "mintempC"),
        };
        if (e.TryGetProperty("hourly", out JsonElement hourly))
        {
            foreach (JsonElement h in hourly.EnumerateArray())
            {
                int hour = (int)D(h, "time") / 100;
                d.Hourly.Add(new HourPoint
                {
                    Time = hour,
                    Ts = d.Date.AddHours(hour),
                    TempC = D(h, "tempC"),
                    RainProb = (int)D(h, "chanceofrain"),
                    ThunderProb = (int)D(h, "chanceofthunder"),
                    Code = (int)D(h, "weatherCode"),
                });
            }
        }
        if (d.Hourly.Count > 0)
            d.DayCode = d.Hourly.OrderBy(h => Math.Abs(h.Time - 12)).First().Code;
        if (e.TryGetProperty("astronomy", out JsonElement astro) && astro.GetArrayLength() > 0)
        {
            JsonElement a = astro[0];
            if (TryTime(S(a, "sunrise"), out TimeSpan sr)) d.Sunrise = d.Date.Add(sr);
            if (TryTime(S(a, "sunset"), out TimeSpan ss)) d.Sunset = d.Date.Add(ss);
        }
        return d;
    }

    private static bool TryTime(string? s, out TimeSpan ts)
    {
        ts = default;
        if (string.IsNullOrEmpty(s)) return false;
        string t = s.Trim();
        return TimeSpan.TryParseExact(t, "hh\\:mm\\ tt", CultureInfo.InvariantCulture, out ts)
            || TimeSpan.TryParseExact(t, "h\\:mm\\ tt", CultureInfo.InvariantCulture, out ts)
            || TimeSpan.TryParseExact(t, "hh\\:mm", CultureInfo.InvariantCulture, out ts)
            || TimeSpan.TryParseExact(t, "h\\:mm", CultureInfo.InvariantCulture, out ts);
    }

    private static string S(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double D(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && double.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : -999;
}

public sealed class NmcAlarmClient(HttpClient http)
{
    private readonly TimeSpan _cacheTtl = TimeSpan.FromMinutes(10);
    private List<NmcAlarm>? _cache;
    private DateTime _cacheAt = DateTime.MinValue;
    public string? TruncationNotice { get; private set; }

    public string? ConsumeTruncationNotice()
    {
        string? n = TruncationNotice;
        TruncationNotice = null;
        return n;
    }

    public async Task<List<NmcAlarm>?> GetAllAsync(CancellationToken ct)
    {
        if (_cache != null && DateTime.Now - _cacheAt < _cacheTtl) return _cache;
        try
        {
            const string url = "https://www.nmc.cn/f/rest/findAlarm?pageNo=1&pageSize=1000";
            using HttpResponseMessage resp = await http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return _cache;
            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("data", out JsonElement data) ||
                !data.TryGetProperty("page", out JsonElement page) ||
                !page.TryGetProperty("list", out JsonElement list) ||
                list.ValueKind != JsonValueKind.Array)
                return null;

            List<NmcAlarm> result = [];
            foreach (JsonElement item in list.EnumerateArray())
            {
                string id = GetStr(item, "alertid");
                string title = GetStr(item, "title");
                if (id.Length == 0 || title.Length == 0) return null;
                result.Add(new NmcAlarm
                {
                    AlertId = id,
                    Title = title,
                    IssueTime = GetStr(item, "issuetime"),
                    Url = GetStr(item, "url"),
                });
            }
            if (page.TryGetProperty("count", out JsonElement cntEl) && cntEl.ValueKind == JsonValueKind.Number
                && cntEl.GetInt32() > result.Count)
                TruncationNotice = $"全国生效预警 {cntEl.GetInt32()} 条超过单页上限 {result.Count}，部分预警不可见";
            else
                TruncationNotice = null;

            _cache = result;
            _cacheAt = DateTime.Now;
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch { return _cache; }
    }

    public async Task<List<NmcAlarm>> GetForCityAsync(string city, CancellationToken ct)
    {
        List<NmcAlarm>? all = await GetAllAsync(ct);
        if (all == null) return [];
        return all.Where(a => a.Title.Contains(city, StringComparison.Ordinal)).ToList();
    }

    private static string GetStr(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private readonly Dictionary<string, string> _detailCache = new();
    private readonly object _detailGate = new();

    public async Task EnrichDetailsAsync(IList<NmcAlarm> alarms, CancellationToken ct, int max = 30)
    {
        List<NmcAlarm> todo = [];
        lock (_detailGate)
        {
            foreach (NmcAlarm a in alarms)
            {
                if (a.Detail.Length > 0) continue;
                if (_detailCache.TryGetValue(a.AlertId, out string? c)) { a.Detail = c; continue; }
                if (a.Url.Length > 0) todo.Add(a);
            }
        }
        todo = todo.Take(max).ToList();
        using SemaphoreSlim gate = new(4);
        IEnumerable<Task> tasks = todo.Select(async a =>
        {
            try
            {
                await gate.WaitAsync(ct);
                try
                {
                    using HttpResponseMessage resp = await http.GetAsync("https://www.nmc.cn" + a.Url, ct);
                    if (!resp.IsSuccessStatusCode) return;
                    string html = await resp.Content.ReadAsStringAsync(ct);
                    Match match = Regex.Match(html, @"<p[^>]*>([^<]{30,})</p>");
                    string detail = match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : "";
                    if (match.Success)
                    {
                        lock (_detailGate)
                        {
                            if (_detailCache.Count > 800) _detailCache.Clear();
                            _detailCache[a.AlertId] = detail;
                        }
                    }
                    a.Detail = detail;
                }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        });
        await Task.WhenAll(tasks);
    }
}

public sealed partial class QWeatherClient(HttpClient http, string host, string apiKey, string apiVersion = "v1")
{
    private readonly ConcurrentDictionary<string, QLoc> _locCache = new(StringComparer.OrdinalIgnoreCase);

    public string ApiVersion { get; set; } = apiVersion;

    public Task<WeatherData> GetWeatherAsync(string city, CancellationToken ct, int forecastDays = 3)
    {
        int days = Math.Clamp(forecastDays, 1, 10);
        return CacheHub.GetOrLoadAsync($"wx:{city}:{days}", CacheHub.QueryTtl,
            () => LoadWeatherAsync(city, days), ct);
    }

    private async Task<WeatherData> LoadWeatherAsync(string city, int days)
    {
        if (ApiVersion != "v7")
        {
            try
            {
                WeatherData v1 = await GetWeatherV1Async(city, days);
                if (v1.Now.Temp > -900 || v1.Days.Count > 0) return v1;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        WeatherData data = await GetWeatherV7Async(city, days);
        if (data.Now.Temp <= -900 && data.Days.Count == 0)
            throw new Exception($"和风天气返回数据结构异常（{city} 实况与预报均为空）");
        return data;
    }

    public Task<List<NmcAlarm>> GetWarningsAsync(string city, CancellationToken ct, TimeSpan? ttl = null)
        => CacheHub.GetOrLoadAsync($"warn:{city}", ttl ?? CacheHub.WarningTtl, async () =>
        {
            QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
            JsonElement root = await GetJsonAsync($"/weatheralert/v1/current/{loc.Lat:0.##}/{loc.Lon:0.##}", CancellationToken.None);
            List<NmcAlarm> list = [];
            if (root.TryGetProperty("alerts", out JsonElement alerts) && alerts.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement a in alerts.EnumerateArray())
                {
                    string detail = Str(a, "description");
                    string ins = Str(a, "instruction");
                    if (ins.Length > 0) detail += (detail.Length > 0 ? "\n" : "") + "防御指南：" + ins;
                    List<string> sup = [];
                    if (a.TryGetProperty("messageType", out JsonElement mt) &&
                        mt.TryGetProperty("supersedes", out JsonElement ss) &&
                        ss.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement s in ss.EnumerateArray())
                            if (s.ValueKind == JsonValueKind.String) sup.Add(s.GetString() ?? "");
                    }
                    list.Add(new NmcAlarm
                    {
                        AlertId = Str(a, "id"),
                        Title = Str(a, "headline"),
                        IssueTime = DateTimeOffset.TryParse(Str(a, "issuedTime"), out DateTimeOffset t)
                            ? t.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "",
                        Url = "",
                        Detail = detail,
                        Supersedes = sup,
                        EndTime = DateTimeOffset.TryParse(Str(a, "expireTime"), out DateTimeOffset ex) ? ex.LocalDateTime : null,
                        SenderName = Str(a, "senderName"),
                    });
                }
            }
            return list;
        }, ct);

    private async Task<QLoc> ResolveLocationAsync(string city, CancellationToken ct)
    {
        if (_locCache.TryGetValue(city, out QLoc? cached)) return cached;
        JsonElement root = await GetJsonAsync($"/geo/v2/city/lookup?location={Uri.EscapeDataString(city)}&number=1", ct);
        if (root.TryGetProperty("location", out JsonElement loc) && loc.GetArrayLength() > 0)
        {
            JsonElement l = loc[0];
            QLoc result = new(
                Str(l, "id"),
                double.TryParse(Str(l, "lat"), NumberStyles.Any, CultureInfo.InvariantCulture, out double la) ? la : 0,
                double.TryParse(Str(l, "lon"), NumberStyles.Any, CultureInfo.InvariantCulture, out double lo) ? lo : 0,
                Str(l, "country"));
            _locCache[city] = result;
            return result;
        }
        throw new Exception($"和风天气无法解析城市：{city}");
    }

    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new Exception("和风天气 API Key 未配置");

        using HttpRequestMessage req = new(HttpMethod.Get, host + path);
        req.Headers.TryAddWithoutValidation("X-QW-Api-Key", apiKey);
        using HttpResponseMessage resp = await http.SendAsync(req, ct);
        using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("error", out JsonElement err))
        {
            string title = err.TryGetProperty("title", out JsonElement t) ? t.GetString() ?? "" : "";
            string detail = err.TryGetProperty("detail", out JsonElement d) ? d.GetString() ?? "" : "";
            throw new Exception($"和风天气错误（{title}）：{detail}");
        }
        if (root.TryGetProperty("code", out JsonElement c) && c.GetString() is { } code && code != "200")
            throw new Exception($"和风天气接口返回 code={code}（402=配额不足，401=Key 无效）");
        return root.Clone();
    }

    internal static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    internal static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v)
            ? v.ValueKind == JsonValueKind.Number ? v.GetDouble()
              : double.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d
              : -999
            : -999;

    internal static int TextToCode(string text) => text switch
    {
        "晴" => 113, "多云" => 116, "阴" => 119, "小雨" => 296, "中雨" => 302, "大雨" => 308,
        "暴雨" => 308, "阵雨" => 353, "雷阵雨" => 389, "雨夹雪" => 362, "小雪" => 368, "中雪" => 371,
        "大雪" => 371, "雾" => 248, "霾" => 143, "扬沙" => 143, "浮尘" => 143,
        _ => text.Contains("雪") ? 371 : text.Contains("雨") ? 296 : text.Contains("雷") ? 389 : 116
    };

    private async Task<WeatherData> GetWeatherV7Async(string city, int days)
    {
        CancellationToken ct = CancellationToken.None;
        (string id, _, _, _) = await ResolveLocationAsync(city, ct);
        WeatherData data = new() { City = city, FetchedAt = DateTime.Now };

        JsonElement nowRoot = await GetJsonAsync($"/v7/weather/now?location={id}", ct);
        if (nowRoot.TryGetProperty("now", out JsonElement now))
        {
            int iconCode = QCodeToWwo(Str(now, "icon"));
            data.Now = new CurrentObs
            {
                Temp = Num(now, "temp"),
                Feels = Num(now, "feelsLike"),
                Humidity = (int)Num(now, "humidity"),
                WindDir = Str(now, "windDir"),
                WindKph = Num(now, "windSpeed"),
                WindScale = (int)Num(now, "windScale"),
                PrecipMm = Num(now, "precip"),
                Pressure = Num(now, "pressure"),
                VisM = Num(now, "vis") * 1000,
                Cloud = Num(now, "cloud"),
                Dew = Num(now, "dew"),
                Code = iconCode > 0 ? iconCode : TextToCode(Str(now, "text")),
                Text = Str(now, "text"),
                ObsTime = DateTimeOffset.TryParse(Str(now, "obsTime"), out DateTimeOffset t) ? t.LocalDateTime : DateTime.Now,
            };
        }

        int span = days <= 3 ? 3 : 7;
        JsonElement dailyRoot = await GetJsonAsync($"/v7/weather/{span}d?location={id}", ct);
        if (dailyRoot.TryGetProperty("daily", out JsonElement daily))
        {
            foreach (JsonElement day in daily.EnumerateArray().Take(days))
            {
                int iconDay = QCodeToWwo(Str(day, "iconDay"));
                data.Days.Add(new DayForecast
                {
                    Date = DateTime.TryParse(Str(day, "fxDate"), out DateTime d0) ? d0 : DateTime.Today,
                    MaxC = Num(day, "tempMax"),
                    MinC = Num(day, "tempMin"),
                    DayCode = iconDay > 0 ? iconDay : TextToCode(Str(day, "textDay")),
                    TextDay = Str(day, "textDay"),
                    TextNight = Str(day, "textNight"),
                    PrecipMm = Num(day, "precip"),
                    Uv = Num(day, "uvIndex"),
                    Humidity = Num(day, "humidity"),
                    WindKph = Num(day, "windSpeedDay"),
                    Sunrise = DateTime.TryParse($"{Str(day, "fxDate")} {Str(day, "sunrise")}", out DateTime sr) ? sr : default,
                    Sunset = DateTime.TryParse($"{Str(day, "fxDate")} {Str(day, "sunset")}", out DateTime ss) ? ss : default,
                });
            }
        }

        JsonElement hourlyRoot = await GetJsonAsync($"/v7/weather/24h?location={id}", ct);
        if (hourlyRoot.TryGetProperty("hourly", out JsonElement hourly))
        {
            foreach (JsonElement h in hourly.EnumerateArray())
            {
                DateTime fx = DateTimeOffset.TryParse(Str(h, "fxTime"), out DateTimeOffset ft) ? ft.LocalDateTime : DateTime.Now;
                DayForecast? day = data.Days.FirstOrDefault(d => d.Date == fx.Date);
                if (day == null) continue;
                int iconCode = QCodeToWwo(Str(h, "icon"));
                HourPoint hp = new()
                {
                    Time = fx.Hour,
                    Ts = fx,
                    TempC = Num(h, "temp"),
                    RainProb = (int)Num(h, "pop"),
                    PrecipMm = Num(h, "precip"),
                    ThunderProb = Str(h, "text").Contains("雷") ? 100 : 0,
                    Code = iconCode > 0 ? iconCode : TextToCode(Str(h, "text")),
                };
                data.HourlyFlat.Add(hp);
                day.Hourly.Add(hp);
            }
        }
        return data;
    }
}
