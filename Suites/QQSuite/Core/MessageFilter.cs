using System.Text.RegularExpressions;
using Elvi.QQSuite.Config;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 移植自 Alife.Function.MessageFilter：入站时间戳/引导词注入、超长截断与出站正则规则校验。
/// </summary>
public sealed class MessageFilter(MessageFilterConfig config)
{
    private DateTime _lastTimestamp = DateTime.MinValue;
    private int _injectionCountdown;
    private readonly object _lock = new();

    public string ApplyInbound(string message, bool isGroup = false)
    {
        if (!config.Enabled || string.IsNullOrEmpty(message))
            return message;

        if (config.MaxMessageLength > 0 && message.Length > config.MaxMessageLength)
        {
            message = message[..config.MaxMessageLength] +
                $"\n(文本过长，超过 {config.MaxMessageLength} 字的部分已截断)";
        }

        lock (_lock)
        {
            if (config.EnableTimestamp)
            {
                TimeSpan interval = TimeSpan.FromSeconds(Math.Max(0, config.TimestampInterval));
                if (DateTime.Now - _lastTimestamp > interval)
                {
                    string format = string.IsNullOrWhiteSpace(config.TimestampFormat)
                        ? "yyyy-MM-dd HH:mm:ss"
                        : config.TimestampFormat;
                    message = $"[时间({DateTime.Now.ToString(format)})]\n{message}";
                    _lastTimestamp = DateTime.Now;
                }
            }

            if (_injectionCountdown <= 0)
            {
                if (!string.IsNullOrWhiteSpace(config.MessageAppend))
                    message = $"{message}\n{config.MessageAppend}";
                _injectionCountdown = Math.Max(0, config.InjectionInterval);
            }
            else
            {
                _injectionCountdown--;
            }
        }

        // 移植自 Alife 的回忆提示：命中关键词才追加一句，提醒角色先去翻记忆
        if ((!isGroup || config.RecallHintInGroup) &&
            config.RecallHintKeywords.Count > 0 &&
            !string.IsNullOrWhiteSpace(config.RecallHintText) &&
            config.RecallHintKeywords.Any(k => !string.IsNullOrWhiteSpace(k) &&
                message.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            message = $"{message}\n{config.RecallHintText}";
        }

        return message;
    }

    public (bool Allowed, string? CorrectionMessage) ValidateOutbound(string outboundMessage, string? lastInboundContext = null)
    {
        if (!config.Enabled)
            return (true, null);

        if (config.MaxOutboundLength > 0 && outboundMessage.Length > config.MaxOutboundLength)
        {
            return (false,
                $"[回复格式纠正] 出站消息过长（{outboundMessage.Length} > {config.MaxOutboundLength} 字），请精简或分条发送。");
        }

        string input = lastInboundContext ?? "";
        foreach (RegexReplyRuleConfig rule in config.MessageReplyRules)
        {
            if (!rule.Enabled)
                continue;
            try
            {
                bool inputMatched = string.IsNullOrEmpty(rule.InputRegex) ||
                    Regex.IsMatch(input, rule.InputRegex, RegexOptions.IgnoreCase);
                if (!inputMatched)
                    continue;

                bool outputMatched = string.IsNullOrEmpty(rule.OutputRegex) ||
                    Regex.IsMatch(outboundMessage, rule.OutputRegex, RegexOptions.IgnoreCase);
                if (!outputMatched)
                    return (false, $"[回复格式纠正]({rule.Name}) {rule.CorrectionMessage}");
            }
            catch
            {
                // 忽略用户配置中的非法正则表达式，避免阻塞正常发送
            }
        }

        return (true, null);
    }
}
