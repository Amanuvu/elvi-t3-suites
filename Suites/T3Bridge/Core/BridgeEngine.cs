using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Elvi.T3Bridge.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.T3Bridge.Core;

public sealed class RouteRuntimeStatus
{
    public string Name { get; init; } = "";
    public bool Enabled { get; set; }
    public string SourceUrl { get; init; } = "";
    public string SourceKind { get; init; } = "";
    public string ProjectPath { get; init; } = "";
    public string PreferredTitle { get; init; } = "";
    public string? TargetThreadId { get; set; }
    public bool? InterruptWhenBusy { get; set; }
    public DateTimeOffset ThreadResolvedAt { get; set; }
    public string State { get; set; } = "Starting";
    public long DeliveredCount { get; set; }
    public long InterruptCount { get; set; }
    public DateTimeOffset? LastInterruptAt { get; set; }
    public DateTimeOffset? LastEventAt { get; set; }
    public string? LastError { get; set; }
}

public sealed class BridgeEngine : IAsyncDisposable
{
    private readonly T3BridgeConfig _cfg;
    private readonly string _configPath;
    private readonly string _logFilePath;
    private readonly T3CliClient _cli;
    private readonly TurnInterrupter _interrupter;
    private readonly McpCredentialRefresher _credentialRefresher;
    private readonly HttpClient _http;
    private readonly ContextLineProvider _contextLine = new();
    private readonly ILogger<BridgeEngine> _logger;
    private readonly ConcurrentDictionary<string, RouteRuntimeStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _workers = [];

    public BridgeEngine(T3BridgeConfig cfg, string configPath, string logFilePath, ILogger<BridgeEngine> logger)
    {
        _cfg = cfg;
        _configPath = configPath;
        _logFilePath = logFilePath;
        _logger = logger;
        _cli = new T3CliClient(cfg);
        string credentialPath = Path.Combine(
            Path.GetDirectoryName(configPath) ?? ".",
            "t3-mcp-credentials.json");
        _interrupter = new TurnInterrupter(cfg, _cli, credentialPath, logger);
        _credentialRefresher = new McpCredentialRefresher(cfg, credentialPath, logger);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Clamp(cfg.WaitTimeoutSeconds, 10, 120) + 30) };
    }

    public void Start()
    {
        _logger.LogInformation("Elvi.T3Bridge started on {Host}:{Port}, config={Config}", _cfg.ListenHost, _cfg.HttpPort, _configPath);
        _workers.Add(Task.Run(() => _credentialRefresher.RunAsync(_cts.Token)));
        foreach (BridgeRouteConfig route in _cfg.Routes)
        {
            RouteRuntimeStatus st = new()
            {
                Name = route.Name,
                Enabled = route.Enabled,
                SourceUrl = route.SourceUrl,
                SourceKind = route.SourceKind,
                ProjectPath = route.ProjectPath,
                PreferredTitle = route.PreferredTitle,
                InterruptWhenBusy = route.InterruptWhenBusy,
                State = route.Enabled ? "Running" : "Disabled"
            };
            _statuses[route.Name] = st;
            _workers.Add(Task.Run(() => RunRouteLoopAsync(route, st, _cts.Token)));
        }
    }

    public object GetHealthSnapshot() => new
    {
        ok = true,
        service = "Elvi.T3Bridge",
        logFile = _logFilePath,
        credentials = new
        {
            path = _credentialRefresher.CredentialPath,
            refreshCount = _credentialRefresher.RefreshCount,
            threadCount = _credentialRefresher.LastThreadCount,
            lastRefreshAt = _credentialRefresher.LastRefreshAt,
            lastError = _credentialRefresher.LastError
        },
        routes = GetRoutesSnapshot()
    };

    public List<RouteRuntimeStatus> GetRoutesSnapshot() =>
        _statuses.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public bool TryBindRoute(string name, string? pinnedThreadId, bool? enabled, out RouteRuntimeStatus? updated)
    {
        updated = null;
        BridgeRouteConfig? route = _cfg.Routes.FirstOrDefault(
            r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (route == null)
            return false;

        if (pinnedThreadId != null)
            route.PinnedThreadId = pinnedThreadId.Trim();
        if (enabled.HasValue)
            route.Enabled = enabled.Value;

        _cfg.Save(_configPath);

        if (_statuses.TryGetValue(route.Name, out RouteRuntimeStatus? st))
        {
            st.Enabled = route.Enabled;
            st.TargetThreadId = string.IsNullOrWhiteSpace(route.PinnedThreadId) ? null : route.PinnedThreadId;
            st.ThreadResolvedAt = DateTimeOffset.MinValue;
            st.State = route.Enabled ? "Running" : "Disabled";
            updated = st;
        }
        return true;
    }

    public bool InvalidateRoute(string name)
    {
        if (!_statuses.TryGetValue(name, out RouteRuntimeStatus? st))
            return false;
        st.ThreadResolvedAt = DateTimeOffset.MinValue;
        return true;
    }

    /// <summary>手工触发一次打断，用于验证与现场救急。</summary>
    public async Task<(bool Ok, bool Interrupted, string? Message)> InterruptNowAsync(string name, CancellationToken ct)
    {
        BridgeRouteConfig? route = _cfg.Routes.FirstOrDefault(
            r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (route == null)
            return (false, false, $"route '{name}' not found");
        if (!_statuses.TryGetValue(route.Name, out RouteRuntimeStatus? st))
            return (false, false, $"route '{name}' has no runtime status");

        string? threadId = await GetOrRefreshThreadIdAsync(route, st, ct);
        if (string.IsNullOrWhiteSpace(threadId))
            return (false, false, "找不到该路由对应的活跃线程");

        bool interrupted = await _interrupter.TryInterruptBusyTurnAsync(route, threadId, ct);
        if (interrupted)
        {
            st.InterruptCount++;
            st.LastInterruptAt = _interrupter.LastInterruptAt;
        }
        return (true, interrupted, interrupted ? "已打断当前回合" : "未打断（线程空闲、冷却中或无该线程的 MCP 凭据）");
    }

    private async Task RunRouteLoopAsync(BridgeRouteConfig route, RouteRuntimeStatus status, CancellationToken ct)
    {
        int waitSec = Math.Clamp(_cfg.WaitTimeoutSeconds, 10, 90);
        int maxBatch = Math.Clamp(route.MaxBatchCount, 1, 100);
        int consecutiveErrors = 0;

        while (!ct.IsCancellationRequested)
        {
            if (!route.Enabled)
            {
                status.State = "Disabled";
                await DelayQuietlyAsync(1000, ct);
                continue;
            }

            try
            {
                string? threadId = await GetOrRefreshThreadIdAsync(route, status, ct);
                if (string.IsNullOrWhiteSpace(threadId))
                {
                    status.State = "WaitingThread";
                    string peekUrl = $"{route.SourceUrl.TrimEnd('/')}/api/wait-event?timeoutSeconds=15&consume=false";
                    using HttpResponseMessage peekResp = await _http.GetAsync(peekUrl, ct);
                    if (peekResp.IsSuccessStatusCode)
                    {
                        string peekBody = await peekResp.Content.ReadAsStringAsync(ct);
                        JsonNode? peekNode = JsonNode.Parse(peekBody);
                        if (peekNode?["hasEvent"]?.GetValue<bool>() == true)
                        {
                            status.LastError = "检测到待推送事件，但对应项目暂无活跃 T3 会话";
                            await DelayQuietlyAsync(5000, ct);
                        }
                    }
                    else
                    {
                        await DelayQuietlyAsync(2000, ct);
                    }
                    continue;
                }

                status.State = "Listening";
                string waitUrl = $"{route.SourceUrl.TrimEnd('/')}/api/wait-event?timeoutSeconds={waitSec}&consume=true&maxCount={maxBatch}";
                using HttpResponseMessage resp = await _http.GetAsync(waitUrl, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    consecutiveErrors++;
                    int delayMs = Math.Min(30000, 1500 * (1 << Math.Min(consecutiveErrors - 1, 4)));
                    status.State = "SourceError";
                    status.LastError = $"HTTP {(int)resp.StatusCode} from {route.SourceUrl}";
                    if (consecutiveErrors == 1 || consecutiveErrors % 10 == 0)
                        _logger.LogWarning("[T3Bridge] Route {Route} HTTP {Code} (第 {N} 次，退避 {Ms}ms)", route.Name, (int)resp.StatusCode, consecutiveErrors, delayMs);
                    await DelayQuietlyAsync(delayMs, ct);
                    continue;
                }

                consecutiveErrors = 0;
                string raw = await resp.Content.ReadAsStringAsync(ct);
                JsonObject? payload = JsonNode.Parse(raw)?.AsObject();
                bool hasEvent = payload?["hasEvent"]?.GetValue<bool>() ?? false;
                JsonArray? events = payload?["events"]?.AsArray();
                if (!hasEvent || events == null || events.Count == 0)
                {
                    status.LastError = null;
                    continue;
                }

                if (route.SourceKind.Equals("qq", StringComparison.OrdinalIgnoreCase) && _cfg.QqMergeDebounceMs > 0)
                {
                    await DelayQuietlyAsync(Math.Clamp(_cfg.QqMergeDebounceMs, 0, 5000), ct);
                    await DrainExtraQqEventsAsync(route, events, maxBatch, ct);
                }

                string rawBody = FormatInboundPushMessage(route, events);
                string? statusLine = null;
                if (route.AttachContextLine)
                {
                    statusLine = await _contextLine.BuildLineAsync(route, ct, threadId);
                }
                await DeliverWithRetryAsync(route, status, rawBody, statusLine, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                int delayMs = Math.Min(30000, 1500 * (1 << Math.Min(consecutiveErrors - 1, 4)));
                status.State = "Retrying";
                status.LastError = ex.Message;
                if (consecutiveErrors == 1 || consecutiveErrors % 10 == 0)
                    _logger.LogWarning(ex, "[T3Bridge] Route {Route} loop error (第 {N} 次，退避 {Ms}ms)", route.Name, consecutiveErrors, delayMs);
                else
                    _logger.LogDebug(ex, "[T3Bridge] Route {Route} loop error (第 {N} 次，退避 {Ms}ms)", route.Name, consecutiveErrors, delayMs);
                await DelayQuietlyAsync(delayMs, ct);
            }
        }
    }

    private async Task<string?> GetOrRefreshThreadIdAsync(
        BridgeRouteConfig route,
        RouteRuntimeStatus status,
        CancellationToken ct,
        bool allowCachedWithoutExpiry = false)
    {
        if (!string.IsNullOrWhiteSpace(route.PinnedThreadId))
        {
            status.TargetThreadId = route.PinnedThreadId.Trim();
            status.ThreadResolvedAt = DateTimeOffset.UtcNow;
            return status.TargetThreadId;
        }

        if (allowCachedWithoutExpiry && !string.IsNullOrWhiteSpace(status.TargetThreadId))
            return status.TargetThreadId;

        int cacheSec = Math.Clamp(_cfg.ThreadCacheSeconds, 2, 120);
        bool fresh = !string.IsNullOrWhiteSpace(status.TargetThreadId)
                     && (DateTimeOffset.UtcNow - status.ThreadResolvedAt).TotalSeconds < cacheSec;
        if (fresh)
            return status.TargetThreadId;

        string? prevThreadId = status.TargetThreadId;
        string? resolved = await _cli.ResolveThreadIdAsync(route, ct);
        status.TargetThreadId = resolved;
        status.ThreadResolvedAt = DateTimeOffset.UtcNow;
        if (!string.Equals(prevThreadId, resolved, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(resolved))
            _logger.LogInformation("Route {Route} resolved thread -> {ThreadId}", route.Name, resolved);
        return resolved;
    }

    private sealed class RouteBurstState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<(DateTimeOffset At, string Body)> Pending { get; } = [];
    }

    private const int BurstMaxItems = 10;
    private static readonly TimeSpan BurstTtl = TimeSpan.FromSeconds(180);
    private readonly ConcurrentDictionary<string, RouteBurstState> _burstStates = new(StringComparer.OrdinalIgnoreCase);

    public static List<(DateTimeOffset At, string Body)> PruneAndAppendBurst(
        List<(DateTimeOffset At, string Body)> pending,
        DateTimeOffset now,
        long lastOwnerOutboundAtMs,
        string newBody,
        TimeSpan ttl,
        int maxItems)
    {
        pending.RemoveAll(item =>
            (now - item.At) > ttl ||
            (lastOwnerOutboundAtMs > 0 && item.At.ToUnixTimeMilliseconds() <= lastOwnerOutboundAtMs));
        if (!string.IsNullOrWhiteSpace(newBody))
            pending.Add((now, newBody));
        if (pending.Count > maxItems)
            pending.RemoveRange(0, pending.Count - maxItems);
        return pending;
    }

    public static string BuildMergedRestartBody(string? statusLine, IReadOnlyList<(DateTimeOffset At, string Body)> burst)
    {
        StringBuilder sb = new();
        if (!string.IsNullOrWhiteSpace(statusLine))
            sb.AppendLine(statusLine);
        for (int i = 0; i < burst.Count; i++)
        {
            sb.AppendLine($"[{i + 1}] {burst[i].Body}");
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<long> FetchLastOwnerOutboundAtMsAsync(BridgeRouteConfig route, CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(250);
            string url = $"{route.SourceUrl.TrimEnd('/')}/health";
            using HttpResponseMessage resp = await _http.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return 0;
            string raw = await resp.Content.ReadAsStringAsync(cts.Token);
            JsonObject? obj = JsonNode.Parse(raw)?.AsObject();
            return obj?["lastOwnerOutboundAtMs"]?.GetValue<long>() ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private async Task DeliverWithRetryAsync(BridgeRouteConfig route, RouteRuntimeStatus status, string rawBody, string? statusLine, CancellationToken ct)
    {
        bool trackBurst = route.SourceKind.Equals("qq", StringComparison.OrdinalIgnoreCase) && _interrupter.ShouldInterrupt(route);
        if (!trackBurst)
        {
            string plainMsg = string.IsNullOrWhiteSpace(statusLine) ? rawBody : $"{statusLine}\n{rawBody}";
            await DeliverCoreAsync(route, status, rawBody, statusLine, plainMsg, isMergeBurst: false, burstSnapshot: null, ct);
            return;
        }

        RouteBurstState state = _burstStates.GetOrAdd(route.Name, _ => new RouteBurstState());
        await state.Gate.WaitAsync(ct);
        try
        {
            string plainMsg = string.IsNullOrWhiteSpace(statusLine) ? rawBody : $"{statusLine}\n{rawBody}";
            await DeliverCoreAsync(route, status, rawBody, statusLine, plainMsg, isMergeBurst: false, burstSnapshot: state, ct);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task DeliverCoreAsync(
        BridgeRouteConfig route,
        RouteRuntimeStatus status,
        string rawBody,
        string? statusLine,
        string singleMessage,
        bool isMergeBurst,
        RouteBurstState? burstSnapshot,
        CancellationToken ct)
    {
        string clientRequestId = $"t3bridge-{route.Name}-{Guid.NewGuid():N}";
        Exception? lastEx = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (attempt > 0)
                {
                    status.TargetThreadId = null;
                    status.ThreadResolvedAt = DateTimeOffset.MinValue;
                }

                string? threadId = await GetOrRefreshThreadIdAsync(
                    route,
                    status,
                    ct,
                    allowCachedWithoutExpiry: attempt == 0);
                if (string.IsNullOrWhiteSpace(threadId))
                    throw new InvalidOperationException($"找不到项目 {route.ProjectPath} 的活跃 T3 会话");

                status.State = "Delivering";

                bool? knownBusy = null;
                int mergeCount = 0;
                string restartMessage = singleMessage;

                if (burstSnapshot != null)
                {
                    DateTimeOffset now = DateTimeOffset.Now;
                    string? threadStatus = await _interrupter.QueryThreadStatusAsync(threadId, ct);
                    bool busy = TurnInterrupter.IsBusyStatus(threadStatus);
                    knownBusy = busy;

                    if (!busy)
                    {
                        burstSnapshot.Pending.Clear();
                        if (!string.IsNullOrWhiteSpace(rawBody))
                            burstSnapshot.Pending.Add((now, rawBody));
                    }
                    else
                    {
                        long lastOwnerMs = await FetchLastOwnerOutboundAtMsAsync(route, ct);
                        PruneAndAppendBurst(burstSnapshot.Pending, now, lastOwnerMs, rawBody, BurstTtl, BurstMaxItems);
                        if (burstSnapshot.Pending.Count >= 2)
                        {
                            isMergeBurst = true;
                            mergeCount = burstSnapshot.Pending.Count;
                            restartMessage = BuildMergedRestartBody(statusLine, burstSnapshot.Pending);
                        }
                    }
                }

                (bool steered, bool wasBusy, string steerDetail, double steerMs) =
                    await _interrupter.TrySteerPauseIfBusyAsync(
                        route,
                        threadId,
                        singleMessage,
                        clientRequestId,
                        ct,
                        knownBusy: knownBusy,
                        isMergeBurst: isMergeBurst,
                        mergeCount: mergeCount);
                if (steered)
                {
                    status.InterruptCount++;
                    status.LastInterruptAt = _interrupter.LastInterruptAt;
                    _logger.LogInformation(
                        "[T3Bridge] Route {Route} 软暂停插话已送达 (steer, merge={Merge}/{Count}, {Ms:F0}ms) -> {ThreadId}",
                        route.Name,
                        isMergeBurst,
                        mergeCount,
                        steerMs,
                        threadId);
                    status.DeliveredCount++;
                    status.LastEventAt = DateTimeOffset.Now;
                    status.LastError = null;
                    status.State = "Listening";
                    return;
                }

                if (wasBusy && steerDetail != "disabled")
                {
                    _logger.LogInformation(
                        "[T3Bridge] Route {Route} 软暂停未生效 ({Detail})，回落硬打断兜底",
                        route.Name,
                        steerDetail);
                }

                if (await _interrupter.TryInterruptBusyTurnAsync(route, threadId, ct))
                {
                    status.InterruptCount++;
                    status.LastInterruptAt = _interrupter.LastInterruptAt;
                }

                string outboundMsg = isMergeBurst
                    ? TurnInterrupter.BuildTaggedMessage(route.SourceKind, restartMessage, isSteerPause: false, isMergeBurst: true, mergeCount: mergeCount)
                    : singleMessage;

                if (knownBusy == false)
                {
                    // 线程已知空闲：t3_thread_send 必报 parent_not_active，直接走 CLI 更清爽零噪音
                    _logger.LogDebug("[T3Bridge] Route {Route} 线程已知空闲，跳过 MCP-HTTP send 直走 CLI", route.Name);
                    await _cli.SendToThreadAsync(threadId, outboundMsg, ct);
                    _logger.LogInformation("[T3Bridge] Route {Route} pushed via CLI (idle-fast) -> {ThreadId}", route.Name, threadId);
                }
                else
                {
                    (bool sentFast, string fastDetail, double fastMs) = await _interrupter.TrySendFastAsync(
                        route, threadId, outboundMsg, clientRequestId, ct, alreadyTagged: isMergeBurst);
                    if (sentFast)
                    {
                        _logger.LogInformation("[T3Bridge] Route {Route} pushed via MCP-HTTP ({Ms:F0}ms) -> {ThreadId}", route.Name, fastMs, threadId);
                    }
                    else
                    {
                        if (_cfg.UseMcpHttpSend && fastDetail != "disabled")
                        {
                            if (fastDetail == "cooldown_parent_not_active")
                                _logger.LogDebug("[T3Bridge] Route {Route} MCP-HTTP send 冷却中，直走 CLI", route.Name);
                            else
                                _logger.LogInformation("[T3Bridge] Route {Route} MCP-HTTP send fallback to CLI ({Detail})", route.Name, fastDetail);
                        }
                        await _cli.SendToThreadAsync(threadId, outboundMsg, ct);
                        _logger.LogInformation("[T3Bridge] Route {Route} pushed via CLI (merge={Merge}/{Count}) -> {ThreadId}", route.Name, isMergeBurst, mergeCount, threadId);
                    }
                }

                status.DeliveredCount++;
                status.LastEventAt = DateTimeOffset.Now;
                status.LastError = null;
                status.State = "Listening";
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
                await DelayQuietlyAsync(500, ct);
            }
        }

        throw lastEx ?? new InvalidOperationException("推送失败");
    }

    public static string FormatInboundPushMessage(BridgeRouteConfig route, JsonArray events)
    {
        StringBuilder sb = new();

        foreach (JsonNode? node in events)
        {
            if (node is not JsonObject obj)
                continue;

            if (route.SourceKind.Equals("qq", StringComparison.OrdinalIgnoreCase))
            {
                string content = obj["content"]?.GetValue<string>()?.Trim() ?? "";
                if (!string.IsNullOrEmpty(content))
                    sb.AppendLine(content);
            }
            else if (route.SourceKind.Equals("pet", StringComparison.OrdinalIgnoreCase))
            {
                string kind = obj["kind"]?.GetValue<string>() ?? "pet";
                string content = obj["content"]?.GetValue<string>()?.Trim() ?? "";
                sb.AppendLine(string.IsNullOrEmpty(content) ? $"[桌宠互动 · {kind}]" : $"[桌宠互动 · {kind}] {content}");
            }
            else
            {
                string source = obj["source"]?.GetValue<string>() ?? "event";
                string priority = obj["priority"]?.GetValue<string>() ?? "P2";
                string title = obj["title"]?.GetValue<string>() ?? "";
                string content = obj["content"]?.GetValue<string>()?.Trim() ?? "";
                string header = string.IsNullOrWhiteSpace(title)
                    ? $"[{source}/{priority}]"
                    : $"[{source}/{priority} · {title}]";
                sb.AppendLine($"{header} {content}".Trim());
            }
        }

        return sb.ToString().TrimEnd();
    }

    private async Task DrainExtraQqEventsAsync(BridgeRouteConfig route, JsonArray events, int maxBatch, CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drainCts.CancelAfter(400);
            string url = $"{route.SourceUrl.TrimEnd('/')}/api/wait-event?timeoutSeconds=0&consume=true&maxCount={maxBatch}";
            using HttpResponseMessage resp = await _http.GetAsync(url, drainCts.Token);
            if (!resp.IsSuccessStatusCode)
                return;

            string raw = await resp.Content.ReadAsStringAsync(drainCts.Token);
            JsonObject? payload = JsonNode.Parse(raw)?.AsObject();
            JsonArray? extra = payload?["events"]?.AsArray();
            if (extra == null || extra.Count == 0)
                return;

            foreach (JsonNode? item in extra)
            {
                if (item != null)
                    events.Add(item.DeepClone());
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 防抖尾包拉取超时说明当前没有新消息，直接继续投递已有消息
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "[T3Bridge] Route {Route} drain extra QQ events skipped", route.Name);
        }
    }

    private static async Task DelayQuietlyAsync(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await Task.WhenAll(_workers); } catch { }
        _http.Dispose();
        _cts.Dispose();
    }
}
