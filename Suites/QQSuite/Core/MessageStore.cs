using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Elvi.QQSuite.Config;
using Elvi.QQSuite.OneBot;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Core;

public sealed class LiveMessage
{
    public long MessageId { get; init; }
    public long UserId { get; init; }
    public long GroupId { get; init; }
    /// <summary>私聊会话对端 QQ（群聊为 0）</summary>
    public long PeerId { get; init; }
    public string Nickname { get; init; } = "";
    public string Raw { get; init; } = "";
    public string FullRaw { get; init; } = "";
    public bool IdNodeOnly { get; init; }
    public bool IsRecalled { get; set; }
    public long Time { get; init; }
    public bool IsSelf { get; init; }
    public long Seq { get; init; }
}

public sealed record ListSnapshot(long ScopeId, bool IsGroup, string Target, DateTime Time, long[] Ids);

/// <summary>
/// QQ 实时消息缓存、历史回拉补齐、已撤回存档与免 ID 目标定位引擎。
/// </summary>
public sealed class MessageStore(
    QQSuiteConfig config,
    Func<OneBotClient?> getClient,
    Func<long, bool> hasKnownGroup,
    Func<long, string?> getKnownGroupName,
    ILogger logger)
{
    private long _liveSeq;
    private readonly ConcurrentQueue<LiveMessage> _liveMessages = new();
    private readonly ConcurrentDictionary<long, LiveMessage> _liveById = new();
    private readonly ConcurrentDictionary<long, long> _recalledIds = new();
    private ListSnapshot? _listSnapshot;

    private string? _botNickname;
    private DateTime _botNicknameLastTry = DateTime.MinValue;
    private readonly SemaphoreSlim _nicknameLock = new(1, 1);

    public string SelfName => _botNickname ?? "我";
    public int CachedCount => _liveMessages.Count;

    public long GetBotId()
    {
        long id = getClient()?.BotId ?? 0;
        return id != 0 ? id : config.QChat.BotId;
    }

    public async Task FetchBotNicknameAsync(OneBotClient client)
    {
        if (_botNickname != null)
            return;
        await _nicknameLock.WaitAsync();
        try
        {
            if (_botNickname != null)
                return;
            if (DateTime.Now - _botNicknameLastTry < TimeSpan.FromSeconds(60))
                return;
            _botNicknameLastTry = DateTime.Now;
            LoginInfoResult? info = await client.CallActionAsync<LoginInfoResult>("get_login_info");
            if (!string.IsNullOrWhiteSpace(info?.Nickname))
                _botNickname = info.Nickname;
        }
        catch
        {
            // 60 秒后自动重试
        }
        finally
        {
            _nicknameLock.Release();
        }
    }

    public bool TryGetById(long messageId, out LiveMessage? msg) => _liveById.TryGetValue(messageId, out msg);

    public IEnumerable<LiveMessage> AllMessages => _liveMessages;

    public void AddLiveMessage(LiveMessage msg)
    {
        if (msg.MessageId == 0)
            return;
        if (_recalledIds.ContainsKey(msg.MessageId))
            msg.IsRecalled = true;
        if (!_liveById.TryAdd(msg.MessageId, msg))
            return;
        _liveMessages.Enqueue(msg);
        TrimLiveCache();
    }

    private void TrimLiveCache()
    {
        int max = Math.Max(50, config.QQEnhance.LiveCacheSize);
        while (_liveMessages.Count > max && _liveMessages.TryDequeue(out LiveMessage? old))
            _liveById.TryRemove(old.MessageId, out _);
    }

    public void RecordSentMessage(long messageId, long groupId, long peerId, string raw)
    {
        if (messageId == 0)
            return;
        long botId = GetBotId();
        AddLiveMessage(new LiveMessage
        {
            MessageId = messageId,
            UserId = botId,
            GroupId = groupId,
            PeerId = peerId,
            Nickname = SelfName,
            Raw = raw,
            FullRaw = raw,
            Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            IsSelf = true,
            Seq = Interlocked.Increment(ref _liveSeq)
        });
    }

    /// <summary>实时接收 WS 推过来的 message / message_sent 报文并入库。</summary>
    public void RecordIncomingJson(string? rawJson, bool isSentEvent)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement m = doc.RootElement;
            long mid = OneBotSegment.ReadPropLong(m, "message_id");
            if (mid == 0 || _liveById.ContainsKey(mid))
                return;

            long botId = GetBotId();
            long uid = OneBotSegment.ReadPropLong(m, "user_id");
            long gid = OneBotSegment.ReadPropLong(m, "group_id");
            long time = OneBotSegment.ReadPropLong(m, "time");
            long targetId = OneBotSegment.ReadPropLong(m, "target_id");
            bool isSelf = isSentEvent || (botId != 0 && uid == botId);

            string nick = "";
            if (m.TryGetProperty("sender", out JsonElement se) && se.ValueKind == JsonValueKind.Object)
            {
                nick = OneBotSegment.ReadPropString(se, "card");
                if (string.IsNullOrEmpty(nick))
                    nick = OneBotSegment.ReadPropString(se, "nickname");
            }
            if (string.IsNullOrEmpty(nick) && isSelf)
                nick = SelfName;

            long peerId = gid != 0 ? 0 : (isSelf && targetId != 0 ? targetId : uid);
            var (fullRaw, idOnly) = OneBotSegment.ExtractFullText(m);
            AddLiveMessage(new LiveMessage
            {
                MessageId = mid,
                UserId = uid,
                GroupId = gid,
                PeerId = peerId,
                Nickname = nick,
                Raw = OneBotSegment.ExtractRawText(m),
                FullRaw = fullRaw,
                IdNodeOnly = idOnly,
                Time = time,
                IsSelf = isSelf,
                Seq = Interlocked.Increment(ref _liveSeq)
            });
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "实时入库消息缓存失败");
        }
    }

    public void MarkRecalled(long mid)
    {
        if (mid == 0)
            return;
        _recalledIds[mid] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_liveById.TryGetValue(mid, out LiveMessage? known))
            known.IsRecalled = true;
        if (_recalledIds.Count > 2000)
        {
            long cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;
            foreach (KeyValuePair<long, long> kv in _recalledIds)
            {
                if (kv.Value < cutoff)
                    _recalledIds.TryRemove(kv.Key, out _);
            }
        }
    }

    public bool NotRecalled(LiveMessage m) => !_recalledIds.ContainsKey(m.MessageId);

    public async Task<(bool ok, int added)> BackfillHistoryAsync(long groupId, long userId, int count)
    {
        OneBotClient? client = getClient();
        if (client == null || !client.IsConnected)
            return (false, 0);
        long botId = GetBotId();

        (int added, long? maxId) ParsePage(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("messages", out JsonElement msgs) ||
                msgs.ValueKind != JsonValueKind.Array)
                return (0, null);

            int added = 0;
            long? maxId = null;
            foreach (JsonElement m in msgs.EnumerateArray())
            {
                long mid = OneBotSegment.ReadPropLong(m, "message_id");
                if (mid == 0)
                    continue;
                if (!maxId.HasValue || mid > maxId.Value)
                    maxId = mid;
                if (_liveById.ContainsKey(mid))
                    continue;

                long uid = OneBotSegment.ReadPropLong(m, "user_id");
                long gid = OneBotSegment.ReadPropLong(m, "group_id");
                long time = OneBotSegment.ReadPropLong(m, "time");
                bool isSelf = botId != 0 && uid == botId;
                string nick = "";
                if (m.TryGetProperty("sender", out JsonElement se) && se.ValueKind == JsonValueKind.Object)
                {
                    nick = OneBotSegment.ReadPropString(se, "card");
                    if (string.IsNullOrEmpty(nick))
                        nick = OneBotSegment.ReadPropString(se, "nickname");
                }
                long peerId = gid == 0 ? (groupId == 0 ? userId : 0) : 0;
                var (fullRaw, idOnly) = OneBotSegment.ExtractFullText(m);
                AddLiveMessage(new LiveMessage
                {
                    MessageId = mid,
                    UserId = uid,
                    GroupId = gid,
                    PeerId = peerId,
                    Nickname = nick,
                    Raw = OneBotSegment.ExtractRawText(m),
                    FullRaw = fullRaw,
                    IdNodeOnly = idOnly,
                    Time = time,
                    IsSelf = isSelf,
                    Seq = Interlocked.Increment(ref _liveSeq),
                    IsRecalled = _recalledIds.ContainsKey(mid)
                });
                added++;
            }
            return (added, maxId);
        }

        try
        {
            int total = 0;
            if (groupId != 0)
            {
                JsonElement data = await client.CallActionAsync<JsonElement>(
                    "get_group_msg_history",
                    new { group_id = groupId, count = Math.Clamp(count, 1, 50) });
                total = ParsePage(data).added;
            }
            else
            {
                JsonElement data = await client.CallActionAsync<JsonElement>(
                    "get_friend_msg_history",
                    new { user_id = userId, count = Math.Clamp(count, 1, 50) });
                total += ParsePage(data).added;

                for (int page = 0; page < 4; page++)
                {
                    long? anchor = _liveMessages
                        .Where(m => m.GroupId == 0 && m.PeerId == userId)
                        .Select(m => (long?)m.MessageId)
                        .OrderByDescending(id => id)
                        .FirstOrDefault();
                    if (!anchor.HasValue || anchor.Value == 0)
                        break;

                    JsonElement fwd = await client.CallActionAsync<JsonElement>(
                        "get_friend_msg_history",
                        new { user_id = userId, message_seq = anchor.Value.ToString(), count = 50 });
                    var (fAdded, fMax) = ParsePage(fwd);
                    total += fAdded;
                    if (fAdded == 0 || !fMax.HasValue || fMax.Value <= anchor.Value)
                        break;
                }
            }
            return (true, total);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "回拉历史消息失败 group={GroupId} user={UserId}", groupId, userId);
            return (false, 0);
        }
    }

    public async Task<bool> DetectIsGroupAsync(long id, string messageType)
    {
        if (string.Equals(messageType, "group", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(messageType, "private", StringComparison.OrdinalIgnoreCase))
            return false;
        if (hasKnownGroup(id))
            return true;
        if (_liveMessages.Any(m => m.GroupId == id))
            return true;
        if (_liveMessages.Any(m => m.GroupId == 0 && m.PeerId == id))
            return false;
        var (ok, _) = await BackfillHistoryAsync(id, 0, 1);
        return ok;
    }

    public LiveMessage? FindFromUser(long scopeId, string target, bool isGroup, int index, bool includeRecalled = false)
    {
        target = target.Trim();
        bool byId = long.TryParse(target, out long targetUin);
        long botId = GetBotId();
        bool self = target is "我" or "自己" || (byId && botId != 0 && targetUin == botId);

        List<LiveMessage> candidates = _liveMessages
            .Where(m => isGroup ? m.GroupId == scopeId : (m.GroupId == 0 && m.PeerId == scopeId))
            .Where(m => includeRecalled || NotRecalled(m))
            .Where(m => self ? m.IsSelf
                : byId ? m.UserId == targetUin
                : m.Nickname.Contains(target, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Time)
            .ThenByDescending(m => m.Seq)
            .ToList();

        if (!byId && !self && candidates.Select(m => m.UserId).Distinct().Count() > 1)
            return null;
        return candidates.Skip(Math.Max(0, index - 1)).FirstOrDefault();
    }

    public LiveMessage? FindLatestFromUserAnywhere(string target)
    {
        target = target.Trim();
        bool byId = long.TryParse(target, out long targetUin);
        long botId = GetBotId();
        bool self = target is "我" or "自己" || (byId && botId != 0 && targetUin == botId);

        List<LiveMessage> matches = _liveMessages
            .Where(NotRecalled)
            .Where(m => self ? m.IsSelf
                : byId ? m.UserId == targetUin
                : m.Nickname.Contains(target, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!byId && !self && matches.Select(m => m.UserId).Distinct().Count() > 1)
            return null;

        return matches
            .OrderByDescending(m => m.Time)
            .ThenByDescending(m => m.Seq)
            .FirstOrDefault();
    }

    public static string NormalizeTarget(string target)
    {
        string t = target.Trim();
        return t is "" or "自己" ? "我" : t;
    }

    private bool SnapshotUsable(ListSnapshot snap, string target, long targetId)
    {
        int ttl = config.QQEnhance.ListSnapshotSeconds;
        if (ttl <= 0)
            return false;
        if ((DateTime.Now - snap.Time).TotalSeconds > Math.Min(ttl, 600))
            return false;
        if (!string.Equals(snap.Target, NormalizeTarget(target), StringComparison.OrdinalIgnoreCase))
            return false;
        return targetId == 0 || targetId == snap.ScopeId;
    }

    public async Task<(LiveMessage? msg, string? error)> ResolveByIndexAsync(string target, long targetId, string messageType, int index)
    {
        ListSnapshot? snap = _listSnapshot;
        if (snap != null && SnapshotUsable(snap, target, targetId))
        {
            if (index > snap.Ids.Length)
                return (null, $"快照候选只有 {snap.Ids.Length} 条，没有第 {index} 条；要看最新请重新 list=true");
            if (_liveById.TryGetValue(snap.Ids[index - 1], out LiveMessage? sm))
                return (sm, null);
            return (null, "快照中该条消息已不在缓存，请重新 list=true 获取候选");
        }
        var (msg, _, _, error) = await ResolveTargetMessageAsync(target, targetId, messageType, index, includeRecalled: false);
        return (msg, error);
    }

    public async Task<string> BuildCandidateListAsync(string target, long targetId, string messageType)
    {
        var (msg, isGroup, scopeId, error) = await ResolveTargetMessageAsync(target, targetId, messageType, 1, includeRecalled: true);
        if (scopeId == 0 && msg == null)
            return error!;
        bool g = msg != null ? isGroup
            : scopeId != 0 ? await DetectIsGroupAsync(scopeId, messageType)
            : messageType != "private";
        long sc = msg != null ? scopeId : targetId;
        string nt = NormalizeTarget(target);
        bool self = nt == "我";
        long botId = GetBotId();
        bool byIdUin = long.TryParse(nt, out long targetUin);

        List<LiveMessage> candidates = _liveMessages
            .Where(m => g ? m.GroupId == sc : (m.GroupId == 0 && m.PeerId == sc))
            .Where(m => self ? m.IsSelf
                : byIdUin ? (m.UserId == targetUin || (botId != 0 && targetUin == botId && m.IsSelf))
                : m.Nickname.Contains(nt, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Time)
            .ThenByDescending(m => m.Seq)
            .Take(10)
            .ToList();

        if (candidates.Count == 0)
            return $"未找到 {target} 的消息记录";

        _listSnapshot = new ListSnapshot(sc, g, nt, DateTime.Now, candidates.Select(c => c.MessageId).ToArray());
        int ttl = Math.Clamp(config.QQEnhance.ListSnapshotSeconds, 0, 600);
        StringBuilder sb = new();
        sb.AppendLine($"{target} 的最近 {candidates.Count} 条消息（用 index=序号 或真实消息ID 操作；标注【已撤回】的不可再操作。序号在 {ttl} 秒内有效，期间不受新消息影响）：");
        for (int i = 0; i < candidates.Count; i++)
        {
            LiveMessage c = candidates[i];
            sb.AppendLine($"{i + 1}. [消息ID:{c.MessageId}]{(c.IsRecalled ? "【已撤回】" : "")} {(c.IsSelf ? SelfName : c.Nickname)}: {OneBotSegment.FoldText(c.Raw)}");
        }
        return sb.ToString().TrimEnd();
    }

    public long ResolvePrivatePeerId(string target)
    {
        string nt = NormalizeTarget(target);
        long botId = GetBotId();
        if (long.TryParse(nt, out long uin))
        {
            if (botId != 0 && uin == botId)
            {
                LiveMessage? mine = _liveMessages.Where(m => m.GroupId == 0 && m.IsSelf)
                    .OrderByDescending(m => m.Time).ThenByDescending(m => m.Seq).FirstOrDefault();
                return mine?.PeerId ?? 0;
            }
            return uin;
        }
        List<LiveMessage> dm = _liveMessages.Where(m => m.GroupId == 0)
            .Where(m => m.Nickname.Contains(nt, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (dm.Select(m => m.PeerId).Distinct().Count() > 1)
            return 0;
        return dm.OrderByDescending(m => m.Time).ThenByDescending(m => m.Seq).FirstOrDefault()?.PeerId ?? 0;
    }

    public long ResolveGroupScopeId(string target)
    {
        string nt = NormalizeTarget(target);
        long botId = GetBotId();
        bool self = nt is "我" or "自己" || (long.TryParse(nt, out long u) && botId != 0 && u == botId);
        bool byId = long.TryParse(nt, out long uin);
        List<LiveMessage> inGroups = _liveMessages.Where(m => m.GroupId != 0)
            .Where(m => self ? m.IsSelf : byId ? m.UserId == uin : m.Nickname.Contains(nt, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (inGroups.Select(m => m.GroupId).Distinct().Count() > 1)
            return 0;
        return inGroups.OrderByDescending(m => m.Time).ThenByDescending(m => m.Seq).FirstOrDefault()?.GroupId ?? 0;
    }

    public async Task<(LiveMessage? msg, bool isGroup, long scopeId, string? error)> ResolveTargetMessageAsync(
        string target, long targetId, string messageType, int index = 1, bool includeRecalled = false)
    {
        long scopeId = targetId;
        bool isGroup;

        if (scopeId != 0)
        {
            isGroup = await DetectIsGroupAsync(scopeId, messageType);
        }
        else if (string.Equals(messageType, "private", StringComparison.OrdinalIgnoreCase))
        {
            isGroup = false;
            scopeId = ResolvePrivatePeerId(target);
            if (scopeId == 0)
                return (null, false, 0, $"未能在私聊会话中定位 {target}（多个同名联系人时请改传QQ号，或显式传 targetId=对方QQ）");
        }
        else if (string.Equals(messageType, "group", StringComparison.OrdinalIgnoreCase))
        {
            isGroup = true;
            scopeId = ResolveGroupScopeId(target);
            if (scopeId == 0)
                return (null, true, 0, $"未能在群聊中定位 {target} 的发言（多个群都有此人时请显式传 targetId=群号）");
        }
        else
        {
            isGroup = messageType != "private";
            LiveMessage? any = FindLatestFromUserAnywhere(target);
            if (any == null)
            {
                var recentScopes = _liveMessages
                    .OrderByDescending(m => m.Time).ThenByDescending(m => m.Seq)
                    .Select(m => (g: m.GroupId, p: m.PeerId))
                    .Distinct()
                    .Take(3)
                    .ToList();
                foreach (var (g, p) in recentScopes)
                    await BackfillHistoryAsync(g, g != 0 ? 0 : p, 20);
                any = FindLatestFromUserAnywhere(target);
            }
            if (any == null)
                return (null, isGroup, 0, $"未找到 {target} 的任何消息记录（缓存+历史回拉均无）。请显式传 targetId（群号或对方QQ）后重试");
            isGroup = any.GroupId != 0;
            scopeId = isGroup ? any.GroupId : any.PeerId;
        }

        await BackfillHistoryAsync(isGroup ? scopeId : 0, isGroup ? 0 : scopeId, Math.Max(20, index + 10));
        LiveMessage? live = FindFromUser(scopeId, target, isGroup, index, includeRecalled);

        if (live == null)
        {
            string scope = isGroup ? $"群 {scopeId}" : $"与 {scopeId} 的私聊";
            return (null, isGroup, scopeId,
                $"未在{scope}中找到 {target} 的消息（昵称匹配到多人时也会返回此提示，请改用QQ号）。可用 QGetMessages 查列表确认");
        }
        return (live, isGroup, scopeId, null);
    }

    public async Task<string> GetGroupNameAsync(long groupId)
    {
        string? known = getKnownGroupName(groupId);
        if (!string.IsNullOrEmpty(known))
            return known;

        OneBotClient? client = getClient();
        if (client == null || !client.IsConnected)
            return "";
        try
        {
            GroupInfoData? info = await client.CallActionAsync<GroupInfoData>(
                "get_group_info",
                new { group_id = groupId, no_cache = false });
            return info?.GroupName ?? "";
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "获取群名失败: {GroupId}", groupId);
            return "";
        }
    }

    public async Task<string> GetGroupInfoTextAsync(long groupId)
    {
        if (groupId == 0)
            return "群号:未知";
        string name = await GetGroupNameAsync(groupId);
        return string.IsNullOrEmpty(name) ? $"群号:{groupId}" : $"群号:{groupId} 群名:{name}";
    }

    public async Task<string> GetQQUserNameAsync(long userId, long groupId = 0)
    {
        OneBotClient? client = getClient();
        if (client == null || !client.IsConnected)
            return "";
        try
        {
            if (groupId != 0)
            {
                try
                {
                    OneBotSender? sender = await client.CallActionAsync<OneBotSender>(
                        "get_group_member_info",
                        new { group_id = groupId, user_id = userId, no_cache = false });
                    if (sender != null)
                    {
                        if (!string.IsNullOrEmpty(sender.Card)) return sender.Card;
                        if (!string.IsNullOrEmpty(sender.Nickname)) return sender.Nickname;
                    }
                }
                catch
                {
                    // 部分轻量协议端不支持群成员信息，继续查陌生人信息
                }
            }

            OneBotSender? stranger = await client.CallActionAsync<OneBotSender>(
                "get_stranger_info",
                new { user_id = userId });
            return stranger?.Nickname ?? "";
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "获取 QQ 用户名失败: {UserId}", userId);
            return "";
        }
    }
}
