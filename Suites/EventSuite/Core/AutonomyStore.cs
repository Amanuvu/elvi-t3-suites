using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elvi.EventSuite.Config;

namespace Elvi.EventSuite.Core;

public sealed class ThoughtItem
{
    public int Id { get; set; }
    /// <summary>followup（事后回访）/ hunch（预感念头）/ care（轻关心）</summary>
    public string Kind { get; set; } = "followup";
    public string Topic { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>time（到点）/ on_return（归座）/ either（谁先到算谁）</summary>
    public string TriggerType { get; set; } = "time";
    public string TriggerAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    /// <summary>pending / fired / resolved / expired</summary>
    public string Status { get; set; } = "pending";
    public string CreatedAt { get; set; } = "";
    public string FiredAt { get; set; } = "";
}

public sealed class AutonomyBudget
{
    public string DayKey { get; set; } = "";
    public int DailySentCount { get; set; }
    public int UnansweredStreak { get; set; }
    public string LastProactiveAttemptAt { get; set; } = "";
    public string LastProactiveSentAt { get; set; } = "";
    public string LastOwnerReplyAt { get; set; } = "";
    public string LastScheduledDispatchAt { get; set; } = "";
    public string LastFiredTopic { get; set; } = "";
}

public sealed class AutonomyStateFile
{
    public AutonomyBudget Budget { get; set; } = new();
    public List<ThoughtItem> Thoughts { get; set; } = [];
}

/// <summary>
/// 自主心声与轻回访状态存储（落盘 autonomy.json，原子写）：
/// - 统一 5 道硬门禁（睡眠/静默、专注/全屏、刚聊完冷却、间隔与未回退避、日软上限）；
/// - 供 event_thought 与 mem_reverie 共享同一套额度和退避，避免打架；
/// - 由 QQSuite 自动回调 owner-active / owner-outbound 闭环记账，免 AI 手动调 record_sent；
/// - 定时提醒通过 RecordScheduledDispatch 防误记入自主额度；
/// - 自动淘汰超过 7 天的已完结/过期历史项。
/// </summary>
public sealed class AutonomyStore
{
    private const int RetentionDays = 7;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly AutonomyConfig _cfg;
    private readonly object _lock = new();
    private AutonomyStateFile _state = new();
    private int _nextId = 1;

    public AutonomyStore(string filePath, AutonomyConfig config)
    {
        _filePath = filePath;
        _cfg = config;
        Load();
    }

    public string FilePath => _filePath;

    public string Handle(
        string action,
        int? id = null,
        string? kind = null,
        string? topic = null,
        string? note = null,
        string? triggerType = null,
        int? afterMinutes = null,
        string? triggerAt = null,
        int? expireHours = null,
        bool includeHistory = false)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        return act switch
        {
            "add" or "set" => AddThought(kind, topic, note, triggerType, afterMinutes, triggerAt, expireHours),
            "resolve" or "done" => UpdateStatus(id, topic, "resolved"),
            "remove" or "delete" or "del" => RemoveThought(id, topic),
            "status" => GetStatusText(DateTimeOffset.Now),
            "list" => ListThoughts(includeHistory),
            _ => $"未知操作 action={action}，支持：add / list / resolve / remove / status"
        };
    }

    public string AddThought(
        string? kind,
        string? topic,
        string? note,
        string? triggerType = null,
        int? afterMinutes = null,
        string? triggerAt = null,
        int? expireHours = null,
        DateTimeOffset? nowOverride = null)
    {
        string t = (topic ?? "").Trim();
        string n = (note ?? "").Trim();
        if (string.IsNullOrEmpty(t))
            return "添加失败：topic 不能为空（如「打球回来」「问店员结果」）";
        if (string.IsNullOrEmpty(n))
            return "添加失败：note 不能为空";

        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        string normKind = NormalizeKind(kind);
        string normTrigger = NormalizeTrigger(triggerType);

        DateTimeOffset trigTime;
        if (!string.IsNullOrWhiteSpace(triggerAt) && DateTimeOffset.TryParse(triggerAt, out DateTimeOffset parsed))
            trigTime = parsed;
        else if (afterMinutes.HasValue && afterMinutes.Value > 0)
            trigTime = now.AddMinutes(afterMinutes.Value);
        else
            trigTime = normTrigger == "on_return" ? now : now.AddMinutes(60);

        int expH = Math.Clamp(expireHours ?? 24, 1, 168);
        DateTimeOffset expTime = (trigTime > now ? trigTime : now).AddHours(expH);

        lock (_lock)
        {
            PruneOldLocked(now);
            ThoughtItem item = new()
            {
                Id = _nextId++,
                Kind = normKind,
                Topic = t,
                Note = n,
                TriggerType = normTrigger,
                TriggerAt = trigTime.ToString("O"),
                ExpiresAt = expTime.ToString("O"),
                Status = "pending",
                CreatedAt = now.ToString("O")
            };
            _state.Thoughts.Add(item);
            SaveLocked();
            return $"已记下念头 #{item.Id} [{item.Kind}｜{item.TriggerType}] {item.Topic}（触发 {trigTime:MM-dd HH:mm}，过期 {expTime:MM-dd HH:mm}）";
        }
    }

    public string ListThoughts(bool includeHistory = false, DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            PruneOldLocked(now);

            List<ThoughtItem> list = includeHistory
                ? _state.Thoughts.OrderByDescending(x => x.Id).ToList()
                : _state.Thoughts.Where(x => x.Status == "pending").OrderBy(x => x.TriggerAt, StringComparer.Ordinal).ToList();

            StringBuilder sb = new();
            sb.AppendLine(FormatBudgetLineLocked());
            if (list.Count == 0)
            {
                sb.Append("当前没有待触发的念头。");
                return sb.ToString();
            }
            foreach (ThoughtItem item in list)
            {
                string trig = DateTimeOffset.TryParse(item.TriggerAt, out DateTimeOffset dto) ? dto.ToLocalTime().ToString("MM-dd HH:mm") : item.TriggerAt;
                sb.AppendLine($"- #{item.Id} [{item.Status}/{item.Kind}/{item.TriggerType}] {item.Topic}：{item.Note} (触发 {trig})");
            }
            return sb.ToString().TrimEnd();
        }
    }

    public string UpdateStatus(int? id, string? keyword, string newStatus)
    {
        lock (_lock)
        {
            ThoughtItem? item = FindLocked(id, keyword);
            if (item == null) return "未找到匹配的念头。";
            item.Status = newStatus;
            SaveLocked();
            return $"已将念头 #{item.Id} [{item.Topic}] 标记为 {newStatus}";
        }
    }

    public string RemoveThought(int? id, string? keyword)
    {
        lock (_lock)
        {
            ThoughtItem? item = FindLocked(id, keyword);
            if (item == null) return "未找到要删除的念头。";
            _state.Thoughts.Remove(item);
            SaveLocked();
            return $"已删除念头 #{item.Id} [{item.Topic}]";
        }
    }

    public string GetStatusText(DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            PruneOldLocked(now);
            int pending = _state.Thoughts.Count(x => x.Status == "pending");
            return $"{FormatBudgetLineLocked()} | 待触发念头: {pending} 条 | 启用={_cfg.Enabled}";
        }
    }

    public object GetStatusSnapshot(DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            PruneOldLocked(now);
            return new
            {
                enabled = _cfg.Enabled,
                dayKey = _state.Budget.DayKey,
                dailySentCount = _state.Budget.DailySentCount,
                dailySoftMax = _cfg.DailySoftMax,
                unansweredStreak = _state.Budget.UnansweredStreak,
                maxUnansweredStreak = _cfg.MaxUnansweredStreak,
                backoffFactor = _state.Budget.UnansweredStreak >= 2 ? 2 : 1,
                pendingThoughts = _state.Thoughts.Count(x => x.Status == "pending"),
                lastOwnerReplyAt = _state.Budget.LastOwnerReplyAt,
                lastProactiveAttemptAt = _state.Budget.LastProactiveAttemptAt,
                lastProactiveSentAt = _state.Budget.LastProactiveSentAt,
                lastScheduledDispatchAt = _state.Budget.LastScheduledDispatchAt,
                lastFiredTopic = _state.Budget.LastFiredTopic
            };
        }
    }

    /// <summary>主人发 QQ 消息（或桌宠主动互动）：清零未回计数并刷新刚聊完冷却。</summary>
    public void RecordOwnerActive(DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            _state.Budget.UnansweredStreak = 0;
            _state.Budget.LastOwnerReplyAt = now.ToString("O");
            SaveLocked();
        }
    }

    /// <summary>定时任务发出时记一下时间戳，避免 5 分钟内 AI 的相关回复被误算成自主念头额度。</summary>
    public void RecordScheduledDispatch(DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            _state.Budget.LastScheduledDispatchAt = now.ToString("O");
            SaveLocked();
        }
    }

    /// <summary>
    /// AI 主动发往 OwnerId 私聊成功时自动调用：
    /// 仅当距上次念头/漫想触发在 ThoughtWindowSeconds（默认 5m）内，
    /// 且 LastScheduledDispatchAt 没有比它更近时，才自动记 1 次自主额度与未回 +1，并消费该窗口防连发双计。
    /// </summary>
    public bool RecordOwnerOutbound(DateTimeOffset? nowOverride = null)
    {
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            if (!TryParseDto(_state.Budget.LastProactiveAttemptAt, out DateTimeOffset attemptAt))
                return false;

            double ageSec = (now - attemptAt).TotalSeconds;
            if (ageSec < 0 || ageSec > Math.Clamp(_cfg.ThoughtWindowSeconds, 30, 1800))
                return false;

            // 若定时提醒比念头尝试更近，则判定为定时提醒引发的回复，不污染自主额度
            if (TryParseDto(_state.Budget.LastScheduledDispatchAt, out DateTimeOffset schedAt) && schedAt >= attemptAt)
                return false;

            _state.Budget.DailySentCount++;
            _state.Budget.UnansweredStreak++;
            _state.Budget.LastProactiveSentAt = now.ToString("O");
            _state.Budget.LastProactiveAttemptAt = ""; // 消费窗口，防连发多句双计
            SaveLocked();
            return true;
        }
    }

    /// <summary>给 mem_reverie（记忆漫想）共用的 5 道门禁检查与窗口登记。</summary>
    public bool TryAllowExternalReverie(
        DateTimeOffset now,
        bool sleeping,
        bool studyFocusActive,
        bool isFullscreen,
        out string reason)
    {
        if (!_cfg.Enabled)
        {
            reason = "autonomy_disabled";
            return true;
        }

        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            PruneOldLocked(now);
            if (!CheckGatesLocked(now, sleeping, studyFocusActive, isFullscreen, out reason))
                return false;

            _state.Budget.LastProactiveAttemptAt = now.ToString("O");
            _state.Budget.LastFiredTopic = "记忆漫想";
            SaveLocked();
            reason = "ok";
            return true;
        }
    }

    /// <summary>检查并取出一条到期（time/either）或归座触发（on_return/either）的念头，输出极简纯事实一行。</summary>
    public bool TryPickDueThought(
        DateTimeOffset now,
        bool sleeping,
        bool studyFocusActive,
        bool isFullscreen,
        bool isReturnEvent,
        out ThoughtItem? picked,
        out string cleanLine,
        out string skipReason)
    {
        picked = null;
        cleanLine = "";
        if (!_cfg.Enabled)
        {
            skipReason = "disabled";
            return false;
        }

        lock (_lock)
        {
            EnsureDayRolloverLocked(now);
            bool dirty = PruneOldLocked(now);

            // 先标过期 pending
            foreach (ThoughtItem item in _state.Thoughts.Where(x => x.Status == "pending"))
            {
                if (TryParseDto(item.ExpiresAt, out DateTimeOffset exp) && now >= exp)
                {
                    item.Status = "expired";
                    dirty = true;
                }
            }

            if (!CheckGatesLocked(now, sleeping, studyFocusActive, isFullscreen, out skipReason))
            {
                if (dirty) SaveLocked();
                return false;
            }

            ThoughtItem? candidate = _state.Thoughts
                .Where(x => x.Status == "pending" && IsTriggerReady(x, now, isReturnEvent))
                .OrderBy(x => isReturnEvent && (x.TriggerType is "on_return" or "either") ? 0 : 1)
                .ThenBy(x => x.TriggerAt, StringComparer.Ordinal)
                .FirstOrDefault();

            if (candidate == null)
            {
                if (dirty) SaveLocked();
                skipReason = "no_due_thought";
                return false;
            }

            candidate.Status = "fired";
            candidate.FiredAt = now.ToString("O");
            _state.Budget.LastProactiveAttemptAt = now.ToString("O");
            _state.Budget.LastFiredTopic = candidate.Topic;
            SaveLocked();

            picked = candidate;
            cleanLine = $"{candidate.Kind}｜{candidate.Topic}：{candidate.Note}（今{_state.Budget.DailySentCount}/{_cfg.DailySoftMax}·未回{_state.Budget.UnansweredStreak}）";
            skipReason = "ok";
            return true;
        }
    }

    private bool CheckGatesLocked(
        DateTimeOffset now,
        bool sleeping,
        bool studyFocusActive,
        bool isFullscreen,
        out string reason)
    {
        if (sleeping) { reason = "sleeping"; return false; }
        if (IsInQuietHours(now.Hour, _cfg.QuietStartHour, _cfg.QuietEndHour)) { reason = "quiet_hours"; return false; }
        if (studyFocusActive) { reason = "study_focus"; return false; }
        if (_cfg.RespectFullscreen && isFullscreen) { reason = "fullscreen"; return false; }

        if (_state.Budget.DailySentCount >= Math.Max(1, _cfg.DailySoftMax))
        {
            reason = "daily_soft_max";
            return false;
        }
        if (_state.Budget.UnansweredStreak >= Math.Max(1, _cfg.MaxUnansweredStreak))
        {
            reason = "unanswered_backoff_pause";
            return false;
        }
        if (TryParseDto(_state.Budget.LastOwnerReplyAt, out DateTimeOffset lastReply) &&
            (now - lastReply).TotalMinutes < Math.Max(0, _cfg.AfterUserReplyCooldownMinutes))
        {
            reason = "recent_owner_chat";
            return false;
        }

        int backoff = _state.Budget.UnansweredStreak >= 2 ? 2 : 1;
        double minGap = Math.Max(1, _cfg.MinGapMinutes) * backoff;
        if (TryParseDto(_state.Budget.LastProactiveSentAt, out DateTimeOffset lastSent) &&
            (now - lastSent).TotalMinutes < minGap)
        {
            reason = "min_gap_sent";
            return false;
        }
        if (TryParseDto(_state.Budget.LastProactiveAttemptAt, out DateTimeOffset lastAtt) &&
            (now - lastAtt).TotalMinutes < minGap)
        {
            reason = "min_gap_attempt";
            return false;
        }

        reason = "ok";
        return true;
    }

    private static bool IsTriggerReady(ThoughtItem item, DateTimeOffset now, bool isReturnEvent)
    {
        string tt = (item.TriggerType ?? "time").Trim().ToLowerInvariant();
        bool timeDue = TryParseDto(item.TriggerAt, out DateTimeOffset trig) && now >= trig;
        return tt switch
        {
            "on_return" => isReturnEvent,
            "either" => isReturnEvent || timeDue,
            _ => timeDue
        };
    }

    public static bool IsInQuietHours(int hour, int startHour, int endHour)
    {
        if (startHour == endHour) return false;
        return startHour > endHour
            ? hour >= startHour || hour < endHour
            : hour >= startHour && hour < endHour;
    }

    private void EnsureDayRolloverLocked(DateTimeOffset now)
    {
        string today = now.ToString("yyyy-MM-dd");
        if (!string.Equals(_state.Budget.DayKey, today, StringComparison.Ordinal))
        {
            _state.Budget.DayKey = today;
            _state.Budget.DailySentCount = 0;
        }
    }

    private bool PruneOldLocked(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now.AddDays(-RetentionDays);
        int removed = _state.Thoughts.RemoveAll(x =>
            x.Status is "resolved" or "expired" or "fired" &&
            TryParseDto(string.IsNullOrEmpty(x.FiredAt) ? x.ExpiresAt : x.FiredAt, out DateTimeOffset dt) &&
            dt < cutoff);
        return removed > 0;
    }

    private ThoughtItem? FindLocked(int? id, string? keyword)
    {
        if (id.HasValue && id.Value > 0)
        {
            ThoughtItem? byId = _state.Thoughts.FirstOrDefault(x => x.Id == id.Value);
            if (byId != null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string kw = keyword.Trim();
            return _state.Thoughts.FirstOrDefault(x =>
                x.Topic.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                x.Note.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    private string FormatBudgetLineLocked()
    {
        int backoff = _state.Budget.UnansweredStreak >= 2 ? 2 : 1;
        return $"自主额度: 今 {_state.Budget.DailySentCount}/{_cfg.DailySoftMax} | 未回 {_state.Budget.UnansweredStreak}/{_cfg.MaxUnansweredStreak} | 退避 ×{backoff}";
    }

    private static string NormalizeKind(string? k)
    {
        string s = (k ?? "followup").Trim().ToLowerInvariant();
        return s switch
        {
            "hunch" or "预感" => "hunch",
            "care" or "关心" => "care",
            _ => "followup"
        };
    }

    private static string NormalizeTrigger(string? t)
    {
        string s = (t ?? "time").Trim().ToLowerInvariant();
        return s switch
        {
            "on_return" or "return" or "归座" => "on_return",
            "either" or "both" => "either",
            _ => "time"
        };
    }

    private static bool TryParseDto(string? s, out DateTimeOffset dto)
    {
        dto = DateTimeOffset.MinValue;
        return !string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(s, out dto);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            AutonomyStateFile? loaded = JsonSerializer.Deserialize<AutonomyStateFile>(json, JsonOptions);
            if (loaded != null)
            {
                _state = loaded;
                _state.Budget ??= new AutonomyBudget();
                _state.Thoughts ??= [];
                _nextId = _state.Thoughts.Count == 0 ? 1 : _state.Thoughts.Max(x => x.Id) + 1;
            }
        }
        catch
        {
            _state = new AutonomyStateFile();
            _nextId = 1;
        }
    }

    private void SaveLocked()
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = _filePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
