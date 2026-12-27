using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Elvi.EventSuite.Config;
using Elvi.EventSuite.Core;

namespace Elvi.EventSuite.Mcp;

public interface IEventBackend
{
    Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default);
}

public sealed record InvokeRequest(string Tool, Dictionary<string, object?> Args);

public sealed class LocalEventBackend(EventSuiteEngine engine) : IEventBackend
{
    public async Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default)
    {
        static string Str(Dictionary<string, JsonElement> a, string key, string def = "")
            => a.TryGetValue(key, out JsonElement el) ? (el.ValueKind == JsonValueKind.String ? el.GetString() ?? def : el.ToString()) : def;

        static string? OptStr(Dictionary<string, JsonElement> a, string key)
            => a.TryGetValue(key, out JsonElement el) && el.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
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

        switch ((toolName ?? "").Replace("_", "").ToLowerInvariant())
        {
            case "eventpollevents":
                return engine.PollEventsJson(
                    Int(args, "maxCount", 20),
                    Bool(args, "consume", true),
                    OptStr(args, "sourceFilter"),
                    OptStr(args, "kindFilter"));

            case "eventstatus":
            {
                string status = engine.GetStatusText();
                if (Bool(args, "includeEcosystem", true))
                {
                    var eco = await engine.Dispatcher.ProbeEcosystemHealthAsync(ct);
                    return $"{status}\n- 生态聚合探针: {eco.ToJsonString()}";
                }
                return status;
            }

            case "eventmanagescheduled":
                return engine.ManageScheduled(
                    Str(args, "action", "list"),
                    OptStr(args, "name"),
                    OptStr(args, "message"),
                    OptInt(args, "hour"),
                    OptInt(args, "minute"),
                    OptStr(args, "daysOfWeek"),
                    OptInt(args, "afterMinutes"),
                    OptStr(args, "dispatchMode"),
                    OptStr(args, "awakeTime"),
                    OptStr(args, "atTime"),
                    OptBool(args, "fireOnBootIfMissed"));

            case "eventtrackb":
                return engine.ManageTrackB(
                    Str(args, "action", "list"),
                    OptStr(args, "name"),
                    OptStr(args, "bindReportMode"),
                    OptStr(args, "prompt"),
                    OptStr(args, "triggerMode"),
                    OptStr(args, "timingMode"),
                    OptInt(args, "intervalSeconds"),
                    OptInt(args, "stepSeconds"),
                    OptInt(args, "maxIntervalSeconds"),
                    OptStr(args, "sequenceSeconds"),
                    OptStr(args, "clockTimes"),
                    OptStr(args, "activeTimeWindow"),
                    OptInt(args, "maxTimes"),
                    OptBool(args, "autoLoop"),
                    OptBool(args, "followBoundTiming"),
                    OptInt(args, "snoozeMinutes"),
                    OptBool(args, "resetOnInteraction"));

            case "eventbombard":
                return engine.ManageBombard(
                    Str(args, "action", "list"),
                    OptStr(args, "task"),
                    OptStr(args, "prompt"),
                    OptInt(args, "intervalSeconds"),
                    OptInt(args, "maxRounds"),
                    OptInt(args, "escalateRound"),
                    OptStr(args, "taskId"),
                    OptStr(args, "reason"));

            case "eventstudy":
                return engine.ManageStudy(
                    Str(args, "action", "status"),
                    OptInt(args, "baseInterval"),
                    OptInt(args, "stepSeconds"),
                    OptInt(args, "maxInterval"),
                    OptInt(args, "sessionMinutes"),
                    OptInt(args, "breakMinutes"),
                    OptStr(args, "reason"));

            case "eventsleep":
                return engine.ManageSleep(
                    Str(args, "action", "sleep"),
                    OptStr(args, "wakeupTime"),
                    OptInt(args, "durationMinutes"),
                    OptBool(args, "waitForUser"));

            case "eventreportmode":
                return engine.ManageReportMode(
                    Str(args, "action", "list"),
                    OptStr(args, "name"),
                    OptStr(args, "prompt"),
                    OptBool(args, "enablePeriodicReport"),
                    OptStr(args, "timingMode"),
                    OptInt(args, "intervalSeconds"),
                    OptInt(args, "stepSeconds"),
                    OptInt(args, "maxIntervalSeconds"),
                    OptStr(args, "sequenceSeconds"),
                    OptStr(args, "clockTimes"),
                    OptStr(args, "activeTimeWindow"),
                    OptBool(args, "resetOnInteraction"));

            case "eventtodo":
                return engine.Todos.Handle(
                    Str(args, "action", "list"),
                    OptInt(args, "id"),
                    OptStr(args, "title"),
                    OptStr(args, "note"),
                    OptStr(args, "due"),
                    Bool(args, "includeDone", false));

            case "eventthought":
                return engine.Autonomy.Handle(
                    Str(args, "action", "list"),
                    OptInt(args, "id"),
                    OptStr(args, "kind"),
                    OptStr(args, "topic"),
                    OptStr(args, "note"),
                    OptStr(args, "triggerType"),
                    OptInt(args, "afterMinutes"),
                    OptStr(args, "triggerAt"),
                    OptInt(args, "expireHours"),
                    Bool(args, "includeHistory", false));

            case "eventcontrol":
                return engine.Control(
                    Str(args, "action", "status"),
                    OptStr(args, "reason"),
                    OptBool(args, "enablePeriodicReport"),
                    OptBool(args, "enablePresenceEvents"),
                    OptInt(args, "awayThresholdSeconds"),
                    OptLong(args, "ownerId"),
                    OptStr(args, "qqSuiteUrl"),
                    OptStr(args, "weatherSuiteUrl"),
                    OptStr(args, "deskPetBridgePath"),
                    OptStr(args, "webhookUrl"),
                    OptStr(args, "emitContent"),
                    OptStr(args, "emitSource"),
                    OptStr(args, "emitPriority"),
                    OptStr(args, "sceneMode"),
                    OptBool(args, "sceneModeEnabled"));

            default:
                return $"未知工具: {toolName}";
        }
    }
}

public sealed class HttpProxyEventBackend(EventSuiteConfig config, string baseDir) : IEventBackend
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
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
            return $"[EventSuite Proxy Error {(int)resp.StatusCode}] {body}";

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
                ProcessStartInfo psi = dllOrExe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                                       dllOrExe.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                    ? new ProcessStartInfo(exePath, $"\"{Path.Combine(AppContext.BaseDirectory, "Elvi.EventSuite.dll")}\" --http")
                    {
                        WorkingDirectory = baseDir,
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    }
                    : new ProcessStartInfo(exePath, "--http")
                    {
                        WorkingDirectory = baseDir,
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                try { Process.Start(psi); } catch { }
            }

            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(200, ct);
                if (await IsHealthyAsync(ct))
                    return;
            }
            throw new InvalidOperationException($"无法连接或拉起 Elvi.EventSuite 守护进程 ({BaseUrl})");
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
