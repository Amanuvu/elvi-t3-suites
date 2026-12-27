namespace Elvi.WeatherSuite.Core;

public sealed class CurrentObs
{
    public double Temp { get; set; } = -999;
    public double Feels { get; set; } = -999;
    public int Humidity { get; set; } = -1;
    public double WindKph { get; set; } = -1;
    public string WindDir { get; set; } = "";
    public double Uv { get; set; } = -1;
    public double PrecipMm { get; set; }
    public int Code { get; set; }
    public DateTime ObsTime { get; set; }
    public int WindScale { get; set; } = -1;
    public double WindGustKph { get; set; } = -1;
    public double Pressure { get; set; } = -1;
    public double VisM { get; set; } = -1;
    public double Cloud { get; set; } = -1;
    public double Dew { get; set; } = -999;
    public string Text { get; set; } = "";
}

public sealed class HourPoint
{
    public int Time { get; set; }
    public double TempC { get; set; }
    public int RainProb { get; set; }
    public int ThunderProb { get; set; }
    public int Code { get; set; }
    public DateTime Ts { get; set; }
    public double PrecipMm { get; set; } = -1;
    public double Uv { get; set; } = -1;
}

public sealed class DayForecast
{
    public DateTime Date { get; set; }
    public double MaxC { get; set; }
    public double MinC { get; set; }
    public int DayCode { get; set; }
    public DateTime Sunrise { get; set; }
    public DateTime Sunset { get; set; }
    public List<HourPoint> Hourly { get; set; } = [];
    public int NightCode { get; set; } = -1;
    public string TextDay { get; set; } = "";
    public string TextNight { get; set; } = "";
    public double PrecipProb { get; set; } = -1;
    public double PrecipMm { get; set; } = -1;
    public double Uv { get; set; } = -1;
    public double Humidity { get; set; } = -1;
    public double WindKph { get; set; } = -1;
    public DateTime CivilDawn { get; set; }
    public DateTime CivilDusk { get; set; }
    public DateTime Moonrise { get; set; }
    public DateTime Moonset { get; set; }
    public string MoonPhase { get; set; } = "";
}

public sealed class WeatherData
{
    public string City { get; set; } = "";
    public CurrentObs Now { get; set; } = new();
    public List<DayForecast> Days { get; set; } = [];
    public DateTime FetchedAt { get; set; }
    public List<HourPoint> HourlyFlat { get; set; } = [];
    public AirInfo? Air { get; set; }
}

public sealed class NmcAlarm
{
    public string AlertId { get; set; } = "";
    public string IssueTime { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Detail { get; set; } = "";
    public List<string>? Supersedes { get; set; }
    public DateTime? EndTime { get; set; }
    public string SenderName { get; set; } = "";
    public bool IsUpdate { get; set; }
    public string Scope { get; set; } = "local";
    public bool LowPriority { get; set; }
}

public sealed record QLoc(string Id, double Lat, double Lon, string Country);

public sealed class AirInfo
{
    public double Aqi { get; set; } = -1;
    public string Category { get; set; } = "";
    public string Primary { get; set; } = "";
    public string Advice { get; set; } = "";
    public string AdviceSensitive { get; set; } = "";
    public List<AirIndex> Indexes { get; set; } = [];
    public List<AirPollutant> Pollutants { get; set; } = [];
    public DateTime Time { get; set; }
}

public sealed class AirIndex
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public double Aqi { get; set; } = -1;
    public string Category { get; set; } = "";
    public string Primary { get; set; } = "";
    public string Advice { get; set; } = "";
    public string AdviceSensitive { get; set; } = "";
}

public sealed class AirPollutant
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public double Value { get; set; } = -1;
    public string Unit { get; set; } = "";
}

public sealed class IndexItem
{
    public DateTime Date { get; set; }
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public int Level { get; set; } = -1;
    public string Category { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class MinutelyInfo
{
    public bool Supported { get; set; } = true;
    public string Summary { get; set; } = "";
    public DateTime UpdateTime { get; set; }
    public List<MinutelyPoint> Items { get; set; } = [];
}

public sealed record MinutelyPoint(DateTime FxTime, double Precip, string Type);

public sealed class HistoryDay
{
    public DateTime Date { get; set; }
    public double TempMax { get; set; } = -999;
    public double TempMin { get; set; } = -999;
    public double Precip { get; set; } = -1;
    public double Humidity { get; set; } = -1;
    public double Pressure { get; set; } = -1;
    public int Code { get; set; } = -1;
    public string Desc { get; set; } = "";
}

public sealed class AstroDay
{
    public DateTime Date { get; set; }
    public DateTime Sunrise { get; set; }
    public DateTime Sunset { get; set; }
    public DateTime CivilDawn { get; set; }
    public DateTime CivilDusk { get; set; }
    public DateTime Moonrise { get; set; }
    public DateTime Moonset { get; set; }
    public string MoonPhase { get; set; } = "";
}

public sealed class DaySnap
{
    public string Date { get; set; } = "";
    public double TempMax { get; set; }
    public double TempMin { get; set; }
    public double TempNow { get; set; }
    public int Code { get; set; }
    public string Desc { get; set; } = "";
    public double Uv { get; set; } = -1;
    public double PrecipMm { get; set; } = -1;
}

public sealed class MonitorState
{
    public Dictionary<string, List<string>> Announced { get; set; } = new();
    public HashSet<string> SuppressedMarineAlertIds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, DaySnap> Baselines { get; set; } = new();
    public Dictionary<string, List<DaySnap>> DayRecords { get; set; } = new();
    public Dictionary<string, DaySnap> Yesterday { get; set; } = new();
    public Dictionary<string, DateTime> FiredAt { get; set; } = new();
    public List<string> PendingPushes { get; set; } = [];
    public string? LastContextLine { get; set; }
    public string? BriefDate { get; set; }
    public string? LastWarningCycle { get; set; }
    public string? LastChangeCycle { get; set; }
}

public sealed record WeatherEventItem(
    long Sequence,
    string Kind,
    string Content,
    DateTime Timestamp);
