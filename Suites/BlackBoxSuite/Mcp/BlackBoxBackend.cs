using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Elvi.BlackBoxSuite.Config;
using Elvi.BlackBoxSuite.Core;

namespace Elvi.BlackBoxSuite.Mcp;

public interface IBlackBoxBackend
{
    Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default);
}

public sealed record InvokeRequest(string Tool, Dictionary<string, object?> Args);

public sealed class LocalBlackBoxBackend(BlackBoxService service) : IBlackBoxBackend
{
    public Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default)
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
            if (!a.TryGetValue(key, out JsonElement el)) return null;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
            return null;
        }

        if (toolName == "BlackBoxCameraCapture")
            return service.CaptureCameraAsync(Str(args, "note"), OptBool(args, "withDsVision"), Bool(args, "skipVisionIfEmpty", false), ct);
        if (toolName == "BlackBoxEnrollFace")
        {
            string rawPaths = Str(args, "paths");
            string[] list = rawPaths.Split([';', '|', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            double th = args.TryGetValue("threshold", out JsonElement thEl) && thEl.TryGetDouble(out double d) ? d : 0;
            return Task.FromResult(service.EnrollOwnerFace(list, Bool(args, "reset", false), th));
        }
        if (toolName == "BlackBoxResetFace")
            return Task.FromResult(service.ResetOwnerFace());
        if (toolName == "BlackBoxVerifyFace")
            return Task.FromResult(service.VerifyOwnerFace(Str(args, "path")));

        string result = (toolName ?? "").Replace("_", "").ToLowerInvariant() switch
        {
            "blackboxcurrentactivity" => service.QueryCurrentActivity(Str(args, "section", "全部")),
            "blackboxclipboardhistory" => service.QueryClipboardHistory(
                Int(args, "page", 1),
                Int(args, "pageSize", 10),
                Str(args, "category", "All"),
                Str(args, "keyword")),
            "blackboxclipboarddetail" => service.GetClipboardDetail(Int(args, "id")),
            "blackboxdailyfocus" => service.QueryDailyFocus(Str(args, "date", "today")),
            "blackboxfocustrend" => service.QueryFocusTrend(Int(args, "days", 7)),
            "blackboxtimeline" => service.QueryTimeline(Int(args, "minutes", 60), Str(args, "category", "All")),
            "blackboxstatus" => service.GetStatusText(),
            "blackboxpollevents" => service.PollEventsJson(Int(args, "maxCount", 20), Bool(args, "consume", true)),
            "blackboxconfigure" => service.Configure(args),
            "blackboxaddtrigger" => service.AddTrigger(
                Str(args, "name", "未命名规则"),
                Str(args, "conditions"),
                Str(args, "prompt"),
                Str(args, "lifecycle", "Once"),
                Int(args, "maxTimes", 1),
                Int(args, "cooldownSeconds", 300),
                Int(args, "priority", 0),
                Str(args, "dispatchMode", "Poke"),
                Int(args, "dailyMaxTimes", 0),
                Bool(args, "dryRun", false),
                OptStr(args, "roleName")),
            "blackboxlisttriggers" => service.ListTriggers(OptStr(args, "roleName")),
            "blackboxremovetrigger" => service.RemoveTrigger(Str(args, "id"), Bool(args, "all", false), OptStr(args, "roleName")),
            "blackboxlistsignals" => BlackBoxService.ListSignals(),
            "blackboxcameracapture" => service.CaptureCamera(Str(args, "note")),
            "blackboxcamerahistory" => service.QueryCameraHistory(
                Str(args, "date"), Str(args, "keyword"),
                Int(args, "page", 1), Int(args, "pageSize", 10)),
            "blackboxcameraprune" => service.PruneCameraHistory(
                Str(args, "date"), Bool(args, "keepMetadataOnly", false)),
            _ => $"未知工具: {toolName}"
        };

        return Task.FromResult(result);
    }
}

public sealed class HttpProxyBlackBoxBackend(BlackBoxSuiteHostConfig config, string baseDir) : IBlackBoxBackend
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
            return $"[BlackBoxSuite Proxy Error {(int)resp.StatusCode}] {body}";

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
        if (await IsHealthyAsync(ct)) return;

        await _launchGate.WaitAsync(ct);
        try
        {
            if (await IsHealthyAsync(ct)) return;

            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                string dllOrExe = Path.GetFileName(exePath);
                ProcessStartInfo psi = dllOrExe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                                       dllOrExe.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                    ? new ProcessStartInfo(exePath, $"\"{Path.Combine(AppContext.BaseDirectory, "Elvi.BlackBoxSuite.dll")}\" --http")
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
                if (await IsHealthyAsync(ct)) return;
            }
            throw new InvalidOperationException($"无法连接或拉起 Elvi.BlackBoxSuite 守护进程 ({BaseUrl})");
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
        catch { return false; }
    }
}
