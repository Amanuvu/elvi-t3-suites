using System.Globalization;
using System.Text.Json;

namespace Elvi.WeatherSuite.Core;

public sealed partial class QWeatherClient
{
    private async Task<WeatherData> GetWeatherV1Async(string city, int days)
    {
        CancellationToken ct = CancellationToken.None;
        QLoc loc = await ResolveLocationAsync(city, ct);
        WeatherData data = new() { City = city, FetchedAt = DateTime.Now };

        JsonElement dailyRoot = await GetJsonAsync($"/weather/v1/daily/{loc.Lat:0.##}/{loc.Lon:0.##}?days={days}", ct);
        if (dailyRoot.TryGetProperty("days", out JsonElement daysArr) && daysArr.ValueKind == JsonValueKind.Array)
            foreach (JsonElement d in daysArr.EnumerateArray())
                data.Days.Add(ParseDayV1(d));

        JsonElement hourlyRoot = await GetJsonAsync($"/weather/v1/hourly/{loc.Lat:0.##}/{loc.Lon:0.##}?hours=72", ct);
        if (hourlyRoot.TryGetProperty("hours", out JsonElement hoursArr) && hoursArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement h in hoursArr.EnumerateArray())
            {
                HourPoint hp = ParseHourV1(h);
                data.HourlyFlat.Add(hp);
                DayForecast? day = data.Days.FirstOrDefault(d => d.Date == hp.Ts.Date);
                if (day != null) day.Hourly.Add(hp);
            }
        }

        JsonElement curRoot = await GetJsonAsync($"/weather/v1/current/{loc.Lat:0.##}/{loc.Lon:0.##}", ct);
        data.Now = ParseCurrentV1(curRoot);
        return data;
    }

    private static CurrentObs ParseCurrentV1(JsonElement root)
    {
        double hum = Dbl(root, "humidity");
        return new CurrentObs
        {
            Temp = NumIn(root, "temperature", "value"),
            Feels = NumIn(root, "feelsLike", "value"),
            Humidity = hum is >= 0 and <= 1 ? (int)Math.Round(hum * 100) : -1,
            WindDir = StrIn(root, "wind", "direction", "compass").ToUpperInvariant(),
            WindKph = Math.Round(NumIn(root, "wind", "speed", "value") * 3.6, 1),
            WindScale = (int)NumIn(root, "wind", "scale"),
            WindGustKph = Math.Round(NumIn(root, "windGust", "value") * 3.6, 1),
            PrecipMm = NzIn(root, "precipitation", "amount", "value"),
            Pressure = NumIn(root, "pressure", "value"),
            VisM = NumIn(root, "visibility", "value"),
            Cloud = Pct(Dbl(root, "cloudCover")),
            Dew = NumIn(root, "dewPoint", "value"),
            Uv = Dbl(root, "uvIndex"),
            Code = QCodeToWwo(StrIn(root, "condition", "code")),
            Text = StrIn(root, "condition", "text"),
            ObsTime = DateTime.Now,
        };
    }

    private static HourPoint ParseHourV1(JsonElement h)
    {
        DateTime fx = DateTimeOffset.TryParse(Str(h, "forecastTime"), out DateTimeOffset t) ? t.LocalDateTime : DateTime.Now;
        string code = StrIn(h, "condition", "code");
        double prob = DblIn(h, "precipitation", "probability");
        return new HourPoint
        {
            Time = fx.Hour,
            Ts = fx,
            TempC = NumIn(h, "temperature", "value"),
            RainProb = prob >= 0 ? (int)Math.Round(prob * 100) : 0,
            ThunderProb = IsQThunder(code) ? 100 : 0,
            PrecipMm = NzIn(h, "precipitation", "amount", "value"),
            Uv = Dbl(h, "uvIndex"),
            Code = QCodeToWwo(code),
        };
    }

    private static DayForecast ParseDayV1(JsonElement d)
    {
        DayForecast day = new();
        if (DateTimeOffset.TryParse(Str(d, "forecastStartTime"), out DateTimeOffset st)) day.Date = st.LocalDateTime.Date;
        day.MaxC = NumIn(d, "temperatureMax", "value");
        day.MinC = NumIn(d, "temperatureMin", "value");
        day.Uv = Dbl(d, "uvIndexMax");
        JsonElement? astro = Obj(d, "astro");
        day.Sunrise = ToLocal(astro, "sunrise");
        day.Sunset = ToLocal(astro, "sunset");
        day.CivilDawn = ToLocal(astro, "civilDawn");
        day.CivilDusk = ToLocal(astro, "civilDusk");
        day.Moonrise = ToLocal(astro, "moonrise");
        day.Moonset = ToLocal(astro, "moonset");
        day.MoonPhase = StrIn(astro, "moonPhase");
        JsonElement? dt = Obj(d, "daytime");
        JsonElement? nt = Obj(d, "nighttime");
        day.DayCode = QCodeToWwo(StrIn(dt, "condition", "code"));
        day.NightCode = QCodeToWwo(StrIn(nt, "condition", "code"));
        day.TextDay = StrIn(dt, "condition", "text");
        day.TextNight = StrIn(nt, "condition", "text");
        day.Humidity = Pct(NumIn(dt, "humidity"));
        day.WindKph = Math.Round(NumIn(dt, "wind", "speed", "value") * 3.6, 1);
        double p1 = DblIn(dt, "precipitation", "probability"), p2 = DblIn(nt, "precipitation", "probability");
        day.PrecipProb = p1 < 0 && p2 < 0 ? -1 : Math.Round(Math.Max(p1, p2) * 100);
        day.PrecipMm = NzIn(dt, "precipitation", "amount", "value") + NzIn(nt, "precipitation", "amount", "value");
        return day;
    }

    public Task<List<HourPoint>?> GetHourlyFlatAsync(string city, int hours, CancellationToken ct, TimeSpan? ttl = null)
    {
        int h = Math.Clamp(hours, 1, 240);
        return SafeAsync($"hourly:{city}:{h}", ttl ?? CacheHub.QueryTtl, async () =>
        {
            try
            {
                QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
                JsonElement root = await GetJsonAsync($"/weather/v1/hourly/{loc.Lat:0.##}/{loc.Lon:0.##}?hours={h}", CancellationToken.None);
                List<HourPoint> list = [];
                if (root.TryGetProperty("hours", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement x in arr.EnumerateArray())
                        list.Add(ParseHourV1(x));
                return list;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                WeatherData data = await GetWeatherV7Async(city, 1);
                return data.HourlyFlat.Take(h).ToList();
            }
        }, ct);
    }

    public Task<AirInfo?> GetAirAsync(string city, CancellationToken ct, TimeSpan? ttl = null)
        => SafeAsync($"air:{city}", ttl ?? CacheHub.AqiTtl, async () =>
        {
            QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
            JsonElement root = await GetJsonAsync($"/airquality/v1/current/{loc.Lat:0.##}/{loc.Lon:0.##}", CancellationToken.None);
            AirInfo info = new() { Time = DateTime.Now };
            if (root.TryGetProperty("indexes", out JsonElement idxs) && idxs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement i in idxs.EnumerateArray())
                {
                    info.Indexes.Add(new AirIndex
                    {
                        Code = Str(i, "code"),
                        Name = Str(i, "name"),
                        Aqi = Dbl(i, "aqi"),
                        Category = Str(i, "category"),
                        Primary = StrIn(i, "primaryPollutant", "name"),
                        Advice = StrIn(i, "health", "advice", "generalPopulation"),
                        AdviceSensitive = StrIn(i, "health", "advice", "sensitivePopulation"),
                    });
                }
            }
            AirIndex? main = info.Indexes.FirstOrDefault(i => i.Code.Contains("cn", StringComparison.OrdinalIgnoreCase))
                       ?? info.Indexes.FirstOrDefault();
            if (main != null)
            {
                info.Aqi = main.Aqi; info.Category = main.Category; info.Primary = main.Primary;
                info.Advice = main.Advice; info.AdviceSensitive = main.AdviceSensitive;
            }
            if (root.TryGetProperty("pollutants", out JsonElement pols) && pols.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in pols.EnumerateArray())
                {
                    info.Pollutants.Add(new AirPollutant
                    {
                        Code = Str(p, "code"),
                        Name = StrIn(p, "name"),
                        Value = NumIn(p, "concentration", "value"),
                        Unit = StrIn(p, "concentration", "unit"),
                    });
                }
            }
            return info;
        }, ct);

    public Task<MinutelyInfo?> GetMinutelyAsync(string city, CancellationToken ct, TimeSpan? ttl = null)
        => SafeAsync($"min:{city}", ttl ?? CacheHub.MinutelyTtl, async () =>
        {
            QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
            if (!IsChina(loc)) return new MinutelyInfo { Supported = false };
            JsonElement root = await GetJsonAsync($"/v7/minutely/5m?location={loc.Lon:0.##},{loc.Lat:0.##}", CancellationToken.None);
            MinutelyInfo mi = new() { Summary = Str(root, "summary") };
            if (DateTimeOffset.TryParse(Str(root, "updateTime"), out DateTimeOffset u)) mi.UpdateTime = u.LocalDateTime;
            if (root.TryGetProperty("minutely", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement m in arr.EnumerateArray())
                {
                    if (!DateTimeOffset.TryParse(Str(m, "fxTime"), out DateTimeOffset fx)) continue;
                    mi.Items.Add(new MinutelyPoint(
                        fx.LocalDateTime,
                        double.TryParse(Str(m, "precip"), NumberStyles.Any, CultureInfo.InvariantCulture, out double p) ? p : 0,
                        Str(m, "type")));
                }
            }
            return mi;
        }, ct);

    public Task<List<IndexItem>?> GetIndicesAsync(string city, string types, int days, CancellationToken ct, TimeSpan? ttl = null)
    {
        int dd = Math.Clamp(days, 1, 3);
        return SafeAsync($"idx:{city}:{types}:{dd}", ttl ?? CacheHub.IndicesTtl, async () =>
        {
            QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
            JsonElement root = await GetJsonAsync($"/v7/indices/{dd}d?type={Uri.EscapeDataString(types)}&location={loc.Lon:0.##},{loc.Lat:0.##}", CancellationToken.None);
            List<IndexItem> list = [];
            if (root.TryGetProperty("daily", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement i in arr.EnumerateArray())
                {
                    list.Add(new IndexItem
                    {
                        Date = DateTime.TryParse(Str(i, "date"), out DateTime d0) ? d0 : DateTime.Today,
                        Type = Str(i, "type"),
                        Name = Str(i, "name"),
                        Level = (int)Num(i, "level"),
                        Category = Str(i, "category"),
                        Text = Str(i, "text"),
                    });
                }
            }
            return list;
        }, ct);
    }

    public Task<HistoryDay?> GetHistoryAsync(string city, DateTime date, CancellationToken ct)
        => SafeAsync($"hist:{city}:{date:yyyyMMdd}", CacheHub.HistoryTtl, async () =>
        {
            QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
            JsonElement root = await GetJsonAsync($"/v7/historical/weather?location={loc.Id}&date={date:yyyyMMdd}", CancellationToken.None);
            HistoryDay hd = new() { Date = date };
            if (root.TryGetProperty("weatherDaily", out JsonElement wd))
            {
                hd.TempMax = Num(wd, "tempMax");
                hd.TempMin = Num(wd, "tempMin");
                hd.Precip = Num(wd, "precip");
                hd.Humidity = Num(wd, "humidity");
                hd.Pressure = Num(wd, "pressure");
            }
            if (root.TryGetProperty("weatherHourly", out JsonElement wh) && wh.ValueKind == JsonValueKind.Array && wh.GetArrayLength() > 0)
            {
                JsonElement mid = wh.EnumerateArray().ElementAtOrDefault(wh.GetArrayLength() / 2);
                int code = QCodeToWwo(Str(mid, "icon"));
                hd.Code = code > 0 ? code : TextToCode(Str(mid, "text"));
                hd.Desc = Str(mid, "text");
            }
            return hd;
        }, ct);

    public Task<AstroDay?> GetAstroAsync(string city, DateTime date, CancellationToken ct)
        => SafeAsync($"astro:{city}:{date:yyyyMMdd}", CacheHub.AstroTtl, async () =>
        {
            QLoc loc = await ResolveLocationAsync(city, CancellationToken.None);
            AstroDay ad = new() { Date = date };
            JsonElement sun = await GetJsonAsync($"/v7/astronomy/sun?location={loc.Lon:0.##},{loc.Lat:0.##}&date={date:yyyyMMdd}", CancellationToken.None);
            ad.Sunrise = ToLocalDT(sun, "sunrise");
            ad.Sunset = ToLocalDT(sun, "sunset");
            JsonElement moon = await GetJsonAsync($"/v7/astronomy/moon?location={loc.Lon:0.##},{loc.Lat:0.##}&date={date:yyyyMMdd}", CancellationToken.None);
            ad.Moonrise = ToLocalDT(moon, "moonrise");
            ad.Moonset = ToLocalDT(moon, "moonset");
            if (moon.TryGetProperty("moonPhase", out JsonElement mp) && mp.ValueKind == JsonValueKind.Array && mp.GetArrayLength() > 0)
                ad.MoonPhase = StrIn(mp.EnumerateArray().Last(), "name");
            return ad;
        }, ct);

    public static bool IsChina(QLoc loc) => loc.Country.Contains("中国") || loc.Country.Contains("China", StringComparison.OrdinalIgnoreCase);

    private static async Task<T?> SafeAsync<T>(string key, TimeSpan ttl, Func<Task<T>> loader, CancellationToken ct) where T : class
    {
        try { return await CacheHub.GetOrLoadAsync(key, ttl, loader, ct); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static DateTime ToLocal(JsonElement? e, string name) =>
        e.HasValue && DateTimeOffset.TryParse(Str(e.Value, name), out DateTimeOffset t) ? t.LocalDateTime : default;

    private static DateTime ToLocalDT(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), out DateTimeOffset t) ? t.LocalDateTime : default;

    private static JsonElement? Obj(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static string StrIn(JsonElement? e, params string[] path)
    {
        if (!e.HasValue) return "";
        JsonElement cur = e.Value;
        for (int i = 0; i < path.Length - 1; i++)
        {
            JsonElement? next = Obj(cur, path[i]);
            if (!next.HasValue) return "";
            cur = next.Value;
        }
        return Str(cur, path[^1]);
    }

    private static double NumIn(JsonElement? e, params string[] path) => DblIn(e, path);

    private static double DblIn(JsonElement? e, params string[] path)
    {
        if (!e.HasValue) return -999;
        JsonElement cur = e.Value;
        for (int i = 0; i < path.Length - 1; i++)
        {
            JsonElement? next = Obj(cur, path[i]);
            if (!next.HasValue) return -999;
            cur = next.Value;
        }
        return Num(cur, path[^1]);
    }

    private static double NzIn(JsonElement? e, params string[] path)
    {
        double v = DblIn(e, path);
        return v < 0 ? 0 : v;
    }

    private static double Dbl(JsonElement e, string name) => Num(e, name);
    private static double Pct(double v01) => v01 is >= 0 and <= 1 ? Math.Round(v01 * 100) : -1;
    private static bool IsQThunder(string qcode) => qcode is "302" or "303" or "304";

    internal static int QCodeToWwo(string qcode)
    {
        if (!int.TryParse(qcode, out int c)) return -1;
        return c switch
        {
            100 or 150 => 113,
            101 or 151 or 102 or 152 or 103 or 153 => 116,
            104 or 154 => 119,
            300 or 350 => 353,
            301 or 351 => 356,
            302 or 303 => 389,
            304 => 200,
            305 => 296,
            306 or 315 => 302,
            307 => 308,
            308 or 310 or 311 or 312 or 317 or 318 => 359,
            309 => 263,
            313 => 182,
            314 => 299,
            316 => 356,
            399 => 302,
            400 or 450 or 408 => 368,
            401 or 402 or 403 or 407 or 409 or 410 or 457 or 499 => 371,
            404 or 405 or 406 or 456 => 362,
            500 or 502 or 503 or 504 or 505 or 506 or 510 or 511 or 514 or 515 or 516 => 143,
            501 or 507 or 512 or 513 or 517 or 518 => 248,
            >= 900 and <= 904 => 113,
            _ => -1,
        };
    }
}
