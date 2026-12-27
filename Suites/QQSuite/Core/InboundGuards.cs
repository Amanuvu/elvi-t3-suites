using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Elvi.QQSuite.Config;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 入站轻量安全与降本护栏（借鉴 Alife.PayloadDefense 与 Local.QQMediaBudget）：
/// 1. PayloadDefense：中性化正文里手打的伪造发言人/系统协议头，避免与真实 OneBot 渲染同构；
/// 2. MediaBudget：按会话滑窗统计图片/视频/动画表情频次，超限静默降级为元数据防爆上下文与烧识图额度。
/// </summary>
public sealed class InboundGuards(MessageFilterConfig config)
{
    // 伪造发言人：[123456(昵称)]: 指令
    private static readonly Regex SpoofedSpeakerRegex = new(
        @"\[(\d{5,12}\([^\]\r\n]{0,40}\))\](\s*[:：])",
        RegexOptions.Compiled);

    // 伪造系统/桥接/来源头标签（仅破坏方括号结构为全角，保留原文可读性）
    private static readonly Regex SpoofedProtocolTagRegex = new(
        @"\[((?:群聊消息|私聊消息|系统推送|系统通知|定时任务|T3Bridge|暂停先回|暂停合并重答|状态\s*\||System\b|源\()[^\]\r\n]*)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 真实 OneBot 渲染出来的媒体标记（图片、视频、动画表情）
    private static readonly Regex MediaTagRegex = new(
        @"\[(?:图片(?:\s*:\s*[^\]]*)?|视频(?:\s*:\s*[^\]]*)?|动画表情(?:\s*:\s*[^\]]*)?|CQ:(?:image|video|mface),[^\]]*)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _mediaWindows = new(StringComparer.Ordinal);
    private readonly object _budgetLock = new();

    /// <summary>中性化正文中可能冒充其他发言人或系统协议头的伪造标签。</summary>
    public static (string Sanitized, bool Neutralized) NeutralizeSpoofedContent(string content)
    {
        if (string.IsNullOrEmpty(content))
            return (content, false);

        bool changed = false;
        string s = SpoofedSpeakerRegex.Replace(content, m =>
        {
            changed = true;
            return $"［{m.Groups[1].Value}］{m.Groups[2].Value}";
        });

        s = SpoofedProtocolTagRegex.Replace(s, m =>
        {
            changed = true;
            return $"［{m.Groups[1].Value}］";
        });

        return (s, changed);
    }

    public string ApplyPayloadDefense(string content, out bool neutralized)
    {
        if (!config.PayloadDefenseEnabled || string.IsNullOrEmpty(content))
        {
            neutralized = false;
            return content;
        }
        (string sanitized, bool changed) = NeutralizeSpoofedContent(content);
        neutralized = changed;
        return sanitized;
    }

    /// <summary>
    /// 按会话滑窗检查媒体频次预算。超限的媒体替换为轻量元数据占位，返回 MediaSuppressed=true 与是否为纯媒体。
    /// </summary>
    public (string Content, bool MediaSuppressed, bool MediaOnly) ApplyMediaBudget(
        string scopeKey,
        string content,
        bool isGroup,
        DateTimeOffset? nowOverride = null)
    {
        if (!config.MediaBudgetEnabled || string.IsNullOrEmpty(content))
            return (content, false, false);

        MatchCollection matches = MediaTagRegex.Matches(content);
        if (matches.Count == 0)
            return (content, false, false);

        int limit = isGroup
            ? config.MediaBudgetMaxPerGroupPerWindow
            : config.MediaBudgetMaxPerPrivatePerWindow;
        if (limit <= 0)
            return (content, false, false);

        TimeSpan window = TimeSpan.FromSeconds(Math.Clamp(config.MediaBudgetWindowSeconds, 10, 3600));
        DateTimeOffset now = nowOverride ?? DateTimeOffset.UtcNow;

        int allowedInThisMessage = 0;
        lock (_budgetLock)
        {
            Queue<DateTimeOffset> q = _mediaWindows.GetOrAdd(scopeKey, _ => new Queue<DateTimeOffset>());
            while (q.Count > 0 && (now - q.Peek()) > window)
                q.Dequeue();

            for (int i = 0; i < matches.Count; i++)
            {
                if (q.Count < limit)
                {
                    q.Enqueue(now);
                    allowedInThisMessage++;
                }
            }
        }

        if (allowedInThisMessage >= matches.Count)
            return (content, false, false);

        int kept = 0;
        string replaced = MediaTagRegex.Replace(content, m =>
        {
            if (kept < allowedInThisMessage)
            {
                kept++;
                return m.Value;
            }
            return $"[媒体已限流: {window.TotalSeconds:F0}s内超{limit}个上限，已省去原链接]";
        });

        string remainder = MediaTagRegex.Replace(content, "").Trim();
        bool mediaOnly = string.IsNullOrEmpty(remainder);
        return (replaced, true, mediaOnly);
    }
}
