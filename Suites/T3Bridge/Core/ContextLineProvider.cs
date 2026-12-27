using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elvi.T3Bridge.Config;

namespace Elvi.T3Bridge.Core;

/// <summary>
/// 入站消息精简状态行组装器：并发拉取 Weather / BlackBox / Event 的 /health 接口，
/// 带本地短缓存与 400ms 硬超时（fail-open，任何异常均不阻塞或丢弃消息）。
/// </summary>
public sealed class ContextLineProvider
{
    private const int TotalTimeoutMs = 400;
    private static readonly TimeSpan WeatherCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FastCacheTtl = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OnChangeFallbackInterval = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, JsonObject? Data)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string Signature)> _lastEmit = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastMemoSig = new(StringComparer.OrdinalIgnoreCase);

    public ContextLineProvider(HttpMessageHandler? handler = null)
    {
        _http = handler != null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
        _http.Timeout = TimeSpan.FromSeconds(2);
    }

    public async Task<string?> BuildLineAsync(BridgeRouteConfig route, CancellationToken ct = default, string? threadId = null)
    {
        if (!route.AttachContextLine)
            return null;

        using CancellationTokenSource budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budgetCts.CancelAfter(TotalTimeoutMs);

        bool attachMemo = route.Name.StartsWith("zimei-", StringComparison.OrdinalIgnoreCase);
        Task<JsonObject?> weatherTask = FetchCachedAsync(route.WeatherHealthUrl, WeatherCacheTtl, budgetCts.Token);
        Task<JsonObject?> blackBoxTask = FetchCachedAsync(route.BlackBoxHealthUrl, FastCacheTtl, budgetCts.Token);
        Task<JsonObject?> eventTask = FetchCachedAsync(route.EventHealthUrl, FastCacheTtl, budgetCts.Token);
        Task<JsonObject?> qqHealthTask = attachMemo && route.SourceKind.Equals("qq", StringComparison.OrdinalIgnoreCase)
            ? FetchCachedAsync($"{route.SourceUrl.TrimEnd('/')}/health", WeatherCacheTtl, budgetCts.Token)
            : (attachMemo ? FetchCachedAsync("http://127.0.0.1:18767/health", WeatherCacheTtl, budgetCts.Token) : Task.FromResult<JsonObject?>(null));

        try
        {
            await Task.WhenAll(weatherTask, blackBoxTask, eventTask, qqHealthTask);
        }
        catch
        {
            // fail-open: use whichever tasks succeeded
        }

        JsonObject? weather = weatherTask.IsCompletedSuccessfully ? weatherTask.Result : null;
        JsonObject? blackBox = blackBoxTask.IsCompletedSuccessfully ? blackBoxTask.Result : null;
        JsonObject? ev = eventTask.IsCompletedSuccessfully ? eventTask.Result : null;
        JsonObject? qqHealth = qqHealthTask.IsCompletedSuccessfully ? qqHealthTask.Result : null;

        string? line = FormatLine(DateTimeOffset.Now, weather, blackBox, ev, out string signature);
        bool emitStatus = !string.IsNullOrWhiteSpace(line) && ShouldEmit(route.Name, route.ContextLineMode, signature, DateTimeOffset.Now);

        string? memoLine = null;
        if (attachMemo)
        {
            string? rawMemo = BuildMemoLine(ev, qqHealth, out string memoSig);
            if (!string.IsNullOrWhiteSpace(rawMemo))
            {
                string memoKey = !string.IsNullOrWhiteSpace(threadId) ? $"{route.Name}::{threadId}" : route.Name;
                if (!_lastMemoSig.TryGetValue(memoKey, out string? prevMemoSig)
                    || !string.Equals(prevMemoSig, memoSig, StringComparison.Ordinal))
                {
                    _lastMemoSig[memoKey] = memoSig;
                    memoLine = rawMemo;
                }
            }
        }

        if (!emitStatus && memoLine == null)
            return null;
        if (emitStatus && memoLine != null)
            return $"{line}\n{memoLine}";
        return emitStatus ? line : memoLine;
    }

    public static string? BuildMemoLine(JsonObject? ev, JsonObject? qqHealth, out string signature)
    {
        List<string> bits = [];
        List<string> sigBits = [];

        if (ev != null)
        {
            int todoCount = ev["pendingTodosCount"]?.GetValue<int>() ?? 0;
            if (todoCount > 0)
            {
                List<string> tops = [];
                if (ev["pendingTodosSummary"] is JsonArray arr)
                {
                    foreach (JsonNode? n in arr)
                    {
                        string s = n?.GetValue<string>()?.Trim() ?? "";
                        if (!string.IsNullOrEmpty(s)) tops.Add(s);
                    }
                }
                string todoText = tops.Count > 0 ? string.Join(" / ", tops) : $"{todoCount} 项";
                if (todoText.Length > 70) todoText = todoText[..70] + "…";
                bits.Add($"待办({todoCount}): {todoText}");
                sigBits.Add($"td={todoCount}:{todoText}");
            }
        }

        string factDigest = qqHealth?["factDigest"]?.GetValue<string>()?.Trim() ?? "";
        if (!string.IsNullOrEmpty(factDigest))
        {
            if (factDigest.Length > 180) factDigest = factDigest[..180] + "…";
            bits.Add($"事实: {factDigest}");
            sigBits.Add($"fd={factDigest}");
        }

        signature = string.Join("|", sigBits);
        if (bits.Count == 0)
            return null;

        string full = $"[备忘 | {string.Join(" | ", bits)}]";
        return full.Length > 280 ? full[..279] + "…" : full;
    }

    public bool ShouldEmit(string routeName, string? mode, string signature, DateTimeOffset now)
    {
        bool onChange = string.Equals(mode?.Trim(), "onChange", StringComparison.OrdinalIgnoreCase);
        if (!onChange)
        {
            _lastEmit[routeName] = (now, signature);
            return true;
        }

        if (_lastEmit.TryGetValue(routeName, out var prev)
            && string.Equals(prev.Signature, signature, StringComparison.Ordinal)
            && (now - prev.At) < OnChangeFallbackInterval)
        {
            return false;
        }

        _lastEmit[routeName] = (now, signature);
        return true;
    }

    public static string? FormatLine(
        DateTimeOffset now,
        JsonObject? weather,
        JsonObject? blackBox,
        JsonObject? ev,
        out string signature)
    {
        List<string> parts = [];
        List<string> sigParts = [];

        string? weatherText = FormatWeather(weather);
        if (!string.IsNullOrWhiteSpace(weatherText))
        {
            parts.Add($"天气:{weatherText}");
            sigParts.Add($"w={weatherText}");
        }

        if (blackBox != null)
        {
            List<string> presenceBits = [];
            if (blackBox["cameraEnabled"]?.GetValue<bool>() == true)
            {
                bool hasFace = blackBox["cameraHasFace"]?.GetValue<bool>() == true;
                presenceBits.Add($"在座:{(hasFace ? "是" : "否")}");
                sigParts.Add($"face={(hasFace ? 1 : 0)}");
            }
            if (blackBox["idleSeconds"] is JsonValue idleVal && idleVal.TryGetValue(out double idleSec))
            {
                int rounded = (int)Math.Max(0, Math.Round(idleSec));
                presenceBits.Add($"空闲:{FormatDuration(rounded)}");
                sigParts.Add($"idleBucket={(rounded >= 300 ? "away" : rounded >= 60 ? "pause" : "active")}");
            }
            if (presenceBits.Count > 0)
                parts.Add(string.Join(" ", presenceBits));

            string? fg = CompactForeground(blackBox["foregroundApp"]?.GetValue<string>());
            if (!string.IsNullOrWhiteSpace(fg))
            {
                parts.Add($"前台:{fg}");
                sigParts.Add($"fg={fg}");
            }

            string? audioText = FormatAudio(blackBox);
            if (!string.IsNullOrWhiteSpace(audioText))
            {
                parts.Add($"音频:{audioText}");
                sigParts.Add($"au={audioText}");
            }
        }

        if (ev != null)
        {
            bool sleeping = ev["sleeping"]?.GetValue<bool>() == true;
            bool studying = ev["studyModeActive"]?.GetValue<bool>() == true;
            if (sleeping)
            {
                parts.Add("睡眠:开");
                sigParts.Add("sl=1");
            }
            else if (studying)
            {
                string phase = ev["studyPhase"]?.GetValue<string>() ?? "on";
                string phaseLabel = phase.ToLowerInvariant() switch
                {
                    "focus" => "学习",
                    "break" => "放风",
                    _ => phase
                };
                parts.Add($"专注:{phaseLabel}");
                sigParts.Add($"st={phase}");
            }
        }

        signature = string.Join("|", sigParts);
        if (parts.Count == 0)
            return null;

        return $"[状态 | {string.Join(" | ", parts)}]";
    }

    private async Task<JsonObject?> FetchCachedAsync(string? url, TimeSpan ttl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string key = url.Trim();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out var hit) && (now - hit.At) < ttl)
            return hit.Data;

        try
        {
            using HttpResponseMessage resp = await _http.GetAsync(key, ct);
            if (!resp.IsSuccessStatusCode)
                return hit.Data;
            string body = await resp.Content.ReadAsStringAsync(ct);
            JsonObject? obj = JsonNode.Parse(body)?.AsObject();
            _cache[key] = (now, obj);
            return obj;
        }
        catch
        {
            return hit.Data;
        }
    }

    private static string? FormatWeather(JsonObject? weather)
    {
        string? raw = weather?["contextLine"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // 提取 "北京：晴 20°C（体感 19°C）"
        Match m = Regex.Match(raw, @"：\s*([^，。]+?)(?:（体感\s*([^）]+)）)?[，。]");
        if (!m.Success)
            return null;

        string main = m.Groups[1].Value.Trim();
        string feels = m.Groups[2].Value.Trim();
        return string.IsNullOrWhiteSpace(feels) ? main : $"{main}(体感{feels})";
    }

    public static string? FormatAudio(JsonObject? blackBox)
    {
        if (blackBox == null)
            return null;

        string? raw = blackBox["audioDevice"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string lower = raw.ToLowerInvariant();
        if (lower.Contains("小爱"))
            return "外放(小爱)";

        bool isSpeaker = lower.Contains("音箱") || lower.Contains("音响") || lower.Contains("扬声器") ||
                         lower.Contains("喇叭") || lower.Contains("speaker") || lower.Contains("soundbar") ||
                         lower.Contains("homepod") || lower.Contains("soundlink");
        if (isSpeaker)
        {
            Match paren = Regex.Match(raw, @"[（(](.+)[）)]");
            if (paren.Success)
            {
                string inner = paren.Groups[1].Value.Trim();
                inner = Regex.Replace(inner, @"[-_][A-Za-z0-9]{3,}$", "").Trim();
                if (!string.IsNullOrWhiteSpace(inner)
                    && !inner.Contains("realtek", StringComparison.OrdinalIgnoreCase)
                    && !inner.Contains("high definition", StringComparison.OrdinalIgnoreCase)
                    && !inner.Contains("audio", StringComparison.OrdinalIgnoreCase))
                {
                    if (inner.Length > 8)
                        inner = inner[..8];
                    return $"外放({inner})";
                }
            }
            return "外放";
        }

        bool isHeadphone = blackBox["audioIsHeadphone"]?.GetValue<bool>() == true ||
                           lower.Contains("耳机") || lower.Contains("耳麦") ||
                           lower.Contains("headphone") || lower.Contains("headset") ||
                           lower.Contains("earphone") || lower.Contains("buds") ||
                           lower.Contains("pods") || lower.Contains("wh-1000") ||
                           lower.Contains("quietcomfort") || lower.Contains("arctis");
        return isHeadphone ? "耳机" : "外放";
    }

    private static string? CompactForeground(string? fg)
    {
        if (string.IsNullOrWhiteSpace(fg))
            return null;

        string s = fg.Trim();
        s = Regex.Replace(s, @"\s*\((全屏|窗口化|无边框)\)\s*$", "");
        int dash = s.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
            s = s[..dash].Trim();
        if (s.Length > 20)
            s = s[..20];
        return s;
    }

    private static string FormatDuration(int seconds)
    {
        if (seconds < 60) return $"{seconds}s";
        if (seconds < 3600) return $"{seconds / 60}m";
        return $"{seconds / 3600}h{(seconds % 3600) / 60}m";
    }
}
