using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Elvi.WeatherSuite.Config;
using Elvi.WeatherSuite.Core;

namespace Elvi.WeatherSuite.Mcp;

public interface IWeatherBackend
{
    Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default);
}

public sealed record InvokeRequest(string Tool, Dictionary<string, object?> Args);

public sealed class LocalWeatherBackend(WeatherSuiteEngine engine) : IWeatherBackend
{
    public async Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default)
    {
        static string Str(Dictionary<string, JsonElement> a, string key, string def = "")
            => a.TryGetValue(key, out JsonElement el) ? (el.ValueKind == JsonValueKind.String ? el.GetString() ?? def : el.ToString()) : def;

        static string? OptStr(Dictionary<string, JsonElement> a, string key)
            => a.TryGetValue(key, out JsonElement el) && el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined
                ? (el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString())
                : null;

        static int Int(Dictionary<string, JsonElement> a, string key, int def = 0)
        {
            if (!a.TryGetValue(key, out JsonElement el)) return def;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int vs)) return vs;
            return def;
        }

        static int? OptInt(Dictionary<string, JsonElement> a, string key)
        {
            if (!a.TryGetValue(key, out JsonElement el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int vs)) return vs;
            return null;
        }

        static double? OptDouble(Dictionary<string, JsonElement> a, string key)
        {
            if (!a.TryGetValue(key, out JsonElement el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)) return v;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), out double vs)) return vs;
            return null;
        }

        static long? OptLong(Dictionary<string, JsonElement> a, string key)
        {
            if (!a.TryGetValue(key, out JsonElement el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out long vs)) return vs;
            return null;
        }

        static bool Bool(Dictionary<string, JsonElement> a, string key, bool def = false)
        {
            if (!a.TryGetValue(key, out JsonElement el)) return def;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
            return def;
        }

        static bool? OptBool(Dictionary<string, JsonElement> a, string key)
        {
            if (!a.TryGetValue(key, out JsonElement el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
            return null;
        }

        return (toolName ?? "").Replace("_", "").ToLowerInvariant() switch
        {
            "weatherquerycurrent" => await engine.QueryWeatherAsync(OptStr(args, "city"), ct),
            "weatherqueryforecast" => await engine.QueryForecastAsync(OptStr(args, "city"), Int(args, "days", 3), ct),
            "weatherqueryhourly" => await engine.QueryHourlyAsync(OptStr(args, "city"), Int(args, "hours", 72), ct),
            "weatherqueryrain" => await engine.QueryRainAsync(OptStr(args, "city"), ct),
            "weatherqueryair" => await engine.QueryAirAsync(OptStr(args, "city"), ct),
            "weatherqueryindices" => await engine.QueryIndicesAsync(OptStr(args, "city"), OptStr(args, "type"), Int(args, "days", 1), ct),
            "weatherqueryastro" => await engine.QueryAstroAsync(OptStr(args, "city"), Int(args, "days", 3), ct),
            "weatherqueryhistory" => await engine.QueryHistoryAsync(OptStr(args, "city"), Int(args, "days", 3), ct),
            "weatherquerywarning" => await engine.QueryWarningAsync(OptStr(args, "city"), ct),
            "weathersetdefaultcity" => await engine.SetDefaultCityAsync(Str(args, "city"), ct),
            "weatherstatus" => engine.GetStatusText(),
            "weatherpollevents" => engine.PollEventsJson(Int(args, "maxCount", 20), Bool(args, "consume", true)),
            "weathermanagerules" => await engine.ManageRulesAsync(
                Str(args, "action", "list"),
                OptStr(args, "name"),
                OptBool(args, "enabled"),
                OptStr(args, "city"),
                OptStr(args, "window"),
                OptStr(args, "metric"),
                OptStr(args, "op"),
                OptDouble(args, "threshold"),
                OptInt(args, "cooldownHours"),
                OptStr(args, "level"),
                OptStr(args, "messageTemplate"),
                ct),
            "weatherconfigure" => engine.Configure(
                OptStr(args, "defaultCity"),
                OptStr(args, "watchCities"),
                OptStr(args, "querySource"),
                OptStr(args, "warningSource"),
                OptStr(args, "qweatherApiHost"),
                OptStr(args, "qweatherApiKey"),
                OptStr(args, "qweatherApiVersion"),
                OptBool(args, "enableWarningMonitor"),
                OptInt(args, "pollIntervalMinutes"),
                OptBool(args, "enableChangeMonitor"),
                OptInt(args, "changeCheckIntervalMinutes"),
                OptBool(args, "dailyBriefEnabled"),
                OptStr(args, "dailyBriefTime"),
                OptStr(args, "quietHours"),
                OptBool(args, "enableAirQuality"),
                OptBool(args, "enableIndices"),
                OptBool(args, "enableRainNowcast"),
                OptBool(args, "forwardToEventHub"),
                OptStr(args, "eventHubUrl"),
                OptStr(args, "qqSuiteUrl"),
                OptLong(args, "directPushOwnerId"),
                OptStr(args, "directPushQQMode"),
                OptStr(args, "webhookUrl")),
            _ => $"未知工具: {toolName}"
        };
    }
}

public sealed class HttpProxyWeatherBackend(WeatherConfig config, string baseDir) : IWeatherBackend
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private string BaseUrl => $"http://{config.ListenHost}:{config.HttpPort}";

    public Task WarmUpAsync() => Task.Run(async () =>
    {
        try { await EnsureDaemonAsync(CancellationToken.None); }
        catch { }
    });

    public async Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default)
    {
        await EnsureDaemonAsync(ct);

        Dictionary<string, object?> rawArgs = args.ToDictionary(k => k.Key, v => (object?)v.Value);
        using HttpResponseMessage resp = await _http.PostAsJsonAsync(
            $"{BaseUrl}/api/invoke",
            new InvokeRequest(toolName, rawArgs),
            ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return $"[WeatherSuite Proxy Error {(int)resp.StatusCode}] {body}";

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out JsonElement r))
                return r.GetString() ?? "";
        }
        catch { }
        return body;
    }

    private async Task EnsureDaemonAsync(CancellationToken ct)
    {
        if (await IsHealthyAsync(ct))
            return;

        await _launchGate.WaitAsync(ct);
        try
        {
            if (await IsHealthyAsync(ct))
                return;

            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                string dllOrExe = Path.GetFileName(exePath);
                ProcessStartInfo psi;
                if (dllOrExe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                    dllOrExe.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    string entryAssembly = Path.Combine(AppContext.BaseDirectory, "Elvi.WeatherSuite.dll");
                    psi = new ProcessStartInfo(exePath, $"\"{entryAssembly}\" --http")
                    {
                        WorkingDirectory = baseDir,
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                }
                else
                {
                    psi = new ProcessStartInfo(exePath, "--http")
                    {
                        WorkingDirectory = baseDir,
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                }

                try { Process.Start(psi); } catch { }
            }

            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(200, ct);
                if (await IsHealthyAsync(ct))
                    return;
            }
            throw new InvalidOperationException($"无法连接或拉起 Elvi.WeatherSuite 守护进程 ({BaseUrl})");
        }
        finally
        {
            _launchGate.Release();
        }
    }

    private async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));
            using HttpResponseMessage resp = await _http.GetAsync($"{BaseUrl}/health", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
