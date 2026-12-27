using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elvi.EventSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.EventSuite.Core;

public sealed class EventDispatcher : IDisposable
{
    private readonly EventSuiteConfig _cfg;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly ConcurrentQueue<EventInboxItem> _inbox = new();
    private readonly object _filterLock = new();
    private long _seq;
    private long _lastListenerPollTicks;

    public int InboxCount => _inbox.Count;
    public event Action<EventInboxItem>? EventEmitted;

    public bool IsListenerActive
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastListenerPollTicks);
            if (ticks <= 0) return false;
            return (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds <= 15;
        }
    }

    public EventDispatcher(EventSuiteConfig cfg, ILogger logger)
    {
        _cfg = cfg;
        _logger = logger;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public void TouchListenerActivity()
        => Interlocked.Exchange(ref _lastListenerPollTicks, DateTime.UtcNow.Ticks);

    public EventInboxItem EnqueueInbox(string source, string kind, string priority, string title, string content)
    {
        EventInboxItem item = new(
            Interlocked.Increment(ref _seq),
            string.IsNullOrWhiteSpace(source) ? "event" : source.Trim(),
            string.IsNullOrWhiteSpace(kind) ? "general" : kind.Trim(),
            string.IsNullOrWhiteSpace(priority) ? "P2" : priority.Trim(),
            title?.Trim() ?? "",
            content,
            DateTime.Now);

        _inbox.Enqueue(item);
        int max = Math.Max(20, _cfg.EventInboxMaxSize);
        while (_inbox.Count > max)
            _inbox.TryDequeue(out _);

        EventEmitted?.Invoke(item);
        return item;
    }

    public List<EventInboxItem> PollEvents(int maxCount = 20, bool consume = true, string? sourceFilter = null, string? kindFilter = null)
    {
        maxCount = Math.Clamp(maxCount, 1, 200);
        bool hasFilter = !string.IsNullOrWhiteSpace(sourceFilter) || !string.IsNullOrWhiteSpace(kindFilter);

        bool Matches(EventInboxItem it) =>
            (string.IsNullOrWhiteSpace(sourceFilter) || it.Source.Equals(sourceFilter.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(kindFilter) || it.Kind.Equals(kindFilter.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!consume)
            return _inbox.Where(Matches).TakeLast(maxCount).ToList();

        List<EventInboxItem> taken = [];
        if (!hasFilter)
        {
            while (taken.Count < maxCount && _inbox.TryDequeue(out EventInboxItem? item))
                taken.Add(item);
            return taken;
        }

        lock (_filterLock)
        {
            List<EventInboxItem> keep = [];
            while (_inbox.TryDequeue(out EventInboxItem? item))
            {
                if (taken.Count < maxCount && Matches(item))
                    taken.Add(item);
                else
                    keep.Add(item);
            }
            foreach (EventInboxItem k in keep)
                _inbox.Enqueue(k);
        }
        return taken;
    }

    public async Task<bool> WaitForEventAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        TouchListenerActivity();
        if (!_inbox.IsEmpty)
            return true;

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(EventInboxItem _) => tcs.TrySetResult(true);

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

    public async Task<(bool Ok, string Message)> TrySendQQAsync(string message, long? targetQQ = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_cfg.QQSuiteUrl))
            return (false, "未配置 QQSuiteUrl");

        long qq = targetQQ is > 0 ? targetQQ.Value : _cfg.OwnerId;
        if (qq <= 0)
            return (false, "未配置 OwnerId");

        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            var payload = new
            {
                Tool = "QChat",
                Args = new
                {
                    type = "private",
                    targetId = qq,
                    message
                }
            };
            using HttpRequestMessage req = new(HttpMethod.Post, $"{_cfg.QQSuiteUrl}/api/invoke")
            {
                Content = JsonContent.Create(payload)
            };
            req.Headers.TryAddWithoutValidation("X-Elvi-Origin", "event");
            using HttpResponseMessage resp = await _http.SendAsync(req, cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}: {body}");
            return (true, body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> TryShowDeskPetBubbleAsync(string message, string mood = "idle")
    {
        (bool Ok, string Message) direct = await TryPostPetBubbleAsync(message);
        if (direct.Ok)
            return direct;

        if (string.IsNullOrWhiteSpace(_cfg.DeskPetBridgePath))
            return (false, $"气泡直连失败({direct.Message})，且未配置 DeskPetBridgePath");

        try
        {
            string fullPath = Path.GetFullPath(_cfg.DeskPetBridgePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return (false, $"桌宠目录不存在: {fullPath}");

            JsonObject obj;
            if (File.Exists(fullPath))
            {
                try { obj = JsonNode.Parse(File.ReadAllText(fullPath, Encoding.UTF8))?.AsObject() ?? new JsonObject(); }
                catch { obj = new JsonObject(); }
            }
            else
            {
                obj = new JsonObject();
            }

            obj["pet_message"] = message;
            obj["mood"] = mood;
            obj["last_message_time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

            string tmp = fullPath + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }), Encoding.UTF8);
            File.Move(tmp, fullPath, overwrite: true);
            return (true, "已更新桌宠气泡");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入桌宠 bridge.json 失败");
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 直连 Elvi.PetSuite 的 /api/bubble。只传 subtitle：PetSuite 收到不存在的表情或动作会直接返回错误而不显示气泡，
    /// 因此这里不做 mood → expression 映射，保证气泡本身必定弹出。
    /// </summary>
    private async Task<(bool Ok, string Message)> TryPostPetBubbleAsync(string message)
    {
        if (string.IsNullOrWhiteSpace(_cfg.PetSuiteUrl))
            return (false, "未配置 PetSuiteUrl");

        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(4));
            using HttpResponseMessage resp = await _http.PostAsJsonAsync(
                $"{_cfg.PetSuiteUrl.TrimEnd('/')}/api/bubble",
                new { subtitle = message },
                cts.Token);
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}: {body}");
            return (true, body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task TryPostWebhookAsync(EventInboxItem item)
    {
        if (string.IsNullOrWhiteSpace(_cfg.WebhookUrl))
            return;
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(4));
            await _http.PostAsJsonAsync(_cfg.WebhookUrl, item, cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "推送 Webhook 失败");
        }
    }

    public static string ResolveUserContent(string content, string? userContent)
        => !string.IsNullOrWhiteSpace(userContent) ? userContent.Trim() : content;

    public async Task DispatchAsync(
        string source,
        string kind,
        string priority,
        string title,
        string content,
        string mode = "Poke",
        long? targetQQ = null,
        string? userContent = null)
    {
        string normMode = NormalizeMode(mode);
        if (normMode == "Silent")
            return;

        string directText = ResolveUserContent(content, userContent);

        if (normMode == "Bubble")
        {
            (bool ok, _) = await TryShowDeskPetBubbleAsync(directText);
            if (!ok)
            {
                EventInboxItem fallback = EnqueueInbox(source, kind, priority, title, $"[气泡降级入站] {content}");
                _ = TryPostWebhookAsync(fallback);
            }
            return;
        }

        if (normMode == "QQ")
        {
            (bool ok, string err) = await TrySendQQAsync(directText, targetQQ);
            if (!ok)
            {
                EventInboxItem fallback = EnqueueInbox(source, kind, priority, title, $"[QQ直推未达({err})->转收件箱] {content}");
                _ = TryPostWebhookAsync(fallback);
            }
            return;
        }

        if (normMode == "Both")
        {
            EventInboxItem item = EnqueueInbox(source, kind, priority, title, content);
            _ = TryPostWebhookAsync(item);
            _ = TrySendQQAsync(directText, targetQQ);
            _ = TryShowDeskPetBubbleAsync(directText);
            return;
        }

        // Poke（默认）
        EventInboxItem inboxItem = EnqueueInbox(source, kind, priority, title, content);
        _ = TryPostWebhookAsync(inboxItem);
    }

    public async Task<JsonObject> ProbeEcosystemHealthAsync(CancellationToken ct = default)
    {
        async Task<JsonObject?> ProbeAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMilliseconds(500));
                using HttpResponseMessage resp = await _http.GetAsync($"{url}/health", cts.Token);
                if (!resp.IsSuccessStatusCode) return null;
                string txt = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonNode.Parse(txt)?.AsObject();
            }
            catch { return null; }
        }

        Task<JsonObject?> qqTask = ProbeAsync(_cfg.QQSuiteUrl);
        Task<JsonObject?> wxTask = ProbeAsync(_cfg.WeatherSuiteUrl);
        Task<JsonObject?> bbTask = ProbeAsync(_cfg.BlackBoxSuiteUrl);
        Task<JsonObject?> petTask = ProbeAsync(_cfg.PetSuiteUrl);
        await Task.WhenAll(qqTask, wxTask, bbTask, petTask);

        JsonObject? qq = qqTask.Result;
        JsonObject? wx = wxTask.Result;
        JsonObject? bb = bbTask.Result;
        JsonObject? pet = petTask.Result;
        int qqInbox = qq?["inboxEvents"]?.GetValue<int>() ?? 0;
        int wxInbox = wx?["inboxEvents"]?.GetValue<int>() ?? 0;
        int bbInbox = bb?["inboxEvents"]?.GetValue<int>() ?? 0;
        int petInbox = pet?["inboxEvents"]?.GetValue<int>() ?? 0;
        int evInbox = InboxCount;

        return new JsonObject
        {
            ["ok"] = true,
            ["service"] = "Elvi.EventSuite",
            ["eventInbox"] = evInbox,
            ["qqOnline"] = qq != null,
            ["qqConnected"] = qq?["connected"]?.GetValue<bool>() ?? false,
            ["qqInbox"] = qqInbox,
            ["weatherOnline"] = wx != null,
            ["weatherInbox"] = wxInbox,
            ["blackboxOnline"] = bb != null,
            ["blackboxInbox"] = bbInbox,
            ["petOnline"] = pet != null,
            ["petReady"] = pet?["ready"]?.GetValue<bool>() ?? false,
            ["petInbox"] = petInbox,
            ["totalPendingWakeup"] = evInbox + qqInbox + wxInbox + bbInbox,
            ["listenerActive"] = IsListenerActive
        };
    }

    public static string NormalizeMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return "Poke";
        return mode.Trim().ToLowerInvariant() switch
        {
            "silent" or "静默" => "Silent",
            "bubble" or "气泡" or "桌宠" => "Bubble",
            "qq" or "private" or "私聊" => "QQ",
            "both" or "双推" => "Both",
            _ => "Poke"
        };
    }

    public void Dispose() => _http.Dispose();
}
