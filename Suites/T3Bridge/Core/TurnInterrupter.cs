using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Elvi.T3Bridge.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.T3Bridge.Core;

/// <summary>
/// 推送前的软打断：优先通过常驻 HTTP MCP（T3McpHttpClient，~17ms）查状态、发打断并轮询落定，
/// 彻底省掉每条 QQ 消息反复冷启动 Node CLI 的开销；无凭据或 HTTP 不可用时自动回落 T3CliClient。
/// </summary>
public sealed class TurnInterrupter
{
    private readonly T3BridgeConfig _cfg;
    private readonly T3CliClient _cli;
    private readonly T3McpHttpClient _mcpHttp;
    private readonly string _credentialPath;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    private static readonly TimeSpan McpSendParentInactiveCooldown = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _mcpSendCooldownUntil = new(StringComparer.Ordinal);
    private DateTimeOffset _lastInterruptAt = DateTimeOffset.MinValue;
    private string? _lastInterruptThreadId;
    private int _interruptCount;

    public TurnInterrupter(T3BridgeConfig cfg, T3CliClient cli, string credentialPath, ILogger logger, T3McpHttpClient? mcpHttp = null)
    {
        _cfg = cfg;
        _cli = cli;
        _credentialPath = credentialPath;
        _logger = logger;
        _mcpHttp = mcpHttp ?? new T3McpHttpClient(logger);
    }

    public int InterruptCount => Volatile.Read(ref _interruptCount);
    public DateTimeOffset? LastInterruptAt => _lastInterruptAt == DateTimeOffset.MinValue ? null : _lastInterruptAt;
    public string? LastInterruptThreadId => _lastInterruptThreadId;

    /// <summary>该路由的入站消息是否允许打断正在跑的回合。</summary>
    public bool ShouldInterrupt(BridgeRouteConfig route)
    {
        if (!_cfg.AutoInterruptBusyTurn)
            return false;
        return route.InterruptWhenBusy ?? true;
    }

    /// <summary>
    /// 若目标线程正在跑回合，请求 T3 打断它并等它落定。返回是否真的打断过。
    /// </summary>
    public async Task<bool> TryInterruptBusyTurnAsync(BridgeRouteConfig route, string threadId, CancellationToken ct)
    {
        if (!ShouldInterrupt(route))
            return false;

        if (IsInCooldown(out int remainingSeconds))
        {
            _logger.LogInformation(
                "[T3Bridge] Route {Route} 打断冷却中（还剩 {Remaining}s），本次直接排队投递",
                route.Name,
                remainingSeconds);
            return false;
        }

        try
        {
            T3McpCredential? cred = TryLoadCredential(threadId);
            string? status = await GetThreadStatusFastAsync(cred, threadId, ct);
            if (!IsBusyStatus(status))
                return false;

            if (cred == null)
            {
                _logger.LogWarning(
                    "[T3Bridge] Route {Route} 线程在跑，但没有 {Thread} 的 MCP 凭据，改为排队投递（不杀进程）",
                    route.Name,
                    threadId);
                return false;
            }

            (bool ok, string detail) = await _mcpHttp.RequestInterruptAsync(cred, threadId, ct);
            if (!ok)
            {
                _logger.LogWarning(
                    "[T3Bridge] Route {Route} 打断请求未成功：{Detail}，改为排队投递",
                    route.Name,
                    detail);
                return false;
            }
            _logger.LogInformation(
                "[T3Bridge] Route {Route} 打断回合：已请求 T3 取消 {Thread} 的当前回合（{Detail}）",
                route.Name,
                threadId,
                detail);
            _mcpSendCooldownUntil.TryRemove(threadId, out _);

            bool settled = await WaitUntilIdleAsync(cred, threadId, ct);
            if (!settled)
                _logger.LogWarning(
                    "[T3Bridge] Route {Route} 打断后 {Seconds}s 内线程仍显示在跑，照常投递",
                    route.Name,
                    _cfg.AutoInterruptSettleSeconds);

            lock (_gate)
            {
                _lastInterruptAt = DateTimeOffset.Now;
                _lastInterruptThreadId = threadId;
                _interruptCount++;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            _logger.LogWarning("[T3Bridge] Route {Route} MCP 凭据已失效，剔除后排队投递", route.Name);
            _mcpHttp.DropSession(threadId);
            InvalidateCredential(threadId);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[T3Bridge] Route {Route} 打断判定失败，改为排队投递", route.Name);
            return false;
        }
    }

    public static string BuildTaggedMessage(
        string? sourceKind,
        string rawMessage,
        bool isSteerPause = false,
        bool isMergeBurst = false,
        int mergeCount = 0)
    {
        string kind = (sourceKind ?? "").Trim().ToLowerInvariant();
        string label = kind switch
        {
            "qq" => "[T3Bridge · QQ]（外部 QQ 消息投递，非其他 agent 对话）",
            "pet" => "[T3Bridge · Pet]（外部桌宠互动投递，非其他 agent 对话）",
            _ => "[T3Bridge · Event]（外部系统事件投递，非其他 agent 对话）"
        };
        if (isMergeBurst)
        {
            int n = Math.Max(2, mergeCount);
            label += $"\n[暂停合并重答] 主人在你处理上一条消息期间又补发了新消息（当前共 {n} 条待合并回应）。请暂停原回复，结合全部消息一并回应：若还未发出 QQ 回复，合并成一次自然回应；若已发出部分回复，勿重复刷屏，只补答新增/漏掉部分；若第 1 条是长任务，同时说明先暂停还是继续。";
        }
        else if (isSteerPause)
        {
            label += "\n[暂停先回] 正在工作时收到主人新消息，请立刻暂停手头步骤先回 QQ，回完等确认再继续或按新指令调整。";
        }
        return $"{label}\n{rawMessage}";
    }

    /// <summary>快速查询目标线程当前状态（~17ms 热 MCP HTTP，失败回落 CLI）。</summary>
    public async Task<string?> QueryThreadStatusAsync(string threadId, CancellationToken ct)
    {
        T3McpCredential? cred = TryLoadCredential(threadId);
        try
        {
            return await GetThreadStatusFastAsync(cred, threadId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            _mcpHttp.DropSession(threadId);
            InvalidateCredential(threadId);
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 软暂停插话：当路由允许打断且线程正忙时，优先用 mode="steer" 插入当前回合（不杀进程、不丢进度），
    /// 让模型在当前步骤完成后先暂停回 QQ。失败或无凭据时返回 WasBusy=true，由调用方无缝回落硬打断。
    /// </summary>
    public async Task<(bool Steered, bool WasBusy, string Detail, double ElapsedMs)> TrySteerPauseIfBusyAsync(
        BridgeRouteConfig route,
        string threadId,
        string rawMessage,
        string clientRequestId,
        CancellationToken ct,
        bool? knownBusy = null,
        bool isMergeBurst = false,
        int mergeCount = 0)
    {
        if (!_cfg.PreferSteerPauseWhenBusy || !ShouldInterrupt(route))
            return (false, false, "disabled", 0);

        T3McpCredential? cred = TryLoadCredential(threadId);
        bool isBusy;
        if (knownBusy.HasValue)
        {
            isBusy = knownBusy.Value;
        }
        else
        {
            string? status;
            try
            {
                status = await GetThreadStatusFastAsync(cred, threadId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                _mcpHttp.DropSession(threadId);
                InvalidateCredential(threadId);
                return (false, false, "unauthorized", 0);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[T3Bridge] Route {Route} 软暂停查状态失败", route.Name);
                return (false, false, "status_failed", 0);
            }
            isBusy = IsBusyStatus(status);
        }

        if (!isBusy)
            return (false, false, "idle", 0);

        if (cred == null)
            return (false, true, "no_credential", 0);

        _mcpSendCooldownUntil.TryRemove(threadId, out _);
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string tagged = BuildTaggedMessage(
                route.SourceKind,
                rawMessage,
                isSteerPause: true,
                isMergeBurst: isMergeBurst,
                mergeCount: mergeCount);
            (bool ok, string detail) = await _mcpHttp.TrySendToThreadAsync(
                cred, threadId, tagged, clientRequestId, ct, mode: "steer");
            sw.Stop();
            if (ok)
            {
                lock (_gate)
                {
                    _lastInterruptAt = DateTimeOffset.Now;
                    _lastInterruptThreadId = threadId;
                    _interruptCount++;
                }
                return (true, true, "steered", sw.Elapsed.TotalMilliseconds);
            }
            return (false, true, detail, sw.Elapsed.TotalMilliseconds);
        }
        catch (UnauthorizedAccessException)
        {
            sw.Stop();
            _mcpHttp.DropSession(threadId);
            InvalidateCredential(threadId);
            return (false, true, "unauthorized", sw.Elapsed.TotalMilliseconds);
        }
    }

    public async Task<(bool Ok, string Detail, double ElapsedMs)> TrySendFastAsync(
        BridgeRouteConfig route,
        string threadId,
        string rawMessage,
        string clientRequestId,
        CancellationToken ct,
        bool alreadyTagged = false)
    {
        if (!_cfg.UseMcpHttpSend)
            return (false, "disabled", 0);

        if (_mcpSendCooldownUntil.TryGetValue(threadId, out DateTimeOffset until))
        {
            if (DateTimeOffset.UtcNow < until)
                return (false, "cooldown_parent_not_active", 0);
            _mcpSendCooldownUntil.TryRemove(threadId, out _);
        }

        T3McpCredential? cred = TryLoadCredential(threadId);
        if (cred == null)
            return (false, "no_credential", 0);

        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string tagged = alreadyTagged ? rawMessage : BuildTaggedMessage(route.SourceKind, rawMessage);
            (bool ok, string detail) = await _mcpHttp.TrySendToThreadAsync(cred, threadId, tagged, clientRequestId, ct);
            sw.Stop();
            if (!ok && detail.Contains("parent_not_active", StringComparison.OrdinalIgnoreCase))
            {
                _mcpSendCooldownUntil[threadId] = DateTimeOffset.UtcNow.Add(McpSendParentInactiveCooldown);
            }
            else if (ok)
            {
                _mcpSendCooldownUntil.TryRemove(threadId, out _);
            }
            return (ok, detail, sw.Elapsed.TotalMilliseconds);
        }
        catch (UnauthorizedAccessException)
        {
            sw.Stop();
            _logger.LogWarning("[T3Bridge] Route {Route} MCP 发送鉴权失效，剔除凭据后回落 CLI", route.Name);
            _mcpHttp.DropSession(threadId);
            InvalidateCredential(threadId);
            return (false, "unauthorized", sw.Elapsed.TotalMilliseconds);
        }
    }

    private async Task<string?> GetThreadStatusFastAsync(T3McpCredential? cred, string threadId, CancellationToken ct)
    {
        if (cred != null)
        {
            (bool ok, string? status) = await _mcpHttp.TryGetThreadStatusAsync(cred, threadId, ct);
            if (ok)
                return status;
        }
        return await _cli.GetThreadStatusAsync(threadId, ct);
    }

    public static bool IsBusyStatus(string? status) =>
        string.Equals(status?.Trim(), "running", StringComparison.OrdinalIgnoreCase);

    /// <summary>剔除某个线程的凭据；续签器发现 provider 还在跑时会把它重新写回来。</summary>
    private void InvalidateCredential(string threadId)
    {
        try
        {
            if (!File.Exists(_credentialPath))
                return;
            JsonNode? root = JsonNode.Parse(File.ReadAllText(_credentialPath));
            if (root?["threads"] is not JsonObject threads || threads[threadId] is null)
                return;
            threads.Remove(threadId);
            string temp = _credentialPath + ".tmp";
            File.WriteAllText(temp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _credentialPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[T3Bridge] 剔除失效凭据失败：{Path}", _credentialPath);
        }
    }

    private T3McpCredential? TryLoadCredential(string threadId)
    {
        try
        {
            if (!File.Exists(_credentialPath))
                return null;

            JsonNode? root = JsonNode.Parse(File.ReadAllText(_credentialPath));
            JsonNode? entry = root?["threads"]?[threadId];
            if (entry is null)
                return null;

            string? endpoint = entry["endpoint"]?.GetValue<string>();
            string? authorization = entry["authorization"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(authorization))
                return null;

            return new T3McpCredential(endpoint.Trim(), authorization.Trim());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[T3Bridge] 读取 MCP 凭据失败：{Path}", _credentialPath);
            return null;
        }
    }

    private bool IsInCooldown(out int remainingSeconds)
    {
        remainingSeconds = 0;
        int cooldown = Math.Clamp(_cfg.AutoInterruptCooldownSeconds, 0, 600);
        if (cooldown == 0 || _lastInterruptAt == DateTimeOffset.MinValue)
            return false;

        double elapsed = (DateTimeOffset.Now - _lastInterruptAt).TotalSeconds;
        if (elapsed >= cooldown)
            return false;

        remainingSeconds = (int)Math.Ceiling(cooldown - elapsed);
        return true;
    }

    private async Task<bool> WaitUntilIdleAsync(T3McpCredential cred, string threadId, CancellationToken ct)
    {
        int budget = Math.Clamp(_cfg.AutoInterruptSettleSeconds, 1, 60);
        DateTimeOffset deadline = DateTimeOffset.Now.AddSeconds(budget);

        while (DateTimeOffset.Now < deadline)
        {
            await Task.Delay(250, ct);
            try
            {
                string? status = await GetThreadStatusFastAsync(cred, threadId, ct);
                if (!IsBusyStatus(status))
                    return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 回合刚取消时状态可能短暂读不到，继续观察
            }
        }

        return false;
    }
}
