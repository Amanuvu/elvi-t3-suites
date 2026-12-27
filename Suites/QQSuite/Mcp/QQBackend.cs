using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Elvi.QQSuite.Config;
using Elvi.QQSuite.Core;

namespace Elvi.QQSuite.Mcp;

public interface IQQBackend
{
    Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default);
}

public sealed record InvokeRequest(string Tool, Dictionary<string, object?> Args);

/// <summary>
/// 进程内直连 QQSuiteEngine 的后端实现（供 --http 守护进程使用）。
/// </summary>
public sealed class LocalQQBackend(QQSuiteEngine engine) : IQQBackend
{
    public async Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default)
    {
        static string Str(Dictionary<string, JsonElement> a, string key, string def = "")
            => a.TryGetValue(key, out JsonElement el) ? (el.ValueKind == JsonValueKind.String ? el.GetString() ?? def : el.ToString()) : def;

        static string? OptStr(Dictionary<string, JsonElement> a, string key)
            => a.TryGetValue(key, out JsonElement el) && el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined
                ? (el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString())
                : null;

        static long Long(Dictionary<string, JsonElement> a, string key, long def = 0)
        {
            if (!a.TryGetValue(key, out JsonElement el)) return def;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out long vs)) return vs;
            return def;
        }

        static int Int(Dictionary<string, JsonElement> a, string key, int def = 0)
        {
            if (!a.TryGetValue(key, out JsonElement el)) return def;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int vs)) return vs;
            return def;
        }

        static bool Bool(Dictionary<string, JsonElement> a, string key, bool def = false)
        {
            if (!a.TryGetValue(key, out JsonElement el)) return def;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
            return def;
        }

        // ISO-8601 时间字符串 -> 毫秒时间戳，解析不出来返回 null（表示不限）
        static long? ParseMs(Dictionary<string, JsonElement> a, string key)
        {
            string raw = Str(a, key).Trim();
            if (raw.Length == 0) return null;
            if (DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeLocal, out DateTimeOffset dto))
                return dto.ToUnixTimeMilliseconds();
            return null;
        }

        switch ((toolName ?? "").Replace("_", "").ToLowerInvariant())
        {
            case "qstatus":
                return engine.GetStatusText();

            case "qreconnect":
                return await engine.ReconnectAsync();

            case "qgroupswitch":
            {
                long groupId = Long(args, "groupId");
                bool enabled = Bool(args, "enabled", true);
                engine.Buffers.QGroupSwitch(groupId, enabled);
                return $"群 {groupId} 主动监听已{(enabled ? "开启" : "关闭")}";
            }

            case "qpollevents":
            {
                int maxCount = Int(args, "maxCount", 20);
                bool consume = Bool(args, "consume", true);
                string kindFilter = Str(args, "kindFilter");
                List<QQEventItem> events = engine.PollEvents(maxCount, consume, kindFilter);
                if (events.Count == 0)
                    return "当前收件箱没有新事件。";
                return JsonSerializer.Serialize(events, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
            }

            case "qsettyping":
            {
                long userId = Long(args, "userId");
                bool active = Bool(args, "active", true);
                if (active) engine.StartTyping(userId);
                else engine.StopTyping(userId);
                return active ? $"已开始向 {userId} 发送输入中状态" : $"已停止向 {userId} 发送输入中状态";
            }

            case "qchat":
                return await engine.QChatAsync(
                    Str(args, "type"),
                    Long(args, "targetId"),
                    Str(args, "message"),
                    trackOwnerOutbound: !Bool(args, "_systemPush", false));

            case "qchatbatch":
            {
                List<string> msgs = [];
                if (args.TryGetValue("messages", out JsonElement msgEl))
                {
                    if (msgEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in msgEl.EnumerateArray())
                        {
                            string s = item.ValueKind == JsonValueKind.String ? (item.GetString() ?? "") : item.ToString();
                            if (!string.IsNullOrWhiteSpace(s))
                                msgs.Add(s);
                        }
                    }
                    else if (msgEl.ValueKind == JsonValueKind.String)
                    {
                        string raw = msgEl.GetString() ?? "";
                        msgs.AddRange(raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    }
                }
                return await engine.QChatBatchAsync(Str(args, "type"), Long(args, "targetId"), msgs, Int(args, "delayMs", 350));
            }

            case "qimage":
                return await engine.QImageAsync(Str(args, "type"), Long(args, "targetId"), Str(args, "image"));

            case "qfile":
                return await engine.QFileAsync(Str(args, "type"), Long(args, "targetId"), Str(args, "file"));

            case "qforward":
                return await engine.QForwardAsync(Str(args, "id"));

            case "qgrouphistory":
                return await engine.QGroupHistoryAsync(Long(args, "groupId"), Int(args, "count", 20));

            case "setemojirecent":
                return await engine.SetEmojiRecentAsync(
                    Str(args, "target"),
                    Int(args, "emojiId", 201),
                    Int(args, "index", 1),
                    Long(args, "messageId"),
                    Long(args, "targetId"),
                    Str(args, "messageType"),
                    Bool(args, "list"));

            case "sendqqlikes":
                return await engine.SendQQLikesAsync(Long(args, "qq"), Int(args, "times", 50));

            case "deletemsgrecent":
                return await engine.DeleteMsgRecentAsync(
                    Long(args, "targetId"),
                    Str(args, "target", "我"),
                    Str(args, "messageType"),
                    Int(args, "index", 1),
                    Long(args, "messageId"),
                    Bool(args, "list"));

            case "groupban":
                return await engine.GroupBanAsync(Long(args, "groupId"), Long(args, "userId"), Int(args, "duration", 600));

            case "pokegroupmember":
                return await engine.PokeGroupMemberAsync(Long(args, "groupId"), Long(args, "userId"));

            case "pokeprivatemember":
                return await engine.PokePrivateMemberAsync(Long(args, "userId"));

            case "pokeback":
                return await engine.PokeBackAsync(Str(args, "decide", "yes"), Long(args, "target"));

            case "replyrecent":
                return await engine.ReplyRecentAsync(
                    Str(args, "message"),
                    Str(args, "target"),
                    Int(args, "index", 1),
                    Long(args, "replyToId"),
                    Long(args, "targetId"),
                    Str(args, "messageType"),
                    Bool(args, "list"));

            case "forwardrecent":
                return await engine.ForwardRecentAsync(Long(args, "targetId"), Int(args, "count", 5), Str(args, "messageType"));

            case "sendforwardbyid":
                return await engine.SendForwardByIdAsync(Long(args, "targetId"), Long(args, "forwardId"), Str(args, "messageType"));

            case "sendforwardnew":
                return await engine.SendForwardNewAsync(Long(args, "targetId"), Str(args, "nodesJson"), Str(args, "messageType"));

            case "sendsharecard":
                return await engine.SendShareCardAsync(
                    Str(args, "url"),
                    Long(args, "targetId"),
                    OptStr(args, "title"),
                    OptStr(args, "desc"),
                    OptStr(args, "preview"),
                    Str(args, "messageType"));

            case "sendmusiccard":
                return await engine.SendMusicCardAsync(
                    Long(args, "targetId"),
                    Str(args, "type"),
                    Str(args, "platform", "search"),
                    Str(args, "musicId"),
                    Str(args, "style"));

            case "qgetmessages":
                return await engine.QGetMessagesAsync(Long(args, "groupId"), Long(args, "userId"), Int(args, "count", 10));

            case "memmemorize":
            {
                int memLevel = Int(args, "level", 1);
                string memName = Str(args, "name");
                string synopsis = Str(args, "synopsis");
                string memContent = Str(args, "content");
                string res = engine.Memory.Memorize(memLevel, memName, synopsis, memContent);
                if (res.StartsWith("已写入", StringComparison.Ordinal))
                    engine.Pipeline.IndexMemorizedEntry(memLevel, memName, synopsis, memContent);
                return res;
            }

            case "memrecall":
                return engine.Memory.Recall(Str(args, "index"));

            case "memforget":
            {
                string idx = Str(args, "index");
                string forgetRes = engine.Memory.Forget(idx);
                if (!string.IsNullOrWhiteSpace(idx) && forgetRes.StartsWith("已删除", StringComparison.Ordinal))
                    engine.Pipeline.Index.Remove(idx.Trim());
                return forgetRes;
            }

            case "memlist":
                return engine.Memory.ListMemories(
                    args.TryGetValue("level", out JsonElement lv) && lv.ValueKind == JsonValueKind.Number ? lv.GetInt32() : null,
                    Int(args, "maxCount", 50));

            case "memsearch":
                return engine.Memory.Search(Str(args, "query"), Int(args, "maxCount", 20));

            case "memsyncalife":
                return engine.Memory.SyncFromAlife(Bool(args, "overwrite", false));

            case "memstatus":
                return engine.Pipeline.Status();

            case "memreindex":
                return engine.Pipeline.ReindexAsync(Bool(args, "force", false));

            case "memcompress":
                return engine.Pipeline.CompressNow() ?? "没有可压缩的内容（同级条目未达合并门槛）";

            case "mempendingcompress":
                return engine.Pipeline.GetPendingCompress(
                    Int(args, "level", 0),
                    Int(args, "maxItems", 12),
                    Int(args, "maxCharsPerItem", 1200));

            case "memcommitsummary":
                return engine.Pipeline.CommitSummary(
                    Int(args, "sourceLevel", 1),
                    Str(args, "sourceNames"),
                    Str(args, "summary"),
                    Int(args, "targetLevel", 0),
                    Str(args, "replaceTargetName"),
                    Str(args, "startTime"),
                    Str(args, "endTime"));

            case "memreverie":
                return engine.Pipeline.GetReverie(
                    Int(args, "minAgeDays", -1),
                    Int(args, "count", -1),
                    Int(args, "maxLevel", -1));

            case "memfact":
                return engine.Pipeline.Facts.Handle(
                    Str(args, "action", "list"),
                    args.TryGetValue("id", out JsonElement fid) && fid.ValueKind == JsonValueKind.Number ? fid.GetInt32() : null,
                    Str(args, "category"),
                    Str(args, "key"),
                    Str(args, "value"),
                    Str(args, "source"),
                    args.TryGetValue("pinned", out JsonElement fp) && (fp.ValueKind == JsonValueKind.True || fp.ValueKind == JsonValueKind.False) ? fp.GetBoolean() : null,
                    Str(args, "keyword"),
                    Bool(args, "pinnedOnly", false));

            case "memrecallvectors":
            {
                string prompt = Str(args, "query");
                string keyword = Str(args, "keyword");
                int level = Int(args, "level", -1);
                int page = Math.Max(1, Int(args, "page", 1));
                int count = Math.Clamp(Int(args, "count", Int(args, "maxCount", 5)), 1, 50);

                MemoryIndexStore.SearchRequest req = new()
                {
                    Prompt = prompt,
                    Keyword = keyword,
                    Level = level >= 0 ? level : null,
                    Page = page,
                    Count = count,
                    MinEndTime = ParseMs(args, "startTime"),
                    MaxStartTime = ParseMs(args, "endTime")
                };

                MemoryIndexStore.SearchPage result = engine.Pipeline.Index.Search(req);
                if (result.Total == 0)
                    return (keyword.Length > 0 ? $"“{keyword}”" : "该条件")
                           + (level >= 0 ? $"在 {level} 级存档中" : "在所有层级中")
                           + "未匹配到内容。";

                int totalPages = (result.Total + count - 1) / count;
                System.Text.StringBuilder sb = new();
                sb.AppendLine($"“{(keyword.Length > 0 ? keyword : prompt)}”的检索结果（第 {page} 页，共 {totalPages} 页，合计 {result.Total} 条）：");
                for (int i = 0; i < result.Hits.Count; i++)
                {
                    MemoryIndexStore.SearchHit hit = result.Hits[i];
                    sb.AppendLine($"> {i + 1}");
                    sb.AppendLine($"[记忆存档({hit.Entry.Name})] 层级 L{hit.Entry.Level} 得分 {hit.Score:0.000}");
                    sb.AppendLine(MemoryIndexStore.HighlightKeyword(hit.Entry.Summary, keyword));
                }
                if (page < totalPages)
                    sb.AppendLine($"(还有 {result.Total - page * count} 条，可用 page={page + 1} 继续翻页)");
                if (result.Degraded)
                    sb.AppendLine("(警告：嵌入服务当前不可用，本次用特征哈希兜底排序，结果可能不准；稍候重试会自动拉起本地嵌入服务)");
                if (result.DimMismatch > 0)
                    sb.AppendLine($"(提示：有 {result.DimMismatch} 条旧向量维度不匹配，需要跑 MemReindex force=true 重建)");
                return sb.ToString().TrimEnd();
            }

            default:
                return $"未知工具: {toolName}";
        }
    }
}

/// <summary>
/// --stdio 代理后端：确保本地单例 HTTP 守护进程在线，并通过本机 HTTP 转发调用以共享同一 OneBot WebSocket 连接与实时缓存。
/// </summary>
public sealed class HttpProxyQQBackend(QQSuiteConfig config, string baseDir) : IQQBackend
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private string BaseUrl => $"http://{config.McpHost.ListenHost}:{config.McpHost.Port}";

    public async Task<string> InvokeAsync(string toolName, Dictionary<string, JsonElement> args, CancellationToken ct = default)
    {
        await EnsureDaemonAsync(ct);

        Dictionary<string, object?> rawArgs = args.ToDictionary(k => k.Key, v => (object?)v.Value);
        using HttpResponseMessage resp = await _http.PostAsJsonAsync(
            $"{BaseUrl}/api/invoke",
            new InvokeRequest(toolName, rawArgs),
            ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return $"[QQSuite Proxy Error {(int)resp.StatusCode}] {body}";

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out JsonElement r))
                return r.GetString() ?? "";
        }
        catch { }
        return body;
    }

    private async Task EnsureDaemonAsync(CancellationToken ct)
    {
        if (await IsHealthyAsync(ct))
            return;

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            string dllOrExe = Path.GetFileName(exePath);
            ProcessStartInfo psi;
            if (dllOrExe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                dllOrExe.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string entryAssembly = Path.Combine(AppContext.BaseDirectory, "Elvi.QQSuite.dll");
                psi = new ProcessStartInfo(exePath, $"\"{entryAssembly}\" --http")
                {
                    WorkingDirectory = baseDir,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
            }
            else
            {
                psi = new ProcessStartInfo(exePath, "--http")
                {
                    WorkingDirectory = baseDir,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
            }

            try
            {
                Process.Start(psi);
            }
            catch
            {
                // 若同时拉起则等待已存在守护就绪
            }
        }

        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(200, ct);
            if (await IsHealthyAsync(ct))
                return;
        }
        throw new InvalidOperationException($"无法连接或拉起 Elvi.QQSuite 守护进程 ({BaseUrl})");
    }

    private async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));
            using HttpResponseMessage resp = await _http.GetAsync($"{BaseUrl}/health", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
