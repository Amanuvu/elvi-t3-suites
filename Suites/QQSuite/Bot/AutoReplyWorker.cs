using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elvi.QQSuite.Config;
using Elvi.QQSuite.Core;
using Elvi.QQSuite.Mcp;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Bot;

/// <summary>
/// 可选独立自主 QQ 陪聊调度器（脱离 Alife 单跑时使用；默认关闭以避免与 Alife 客户端重复回复）。
/// </summary>
public sealed class AutoReplyWorker : IAsyncDisposable
{
    private readonly QQSuiteEngine _engine;
    private readonly LocalQQBackend _backend;
    private readonly string _baseDir;
    private readonly ILogger<AutoReplyWorker> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly List<JsonObject> _history = [];
    private CancellationTokenSource? _cts;

    public AutoReplyWorker(QQSuiteEngine engine, LocalQQBackend backend, string baseDir, ILogger<AutoReplyWorker> logger)
    {
        _engine = engine;
        _backend = backend;
        _baseDir = baseDir;
        _logger = logger;
    }

    public void Start()
    {
        if (!_engine.Config.AutoReply.Enabled)
            return;
        _cts = new CancellationTokenSource();
        _engine.Buffers.EventEmitted += OnEventEmitted;
        _logger.LogInformation("[AutoReply] 独立自主 QQ 响应器已启用 (Model={Model})", _engine.Config.AutoReply.Model);
    }

    public async ValueTask DisposeAsync()
    {
        _engine.Buffers.EventEmitted -= OnEventEmitted;
        if (_cts != null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
            _cts = null;
        }
        _turnLock.Dispose();
        _http.Dispose();
    }

    private void OnEventEmitted(QQEventItem item)
    {
        if (_cts == null || _cts.IsCancellationRequested)
            return;
        AutoReplyConfig cfg = _engine.Config.AutoReply;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Endpoint) || string.IsNullOrWhiteSpace(cfg.ApiKey))
            return;

        if (item.Kind == "private_message")
        {
            if (item.IsOwnerPriority && !cfg.ReplyOwnerPrivate) return;
            if (!item.IsOwnerPriority && !cfg.ReplyOtherPrivate) return;
        }
        else if (item.Kind == "group_message" && !cfg.ReplyGroup)
        {
            return;
        }

        _ = Task.Run(() => ProcessEventAsync(item, _cts.Token));
    }

    private async Task ProcessEventAsync(QQEventItem item, CancellationToken ct)
    {
        await _turnLock.WaitAsync(ct);
        bool startedTyping = !item.IsGroup && item.Kind == "private_message" && item.UserId > 0;
        try
        {
            if (startedTyping)
                _engine.StartTyping(item.UserId);

            // 消费该事件避免重复堆在收件箱
            _engine.Buffers.PollEvents(1, consume: true, item.Kind);

            string systemPrompt = BuildSystemPrompt();
            List<JsonObject> messages = [new JsonObject { ["role"] = "system", ["content"] = systemPrompt }];
            foreach (JsonObject old in _history)
                messages.Add(old.DeepClone().AsObject());
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = item.Content });

            JsonArray tools = BuildToolDefinitions();
            string finalReply = "";
            for (int round = 0; round < Math.Max(1, _engine.Config.AutoReply.MaxToolRounds); round++)
            {
                JsonObject? choiceMsg = await CallChatCompletionAsync(messages, tools, ct);
                if (choiceMsg == null)
                    break;

                messages.Add(choiceMsg.DeepClone().AsObject());
                if (choiceMsg["tool_calls"] is JsonArray toolCalls && toolCalls.Count > 0)
                {
                    foreach (JsonNode? tcNode in toolCalls)
                    {
                        if (tcNode is not JsonObject tc) continue;
                        string callId = tc["id"]?.GetValue<string>() ?? "";
                        string fnName = tc["function"]?["name"]?.GetValue<string>() ?? "";
                        string argJson = tc["function"]?["arguments"]?.GetValue<string>() ?? "{}";

                        Dictionary<string, JsonElement> parsedArgs = new(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(argJson);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            {
                                foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                                    parsedArgs[p.Name] = p.Value.Clone();
                            }
                        }
                        catch { }

                        string toolOutput = await _backend.InvokeAsync(fnName, parsedArgs, ct);
                        messages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = callId,
                            ["content"] = toolOutput
                        });
                    }
                    continue;
                }

                finalReply = choiceMsg["content"]?.GetValue<string>() ?? "";
                break;
            }

            _history.Add(new JsonObject { ["role"] = "user", ["content"] = item.Content });
            if (!string.IsNullOrWhiteSpace(finalReply))
                _history.Add(new JsonObject { ["role"] = "assistant", ["content"] = finalReply });
            int maxHistory = Math.Max(4, _engine.Config.AutoReply.ContextWindowMessages);
            while (_history.Count > maxHistory)
                _history.RemoveAt(0);

            if (!string.IsNullOrWhiteSpace(finalReply) && _engine.Config.AutoReply.PushToElviPet)
                PushToElviPet(finalReply);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AutoReply] 处理事件 {Seq} 失败", item.Sequence);
        }
        finally
        {
            if (startedTyping)
                _engine.StopTyping(item.UserId);
            _turnLock.Release();
        }
    }

    private string BuildSystemPrompt()
    {
        StringBuilder sb = new();
        sb.AppendLine(_engine.Config.AutoReply.SystemPrompt);
        sb.AppendLine();
        sb.AppendLine($"- 你的 QQ: {_engine.Store.GetBotId()}");
        sb.AppendLine($"- 主人 QQ: {_engine.Config.QChat.OwnerId}");
        sb.AppendLine(_engine.Config.QChat.AppendDocumentPrompt);
        if (!string.IsNullOrWhiteSpace(_engine.Config.QQEnhance.SocialPrompt))
        {
            sb.AppendLine();
            sb.AppendLine(_engine.Config.QQEnhance.SocialPrompt);
        }
        List<string> emotes = _engine.ListEmotesSummary();
        if (emotes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 可用表情库（可用 QImage 直接传入名称/分类发送）");
            foreach (string e in emotes) sb.AppendLine("- " + e);
        }
        return sb.ToString();
    }

    private async Task<JsonObject?> CallChatCompletionAsync(List<JsonObject> messages, JsonArray tools, CancellationToken ct)
    {
        AutoReplyConfig cfg = _engine.Config.AutoReply;
        string endpoint = cfg.Endpoint.TrimEnd('/') + "/chat/completions";
        JsonArray msgArr = new();
        foreach (JsonObject m in messages) msgArr.Add(m.DeepClone());

        JsonObject payload = new()
        {
            ["model"] = cfg.Model,
            ["messages"] = msgArr,
            ["tools"] = tools.DeepClone(),
            ["temperature"] = cfg.Temperature
        };

        using HttpRequestMessage req = new(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("[AutoReply] LLM 返回 {Code}: {Body}", (int)resp.StatusCode, body.Length > 300 ? body[..300] : body);
            return null;
        }
        JsonNode? root = JsonNode.Parse(body);
        return root?["choices"]?[0]?["message"]?.AsObject();
    }

    private void PushToElviPet(string message)
    {
        try
        {
            string rawPath = _engine.Config.AutoReply.ElviPetBridgePath;
            string bridgePath = Path.IsPathRooted(rawPath) ? rawPath : Path.GetFullPath(Path.Combine(_baseDir, rawPath));
            if (!File.Exists(bridgePath)) return;
            JsonObject state = JsonNode.Parse(File.ReadAllText(bridgePath))?.AsObject() ?? new JsonObject();
            state["pet_message"] = message.Length > 120 ? message[..120] + "..." : message;
            state["mood"] = "brat";
            state["last_message_time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            File.WriteAllText(bridgePath, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static JsonArray BuildToolDefinitions()
    {
        static JsonObject Fn(string name, string desc, JsonObject props, params string[] required) => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = new JsonArray(required.Select(r => JsonValue.Create(r)).ToArray())
                }
            }
        };

        static JsonObject P(string type, string desc) => new() { ["type"] = type, ["description"] = desc };

        return new JsonArray(
            Fn("QChat", "发送QQ私聊或群聊文本/CQ码消息", new JsonObject { ["type"] = P("string", "group或private"), ["targetId"] = P("integer", "群号或QQ号"), ["message"] = P("string", "消息内容") }, "type", "targetId", "message"),
            Fn("QImage", "发送图片或表情库图片", new JsonObject { ["type"] = P("string", "group或private"), ["targetId"] = P("integer", "群号或QQ号"), ["image"] = P("string", "URL/本地路径/表情库名称") }, "type", "targetId", "image"),
            Fn("SetEmojiRecent", "给群消息贴表情回应", new JsonObject { ["target"] = P("string", "目标QQ或昵称"), ["emojiId"] = P("integer", "表情ID，0=查表"), ["index"] = P("integer", "倒数第N条"), ["targetId"] = P("integer", "群号") }),
            Fn("ReplyRecent", "引用回复消息", new JsonObject { ["message"] = P("string", "回复内容"), ["target"] = P("string", "目标QQ或昵称"), ["targetId"] = P("integer", "群号或QQ"), ["messageType"] = P("string", "group或private") }, "message"),
            Fn("PokeGroupMember", "群内戳一戳", new JsonObject { ["groupId"] = P("integer", "群号"), ["userId"] = P("integer", "QQ号") }, "groupId", "userId"),
            Fn("PokePrivateMember", "私聊戳一戳", new JsonObject { ["userId"] = P("integer", "QQ号") }, "userId"),
            Fn("PokeBack", "回应被戳", new JsonObject { ["decide"] = P("string", "yes或no"), ["target"] = P("integer", "可选QQ") }, "decide"),
            Fn("SendQQLikes", "资料卡点赞", new JsonObject { ["qq"] = P("integer", "QQ号"), ["times"] = P("integer", "次数1-50") }, "qq"),
            Fn("DeleteMsgRecent", "撤回消息", new JsonObject { ["targetId"] = P("integer", "会话ID"), ["target"] = P("string", "目标"), ["index"] = P("integer", "倒数第N条") }),
            Fn("SendMusicCard", "点歌或发送B站视频卡片", new JsonObject { ["targetId"] = P("integer", "会话ID"), ["platform"] = P("string", "search/163/qq/kugou/bilibili"), ["musicId"] = P("string", "歌名/ID/BV号") }, "targetId", "musicId"),
            Fn("QGetMessages", "查询消息与真实ID", new JsonObject { ["groupId"] = P("integer", "群号"), ["userId"] = P("integer", "私聊QQ"), ["count"] = P("integer", "条数") })
        );
    }
}
