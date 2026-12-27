using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Elvi.SpeechSuite.Config;
using Elvi.SpeechSuite.Core;

namespace Elvi.SpeechSuite.Mcp;

public interface ISpeechBackend
{
    Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default);
}

public sealed record InvokeRequest(string Tool, Dictionary<string, object?> Args);

public sealed class LocalSpeechBackend(SpeechService service) : ISpeechBackend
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

        static float? OptFloat(Dictionary<string, JsonElement> a, string key)
        {
            if (!a.TryGetValue(key, out JsonElement el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float v)) return v;
            if (el.ValueKind == JsonValueKind.String && float.TryParse(el.GetString(), out float vs)) return vs;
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
            "speechspeak" => await service.SpeakAsync(
                Str(args, "text"),
                Bool(args, "wait", false),
                OptInt(args, "speakerId"),
                OptFloat(args, "noiseScale"),
                OptFloat(args, "noiseScaleW"),
                OptFloat(args, "lengthScale"),
                Bool(args, "playAudio", true),
                OptStr(args, "outputWavPath"),
                OptBool(args, "respectHeadphoneGuard"),
                ct,
                OptStr(args, "preset")),
            "speechsynthesize" => await service.SynthesizeToFileAsync(
                Str(args, "text"),
                OptInt(args, "speakerId"),
                OptFloat(args, "noiseScale"),
                OptFloat(args, "noiseScaleW"),
                OptFloat(args, "lengthScale"),
                OptStr(args, "outputWavPath"),
                ct),
            "speechstop" => service.Stop(),
            "speechstatus" => service.GetStatusText(),
            "speechconfigure" => service.Configure(args),
            "speechlistspeakers" => service.ListSpeakers(
                OptStr(args, "keyword"),
                Int(args, "page", 1),
                Int(args, "pageSize", 25)),
            _ => $"未知工具: {toolName}"
        };
    }
}

public sealed class HttpProxySpeechBackend(SpeechSuiteConfig config, string baseDir) : ISpeechBackend
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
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
            return $"[SpeechSuite Proxy Error {(int)resp.StatusCode}] {body}";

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
                    ? new ProcessStartInfo(exePath, $"\"{Path.Combine(AppContext.BaseDirectory, "Elvi.SpeechSuite.dll")}\" --http")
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

            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250, ct);
                if (await IsHealthyAsync(ct)) return;
            }
            throw new InvalidOperationException($"无法连接或拉起 Elvi.SpeechSuite 守护进程 ({BaseUrl})");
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
