using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.OneBot;

/// <summary>
/// 线程安全的 OneBot v11 WebSocket 客户端，支持心跳握手、echo 关联调用与事件分发。
/// </summary>
public sealed class OneBotClient(string url, string token = "", ILogger? logger = null) : IAsyncDisposable
{
    public event Action<OneBotBaseEvent>? EventReceived;
    public event Action<bool>? ConnectionStatusChanged;

    public long BotId { get; private set; }
    public bool IsConnected => _ws.State == WebSocketState.Open && BotId != 0;
    public string Url { get; set; } = url;
    public string Token { get; set; } = token;

    private readonly byte[] _buffer = new byte[1024 * 64];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingActions = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket _ws = new();
    private CancellationTokenSource? _loopCancellation;
    private Task? _receiveTask;

    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            await CloseInternalAsync();

            _ws = new ClientWebSocket();
            if (!string.IsNullOrEmpty(Token))
                _ws.Options.SetRequestHeader("Authorization", $"Bearer {Token}");

            using CancellationTokenSource connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _ws.ConnectAsync(new Uri(Url), connectTimeout.Token);

            // 同步握手：预期首个有效报文为 lifecycle connect，若先到心跳也继续等 3 秒
            using CancellationTokenSource handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));
            while (!handshakeCts.IsCancellationRequested)
            {
                OneBotBaseEvent? ev = await ReceiveEventAsync(handshakeCts.Token);
                if (ev is OneBotMetaEvent { MetaEventType: OneBotMetaType.Lifecycle, SubType: "connect" })
                {
                    BotId = ev.SelfId;
                    _loopCancellation = new CancellationTokenSource();
                    _receiveTask = Task.Run(() => ReceiveLoopAsync(_loopCancellation.Token));
                    SafeInvoke(() => ConnectionStatusChanged?.Invoke(true));
                    return;
                }

                if (ev is OneBotMetaEvent && ev.SelfId != 0)
                {
                    // 部分协议端或二次连接场景先推送 heartbeat
                    BotId = ev.SelfId;
                    _loopCancellation = new CancellationTokenSource();
                    _receiveTask = Task.Run(() => ReceiveLoopAsync(_loopCancellation.Token));
                    SafeInvoke(() => ConnectionStatusChanged?.Invoke(true));
                    return;
                }

                if (ev == null && _ws.State != WebSocketState.Open)
                    break;
            }

            throw new ProtocolViolationException("[OneBotClient] 握手失败：未收到有效的 connect/meta 事件。");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _connectLock.WaitAsync();
        try
        {
            await CloseInternalAsync();
        }
        finally
        {
            _connectLock.Release();
            _connectLock.Dispose();
            _sendLock.Dispose();
        }
    }

    public async Task SendActionAsync(string action, object? @params = null, string? echo = null, CancellationToken cancellationToken = default)
    {
        if (_ws.State != WebSocketState.Open)
            throw new InvalidOperationException("OneBot WebSocket 未连接");

        OneBotAction payload = new() { Action = action, Params = @params, Echo = echo };
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            if (_ws.State != WebSocketState.Open)
                throw new InvalidOperationException("OneBot WebSocket 已断开");
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<T?> CallActionAsync<T>(string action, object? @params = null, CancellationToken cancellationToken = default)
    {
        string echo = Guid.NewGuid().ToString("N");
        TaskCompletionSource<JsonElement> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingActions[echo] = tcs;

        try
        {
            await SendActionAsync(action, @params, echo, cancellationToken);

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            await using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));

            JsonElement result = await tcs.Task;
            OneBotResponse<T>? response = result.Deserialize<OneBotResponse<T>>(ParseOptions);
            if (response != null && response.RetCode != 0 && response.RetCode != 1)
                throw new InvalidOperationException($"调用失败 (RetCode: {response.RetCode}) - {response.Message}");

            return response != null ? response.Data : default;
        }
        finally
        {
            _pendingActions.TryRemove(echo, out _);
        }
    }

    private async Task CloseInternalAsync()
    {
        BotId = 0;
        if (_loopCancellation != null)
        {
            await _loopCancellation.CancelAsync();
            _loopCancellation.Dispose();
            _loopCancellation = null;
        }

        foreach (var kv in _pendingActions)
        {
            if (_pendingActions.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
        {
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", cts.Token);
            }
            catch
            {
                // 忽略关闭握手异常
            }
        }

        _ws.Dispose();
        if (_receiveTask != null)
        {
            try { await _receiveTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _receiveTask = null;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                OneBotBaseEvent? ev = await ReceiveEventAsync(ct);
                if (ev != null)
                    SafeInvoke(() => EventReceived?.Invoke(ev));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger?.LogWarning("[OneBotClient] 接收链路异常: {Message}", ex.Message);
        }
        finally
        {
            BotId = 0;
            SafeInvoke(() => ConnectionStatusChanged?.Invoke(false));
        }
    }

    private async Task<OneBotBaseEvent?> ReceiveEventAsync(CancellationToken ct)
    {
        using MemoryStream ms = new();
        WebSocketReceiveResult result;
        do
        {
            result = await _ws.ReceiveAsync(new ArraySegment<byte>(_buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(_buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        string json = Encoding.UTF8.GetString(ms.ToArray());
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("echo", out JsonElement echoElem) &&
                echoElem.ValueKind == JsonValueKind.String)
            {
                string echo = echoElem.GetString() ?? "";
                if (!string.IsNullOrEmpty(echo) && _pendingActions.TryRemove(echo, out var tcs))
                {
                    tcs.TrySetResult(doc.RootElement.Clone());
                    return null;
                }
            }

            string? type = doc.RootElement.TryGetProperty("post_type", out JsonElement typeElem) ? typeElem.GetString() : "";
            string? subType = doc.RootElement.TryGetProperty("sub_type", out JsonElement subElem) ? subElem.GetString() : "";

            OneBotBaseEvent? ev = type switch
            {
                "message" => doc.RootElement.Deserialize<OneBotMessageEvent>(ParseOptions),
                "message_sent" => doc.RootElement.Deserialize<OneBotMessageSentEvent>(ParseOptions),
                "meta_event" => doc.RootElement.Deserialize<OneBotMetaEvent>(ParseOptions),
                "notice" => subType switch
                {
                    "poke" => doc.RootElement.Deserialize<OneBotPokeEvent>(ParseOptions),
                    _ => doc.RootElement.Deserialize<OneBotNoticeEvent>(ParseOptions)
                },
                "request" => doc.RootElement.Deserialize<OneBotRequestEvent>(ParseOptions),
                _ => null
            };
            if (ev != null)
                ev.RawJson = json;
            return ev;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "[OneBotClient] 报文解析异常");
            return null;
        }
    }

    private void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "[OneBotClient] 事件回调异常");
        }
    }
}
