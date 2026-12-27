using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elvi.Common;
using Elvi.QQSuite.Config;
using Elvi.QQSuite.OneBot;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 统一 QQ 引擎：完整整合 Alife.Function.QChat（除语音）与 Alife.QQEnhance 的全部工具、事件感知与防护机制。
/// </summary>
public sealed class QQSuiteEngine : IAsyncDisposable
{
    private readonly QQSuiteConfig _config;
    private readonly string _baseDir;
    private readonly ILogger<QQSuiteEngine> _logger;
    private readonly OneBotClient _client;
    private readonly MessageStore _store;
    private readonly QChatBufferManager _buffers;
    private readonly CardServices _cards;
    private readonly MessageFilter _filter;
    private readonly MemoryService _memory;
    private readonly MemoryPipeline _pipeline;
    private readonly PetIndicatorClient _petIndicator;
    private readonly EmoteLruStore _emoteLru;

    private CancellationTokenSource? _tickCts;
    private Task? _tickTask;
    private DateTime _lastReconnectAttempt = DateTime.MinValue;

    private static readonly HttpClient _eventSuiteHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    // 防抖与冷却状态
    private readonly ConcurrentDictionary<string, List<DateTime>> _qgetTimes = new();    private readonly object _qgetLock = new();

    private DateTime _lastLikePromptTime = DateTime.MinValue;
    private DateTime _lastEmojiLikePromptTime = DateTime.MinValue;
    private DateTime _lastOthersEmojiLikePromptTime = DateTime.MinValue;
    private DateTime _lastPokePromptTime = DateTime.MinValue;

    private sealed record PokeRequest(long UserId, long GroupId, bool IsGroup, DateTime Time);
    private readonly Dictionary<string, PokeRequest> _pendingPokes = new();
    private static readonly TimeSpan PokeRequestTtl = TimeSpan.FromMinutes(10);
    private readonly object _pokeLock = new();
    private readonly List<(long UserId, DateTime Time)> _recentOutgoingPokes = [];
    private readonly Dictionary<(long UserId, long GroupId), List<DateTime>> _pokeFlood = new();

    // 私聊输入中状态
    private readonly Dictionary<long, CancellationTokenSource> _typingCts = new();
    private readonly object _typingLock = new();
    private long _lastListenerActivityTicks;
    private long _lastOwnerOutboundAtMs;
    private long _lastOwnerInboundAtMs;
    private int _activeWaiters;
    private static readonly HttpClient AutonomyCallbackHttp = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
    {
        Timeout = TimeSpan.FromMilliseconds(800)
    };

    public long LastOwnerOutboundAtMs => Interlocked.Read(ref _lastOwnerOutboundAtMs);
    public long LastOwnerInboundAtMs => Interlocked.Read(ref _lastOwnerInboundAtMs);

    public void MarkOwnerInbound()
        => Interlocked.Exchange(ref _lastOwnerInboundAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public void MarkOwnerOutboundIfTarget(bool isGroup, long targetId)
    {
        if (!isGroup && targetId > 0 && targetId == _config.QChat.OwnerId)
        {
            Interlocked.Exchange(ref _lastOwnerOutboundAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _ = NotifyEventSuiteAutonomyAsync("owner-outbound");
        }
    }

    private async Task NotifyEventSuiteAutonomyAsync(string action)
    {
        string baseUrl = _config.Memory.EventSuiteUrl?.Trim().TrimEnd('/') ?? "";
        if (string.IsNullOrEmpty(baseUrl))
            return;
        try
        {
            using StringContent empty = new("{}", Encoding.UTF8, "application/json");
            using HttpResponseMessage _ = await AutonomyCallbackHttp.PostAsync($"{baseUrl}/api/autonomy/{action}", empty);
        }
        catch { }
    }

    public QQSuiteConfig Config => _config;
    public OneBotClient Client => _client;
    public MessageStore Store => _store;
    public QChatBufferManager Buffers => _buffers;
    public MessageFilter Filter => _filter;
    public MemoryService Memory => _memory;
    public MemoryPipeline Pipeline => _pipeline;
    public EmoteLruStore EmoteLru => _emoteLru;
    public bool IsConnected => _client.IsConnected;

    public QQSuiteEngine(QQSuiteConfig config, string baseDir, ILogger<QQSuiteEngine> logger, ILogger<CardServices> cardLogger, ILogger<MessageStore> storeLogger)
    {
        _config = config;
        _baseDir = baseDir;
        _logger = logger;
        _client = new OneBotClient(config.QChat.Url, config.QChat.Token, logger);
        _buffers = new QChatBufferManager(config);
        _store = new MessageStore(
            config,
            () => _client,
            gid => _buffers.GroupStates.ContainsKey(gid),
            gid => _buffers.GroupStates.TryGetValue(gid, out GroupMessageSource? s) ? s.Name : null,
            storeLogger);
        _cards = new CardServices(config, cardLogger);
        _filter = new MessageFilter(config.MessageFilter);
        _memory = new MemoryService(config.Memory, baseDir);
        _pipeline = new MemoryPipeline(config.Memory, _memory.RootDir, logger);
        _petIndicator = new PetIndicatorClient(config.PetIndicator, logger);
        string? elviHome = ElviLayout.FindElviHome();
        string role = ElviLayout.FindRole(baseDir);
        string characterDir = elviHome != null
            ? ElviLayout.ResolveCharacterDir(elviHome, baseDir, role)
            : (Directory.GetParent(_memory.RootDir)?.FullName ?? baseDir);
        _emoteLru = new EmoteLruStore(characterDir);

        _client.EventReceived += OnEventReceived;
        _buffers.EventEmitted += OnBufferEventEmitted;
        _client.ConnectionStatusChanged += connected =>
        {
            _logger.LogInformation("[OneBot] 连接状态变更: {State} (BotId={BotId})", connected ? "已连接" : "已断开", _client.BotId);
            if (connected)
                _ = _store.FetchBotNicknameAsync(_client);
        };
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.ConnectAsync(cancellationToken);
            await _store.FetchBotNicknameAsync(_client);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[QQSuite] 初始连接 OneBot ({Url}) 失败，将在后台自动重连: {Msg}", _config.QChat.Url, ex.Message);
        }

        _tickCts = new CancellationTokenSource();
        _tickTask = Task.Run(() => TickLoopAsync(_tickCts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        if (_tickCts != null)
        {
            await _tickCts.CancelAsync();
            _tickCts.Dispose();
            _tickCts = null;
        }
        if (_tickTask != null)
        {
            try { await _tickTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _tickTask = null;
        }
        StopAllTyping();
        _petIndicator.Dispose();
        _buffers.EventEmitted -= OnBufferEventEmitted;
        _client.EventReceived -= OnEventReceived;
        _pipeline.StopReverieLoop();
        await _client.DisposeAsync();
    }

    private async Task TickLoopAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(300));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                _buffers.Tick(_store.GetBotId());
                _petIndicator.TickWatchdog();

                int reconnectSeconds = _config.QChat.AutoReconnectSeconds;
                if (reconnectSeconds > 0 && !_client.IsConnected &&
                    (DateTime.Now - _lastReconnectAttempt).TotalSeconds >= reconnectSeconds)
                {
                    _lastReconnectAttempt = DateTime.Now;
                    _ = TryReconnectSilentAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Tick 循环异常");
            }
        }
    }

    private async Task TryReconnectSilentAsync(CancellationToken ct)
    {
        try
        {
            await _client.ConnectAsync(ct);
            await _store.FetchBotNicknameAsync(_client);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("自动重连失败: {Msg}", ex.Message);
        }
    }

    public async Task<string> ReconnectAsync()
    {
        _client.Url = _config.QChat.Url;
        _client.Token = _config.QChat.Token;
        await _client.ConnectAsync();
        await _store.FetchBotNicknameAsync(_client);
        return $"已重新连接 {_client.Url}（BotId={_client.BotId}, Nickname={_store.SelfName}）";
    }

    // ==================== 事件接入管道 ====================

    private async void OnEventReceived(OneBotBaseEvent ev)
    {
        try
        {
            if (ev is OneBotMessageSentEvent sentEvent)
            {
                _store.RecordIncomingJson(sentEvent.RawJson, isSentEvent: true);
                return;
            }

            if (ev is OneBotMessageEvent messageEvent)
            {
                _store.RecordIncomingJson(messageEvent.RawJson, isSentEvent: false);
                if (messageEvent.UserId == _store.GetBotId())
                    return;

                string content = await messageEvent.GetReadableMessage(_client);
                long? atId = messageEvent.GetAtID();
                bool isAwakening = (atId.HasValue && atId.Value == _store.GetBotId()) ||
                                   _buffers.WakingWords.Any(w =>
                                       messageEvent.RawMessage.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                                       content.Contains(w, StringComparison.OrdinalIgnoreCase));

                if (messageEvent.MessageType == OneBotMessageType.Private)
                {
                    _buffers.EnqueuePrivate(messageEvent.UserId, messageEvent.GetPrivateName(), content);
                    _pipeline.Ingest("user", content);
                    if (messageEvent.UserId == _config.QChat.OwnerId)
                        MarkOwnerInbound();
            _ = NotifyEventSuiteAutonomyAsync("owner-active");
                }
                else
                {
                    if (_buffers.IgnoredGroups.Contains(messageEvent.GroupId.ToString()))
                        return;
                    _buffers.EnqueueGroup(
                        messageEvent.GroupId,
                        messageEvent.GetGroupName(),
                        messageEvent.GetSpeakerTag(),
                        content,
                        isAwakening);
                }
                return;
            }

            if (ev is OneBotNoticeEvent noticeEvent)
            {
                await HandleNoticeEventAsync(noticeEvent);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理 OneBot 事件异常");
        }
    }

    private async Task HandleNoticeEventAsync(OneBotNoticeEvent noticeEvent)
    {
        QQEnhanceConfig cfg = _config.QQEnhance;
        string? noticeType = noticeEvent.NoticeType;

        if (noticeType == "group_recall" || noticeType == "friend_recall")
        {
            if (!string.IsNullOrEmpty(noticeEvent.RawJson))
            {
                using JsonDocument doc = JsonDocument.Parse(noticeEvent.RawJson);
                long recalledMid = OneBotSegment.ReadPropLong(doc.RootElement, "message_id");
                if (recalledMid != 0)
                    _store.MarkRecalled(recalledMid);
            }
            return;
        }

        if (noticeType == "profile_like" && cfg.PerceiveProfileLike)
        {
            if (DateTime.Now - _lastLikePromptTime < Cool(cfg.ProfileLikeCooldownSeconds))
                return;
            _lastLikePromptTime = DateTime.Now;
            long uid = noticeEvent.UserId;
            _buffers.EmitNotice(
                "profile_like",
                isGroup: false,
                scopeId: uid,
                userId: uid,
                $"[System 用户{uid} 赞了你的资料卡。可以回赞（SendQQLikes qq={uid}）或戳一戳回应，也可以忽略]");
            return;
        }

        if (noticeType == "group_msg_emoji_like" && cfg.PerceiveEmojiLike)
        {
            long uid = noticeEvent.UserId;
            if (uid == noticeEvent.SelfId)
                return;
            if (string.Equals(noticeEvent.SubType, "remove", StringComparison.OrdinalIgnoreCase))
                return;

            long messageId = 0;
            long likeId = 0;
            string likeText = "";
            if (!string.IsNullOrEmpty(noticeEvent.RawJson))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(noticeEvent.RawJson);
                    if (doc.RootElement.TryGetProperty("message_id", out JsonElement msgIdEl))
                        messageId = OneBotSegment.ReadLong(msgIdEl);
                    likeText = EmojiCatalog.RenderLikes(doc.RootElement);
                    if (doc.RootElement.TryGetProperty("likes", out JsonElement likesEl) && likesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement lk in likesEl.EnumerateArray())
                        {
                            long first = OneBotSegment.ReadPropLong(lk, "emoji_id");
                            if (first != 0) { likeId = first; break; }
                        }
                    }
                }
                catch { }
            }

            long targetUid = 0;
            string targetName = "";
            if (messageId != 0)
            {
                if (_store.TryGetById(messageId, out LiveMessage? lm) && lm != null)
                {
                    targetUid = lm.UserId;
                    targetName = lm.Nickname;
                }
                else
                {
                    try
                    {
                        JsonElement? je = await _client.CallActionAsync<JsonElement?>("get_msg", new { message_id = messageId });
                        if (je.HasValue && je.Value.ValueKind == JsonValueKind.Object &&
                            je.Value.TryGetProperty("sender", out JsonElement sender) && sender.ValueKind == JsonValueKind.Object)
                        {
                            targetUid = OneBotSegment.ReadPropLong(sender, "user_id");
                            targetName = OneBotSegment.ReadPropString(sender, "nickname");
                        }
                    }
                    catch { }
                }
            }

            if (targetUid == 0)
                return;
            bool isOwnMessage = targetUid == noticeEvent.SelfId;
            if (!isOwnMessage && !cfg.PerceiveOthersEmojiLike)
                return;

            DateTime lastPrompt = isOwnMessage ? _lastEmojiLikePromptTime : _lastOthersEmojiLikePromptTime;
            TimeSpan cooldown = isOwnMessage ? Cool(cfg.EmojiLikeCooldownSeconds) : Cool(cfg.OthersEmojiLikeCooldownSeconds);
            if (DateTime.Now - lastPrompt < cooldown)
                return;

            if (isOwnMessage) _lastEmojiLikePromptTime = DateTime.Now;
            else _lastOthersEmojiLikePromptTime = DateTime.Now;

            string opName = uid == 0 ? "" : await _store.GetQQUserNameAsync(uid, noticeEvent.GroupId);
            string opText = uid == 0 ? "某位用户" : (string.IsNullOrEmpty(opName) ? $"用户{uid}" : $"用户{uid}({opName})");
            string targetText = isOwnMessage ? $"我的消息(我,{noticeEvent.SelfId})" : $"用户{targetUid}({targetName})的消息";
            string likePart = likeText.Length > 0 ? $"贴了表情：{likeText}" : "贴了表情";
            string backArgs = likeId != 0
                ? $"SetEmojiRecent target={uid} targetId={noticeEvent.GroupId} emojiId={likeId}，或换个别的 emojiId"
                : $"SetEmojiRecent target={uid} targetId={noticeEvent.GroupId}，或换个别的 emojiId";

            _buffers.EmitNotice(
                "emoji_like",
                isGroup: true,
                scopeId: noticeEvent.GroupId,
                userId: uid,
                $"[System {opText} 在群 {noticeEvent.GroupId} 给{targetText}{likePart}。想回应的话可以贴回表情（{backArgs}）、说句话，也可以忽略]");
            return;
        }

        if (noticeType == "group_ban" && cfg.PerceiveGroupBan)
        {
            if (noticeEvent.SelfId == noticeEvent.UserId)
            {
                string subType = noticeEvent.SubType ?? "";
                string groupInfo = await _store.GetGroupInfoTextAsync(noticeEvent.GroupId);
                if (subType == "ban")
                    _buffers.EmitNotice("group_ban", true, noticeEvent.GroupId, noticeEvent.UserId, $"[System 你被禁言了（{groupInfo}）]");
                else if (subType == "lift_ban")
                    _buffers.EmitNotice("group_ban", true, noticeEvent.GroupId, noticeEvent.UserId, $"[System 你被解除禁言了（{groupInfo}）]");
            }
            return;
        }

        if (noticeType == "group_increase" && cfg.PerceiveGroupIncrease)
        {
            long userId = noticeEvent.UserId;
            string userName = await _store.GetQQUserNameAsync(userId, noticeEvent.GroupId);
            string userText = string.IsNullOrEmpty(userName) ? $"用户{userId}" : $"用户{userId}({userName})";
            string groupInfo = await _store.GetGroupInfoTextAsync(noticeEvent.GroupId);
            _buffers.EmitNotice("group_increase", true, noticeEvent.GroupId, userId, $"[System {userText}加入了群聊（{groupInfo}）]");
            return;
        }

        if (noticeType == "notify" && noticeEvent.SubType == "poke" && cfg.PokeDecideEnabled)
        {
            long targetId = noticeEvent is OneBotPokeEvent pe ? pe.TargetId : 0;
            long senderId = TryReadSenderId(noticeEvent.RawJson);
            bool fromSelf = senderId != 0 ? senderId == noticeEvent.SelfId : noticeEvent.UserId == noticeEvent.SelfId;
            if (fromSelf)
            {
                if (noticeEvent.GroupId == 0 && cfg.PokeEchoDropTurnEnabled && targetId != 0)
                    _buffers.TryRemoveExactPrivateLine(noticeEvent.UserId, "戳了戳 " + targetId);
                if (cfg.PokeEchoDropTurnEnabled && targetId != 0)
                    MarkOutgoingPoke(targetId);
                return;
            }

            if (targetId == 0 || targetId != noticeEvent.SelfId)
                return;

            int echoSec = cfg.PokeEchoSuppressSeconds;
            if (echoSec > 0)
            {
                lock (_pokeLock)
                {
                    _recentOutgoingPokes.RemoveAll(p => (DateTime.Now - p.Time).TotalMinutes > 2);
                    if (_recentOutgoingPokes.Any(p => (p.UserId == noticeEvent.UserId || p.UserId == targetId) &&
                                                     (DateTime.Now - p.Time).TotalSeconds <= echoSec))
                        return;
                }
            }

            int limitCount = cfg.PokeBackFloodLimitCount;
            int limitWin = cfg.PokeBackFloodWindowSeconds;
            if (limitCount > 0 && limitWin > 0)
            {
                lock (_pokeLock)
                {
                    var key = (noticeEvent.UserId, noticeEvent.GroupId);
                    if (!_pokeFlood.TryGetValue(key, out List<DateTime>? list))
                    {
                        list = [];
                        _pokeFlood[key] = list;
                    }
                    list.RemoveAll(t => (DateTime.Now - t).TotalSeconds > limitWin);
                    if (list.Count >= limitCount)
                        return;
                    list.Add(DateTime.Now);
                }
            }

            bool isGroup = noticeEvent.GroupId != 0;
            long scopeId = isGroup ? noticeEvent.GroupId : noticeEvent.UserId;
            lock (_pokeLock)
            {
                _pendingPokes[PokeSessionKey(isGroup, scopeId)] =
                    new PokeRequest(noticeEvent.UserId, noticeEvent.GroupId, isGroup, DateTime.Now);
            }

            if (DateTime.Now - _lastPokePromptTime < Cool(cfg.PokeCooldownSeconds))
                return;
            _lastPokePromptTime = DateTime.Now;

            string userName = await _store.GetQQUserNameAsync(noticeEvent.UserId, noticeEvent.GroupId);
            string userText = string.IsNullOrEmpty(userName)
                ? $"用户{noticeEvent.UserId}"
                : $"用户{noticeEvent.UserId}({userName})";
            string where = isGroup ? $"在群 {noticeEvent.GroupId} 戳了戳你" : "私聊戳了戳你";
            _buffers.EmitNotice(
                "poke",
                isGroup,
                scopeId,
                noticeEvent.UserId,
                $"[System {userText} {where}。你可以调用 PokeBack(decide=\"yes\", target={noticeEvent.UserId}) 回戳，或 decide=\"no\" 忽略]");
        }
    }

    private static TimeSpan Cool(double seconds) => TimeSpan.FromSeconds(Math.Max(1, seconds));
    private static string PokeSessionKey(bool isGroup, long scopeId) => (isGroup ? "group:" : "private:") + scopeId;

    private bool IsSelfQQ(long userId)
    {
        long botId = _store.GetBotId();
        return botId != 0 && userId == botId;
    }

    private void MarkOutgoingPoke(long userId)
    {
        lock (_pokeLock)
        {
            _recentOutgoingPokes.RemoveAll(p => (DateTime.Now - p.Time).TotalMinutes > 2);
            _recentOutgoingPokes.Add((userId, DateTime.Now));
        }
    }

    private static long TryReadSenderId(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.TryGetProperty("sender_id", out JsonElement v) && v.TryGetInt64(out long s))
                return s;
        }
        catch { }
        return 0;
    }

    private PokeRequest? TakePendingPoke(long target, out string? error)
    {
        error = null;
        List<PokeRequest> all;
        lock (_pokeLock)
        {
            DateTime now = DateTime.Now;
            foreach (string k in _pendingPokes.Where(kv => (now - kv.Value.Time) > PokeRequestTtl).Select(kv => kv.Key).ToList())
                _pendingPokes.Remove(k);
            all = _pendingPokes.Values.ToList();
        }
        if (all.Count == 0)
        {
            error = "没有待回应的戳一戳（可能已过期或已处理）";
            return null;
        }

        PokeRequest? req = null;
        if (target > 0)
        {
            req = all.Where(r => r.UserId == target).OrderByDescending(r => r.Time).FirstOrDefault();
            if (req == null)
            {
                error = $"没有来自 {target} 的待回应戳一戳（可能已过期/已处理，或该QQ没有戳过你）";
                return null;
            }
        }
        req ??= all.OrderByDescending(r => r.Time).First();
        lock (_pokeLock)
            _pendingPokes.Remove(PokeSessionKey(req.IsGroup, req.IsGroup ? req.GroupId : req.UserId));
        return req;
    }

    private void ClearPendingPoke(long target)
    {
        lock (_pokeLock)
        {
            if (target <= 0) { _pendingPokes.Clear(); return; }
            foreach (string k in _pendingPokes.Where(kv => kv.Value.UserId == target).Select(kv => kv.Key).ToList())
                _pendingPokes.Remove(k);
        }
    }

    // ==================== 输入中状态 ====================

    public void TouchListenerActivity()
    {
        Volatile.Write(ref _lastListenerActivityTicks, DateTime.UtcNow.Ticks);
    }

    public void BeginWaiter()
    {
        Interlocked.Increment(ref _activeWaiters);
        TouchListenerActivity();
    }

    public void EndWaiter()
    {
        Interlocked.Decrement(ref _activeWaiters);
        TouchListenerActivity();
    }

    public bool IsListenerActive(TimeSpan? window = null)
    {
        if (Volatile.Read(ref _activeWaiters) > 0)
            return true;
        long ticks = Volatile.Read(ref _lastListenerActivityTicks);
        if (ticks == 0)
            return false;
        TimeSpan maxAge = window ?? TimeSpan.FromSeconds(120);
        return (DateTime.UtcNow.Ticks - ticks) <= maxAge.Ticks;
    }

    public bool IsTyping(long userId)
    {
        lock (_typingLock)
            return _typingCts.ContainsKey(userId);
    }

    public List<QQEventItem> PollEvents(int maxCount = 20, bool consume = true, string kindFilter = "")
    {
        TouchListenerActivity();
        List<QQEventItem> events = _buffers.PollEvents(maxCount, consume, kindFilter);
        if (consume && !_config.AutoReply.Enabled)
        {
            foreach (QQEventItem item in events)
            {
                if (!item.IsGroup && item.Kind == "private_message" && item.UserId > 0)
                    EnsureTyping(item.UserId);
            }
        }
        return events;
    }

    private void OnBufferEventEmitted(QQEventItem item)
    {
        NotifyEventSuiteInteraction();
        if (_config.AutoReply.Enabled)
            return;
        if (!item.IsGroup && item.Kind == "private_message" && item.UserId > 0 && IsListenerActive())
            EnsureTyping(item.UserId);
    }

    /// <summary>
    /// 把这次的入站消息同步给 EventSuite：重置周期报点倒计时，同时解除它的睡眠等待。
    /// 失败只记 Debug，不让事件推送链路受影响。
    /// </summary>
    public void NotifyEventSuiteInteraction()
    {
        if (!_config.NotifyEventSuiteOnInbound || string.IsNullOrWhiteSpace(_config.EventSuiteUrl))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                using HttpResponseMessage resp = await _eventSuiteHttp.PostAsJsonAsync(
                    $"{_config.EventSuiteUrl.TrimEnd('/')}/api/invoke",
                    new { Tool = "EventControl", Args = new { action = "notify_interaction" } });
                if (!resp.IsSuccessStatusCode)
                    _logger.LogDebug("[QQSuite] 通知 EventSuite 交互失败: HTTP {Code}", (int)resp.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[QQSuite] 通知 EventSuite 交互异常");
            }
        });
    }

    public void EnsureTyping(long userId) => StartTypingCore(userId, restart: false);

    public void StartTyping(long userId) => StartTypingCore(userId, restart: true);

    private void StartTypingCore(long userId, bool restart)
    {
        if (!_config.QQEnhance.TypingIndicatorEnabled || userId <= 0)
            return;
        lock (_typingLock)
        {
            if (_typingCts.TryGetValue(userId, out CancellationTokenSource? existing))
            {
                if (!restart)
                    return;
                existing.Cancel();
                _typingCts.Remove(userId);
            }
            CancellationTokenSource cts = new();
            _typingCts[userId] = cts;
            _ = RunTypingLoopAsync(userId, cts);
        }
        _petIndicator.SetWorking(true);
    }

    public void StopTyping(long userId)
    {
        lock (_typingLock)
        {
            if (_typingCts.TryGetValue(userId, out CancellationTokenSource? existing))
            {
                existing.Cancel();
                _typingCts.Remove(userId);
            }
        }
        _petIndicator.SetWorking(false);
    }

    public void StopAllTyping()
    {
        lock (_typingLock)
        {
            foreach (CancellationTokenSource cts in _typingCts.Values)
                cts.Cancel();
            _typingCts.Clear();
        }
        _petIndicator.SetWorking(false);
    }

    private async Task RunTypingLoopAsync(long userId, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        try
        {
            if (_config.QQEnhance.TypingDelaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(_config.QQEnhance.TypingDelaySeconds), ct);
            DateTime startTime = DateTime.Now;
            while (!ct.IsCancellationRequested)
            {
                await _client.CallActionAsync<object>("set_input_status", new { user_id = userId, event_type = 1 }, ct);
                if ((DateTime.Now - startTime).TotalSeconds >= _config.QQEnhance.TypingMaxSeconds)
                    break;
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.2, _config.QQEnhance.TypingIntervalSeconds)), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning("Typing indicator 发送失败 (userId={UserId}): {Msg}", userId, ex.Message);
        }
        finally
        {
            lock (_typingLock)
            {
                if (_typingCts.TryGetValue(userId, out CancellationTokenSource? cur) && cur == cts)
                    _typingCts.Remove(userId);
            }
        }
    }

    // ==================== 统一调用与工具函数实现 ====================

    private async Task<string?> CallActionSafeAsync(string action, object? @params, string feature)
    {
        if (!_client.IsConnected)
            return $"{feature}失败：OneBot WebSocket 未连接";
        try
        {
            await _client.CallActionAsync<object>(action, @params);
            return null;
        }
        catch (TaskCanceledException)
        {
            return $"{feature}请求超时（10秒未收到响应）。操作可能已生效，请稍后用 QGetMessages 检查确认，不要重复操作";
        }
        catch (Exception ex)
        {
            return $"{feature}失败：{ex.Message}";
        }
    }

    private static long ExtractSentId(SendResult? result) =>
        result == null ? 0 : OneBotSegment.ReadLong(result.MessageId);

    private static long ExtractResId(SendResult? result) =>
        result == null ? 0 : OneBotSegment.ReadLong(result.ResId);

    public string GetEmotesRoot()
    {
        string configured = _config.QChat.EmotesDir;
        if (Path.IsPathRooted(configured))
        {
            if (Directory.Exists(configured))
                return configured;
        }

        string? elviHome = ElviLayout.FindElviHome();
        if (elviHome != null)
        {
            string role = ElviLayout.FindRole(_baseDir);
            string sub = string.IsNullOrWhiteSpace(role) ? "Default" : role;
            string? runtimeRoleEmotes = ElviLayout.ResolveRuntimePath(elviHome, "Emotes", sub);
            if (!string.IsNullOrEmpty(runtimeRoleEmotes) && Directory.Exists(runtimeRoleEmotes) &&
                Directory.EnumerateFileSystemEntries(runtimeRoleEmotes).Any())
                return runtimeRoleEmotes;
        }

        string primary = Path.IsPathRooted(configured) ? configured : Path.GetFullPath(Path.Combine(_baseDir, configured));
        if (Directory.Exists(primary) && Directory.EnumerateFileSystemEntries(primary).Any())
            return primary;

        if (!Path.IsPathRooted(configured))
        {
            string? dir = _baseDir;
            for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
            {
                string candidate = Path.GetFullPath(Path.Combine(dir, configured));
                if (Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any())
                    return candidate;
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        return primary;
    }

    public List<string> ListEmotesSummary()
    {
        string emoteBase = GetEmotesRoot();
        List<string> lines = [];
        if (!Directory.Exists(emoteBase))
            return lines;

        string[] cats = Directory.GetDirectories(emoteBase).Select(Path.GetFileName).OfType<string>().ToArray();
        string[] files = Directory.GetFiles(emoteBase).Select(Path.GetFileNameWithoutExtension).OfType<string>().ToArray();
        if (cats.Length > 0) lines.Add($"分类(随机抽图): {string.Join(", ", cats)}");
        if (files.Length > 0) lines.Add($"独立表情: {string.Join(", ", files)}");
        return lines;
    }

    // ---------- QChat 基础功能（无语音） ----------

    public async Task<string> QChatAsync(string type, long targetId, string message, bool trackOwnerOutbound = true)
    {
        if (targetId <= 0) return "targetId 必须为有效的群号或 QQ 号";
        if (targetId == _store.GetBotId()) return "不允许将消息发送给自己";
        string text = (message ?? "").Trim();
        if (string.IsNullOrEmpty(text)) return "消息内容不能为空";
        var (allowed, correction) = _filter.ValidateOutbound(text);
        if (!allowed) return correction!;
        if (!_client.IsConnected) return "OneBot WebSocket 未连接";

        bool isGroup = await _store.DetectIsGroupAsync(targetId, type);
        try
        {
            SendResult? sent;
            if (isGroup)
            {
                _buffers.OnAIGroupActivity(targetId);
                sent = await _client.SendGroupMessage(targetId, text);
            }
            else
            {
                sent = await _client.SendPrivateMessage(targetId, text);
            }
            long mid = ExtractSentId(sent);
            if (mid != 0)
                _store.RecordSentMessage(mid, isGroup ? targetId : 0, isGroup ? 0 : targetId, text);
            if (!isGroup)
            {
                _pipeline.Ingest("assistant", text);
                if (trackOwnerOutbound)
                    MarkOwnerOutboundIfTarget(false, targetId);
            }
            return $"已发送{(isGroup ? "群聊" : "私聊")}消息到 {targetId}" + (mid != 0 ? $" [消息ID:{mid}]" : "");
        }
        catch (Exception ex)
        {
            return $"[QQ消息发送失败] {ex.Message}";
        }
        finally
        {
            if (!isGroup)
                StopTyping(targetId);
        }
    }

    public async Task<string> QChatBatchAsync(string type, long targetId, IReadOnlyList<string> messages, int delayMs = 350)
    {
        if (targetId <= 0) return "targetId 必须为有效的群号或 QQ 号";
        if (targetId == _store.GetBotId()) return "不允许将消息发送给自己";
        List<string> items = messages
            .Select(m => (m ?? "").Trim())
            .Where(m => !string.IsNullOrEmpty(m))
            .ToList();
        if (items.Count == 0) return "messages 不能为空";
        if (!_client.IsConnected) return "OneBot WebSocket 未连接";

        int waitMs = Math.Clamp(delayMs, 0, 3000);
        int ok = 0;
        List<string> details = [];
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0 && waitMs > 0)
                await Task.Delay(waitMs);
            string res = await QChatAsync(type, targetId, items[i]);
            if (res.StartsWith("已发送", StringComparison.Ordinal))
                ok++;
            int idStart = res.IndexOf("[消息ID:", StringComparison.Ordinal);
            string tag = idStart >= 0 ? res[idStart..] : res;
            details.Add($"#{i + 1} {tag}");
        }
        return $"批量发送完成 {ok}/{items.Count} 条 -> {targetId}: {string.Join(" | ", details)}";
    }

    public object GetEmoteLruSnapshot(int limit = 30) => _emoteLru.BuildRecentSnapshot(GetEmotesRoot(), limit);

    /// <summary>跨子目录按情绪关键词模糊匹配表情文件（跳过 temp/ 与 preview_ 杂项），返回全部命中候选。</summary>
    public static List<string> FindEmoteFuzzyCandidates(string emoteBase, string query)
    {
        if (string.IsNullOrWhiteSpace(emoteBase) || !Directory.Exists(emoteBase))
            return [];
        string q = (query ?? "").Trim();
        if (q.Length == 0 || q.Contains('/') || q.Contains('\\') || q.Contains(':'))
            return [];

        try
        {
            return EmoteLruStore.ListAvailableEmotes(emoteBase)
                .Where(path => Path.GetFileNameWithoutExtension(path).Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>跨子目录按情绪关键词模糊匹配表情文件（跳过 temp/ 与 preview_ 杂项），命中则随机返回一张。</summary>
    public static string? FindEmoteFuzzy(string emoteBase, string query)
    {
        List<string> matches = FindEmoteFuzzyCandidates(emoteBase, query);
        return matches.Count > 0 ? matches[Random.Shared.Next(matches.Count)] : null;
    }

    public async Task<string> QImageAsync(string type, long targetId, string image)
    {
        image = (image ?? "").Trim();
        if (string.IsNullOrEmpty(image)) return "image 不能为空";
        if (targetId <= 0) return "targetId 不能为 0";
        if (targetId == _store.GetBotId()) return "不允许将消息发送给自己";
        if (!_client.IsConnected) return "OneBot WebSocket 未连接";

        string emoteBase = GetEmotesRoot();
        string emotePath = Path.Combine(emoteBase, image).Replace('\\', '/');

        if (image.Equals("random", StringComparison.OrdinalIgnoreCase) || image.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            List<string> allCandidates = EmoteLruStore.ListAvailableEmotes(emoteBase);
            if (allCandidates.Count > 0)
                image = _emoteLru.PickWithLru(emoteBase, allCandidates);
        }
        else if (Directory.Exists(emotePath))
        {
            List<string> files = EmoteLruStore.ListAvailableEmotes(emoteBase, emotePath);
            if (files.Count > 0)
                image = _emoteLru.PickWithLru(emoteBase, files);
        }
        else if (File.Exists(emotePath))
        {
            image = emotePath;
        }
        else
        {
            string[] extensions = [".png", ".jpg", ".jpeg", ".gif"];
            string? foundFile = extensions.Select(ext => emotePath + ext).FirstOrDefault(File.Exists);
            if (foundFile == null && !image.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                List<string> fuzzyMatches = FindEmoteFuzzyCandidates(emoteBase, image);
                if (fuzzyMatches.Count > 0)
                    foundFile = _emoteLru.PickWithLru(emoteBase, fuzzyMatches);
            }
            if (foundFile != null)
                image = foundFile;
        }

        if (!image.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !File.Exists(image))
            return $"图片不存在：{image}";

        string sentLocalPath = image;
        image = image.Replace('\\', '/');
        bool isGroup = await _store.DetectIsGroupAsync(targetId, type);
        string cq = $"[CQ:image,file={image}]";
        try
        {
            SendResult? sent;
            if (isGroup)
            {
                _buffers.OnAIGroupActivity(targetId);
                sent = await _client.SendGroupMessage(targetId, cq);
            }
            else
            {
                sent = await _client.SendPrivateMessage(targetId, cq);
            }
            long mid = ExtractSentId(sent);
            if (!sentLocalPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                _emoteLru.RecordSent(emoteBase, sentLocalPath);
            if (mid != 0)
                _store.RecordSentMessage(mid, isGroup ? targetId : 0, isGroup ? 0 : targetId, "[图片]");
            if (!isGroup)
                MarkOwnerOutboundIfTarget(false, targetId);
            return $"已发送图片到{(isGroup ? "群" : "私聊")} {targetId}" + (mid != 0 ? $" [消息ID:{mid}]" : "");
        }
        catch (Exception ex)
        {
            return $"[QQ图片发送失败] {ex.Message}";
        }
        finally
        {
            if (!isGroup)
                StopTyping(targetId);
        }
    }

    public async Task<string> QFileAsync(string type, long targetId, string file)
    {
        file = (file ?? "").Trim();
        if (string.IsNullOrEmpty(file)) return "file 不能为空";
        if (targetId <= 0) return "targetId 不能为 0";
        if (targetId == _store.GetBotId()) return "不允许将消息发送给自己";
        if (!_client.IsConnected) return "OneBot WebSocket 未连接";

        file = file.Replace('\\', '/');
        string fileName = Path.GetFileName(file);
        bool isGroup = await _store.DetectIsGroupAsync(targetId, type);
        try
        {
            if (isGroup)
            {
                _buffers.OnAIGroupActivity(targetId);
                await _client.UploadGroupFile(targetId, file, fileName);
            }
            else
            {
                await _client.UploadPrivateFile(targetId, file, fileName);
            }
            return $"已上传文件 {fileName} 到{(isGroup ? "群" : "私聊")} {targetId}";
        }
        catch (Exception ex)
        {
            return $"[QQ文件发送失败] {ex.Message}";
        }
        finally
        {
            if (!isGroup)
                StopTyping(targetId);
        }
    }

    public async Task<string> QForwardAsync(string id)
    {
        if (!_client.IsConnected) return "OneBot WebSocket 未连接";
        List<OneBotForwardMessage>? messages = await _client.GetForwardMessage(id);
        if (messages == null || messages.Count == 0)
            return $"转发消息 {id} 为空或获取失败。";
        return OneBotSegment.FormatForwardList(id, messages);
    }

    public async Task<string> QGroupHistoryAsync(long groupId, int count = 20)
    {
        if (!_client.IsConnected) return "OneBot WebSocket 未连接";
        List<OneBotMessageEvent>? messages = await _client.GetGroupMsgHistory(groupId, null, Math.Clamp(count, 1, 50));
        if (messages == null || messages.Count == 0)
            return $"群 {groupId} 没有历史消息或获取失败。";

        StringBuilder sb = new();
        sb.AppendLine($"群 {groupId} 的最近 {messages.Count} 条消息：");
        foreach (OneBotMessageEvent msg in messages)
        {
            string speaker = msg.GetSpeakerTag();
            string content = await msg.GetReadableMessage(_client);
            DateTime time = DateTimeOffset.FromUnixTimeSeconds(msg.Time).LocalDateTime;
            sb.AppendLine($"[{time:HH:mm:ss}] {speaker}:{content}");
        }
        return sb.ToString().TrimEnd();
    }

    // ---------- QQEnhance 全部增强功能 ----------

    public async Task<string> SetEmojiRecentAsync(
        string target = "", int emojiId = 201, int index = 1, long messageId = 0,
        long targetId = 0, string messageType = "", bool list = false)
    {
        if (!_config.QQEnhance.EmojiReactEnabled) return "贴表情功能已禁用";
        if (emojiId == 0)
            return "QQ表情ID对照（选一个重新调用 SetEmojiRecent 并带上该 emojiId）：" + EmojiCatalog.EmojiIdTable;

        index = Math.Clamp(index, 1, 20);
        if (list)
            return await _store.BuildCandidateListAsync(target, targetId, messageType);

        long mid;
        if (messageId != 0)
        {
            if (_store.TryGetById(messageId, out LiveMessage? k) && k != null)
            {
                if (k.GroupId == 0) return "QQ私聊不支持贴表情回应，可用文字/戳一戳回应";
                if (k.IsRecalled) return $"[消息ID:{messageId}]已被撤回，不能贴表情，请选其他消息";
            }
            mid = messageId;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(target) && targetId != 0 &&
                !await _store.DetectIsGroupAsync(targetId, messageType))
                target = targetId.ToString();
            if (string.IsNullOrWhiteSpace(target))
                return "请传 target（QQ号或昵称）或 messageId（真实消息ID）";
            var (msg, error) = await _store.ResolveByIndexAsync(target, targetId, messageType, index);
            if (msg == null) return error!;
            if (msg.GroupId == 0) return "QQ私聊不支持贴表情回应，可用文字/戳一戳回应";
            if (msg.IsRecalled) return $"第 {index} 条 [消息ID:{msg.MessageId}]已被撤回，不能贴表情，请选其他序号或重新 list=true";
            mid = msg.MessageId;
        }

        if (_store.TryGetById(mid, out LiveMessage? known) && known != null && known.IsSelf && target is not ("我" or "自己"))
            return "这条消息是你自己发的，不建议给自己的消息贴表情，已跳过。请选别人发的消息";

        string? err = await CallActionSafeAsync("set_msg_emoji_like", new { message_id = mid, emoji_id = emojiId.ToString(), set = true }, "贴表情");
        return err ?? $"已给 [消息ID:{mid}] 贴表情 {EmojiCatalog.DescribeEmojiId(emojiId)}";
    }

    public async Task<string> SendQQLikesAsync(long qq, int times = 50)
    {
        if (!_config.QQEnhance.SendLikesEnabled) return "点赞功能已禁用";
        if (!_client.IsConnected) return "点赞失败：QQ客户端不可用";
        if (qq <= 0) return "请传有效的 QQ 号";

        times = Math.Clamp(times, 1, 50);
        List<int> chunks = [];
        for (int i = 0; i < times / 10; i++) chunks.Add(10);
        if (times % 10 > 0) chunks.Add(times % 10);

        int count = 0;
        foreach (int chunk in chunks)
        {
            string? err = await CallActionSafeAsync("send_like", new { user_id = qq, times = chunk }, "点赞");
            if (err != null)
                return $"{err}（已成功 {count} 个赞。若提示\"今日同一好友点赞数已达上限\"说明今天已点满，明天再来；不要重复尝试）";
            count += chunk;
        }
        return _config.QQEnhance.LikeConfirmEnabled
            ? $"点赞成功，给 {qq} 点了 {count} 个赞"
            : $"已给 {qq} 点赞 {count} 次";
    }

    public async Task<string> DeleteMsgRecentAsync(
        long targetId = 0, string target = "我", string messageType = "",
        int index = 1, long messageId = 0, bool list = false)
    {
        if (!_config.QQEnhance.DeleteMsgEnabled) return "撤回功能已禁用";
        index = Math.Clamp(index, 1, 20);

        if (messageId != 0)
        {
            if (_store.TryGetById(messageId, out LiveMessage? byId) && byId != null)
            {
                if (byId.IsRecalled)
                    return $"[消息ID:{messageId}]已经是撤回状态（列表中标注【已撤回】），无需再撤，也不要再对它贴表情/引用";
                if (!byId.IsSelf && byId.GroupId == 0)
                    return "私聊无法撤回对方的消息（平台限制），只能撤回自己发的";
            }
            return await RecallByIdAsync(messageId);
        }

        if (list)
            return await _store.BuildCandidateListAsync(target, targetId, messageType);

        var (msg, error) = await _store.ResolveByIndexAsync(target, targetId, messageType, index);
        if (msg == null) return error!;
        if (msg.IsRecalled)
            return $"第 {index} 条 [消息ID:{msg.MessageId}]已经是撤回状态（列表中标注【已撤回】），无需再撤。要撤别的请用快照内其他序号，或重新 list=true 看最新候选";
        if (!msg.IsSelf && msg.GroupId == 0)
            return "私聊无法撤回对方的消息（平台限制），只能撤回自己发的";

        return await RecallByIdAsync(msg.MessageId);
    }

    private async Task<string> RecallByIdAsync(long mid)
    {
        _store.TryGetById(mid, out LiveMessage? known);
        string preview = known != null
            ? $" {(known.IsSelf ? _store.SelfName : known.Nickname)}: {OneBotSegment.FoldText(known.Raw)}"
            : "";

        string? err = await CallActionSafeAsync("delete_msg", new { message_id = mid }, "撤回");
        if (err != null)
            return err + "（RetCode 1200 常见原因：消息超过约2分钟撤回时限、非管理员撤回他人消息、目标是卡片/合并转发类消息、或协议端内存中已丢失该消息记录）";

        _store.MarkRecalled(mid);
        return $"撤回请求已被协议端接受 [消息ID:{mid}]{preview}";
    }

    public async Task<string> GroupBanAsync(long groupId, long userId, int duration = 600)
    {
        if (!_config.QQEnhance.GroupBanEnabled) return "禁言功能已禁用";
        if (groupId <= 0 || userId <= 0) return "groupId 与 userId 必须有效";
        string? err = await CallActionSafeAsync("set_group_ban", new { group_id = groupId, user_id = userId, duration }, "禁言");
        return err ?? (duration == 0 ? $"已解除群 {groupId} 成员 {userId} 禁言" : $"已禁言群 {groupId} 成员 {userId} {duration} 秒");
    }

    public async Task<string> PokeGroupMemberAsync(long groupId, long userId)
    {
        if (!_config.QQEnhance.PokeEnabled) return "戳一戳功能已禁用";
        if (groupId <= 0) return "请传有效的群号";
        if (userId <= 0) return "请传有效的 QQ 号";
        string? err = await CallActionSafeAsync("group_poke", new { group_id = groupId, user_id = userId }, "戳一戳");
        if (err != null) return err;
        MarkOutgoingPoke(userId);
        return $"已在群 {groupId} 戳了戳 {userId}";
    }

    public async Task<string> PokePrivateMemberAsync(long userId)
    {
        if (!_config.QQEnhance.PokeEnabled) return "戳一戳功能已禁用";
        if (userId <= 0) return "请传有效的 QQ 号";
        string? err = await CallActionSafeAsync("friend_poke", new { user_id = userId }, "私聊戳一戳");
        if (err != null) return err;
        StopTyping(userId);
        MarkOutgoingPoke(userId);
        return $"已私聊戳了戳 {userId}";
    }

    public async Task<string> PokeBackAsync(string decide = "yes", long target = 0)
    {
        if (!_config.QQEnhance.PokeDecideEnabled || !_config.QQEnhance.PokeEnabled)
            return "戳回功能已禁用";

        if (!string.Equals(decide, "yes", StringComparison.OrdinalIgnoreCase))
        {
            ClearPendingPoke(target);
            return "已忽略本次戳一戳";
        }

        PokeRequest? req = TakePendingPoke(target, out string? takeErr);
        if (req == null) return takeErr!;
        if (IsSelfQQ(req.UserId))
            return "这条戳是你自己发起的（自戳），不需要回戳";

        string? err = req.IsGroup
            ? await CallActionSafeAsync("group_poke", new { group_id = req.GroupId, user_id = req.UserId }, "戳一戳")
            : await CallActionSafeAsync("friend_poke", new { user_id = req.UserId }, "私聊戳一戳");
        if (err != null) return err;

        if (!req.IsGroup)
            StopTyping(req.UserId);
        MarkOutgoingPoke(req.UserId);
        return req.IsGroup
            ? $"已在群 {req.GroupId} 回戳了 {req.UserId}"
            : $"已私聊回戳了 {req.UserId}";
    }

    public async Task<string> ReplyRecentAsync(
        string message, string target = "", int index = 1, long replyToId = 0,
        long targetId = 0, string messageType = "", bool list = false)
    {
        if (!_config.QQEnhance.ReplyEnabled) return "引用回复功能已禁用";
        index = Math.Clamp(index, 1, 20);
        if (list)
            return await _store.BuildCandidateListAsync(target, targetId, messageType);
        if (string.IsNullOrEmpty(message))
            return "回复内容 message 不能为空";
        var (allowed, correction) = _filter.ValidateOutbound(message);
        if (!allowed) return correction!;

        long mid; bool isGroup; long scopeId;
        if (replyToId != 0)
        {
            mid = replyToId;
            scopeId = targetId;
            if (scopeId != 0)
            {
                isGroup = await _store.DetectIsGroupAsync(scopeId, messageType);
            }
            else if (_store.TryGetById(replyToId, out LiveMessage? known) && known != null)
            {
                isGroup = known.GroupId != 0;
                scopeId = isGroup ? known.GroupId : known.PeerId;
            }
            else
            {
                return "该消息ID不在缓存中，无法推断会话。请显式传 targetId（群号或对方QQ）与 messageType";
            }

            if (_store.TryGetById(replyToId, out LiveMessage? knownMsg) && knownMsg != null && knownMsg.IsRecalled)
                return $"[消息ID:{replyToId}]已被撤回，无法引用，请选择其他消息";
        }
        else
        {
            if (string.IsNullOrWhiteSpace(target) && targetId != 0 &&
                !await _store.DetectIsGroupAsync(targetId, messageType))
                target = targetId.ToString();
            if (string.IsNullOrWhiteSpace(target))
                return "请传 target（QQ号或昵称）或 replyToId（真实消息ID）";

            var (msg, error) = await _store.ResolveByIndexAsync(target, targetId, messageType, index);
            if (msg == null) return error!;
            if (msg.IsRecalled) return $"第 {index} 条 [消息ID:{msg.MessageId}]已被撤回，不能引用，请选其他序号或重新 list=true";
            mid = msg.MessageId;
            isGroup = msg.GroupId != 0;
            scopeId = isGroup ? msg.GroupId : msg.PeerId;
        }

        if (!_client.IsConnected) return "引用回复失败：QQ客户端不可用";
        object[] msgArr =
        [
            new { type = "reply", data = new { id = mid.ToString() } },
            new { type = "text", data = new { text = message } }
        ];
        try
        {
            SendResult? sent = isGroup
                ? await _client.CallActionAsync<SendResult>("send_group_msg", new { group_id = scopeId, message = msgArr })
                : await _client.CallActionAsync<SendResult>("send_private_msg", new { user_id = scopeId, message = msgArr });
            long sentId = ExtractSentId(sent);
            if (sentId != 0)
                _store.RecordSentMessage(sentId, isGroup ? scopeId : 0, isGroup ? 0 : scopeId, message);
            return $"引用回复发送成功（target={(isGroup ? "群" : "私聊")} {scopeId}, replyTo={mid}{(sentId != 0 ? $", sentId={sentId}" : "")}）";
        }
        catch (TaskCanceledException)
        {
            return "引用回复请求超时（10秒），可能已发送成功，请用 QGetMessages 确认，不要重复发送";
        }
        catch (Exception ex)
        {
            return $"引用回复失败：{ex.Message}";
        }
        finally
        {
            if (!isGroup)
                StopTyping(scopeId);
        }
    }

    private async Task<(bool ok, string text)> SendForwardCoreAsync(bool isGroup, long scopeId, List<object> nodes)
    {
        try
        {
            SendResult? sent = isGroup
                ? await _client.CallActionAsync<SendResult>("send_group_forward_msg", new { group_id = scopeId, messages = nodes })
                : await _client.CallActionAsync<SendResult>("send_private_forward_msg", new { user_id = scopeId, messages = nodes });
            long sentId = ExtractSentId(sent);
            long resId = ExtractResId(sent);
            if (sentId != 0)
                _store.RecordSentMessage(sentId, isGroup ? scopeId : 0, isGroup ? 0 : scopeId,
                    resId != 0 ? $"[CQ:forward,id={resId}]" : "[合并转发]");
            return (true, $"合并转发发送成功（{nodes.Count} 个节点{(resId != 0 ? $"，res_id={resId}" : "")}）");
        }
        catch (TaskCanceledException)
        {
            return (false, "合并转发请求超时（10秒），可能已发送成功，请稍后确认，不要重复发送");
        }
        catch (Exception ex)
        {
            return (false, $"合并转发失败：{ex.Message}");
        }
        finally
        {
            if (!isGroup)
                StopTyping(scopeId);
        }
    }

    public async Task<string> ForwardRecentAsync(long targetId, int count = 5, string messageType = "")
    {
        if (targetId == 0) return "targetId 不能为 0";

        bool isGroup = await _store.DetectIsGroupAsync(targetId, messageType);
        count = Math.Clamp(count, 1, 50);
        await _store.BackfillHistoryAsync(isGroup ? targetId : 0, isGroup ? 0 : targetId, count);

        List<LiveMessage> matches = _store.AllMessages
            .Where(m => isGroup ? m.GroupId == targetId : (m.GroupId == 0 && m.PeerId == targetId))
            .Where(_store.NotRecalled)
            .OrderByDescending(m => m.Time).ThenByDescending(m => m.Seq)
            .Take(count)
            .OrderBy(m => m.Time).ThenBy(m => m.Seq)
            .ToList();

        if (matches.Count == 0)
            return $"{(isGroup ? $"群 {targetId}" : $"与 {targetId} 的私聊")}暂无可转发的消息记录";

        if (matches.Any(m => m.IsSelf) && _client.IsConnected)
            await _store.FetchBotNicknameAsync(_client);

        List<object> nodes = matches.Select(m =>
        {
            string nick = m.IsSelf ? _store.SelfName : (string.IsNullOrEmpty(m.Nickname) ? m.UserId.ToString() : m.Nickname);
            if (m.IdNodeOnly && !m.IsRecalled)
                return (object)new { type = "node", data = new { id = m.MessageId.ToString(), nickname = nick, uin = m.UserId.ToString(), content = m.Raw } };
            return (object)new { type = "node", data = new { name = nick, nickname = nick, uin = m.UserId.ToString(), content = string.IsNullOrEmpty(m.FullRaw) ? m.Raw : m.FullRaw } };
        }).ToList();

        var (_, text) = await SendForwardCoreAsync(isGroup, targetId, nodes);
        return text;
    }

    public async Task<string> SendForwardByIdAsync(long targetId, long forwardId, string messageType = "")
    {
        if (!_config.QQEnhance.ForwardEnabled) return "合并转发功能已禁用";
        if (targetId == 0) return "targetId 不能为 0";
        List<object> nodes = [new { type = "node", data = new { id = forwardId.ToString(), nickname = "QQ用户", content = "" } }];
        var (_, text) = await SendForwardCoreAsync(await _store.DetectIsGroupAsync(targetId, messageType), targetId, nodes);
        return text;
    }

    public async Task<string> SendForwardNewAsync(long targetId, string nodesJson, string messageType = "")
    {
        if (!_config.QQEnhance.ForwardEnabled) return "合并转发功能已禁用";
        if (targetId == 0) return "targetId 不能为 0";
        try
        {
            string json = (nodesJson ?? "").Trim();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return "nodesJson 必须为 JSON 数组";
            }
            catch (JsonException)
            {
                string? repaired = RepairJsonArray(json);
                if (repaired == null)
                    return "nodesJson 不是合法 JSON 数组（检查是否漏了收尾括号或引号未闭合）";
                json = repaired;
            }

            using JsonDocument doc2 = JsonDocument.Parse(json);
            List<object> nodes = [];
            List<long> missingIds = [];
            foreach (JsonElement node in doc2.RootElement.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object)
                    return "每个节点必须是 JSON 对象";

                bool hasId = node.TryGetProperty("id", out JsonElement idElem) &&
                             (idElem.ValueKind == JsonValueKind.Number ||
                              (idElem.ValueKind == JsonValueKind.String && long.TryParse(idElem.GetString(), out _)));
                if (hasId)
                {
                    long id = idElem.ValueKind == JsonValueKind.Number ? idElem.GetInt64() : long.Parse(idElem.GetString()!);
                    if (!_store.TryGetById(id, out LiveMessage? idMsg) || idMsg == null)
                    {
                        missingIds.Add(id);
                        continue;
                    }
                    string idNick = idMsg.IsSelf ? _store.SelfName : (string.IsNullOrEmpty(idMsg.Nickname) ? idMsg.UserId.ToString() : idMsg.Nickname);
                    nodes.Add(new { type = "node", data = new { id = id.ToString(), nickname = idNick, uin = idMsg.UserId.ToString(), content = idMsg.Raw } });
                }
                else
                {
                    string name = node.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                    long uin = node.TryGetProperty("uin", out JsonElement u) && u.ValueKind == JsonValueKind.Number ? u.GetInt64()
                        : (node.TryGetProperty("uin", out JsonElement u2) && u2.ValueKind == JsonValueKind.String && long.TryParse(u2.GetString(), out long u3) ? u3 : 0);
                    string content = node.TryGetProperty("content", out JsonElement c) ? c.GetString() ?? "" : "";
                    nodes.Add(new { type = "node", data = new { name, nickname = name, uin = uin.ToString(), content } });
                }
            }

            if (missingIds.Count > 0)
            {
                string miss = string.Join(",", missingIds.Take(5));
                return $"警告：{missingIds.Count} 个 id 节点不在消息缓存中（{miss}）。请先用 QGetMessages 取真实 ID，或改用 name/uin/content 自定义内容格式";
            }
            if (nodes.Count == 0)
                return "节点列表为空";

            var (_, text) = await SendForwardCoreAsync(await _store.DetectIsGroupAsync(targetId, messageType), targetId, nodes);
            return text;
        }
        catch (Exception ex)
        {
            return $"合并转发失败：{ex.Message}";
        }
    }

    public static string? RepairJsonArray(string json)
    {
        string s = json.Trim();
        if (string.IsNullOrEmpty(s) || s[0] != '[')
            return null;

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; break;
                case '[':
                case '{': depth++; break;
                case ']':
                case '}': depth--; break;
            }
        }
        if (inString || depth != 1)
            return null;

        string candidate = s + "]";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(candidate);
            return doc.RootElement.ValueKind == JsonValueKind.Array ? candidate : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<string> SendShareCardAsync(
        string url, long targetId, string? title = null, string? desc = null, string? preview = null, string messageType = "")
    {
        if (!_config.QQEnhance.ShareCardEnabled) return "通用分享卡功能已禁用";
        string link = (url ?? "").Trim();
        if (!Regex.IsMatch(link, @"^https?://"))
            return "请传以 http/https 开头的链接";
        if (targetId <= 0) return "targetId 不能为 0";
        if (!_client.IsConnected) return "分享卡发送失败：QQ客户端不可用";

        bool? sentAsGroup = null;
        try
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(desc) || string.IsNullOrWhiteSpace(preview))
            {
                var (ot, od, oi) = await _cards.FetchLinkMetaAsync(link);
                if (string.IsNullOrWhiteSpace(title)) title = ot;
                if (string.IsNullOrWhiteSpace(desc)) desc = od;
                if (string.IsNullOrWhiteSpace(preview)) preview = oi;
            }

            string host = Uri.TryCreate(link, UriKind.Absolute, out Uri? u) ? u.Host : link;
            string t = string.IsNullOrWhiteSpace(title) ? host : title!;

            string? cardJson = null;
            foreach (string signUrl in new[]
                     {
                         _config.QQEnhance.MusicSignUrl?.Trim() ?? "",
                         _config.QQEnhance.MusicSignFallbackUrl?.Trim() ?? ""
                     })
            {
                if (signUrl.Length == 0) continue;
                cardJson = await CardServices.SignNcmCardAsync(signUrl, link, t, desc ?? "", preview ?? "", "", platformType: "link");
                if (cardJson != null) break;
            }
            if (cardJson == null)
                return "分享卡签名失败（第三方签名服务不可用），未发送";

            bool isGroup = await _store.DetectIsGroupAsync(targetId, messageType);
            sentAsGroup = isGroup;
            object message = new object[] { new { type = "json", data = new { data = cardJson } } };
            object sendParams = isGroup ? new { group_id = targetId, message } : new { user_id = targetId, message };
            SendResult? sent = await _client.CallActionAsync<SendResult>("send_msg", sendParams);
            long sentId = ExtractSentId(sent);
            if (sentId != 0)
                _store.RecordSentMessage(sentId, isGroup ? targetId : 0, isGroup ? 0 : targetId, $"[分享卡 {host}]");
            return $"分享卡已发送 ({t} -> {host})";
        }
        catch (TaskCanceledException)
        {
            return "分享卡发送超时（10秒未收到协议端响应）。卡片可能已发出，请先用 QGetMessages 确认，不要重复发送";
        }
        catch (Exception ex)
        {
            return $"分享卡发送失败：{ex.Message}";
        }
        finally
        {
            if (sentAsGroup == false)
                StopTyping(targetId);
        }
    }

    public async Task<string> SendMusicCardAsync(
        long targetId, string type = "", string platform = "search", string musicId = "", string style = "")
    {
        if (!_config.QQEnhance.MusicCardEnabled) return "音乐卡片功能已禁用";
        if (targetId <= 0) return "targetId 不能为 0";
        if (string.IsNullOrWhiteSpace(musicId)) return "请传 musicId（歌名关键词或平台音乐 ID / BV 号）";
        if (!_client.IsConnected) return "音乐卡片发送失败：QQ客户端不可用";

        string rawPlatform = platform.Trim().ToLowerInvariant();
        string pf = rawPlatform switch
        {
            "qq" or "qq音乐" or "qqmusic" => "qq",
            "kugou" or "酷狗" => "kugou",
            "kuwo" or "酷我" => "kuwo",
            "migu" or "咪咕" => "migu",
            "bilibili" or "b站" or "哔哩哔哩" or "bili" or "bv" => "bilibili",
            _ => long.TryParse(musicId.Trim(), out _) ? "163" : "search"
        };
        bool ncmFamily = pf is "search" or "163";

        bool styleExplicit = !string.IsNullOrWhiteSpace(style);
        string cfgStyle = (styleExplicit ? style : _config.QQEnhance.MusicCardStyle).Trim().ToLowerInvariant();
        if (cfgStyle is not ("163" or "custom" or "record")) cfgStyle = "163";

        bool isGroup = await _store.DetectIsGroupAsync(targetId, type);

        if (pf == "bilibili")
        {
            if (!_config.QQEnhance.BiliCardEnabled) return "B站卡片功能已禁用";
            return await SendBiliCardAsync(targetId, isGroup, musicId.Trim());
        }

        long ncmId = 0;
        string songTitle = "", songArtist = "", songCover = "", playUrl = "", otherJumpUrl = "";
        bool resolved = false;

        if (pf == "search")
        {
            ncmId = await _cards.SearchNetEaseIdAsync(musicId);
            if (ncmId == 0)
                return $"未找到歌曲：{musicId}。可换个更短的关键词重试";
        }
        else if (pf == "163")
        {
            _ = long.TryParse(musicId.Trim(), out ncmId);
        }

        if (ncmFamily && ncmId != 0)
        {
            (songTitle, songArtist, songCover) = await CardServices.GetNcmSongDetailAsync(ncmId);
            string? directUrl = await CardServices.ResolveNcmUrlAsync(ncmId);
            playUrl = !string.IsNullOrEmpty(directUrl) && await CardServices.IsPlayableAudioAsync(directUrl)
                ? directUrl
                : CardServices.NeteaseOuterUrl(ncmId);
            resolved = true;
        }
        else if (!ncmFamily)
        {
            (songTitle, songArtist, songCover, otherJumpUrl, playUrl) = await _cards.ResolveOtherPlatformInfoAsync(pf, musicId.Trim());
        }

        async Task<bool> ResolveSongAsync()
        {
            if (resolved) return ncmId != 0;
            resolved = true;
            if (ncmId == 0) ncmId = await _cards.ResolveNcmIdAsync(pf, musicId);
            if (ncmId == 0) return false;
            (songTitle, songArtist, songCover) = await CardServices.GetNcmSongDetailAsync(ncmId);
            string? direct = await CardServices.ResolveNcmUrlAsync(ncmId);
            playUrl = !string.IsNullOrEmpty(direct) && await CardServices.IsPlayableAudioAsync(direct)
                ? direct
                : CardServices.NeteaseOuterUrl(ncmId);
            return true;
        }

        object BuildCustomCard() => new object[]
        {
            new
            {
                type = "music",
                data = new
                {
                    type = "custom",
                    url = ncmId != 0 ? $"https://music.163.com/song?id={ncmId}"
                        : (otherJumpUrl.Length > 0 ? otherJumpUrl : musicId),
                    audio = playUrl,
                    title = songTitle,
                    content = songArtist,
                    singer = songArtist,
                    image = songCover
                }
            }
        };

        object BuildRecord() => new object[] { new { type = "record", data = new { file = playUrl } } };

        string? templateCard = null;
        bool templateTried = false;
        async Task<string?> GetTemplateAsync()
        {
            if (templateTried) return templateCard;
            templateTried = true;
            string signUrl = _config.QQEnhance.MusicSignUrl?.Trim() ?? "";
            if (signUrl.Length == 0 && _config.QQEnhance.MusicSignAutoFallback)
                signUrl = _config.QQEnhance.MusicSignFallbackUrl?.Trim() ?? "";
            if (signUrl.Length == 0 || ncmId == 0) return null;
            try { templateCard = await CardServices.SignNcmCardAsync(signUrl, ncmId.ToString(), songTitle, songArtist, songCover, playUrl); }
            catch { templateCard = null; }
            return templateCard;
        }

        async Task<object?> TryArkAsync(string platformType, string cardId)
        {
            if (!_config.QQEnhance.MusicArkEnabled || string.IsNullOrWhiteSpace(_config.QQEnhance.MusicArkToken))
                return null;
            if (styleExplicit || _cards.ArkBroken)
                return null;
            string arkUrl = _config.QQEnhance.MusicArkUrl?.Trim() ?? "";
            if (arkUrl.Length == 0) return null;
            string? arkJson = await _cards.SignMusicArkAsync(
                arkUrl, _config.QQEnhance.MusicArkToken.Trim(), platformType, cardId,
                songTitle, songArtist, songCover, playUrl, otherJumpUrl);
            if (arkJson != null)
            {
                string? shelled = CardServices.ApplyCardShell(arkJson, await GetTemplateAsync(), _store.GetBotId());
                return new object[] { new { type = "json", data = new { data = shelled ?? arkJson } } };
            }
            if (_cards.LastArkServiceUnavailable)
                _cards.ArkBroken = true;
            return null;
        }

        async Task<object> BuildNativeCardAsync(string platformType, string cardId)
        {
            object? ark = await TryArkAsync(platformType, cardId);
            if (ark != null) return ark;

            string configured = _config.QQEnhance.MusicSignUrl?.Trim() ?? "";
            string? signUrl = configured.Length > 0
                ? configured
                : (_cards.PreferPluginSign != false && _config.QQEnhance.MusicSignAutoFallback
                    ? _config.QQEnhance.MusicSignFallbackUrl?.Trim()
                    : "");

            if (!string.IsNullOrEmpty(signUrl))
            {
                string? signedJson = await CardServices.SignNcmCardAsync(
                    signUrl, cardId, songTitle, songArtist, songCover, playUrl, platformType);
                if (signedJson != null)
                {
                    _cards.PreferPluginSign = true;
                    string? shelled = CardServices.ApplyCardShell(signedJson, null, _store.GetBotId());
                    return new object[] { new { type = "json", data = new { data = shelled ?? signedJson } } };
                }
                if (configured.Length == 0)
                    _cards.PreferPluginSign = false;
            }
            return new object[] { new { type = "music", data = new { type = platformType, id = cardId } } };
        }

        async Task<(bool ok, bool rejected, string reason, long attemptAt)> SendAsync(object message)
        {
            object sendParams = isGroup ? new { group_id = targetId, message } : new { user_id = targetId, message };
            long attemptAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                SendResult? sent = await _client.CallActionAsync<SendResult>("send_msg", sendParams);
                long sentId = ExtractSentId(sent);
                if (sentId != 0)
                    _store.RecordSentMessage(sentId, isGroup ? targetId : 0, isGroup ? 0 : targetId, $"[音乐 {pf}:{musicId}]");
                return (true, false, "", attemptAt);
            }
            catch (TaskCanceledException)
            {
                return (false, false, "timeout", attemptAt);
            }
            catch (Exception ex)
            {
                bool rejected = ex.Message.Contains("调用失败 (RetCode:", StringComparison.Ordinal);
                return (false, rejected, ex.Message, attemptAt);
            }
            finally
            {
                if (!isGroup)
                    StopTyping(targetId);
            }
        }

        async Task<bool> VerifySentAsync(long attemptAt)
        {
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    await _store.BackfillHistoryAsync(isGroup ? targetId : 0, isGroup ? 0 : targetId, 10);
                    bool found = _store.AllMessages.Any(m => m.IsSelf &&
                        (isGroup ? m.GroupId == targetId : (m.GroupId == 0 && m.PeerId == targetId)) &&
                        m.Time >= attemptAt - 3);
                    if (found) return true;
                    if (i == 0) await Task.Delay(2000);
                }
            }
            catch { }
            return false;
        }

        const string timeoutUnverifiedHint = "音乐卡片未在10秒内收到协议端回执（回执慢≠未发出）。消息很可能已发出，请勿重复发送；可用 QGetMessages 查看";
        const string timeoutVerifiedHint = "音乐卡片已发出（协议端回执较慢，已通过历史核验确认），无需重复发送";

        async Task<string?> TryFallbackSignAsync(string platformType, string cardId)
        {
            if (!_config.QQEnhance.MusicSignAutoFallback) return null;
            if ((_config.QQEnhance.MusicSignUrl?.Trim() ?? "").Length > 0) return null;
            string fallbackUrl = _config.QQEnhance.MusicSignFallbackUrl?.Trim() ?? "";
            if (fallbackUrl.Length == 0 || _cards.PreferPluginSign == false) return null;

            string? signedJson = await CardServices.SignMusicCardAsync(fallbackUrl, platformType, cardId);
            if (signedJson == null)
            {
                _cards.PreferPluginSign = false;
                return null;
            }
            _cards.PreferPluginSign = true;
            var r = await SendAsync(new object[] { new { type = "json", data = new { data = signedJson } } });
            if (r.ok) return $"音乐卡片已通过公共签名发送：{songTitle} ({pf})";
            if (r.reason == "timeout")
                return await VerifySentAsync(r.attemptAt) ? timeoutVerifiedHint : timeoutUnverifiedHint;
            return null;
        }

        if (cfgStyle == "163")
        {
            string cardId = pf == "search" ? ncmId.ToString() : musicId.Trim();
            var r1 = await SendAsync(await BuildNativeCardAsync(pf == "search" ? "163" : pf, cardId));
            if (r1.ok) return $"音乐卡片已发送：{songTitle} ({pf})";
            if (r1.reason == "timeout")
                return await VerifySentAsync(r1.attemptAt) ? timeoutVerifiedHint : timeoutUnverifiedHint;

            if (r1.rejected)
            {
                string? fbRes = await TryFallbackSignAsync(pf == "search" ? "163" : pf, cardId);
                if (fbRes != null) return fbRes;
            }

            if (r1.rejected && ncmFamily && await ResolveSongAsync())
            {
                var r2 = await SendAsync(BuildCustomCard());
                if (r2.ok) return $"音乐卡片（降级 custom）已发送：{songTitle}";
                if (r2.reason == "timeout")
                    return await VerifySentAsync(r2.attemptAt) ? timeoutVerifiedHint : timeoutUnverifiedHint;
                if (r2.rejected)
                {
                    var r3 = await SendAsync(BuildRecord());
                    if (r3.ok) return $"音乐已降级为语音条发送：{songTitle}";
                    if (r3.reason == "timeout")
                        return await VerifySentAsync(r3.attemptAt) ? timeoutVerifiedHint : timeoutUnverifiedHint;
                    return $"音乐卡片发送失败：{r3.reason}";
                }
                return $"音乐卡片发送失败：{r2.reason}";
            }
            return $"音乐卡片发送失败：{r1.reason}";
        }

        if (ncmFamily)
        {
            if (ncmId == 0)
                return $"未找到歌曲：{musicId}";
        }
        else if (string.IsNullOrWhiteSpace(playUrl))
        {
            var rFb = await SendAsync(await BuildNativeCardAsync(pf, musicId.Trim()));
            if (rFb.ok) return $"平台 {pf} 未取到音频直链，已改按原生卡片发送：{songTitle}";
            if (rFb.reason == "timeout") return timeoutUnverifiedHint;
            return $"音乐卡片发送失败：{rFb.reason}";
        }

        object? arkStyle = styleExplicit ? null : await TryArkAsync("163", ncmId.ToString());
        var rC = await SendAsync(arkStyle ?? (cfgStyle == "record" ? BuildRecord() : BuildCustomCard()));
        if (rC.ok) return $"音乐{(cfgStyle == "record" ? "语音条" : "卡片")}已发送：{songTitle}";
        if (rC.reason == "timeout")
            return await VerifySentAsync(rC.attemptAt) ? timeoutVerifiedHint : timeoutUnverifiedHint;

        if (rC.rejected && cfgStyle == "custom")
        {
            var rR = await SendAsync(BuildRecord());
            if (rR.ok) return $"custom 卡片被拒，已降级语音条发送：{songTitle}";
            if (rR.reason == "timeout")
                return await VerifySentAsync(rR.attemptAt) ? timeoutVerifiedHint : timeoutUnverifiedHint;
            return $"音乐卡片发送失败：{rR.reason}";
        }
        return $"音乐卡片发送失败：{rC.reason}";
    }

    private async Task<string> SendBiliCardAsync(long targetId, bool isGroup, string bv)
    {
        bv = await _cards.NormalizeBiliInputAsync(bv);
        if (!Regex.IsMatch(bv, @"^BV[0-9A-Za-z]{10}$"))
            return $"没识别出B站视频号：{bv}。请传 BV 号（如 BV15wUXYAEci）或视频链接";

        var (ok, title, up, cover, err) = await _cards.FetchBiliVideoInfoAsync(bv);
        if (!ok) return err!;

        string jump = $"https://www.bilibili.com/video/{bv}";
        string? signedCard = await _cards.TrySignBiliCardAsync(bv, title, up, cover, jump);
        string cardJson = signedCard ?? CardServices.BuildBiliFallbackCardJson(title, up, cover, jump, _client.BotId);
        object message = new object[] { new { type = "json", data = new { data = cardJson } } };

        try
        {
            object sendParams = isGroup ? new { group_id = targetId, message } : new { user_id = targetId, message };
            SendResult? sent = await _client.CallActionAsync<SendResult>("send_msg", sendParams);
            long sentId = ExtractSentId(sent);
            if (sentId != 0)
                _store.RecordSentMessage(sentId, isGroup ? targetId : 0, isGroup ? 0 : targetId, $"[B站卡片 {bv}]");
            return $"B站视频卡片已发送：{title} ({bv})";
        }
        catch (TaskCanceledException)
        {
            return "B站卡片请求超时（10秒未收到协议端响应）。卡片可能已发出，请先用 QGetMessages 确认，不要重复发送";
        }
        catch (Exception ex)
        {
            return $"B站卡片发送失败：{ex.Message}";
        }
        finally
        {
            if (!isGroup)
                StopTyping(targetId);
        }
    }

    public async Task<string> QGetMessagesAsync(long groupId = 0, long userId = 0, int count = 10)
    {
        if (!_client.IsConnected) return "获取消息失败：QQ客户端不可用";
        if (groupId == 0 && userId == 0) return "群聊请传 groupId，私聊请传 userId";

        if (userId == 0 && groupId != 0 && !await _store.DetectIsGroupAsync(groupId, ""))
        {
            userId = groupId;
            groupId = 0;
        }

        string scopeKey = groupId != 0 ? $"g{groupId}" : $"u{userId}";
        lock (_qgetLock)
        {
            DateTime now = DateTime.Now;
            List<DateTime> times = _qgetTimes.GetOrAdd(scopeKey, _ => []);
            times.RemoveAll(t => (now - t).TotalSeconds > 15);
            if (times.Count >= 2)
                return "查询过于频繁：该会话15秒内已查询2次，请稍后再试。列表中的[消息ID:xxx]短期内不会变化，直接用上次结果里的ID操作即可";
            times.Add(now);
        }

        try
        {
            count = Math.Clamp(count, 1, 50);
            await _store.BackfillHistoryAsync(groupId, userId, count);

            List<LiveMessage> matches = _store.AllMessages
                .Where(m => groupId != 0 ? m.GroupId == groupId : (m.GroupId == 0 && m.PeerId == userId))
                .OrderByDescending(m => m.Time).ThenByDescending(m => m.Seq)
                .Take(count)
                .OrderBy(m => m.Time).ThenBy(m => m.Seq)
                .ToList();

            if (matches.Count == 0)
            {
                return groupId != 0
                    ? $"群 {groupId} 暂无消息记录（已尝试历史回拉也为空；请检查 OneBot 连接与群号是否正确）"
                    : $"与 {userId} 暂无消息记录";
            }

            StringBuilder sb = new();
            string target = groupId != 0 ? $"群 {groupId}" : $"与 {userId} 的私聊";
            sb.AppendLine($"{target} 最近 {matches.Count} 条消息（[消息ID:xxx]即真实ID，可为负数；标注【已撤回】的仅作内容存档）：");
            foreach (LiveMessage m in matches)
            {
                string nick = m.IsSelf ? _store.SelfName : (string.IsNullOrEmpty(m.Nickname) ? m.UserId.ToString() : m.Nickname);
                DateTime time = DateTimeOffset.FromUnixTimeSeconds(m.Time).LocalDateTime;
                sb.AppendLine($"[{time:HH:mm:ss}] {m.UserId}({nick}) [消息ID:{m.MessageId}]{(m.IsRecalled ? "【已撤回】" : "")} {m.Raw}");
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"获取消息失败：{ex.Message}";
        }
    }

    public string GetStatusText()
    {
        StringBuilder sb = new();
        sb.AppendLine("=== Elvi.QQSuite 状态 ===");
        sb.AppendLine($"- OneBot 连接: {(_client.IsConnected ? "已连接" : "未连接")} ({_config.QChat.Url})");
        sb.AppendLine($"- BotId: {_store.GetBotId()} | Nickname: {_store.SelfName} | OwnerId: {_config.QChat.OwnerId}");
        sb.AppendLine($"- 实时消息缓存数: {_store.CachedCount}");
        sb.AppendLine($"- 收件箱未读事件数: {_buffers.InboxCount}");
        lock (_pokeLock)
            sb.AppendLine($"- 待回应戳一戳数: {_pendingPokes.Count}");
        sb.AppendLine($"- 自动回复独立 Bot: {(_config.AutoReply.Enabled ? "已开启" : "已关闭")}");

        List<string> emotes = ListEmotesSummary();
        sb.AppendLine($"- 表情库路径: {GetEmotesRoot()}");
        foreach (string e in emotes)
            sb.AppendLine($"  * {e}");

        if (_buffers.GroupStates.Count > 0)
        {
            sb.AppendLine("- 已观测群状态:");
            foreach (var kv in _buffers.GroupStates)
                sb.AppendLine($"  * 群 {kv.Key}({kv.Value.Name ?? "?"}): 监听={(kv.Value.IsEnabled ? "开" : "关")} 缓冲={kv.Value.MessageBuffer.Count} 预存={kv.Value.PreMessageBuffer.Count}");
        }
        return sb.ToString().TrimEnd();
    }
}
