using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Elvi.QQSuite.Config;

namespace Elvi.QQSuite.Core;

public abstract class MessageSource(long id)
{
    public long Id => id;
    public string? Name { get; set; }
    public List<string> MessageBuffer { get; set; } = [];
    public DateTime LastFlushedTime { get; set; } = DateTime.Now;

    private int _promptCountdown;

    /// <summary>按 PromptInterval 决定本批是否附带风格提示，避免每条通知都重复一大段说明。</summary>
    protected bool ShouldAppendPrompt(int interval)
    {
        if (interval <= 1)
            return true;
        if (_promptCountdown <= 0)
        {
            _promptCountdown = interval - 1;
            return true;
        }
        _promptCountdown--;
        return false;
    }

    public abstract string GetSourceTag();
    public abstract string ExtractMessage();
}

public sealed class GroupMessageSource(long id, QChatConfig config) : MessageSource(id)
{
    public static bool HasSourceTag(string message) => message.Contains("[群聊消息(");

    public Queue<string> PreMessageBuffer { get; } = [];
    public bool IsEnabled { get; set; }
    public DateTime LastUsingTime { get; set; }

    public override string GetSourceTag() => $"[群聊消息({Id}{(Name != null ? $",{Name}" : "")})]";

    public override string ExtractMessage() => ExtractMessage(includePrompt: true);

    public string ExtractMessage(bool includePrompt)
    {
        StringBuilder sb = new();
        sb.AppendLine(GetSourceTag());

        foreach (string msg in PreMessageBuffer)
            sb.AppendLine(msg);
        PreMessageBuffer.Clear();

        foreach (string msg in MessageBuffer)
            sb.AppendLine(msg);
        MessageBuffer.Clear();

        if (includePrompt && ShouldAppendPrompt(config.PromptInterval) && !string.IsNullOrWhiteSpace(config.AppendGroupChatPrompt))
            sb.AppendLine(config.AppendGroupChatPrompt);
        return sb.ToString();
    }
}

public sealed class PrivateMessageSource(long id, QChatConfig config) : MessageSource(id)
{
    public override string GetSourceTag() => $"[私聊消息({Id}{(Name != null ? $",{Name}" : "")})]";

    public override string ExtractMessage() => ExtractMessage(includePrompt: true);

    public string ExtractMessage(bool includePrompt)
    {
        StringBuilder sb = new();
        sb.AppendLine(GetSourceTag());

        foreach (string msg in MessageBuffer)
            sb.AppendLine(msg);
        MessageBuffer.Clear();

        if (includePrompt && ShouldAppendPrompt(config.PromptInterval) && !string.IsNullOrWhiteSpace(config.AppendPrivateChatPrompt))
            sb.AppendLine(config.AppendPrivateChatPrompt);
        return sb.ToString();
    }
}

public sealed record QQEventItem(
    long Sequence,
    string Kind,
    bool IsOwnerPriority,
    bool IsGroup,
    long ScopeId,
    long UserId,
    string Content,
    DateTime Timestamp);

/// <summary>
/// 移植 QChatService 群/私聊缓冲队列、唤醒/概率插话/自动关闭状态机、互动提示与收件箱。
/// </summary>
public sealed class QChatBufferManager(QQSuiteConfig config)
{
    private readonly ConcurrentDictionary<long, GroupMessageSource> _groupStates = new();
    private readonly ConcurrentDictionary<long, PrivateMessageSource> _privateStates = new();
    private readonly object _bufferLock = new();

    private long _eventSeq;
    private int _promptCountdown;
    private readonly ConcurrentQueue<QQEventItem> _inbox = new();
    private readonly MessageFilter _filter = new(config.MessageFilter);
    private readonly InboundGuards _guards = new(config.MessageFilter);

    private bool ShouldInjectPrompt()
    {
        if (!config.MessageFilter.Enabled || config.MessageFilter.InjectionInterval <= 0)
            return true;
        lock (_bufferLock)
        {
            if (_promptCountdown <= 0)
            {
                _promptCountdown = config.MessageFilter.InjectionInterval;
                return true;
            }
            _promptCountdown--;
            return false;
        }
    }

    public event Action<QQEventItem>? EventEmitted;

    public IReadOnlyDictionary<long, GroupMessageSource> GroupStates => _groupStates;
    public IReadOnlyDictionary<long, PrivateMessageSource> PrivateStates => _privateStates;
    public int InboxCount => _inbox.Count;

    public string[] IgnoredGroups =>
        config.QChat.IgnoredGroup.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public string[] WakingWords =>
        config.QChat.WakingWords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public GroupMessageSource GetGroupState(long groupId) =>
        _groupStates.GetOrAdd(groupId, id => new GroupMessageSource(id, config.QChat));

    public PrivateMessageSource GetPrivateState(long userId) =>
        _privateStates.GetOrAdd(userId, id => new PrivateMessageSource(id, config.QChat));

    public void QGroupSwitch(long groupId, bool enabled)
    {
        GroupMessageSource state = GetGroupState(groupId);
        QGroupSwitch(state, enabled);
    }

    public void QGroupSwitch(GroupMessageSource state, bool enabled)
    {
        lock (_bufferLock)
        {
            state.IsEnabled = enabled;
            if (enabled)
            {
                state.LastUsingTime = DateTime.Now;
                state.LastFlushedTime = DateTime.Now -
                    TimeSpan.FromSeconds(Random.Shared.NextSingle() * Math.Max(0.1f, config.QChat.FlushInterval));
            }
            else
            {
                state.MessageBuffer.Clear();
            }
        }
    }

    public void OnAIGroupActivity(long groupId)
    {
        GroupMessageSource state = GetGroupState(groupId);
        state.LastUsingTime = DateTime.Now;
        if (config.QChat.CloseGroupAfterReply)
            QGroupSwitch(state, false);
        else if (!state.IsEnabled)
            QGroupSwitch(state, true);
    }

    public void EnqueuePrivate(long userId, string? nickname, string content)
    {
        PrivateMessageSource state = GetPrivateState(userId);
        if (!string.IsNullOrEmpty(nickname))
            state.Name = nickname;

        content = _guards.ApplyPayloadDefense(content, out _);
        (content, _, _) = _guards.ApplyMediaBudget($"p:{userId}", content, isGroup: false);

        lock (_bufferLock)
        {
            state.MessageBuffer.Add(content);
            state.LastFlushedTime = DateTime.Now;
        }
    }

    public void EnqueueGroup(long groupId, string? groupName, string speaker, string content, bool isAwakening)
    {
        GroupMessageSource state = GetGroupState(groupId);
        if (!string.IsNullOrEmpty(groupName))
            state.Name = groupName;

        content = _guards.ApplyPayloadDefense(content, out bool spoofNeutralized);
        (content, bool mediaSuppressed, bool mediaOnly) = _guards.ApplyMediaBudget($"g:{groupId}", content, isGroup: true);
        if (spoofNeutralized)
            isAwakening = false; // 疑似伪造标签时不主动唤醒
        if (mediaSuppressed && mediaOnly && !isAwakening)
        {
            // 纯媒体超限且非 @/唤醒词：静默留元数据到前置缓冲，不主动唤醒 AI
            lock (_bufferLock)
            {
                state.PreMessageBuffer.Enqueue($"{speaker}:{content}");
                int maxPre = Math.Max(0, config.QChat.PerBufferSize);
                while (state.PreMessageBuffer.Count > maxPre)
                    state.PreMessageBuffer.Dequeue();
            }
            return;
        }

        if (isAwakening && !state.IsEnabled)
            QGroupSwitch(state, true);

        bool shouldFlushNow = false;
        lock (_bufferLock)
        {
            if (state.IsEnabled || Random.Shared.NextSingle() < config.QChat.ProactiveChatProbability)
            {
                state.MessageBuffer.Add($"{speaker}:{content}");
                if (config.QChat.DebounceEnabled)
                    state.LastFlushedTime = DateTime.Now;
                if (config.QChat.MaxBufferMessages != -1 && state.MessageBuffer.Count > config.QChat.MaxBufferMessages)
                    shouldFlushNow = true;
                if (config.QChat.PushOnWakeUp && isAwakening)
                    shouldFlushNow = true;
            }
            else
            {
                state.PreMessageBuffer.Enqueue($"{speaker}:{content}");
                int maxPre = Math.Max(0, config.QChat.PerBufferSize);
                while (state.PreMessageBuffer.Count > maxPre)
                    state.PreMessageBuffer.Dequeue();
            }
        }

        if (shouldFlushNow)
            FlushGroupMessage(state, 0);
    }

    public bool TryRemoveExactPrivateLine(long peerId, string exactLine)
    {
        if (_privateStates.TryGetValue(peerId, out PrivateMessageSource? src))
        {
            lock (_bufferLock)
            {
                for (int i = src.MessageBuffer.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(src.MessageBuffer[i].TrimEnd('\r'), exactLine, StringComparison.Ordinal))
                    {
                        src.MessageBuffer.RemoveAt(i);
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public void Tick(long botId)
    {
        foreach (GroupMessageSource state in _groupStates.Values)
        {
            if ((DateTime.Now - state.LastFlushedTime).TotalSeconds >= config.QChat.FlushInterval)
                FlushGroupMessage(state, botId);
        }

        foreach (PrivateMessageSource state in _privateStates.Values)
        {
            if ((DateTime.Now - state.LastFlushedTime).TotalSeconds >= config.QChat.PrivateDebounceTime)
                FlushPrivateMessage(state, botId);
        }

        foreach (KeyValuePair<long, GroupMessageSource> kv in _groupStates)
        {
            if (kv.Value.IsEnabled && (DateTime.Now - kv.Value.LastUsingTime).TotalMinutes > config.QChat.AutoCloseMinutes)
                QGroupSwitch(kv.Value, false);
        }
    }

    public void FlushGroupMessage(GroupMessageSource state, long botId)
    {
        bool injectPrompt;
        string? raw;
        lock (_bufferLock)
        {
            state.LastFlushedTime = DateTime.Now;
            if (state.MessageBuffer.Count == 0)
                return;
            injectPrompt = ShouldInjectPrompt();
            raw = state.ExtractMessage(injectPrompt);
        }

        string withHint = injectPrompt ? ApplyInteractionHint(raw, botId) : raw;
        string decorated = _filter.ApplyInbound(withHint, isGroup: true);
        EmitEvent(new QQEventItem(
            Interlocked.Increment(ref _eventSeq),
            "group_message",
            IsOwnerPriority: false,
            IsGroup: true,
            ScopeId: state.Id,
            UserId: 0,
            Content: decorated,
            Timestamp: DateTime.Now));

        if (config.QChat.CloseGroupAfterReply)
            QGroupSwitch(state, false);
    }

    public void FlushPrivateMessage(PrivateMessageSource state, long botId)
    {
        bool injectPrompt;
        string? raw;
        lock (_bufferLock)
        {
            state.LastFlushedTime = DateTime.Now;
            if (state.MessageBuffer.Count == 0)
                return;
            injectPrompt = ShouldInjectPrompt();
            raw = state.ExtractMessage(injectPrompt);
        }

        string withHint = injectPrompt ? ApplyInteractionHint(raw, botId) : raw;
        string decorated = _filter.ApplyInbound(withHint, isGroup: false);
        bool isOwner = config.QChat.OwnerId != 0 && state.Id == config.QChat.OwnerId;
        EmitEvent(new QQEventItem(
            Interlocked.Increment(ref _eventSeq),
            "private_message",
            IsOwnerPriority: isOwner,
            IsGroup: false,
            ScopeId: state.Id,
            UserId: state.Id,
            Content: decorated,
            Timestamp: DateTime.Now));
    }

    public void EmitNotice(string kind, bool isGroup, long scopeId, long userId, string content)
    {
        EmitEvent(new QQEventItem(
            Interlocked.Increment(ref _eventSeq),
            kind,
            IsOwnerPriority: false,
            IsGroup: isGroup,
            ScopeId: scopeId,
            UserId: userId,
            Content: content,
            Timestamp: DateTime.Now));
    }

    private void EmitEvent(QQEventItem item)
    {
        _inbox.Enqueue(item);
        int max = Math.Max(20, config.McpHost.EventInboxMaxSize);
        while (_inbox.Count > max)
            _inbox.TryDequeue(out _);

        EventEmitted?.Invoke(item);
    }

    public List<QQEventItem> PollEvents(int maxCount = 20, bool consume = true, string kindFilter = "")
    {
        maxCount = Math.Clamp(maxCount, 1, 100);
        if (!consume)
        {
            return _inbox
                .Where(e => string.IsNullOrWhiteSpace(kindFilter) ||
                    e.Kind.Equals(kindFilter, StringComparison.OrdinalIgnoreCase))
                .TakeLast(maxCount)
                .ToList();
        }

        List<QQEventItem> taken = [];
        List<QQEventItem> kept = [];
        while (_inbox.TryDequeue(out QQEventItem? item))
        {
            bool match = string.IsNullOrWhiteSpace(kindFilter) ||
                item.Kind.Equals(kindFilter, StringComparison.OrdinalIgnoreCase);
            if (match && taken.Count < maxCount)
                taken.Add(item);
            else
                kept.Add(item);
        }
        foreach (QQEventItem item in kept)
            _inbox.Enqueue(item);
        return taken;
    }

    /// <summary>
    /// 阻塞等待直到收件箱非空、有新事件触发或超时取消（用于零轮询长连接）。
    /// </summary>
    public async Task<bool> WaitForEventAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (!_inbox.IsEmpty)
            return true;

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(QQEventItem _) => tcs.TrySetResult(true);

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
        }
    }

    // ==================== 互动提示与回引建议（与原版 OnChatSendHint 一致） ====================

    public static bool IsNonContentLine(string line)
    {
        string left = Regex.Replace(line, @"\[[^\]]*\]", "").Trim();
        if (left.Length == 0)
            return true;
        if (left.Length >= 2 && left[0] == '(' && left[^1] == ')')
            return true;
        return false;
    }

    public static bool HasRealContent(string message)
    {
        foreach (string raw in message.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (!IsNonContentLine(line))
                return true;
        }
        return false;
    }

    public string ApplyInteractionHint(string message, long botId)
    {
        QQEnhanceConfig cfg = config.QQEnhance;
        if (!cfg.InteractionHintEnabled)
            return message;
        if (!HasRealContent(message))
            return message;
        if (string.IsNullOrWhiteSpace(cfg.InteractionHintText))
            return message;

        bool isGroupMsg = message.Contains("[群聊消息(");
        if (!isGroupMsg && !message.Contains("[私聊消息("))
            return message;

        int prob = Math.Clamp(cfg.InteractionHintProbability, 0, 100);
        if (prob < 100 && Random.Shared.Next(100) >= prob)
            return message;

        Match scopeMatch = Regex.Match(message, isGroupMsg ? @"\[群聊消息\((?<id>\d+)" : @"\[私聊消息\((?<id>\d+)");
        string scope = scopeMatch.Success ? scopeMatch.Groups["id"].Value : "";
        Match? speakerMatch = Regex.Matches(message, @"\[(?<uin>\d+)\((?<nick>[^)]*)\)\]:")
            .Cast<Match>()
            .LastOrDefault();
        string uin = speakerMatch?.Groups["uin"].Value ?? scope;
        string nick = speakerMatch?.Groups["nick"].Value ?? "对方";

        string hint = cfg.InteractionHintText
            .Replace("{scope}", scope)
            .Replace("{type}", isGroupMsg ? "group" : "private")
            .Replace("{uin}", uin)
            .Replace("{nick}", nick)
            .Replace("{pokeargs}", isGroupMsg ? $"groupId={scope} userId={uin}" : $"userId={uin}")
            .Replace("{poke}", isGroupMsg ? "PokeGroupMember" : "PokePrivateMember");

        if (cfg.QuoteBackHintEnabled && botId != 0 && !string.IsNullOrEmpty(uin) && uin != botId.ToString())
        {
            if (message.Contains($"的回复]@{botId}") || message.Contains($"@{botId}") ||
                message.Contains($"对\"{botId}："))
            {
                bool quoted = message.Contains($"的回复]@{botId}") || message.Contains($"对\"{botId}：");
                string reason = quoted ? "引用了你的消息" : "@了你";
                hint += $"（{nick}{reason}，回应时可用上面的 ReplyRecent 参数引用TA这条）";
            }
        }

        return message + "\n" + hint;
    }
}
