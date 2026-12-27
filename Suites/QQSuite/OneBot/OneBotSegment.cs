using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elvi.QQSuite.OneBot;

/// <summary>
/// OneBot CQ 码与富文本消息段转换工具。
/// </summary>
public static class OneBotSegment
{
    public static string GetSpeakerTag(this OneBotBasicMessageEvent basicMessage)
    {
        string sayerLabel = basicMessage is OneBotMessageEvent messageEvent
            ? $"{basicMessage.UserId}({(!string.IsNullOrEmpty(messageEvent.Sender?.Card) ? messageEvent.Sender!.Card : messageEvent.Sender?.Nickname)})"
            : $"{basicMessage.UserId}";
        return $"[{sayerLabel}]";
    }

    public static string? GetPrivateName(this OneBotBasicMessageEvent basicMessage)
    {
        if (basicMessage is OneBotMessageEvent messageEvent)
            return messageEvent.Sender?.Nickname;
        return null;
    }

    public static string? GetGroupName(this OneBotBasicMessageEvent basicMessage)
    {
        if (basicMessage is OneBotMessageEvent messageEvent)
            return messageEvent.GroupName;
        return null;
    }

    public static async Task<string> GetReadableMessage(this OneBotMessageEvent messageEvent, OneBotClient oneBotClient)
    {
        string content = string.IsNullOrEmpty(messageEvent.RawMessage) && messageEvent.Message is JsonElement elem
            ? elem.ToCQString()
            : messageEvent.RawMessage;
        content = FilterFace(content);
        content = FilterAt(content);
        content = await FilterReply(content, oneBotClient);
        content = await FilterFile(content, messageEvent.GroupId, oneBotClient);
        content = FilterForward(content);
        content = FilterImage(content);
        content = FilterRecord(content);
        return content;
    }

    public static string GetReadableForwardContent(JsonElement content)
    {
        string text = content.ToCQString();
        text = FilterFace(text);
        text = FilterAt(text);
        text = FilterForward(text, isNested: true);
        text = FilterImage(text);
        text = FilterRecord(text);
        return text;
    }

    public static string ToCQString(this JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString() ?? "";

        if (element.ValueKind == JsonValueKind.Array)
        {
            StringBuilder sb = new();
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out JsonElement typeElem))
                    continue;
                string type = typeElem.GetString() ?? "";
                if (!item.TryGetProperty("data", out JsonElement dataElem) || dataElem.ValueKind != JsonValueKind.Object)
                    continue;

                if (type == "text")
                {
                    if (dataElem.TryGetProperty("text", out JsonElement textElem))
                        sb.Append(textElem.GetString());
                }
                else
                {
                    sb.Append($"[CQ:{type}");
                    foreach (JsonProperty prop in dataElem.EnumerateObject())
                    {
                        string val = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? ""
                            : prop.Value.GetRawText();
                        sb.Append($",{prop.Name}={val}");
                    }
                    sb.Append(']');
                }
            }
            return sb.ToString();
        }

        return "";
    }

    public static string FormatForwardList(string forwardId, List<OneBotForwardMessage> messages)
    {
        StringBuilder sb = new();
        sb.AppendLine($"# 转发消息内容 (ID: {forwardId})");
        foreach (OneBotForwardMessage msg in messages)
        {
            string readableContent = GetReadableForwardContent(msg.Content);
            sb.AppendLine($"## {msg.Sender?.UserId}({msg.Sender?.Nickname})：");
            sb.AppendLine(readableContent);
        }
        return sb.ToString();
    }

    public static string FilterFace(string text) =>
        Regex.Replace(text, @"\[CQ:face,.*?id=(?<id>\d+).*?\]", "[表情: ${id}]");

    public static string FilterForward(string text, bool isNested = false)
    {
        string label = isNested ? "嵌套转发消息" : "转发消息";
        return Regex.Replace(text, @"\[CQ:forward,.*?id=(?<id>[^,\]]+).*?\]", $"[{label}: ${{id}}]");
    }

    public static string FilterAt(string text) =>
        Regex.Replace(text, @"\[CQ:at,.*?qq=(?<qq>\d+)[^\]]*\]", "@${qq}");

    public static async Task<string> FilterReply(string text, OneBotClient client)
    {
        MatchCollection matches = Regex.Matches(text, @"\[CQ:reply,.*?id=(?<id>-?\d+)[^\]]*\]");
        foreach (Match match in matches)
        {
            if (long.TryParse(match.Groups["id"].Value, out long replyId))
            {
                OneBotMessageEvent? quoted = null;
                try { quoted = await client.GetMessage(replyId); } catch { }
                string quotedInfo = quoted != null
                    ? $"[对“{quoted.UserId}：{await quoted.GetReadableMessage(client)}”的回复]"
                    : "[对其他消息的回复]";
                text = text.Replace(match.Value, quotedInfo);
            }
        }
        return text;
    }

    public static string FilterImage(string text)
    {
        text = Regex.Replace(text, @"\[CQ:image,.*?path=(?<path>[^,\]]+).*?\]", "[图片: ${path}]");
        text = Regex.Replace(text, @"\[CQ:image,.*?url=(?<url>[^,\]]+).*?\]", "[图片: ${url}]");
        text = Regex.Replace(text, @"\[CQ:image,.*?file=(?<file>[^,\]]+).*?\]", "[图片: ${file}]");
        text = Regex.Replace(text, @"\[CQ:image[^\]]*\]", "[图片]");
        return text;
    }

    public static string FilterRecord(string text)
    {
        text = Regex.Replace(text, @"\[CQ:record,.*?path=(?<path>[^,\]]+).*?\]", "[音频: ${path}]");
        text = Regex.Replace(text, @"\[CQ:record,.*?url=(?<url>[^,\]]+).*?\]", "[音频: ${url}]");
        text = Regex.Replace(text, @"\[CQ:record,.*?file=(?<file>[^,\]]+).*?\]", "[音频: ${file}]");
        text = Regex.Replace(text, @"\[CQ:record[^\]]*\]", "[音频]");
        return text;
    }

    public static async Task<string> FilterFile(string text, long groupId, OneBotClient client)
    {
        MatchCollection matches = Regex.Matches(text, @"\[CQ:file,.*?\]");
        foreach (Match match in matches)
        {
            string segment = match.Value;
            string fileId = Regex.Match(segment, @"file_id=(?<id>[^,\]]+)").Groups["id"].Value;
            string fileName = Regex.Match(segment, @"file=(?<name>[^,\]]+)").Groups["name"].Value;

            if (string.IsNullOrEmpty(fileId))
                continue;

            OneBotFile? fileInfo = null;
            try
            {
                fileInfo = groupId != 0
                    ? await client.GetGroupFileUrl(groupId, fileId)
                    : await client.GetPrivateFileUrl(fileId);
            }
            catch { }

            string info = fileInfo != null
                ? $"[文件: {fileName}, 大小: {fileInfo.Size}b, 下载地址: {fileInfo.Url}]"
                : $"[文件: {fileName}]";
            text = text.Replace(segment, info);
        }
        return text;
    }

    public static long? GetAtID(this OneBotMessageEvent message)
    {
        string raw = string.IsNullOrEmpty(message.RawMessage) && message.Message is JsonElement elem
            ? elem.ToCQString()
            : message.RawMessage;
        return GetAtID(raw);
    }

    public static long? GetAtID(string rawMessage)
    {
        if (string.IsNullOrEmpty(rawMessage))
            return null;
        Match match = Regex.Match(rawMessage, @"\[CQ:at,.*?qq=(?<id>-?\d+)");
        if (!match.Success)
            return null;
        return long.TryParse(match.Groups["id"].Value, out long id) ? id : null;
    }

    public static long? GetReplyId(this OneBotMessageEvent message) => GetReplyId(message.RawMessage);

    public static long? GetReplyId(string rawMessage)
    {
        if (string.IsNullOrEmpty(rawMessage))
            return null;
        Match match = Regex.Match(rawMessage, @"\[CQ:reply,.*?id=(?<id>-?\d+)");
        if (!match.Success)
            return null;
        return long.TryParse(match.Groups["id"].Value, out long id) ? id : null;
    }

    public static bool HasFile(this OneBotMessageEvent message) => message.RawMessage.Contains("[CQ:file");

    public static string? GetFileId(this OneBotMessageEvent message)
    {
        Match match = Regex.Match(message.RawMessage, @"\[CQ:file,.*?file_id=(?<id>[^,\]]+)");
        return match.Success ? match.Groups["id"].Value : null;
    }

    public static string? GetFileName(this OneBotMessageEvent message)
    {
        Match match = Regex.Match(message.RawMessage, @"file=(?<name>[^,\]]+)");
        return match.Success ? match.Groups["name"].Value : null;
    }

    public static long? GetFileSize(this OneBotMessageEvent message)
    {
        Match match = Regex.Match(message.RawMessage, @"file_size=(?<size>\d+)");
        return match.Success && long.TryParse(match.Groups["size"].Value, out long result) ? result : null;
    }

    public static string? GetForwardId(this OneBotMessageEvent message)
    {
        Match match = Regex.Match(message.RawMessage, @"\[CQ:forward,.*?id=(?<id>[^,\]]+)");
        return match.Success ? match.Groups["id"].Value : null;
    }

    public static string GetPlainText(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : Regex.Replace(text, @"\[CQ:.*?\]", "").Trim();

    public static string FoldText(string s) => s.Length <= 15 ? s : s[..5] + "..." + s[^5..];

    public static string CqEscape(string s) =>
        s.Replace("&", "&amp;").Replace("[", "&#91;").Replace("]", "&#93;").Replace(",", "&#44;");

    // ==================== 供缓存与合并转发复用的消息段提取 ====================

    private static readonly HashSet<string> IdNodeSegmentTypes = ["file", "forward", "reply", "json", "music"];

    public static long ReadLong(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.TryGetInt64(out long v) ? v : 0,
        JsonValueKind.String => long.TryParse(e.GetString(), out long v) ? v : 0,
        _ => 0
    };

    public static long ReadPropLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement e) ? ReadLong(e) : 0;

    public static string ReadPropString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";

    public static string ExtractRawText(JsonElement root)
    {
        string raw = ReadPropString(root, "raw_message");
        if (!string.IsNullOrEmpty(raw))
            return raw;
        if (!root.TryGetProperty("message", out JsonElement me))
            return "";
        if (me.ValueKind == JsonValueKind.String)
            return me.GetString() ?? "";
        if (me.ValueKind == JsonValueKind.Array)
            return SegmentArrayToText(me);
        return "";
    }

    public static string SegmentArrayToText(JsonElement segments)
    {
        List<string> parts = [];
        foreach (JsonElement seg in segments.EnumerateArray())
        {
            if (seg.ValueKind != JsonValueKind.Object)
                continue;
            string type = ReadPropString(seg, "type");
            if (!seg.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                continue;
            switch (type)
            {
                case "text": parts.Add(ReadPropString(data, "text")); break;
                case "at": parts.Add($"[CQ:at,qq={ReadPropString(data, "qq")}]"); break;
                case "image": parts.Add("[图片]"); break;
                case "face": parts.Add("[表情]"); break;
                case "record": parts.Add("[语音]"); break;
                case "video": parts.Add("[视频]"); break;
                case "reply": parts.Add("[引用]"); break;
                case "forward": parts.Add("[合并转发]"); break;
                case "json": parts.Add("[卡片]"); break;
                case "file": parts.Add("[文件]"); break;
                case "music": parts.Add("[音乐]"); break;
            }
        }
        return string.Join("", parts);
    }

    public static (string text, bool idNodeOnly) ExtractFullText(JsonElement root)
    {
        bool idOnly = false;
        if (root.TryGetProperty("message", out JsonElement me) && me.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement seg in me.EnumerateArray())
            {
                if (seg.ValueKind == JsonValueKind.Object && IdNodeSegmentTypes.Contains(ReadPropString(seg, "type")))
                {
                    idOnly = true;
                    break;
                }
            }
        }
        string raw = ReadPropString(root, "raw_message");
        if (!string.IsNullOrEmpty(raw))
            return (raw, idOnly);
        if (me.ValueKind == JsonValueKind.Undefined)
            return ("", idOnly);
        if (me.ValueKind == JsonValueKind.String)
            return (me.GetString() ?? "", idOnly);
        return (SegmentArrayToFullText(me), idOnly);
    }

    public static string SegmentArrayToFullText(JsonElement segments)
    {
        List<string> parts = [];
        foreach (JsonElement seg in segments.EnumerateArray())
        {
            if (seg.ValueKind != JsonValueKind.Object)
                continue;
            string type = ReadPropString(seg, "type");
            if (!seg.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                continue;
            string MediaUrl() => ReadPropString(data, "url") is { Length: > 0 } u ? u : ReadPropString(data, "file");
            switch (type)
            {
                case "text": parts.Add(ReadPropString(data, "text")); break;
                case "at": parts.Add($"[CQ:at,qq={ReadPropString(data, "qq")}]"); break;
                case "face": parts.Add($"[CQ:face,id={ReadPropString(data, "id")}]"); break;
                case "image": parts.Add($"[CQ:image,file={MediaUrl()}]"); break;
                case "record": parts.Add($"[CQ:record,file={MediaUrl()}]"); break;
                case "video": parts.Add($"[CQ:video,file={MediaUrl()}]"); break;
                case "reply": break;
                case "forward": parts.Add("[合并转发]"); break;
                case "json": parts.Add("[卡片]"); break;
                case "file": parts.Add("[文件]"); break;
                case "music": parts.Add("[音乐]"); break;
            }
        }
        return string.Join("", parts);
    }
}
