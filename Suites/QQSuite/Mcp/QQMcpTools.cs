using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Elvi.QQSuite.Mcp;

[McpServerToolType]
public sealed class QQMcpTools(IQQBackend backend)
{
    private static Dictionary<string, JsonElement> Pack(params (string key, object? value)[] pairs)
    {
        Dictionary<string, JsonElement> dict = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
        {
            if (value != null)
                dict[key] = JsonSerializer.SerializeToElement(value);
        }
        return dict;
    }

    [McpServerTool]
    [Description("查看 Elvi.QQSuite 连接状态、BotId、群聊监听状态、缓存消息数、待回应戳一戳、未读事件数与表情库清单。")]
    public Task<string> QStatus(CancellationToken ct = default) =>
        backend.InvokeAsync("QStatus", Pack(), ct);

    [McpServerTool]
    [Description("重新连接 OneBot v11 WebSocket 协议端。")]
    public Task<string> QReconnect(CancellationToken ct = default) =>
        backend.InvokeAsync("QReconnect", Pack(), ct);

    [McpServerTool]
    [Description("开启或关闭指定 QQ 群的主动监听状态。")]
    public Task<string> QGroupSwitch(
        [Description("群号")] long groupId,
        [Description("true=开启监听，false=关闭监听")] bool enabled = true,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QGroupSwitch", Pack(("groupId", groupId), ("enabled", enabled)), ct);

    [McpServerTool]
    [Description("拉取或查看后台收集的 QQ 收件箱事件（私聊消息、群聊唤醒消息、被戳、被赞、被贴表情、禁言、新成员进群通知）。")]
    public Task<string> QPollEvents(
        [Description("最多返回条数，1-100，默认20")] int maxCount = 20,
        [Description("true=取出并消费事件，false=仅查看不移除")] bool consume = true,
        [Description("可选按类型过滤：private_message / group_message / poke / profile_like / emoji_like / group_ban / group_increase")] string kindFilter = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("QPollEvents", Pack(("maxCount", maxCount), ("consume", consume), ("kindFilter", kindFilter)), ct);

    [McpServerTool]
    [Description("控制私聊对端的「正在输入中」状态提示。")]
    public Task<string> QSetTyping(
        [Description("对方 QQ 号")] long userId,
        [Description("true=开始发送输入中状态，false=停止")] bool active = true,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QSetTyping", Pack(("userId", userId), ("active", active)), ct);

    [McpServerTool]
    [Description("发送 QQ 私聊或群聊消息（支持纯文本与 CQ 码，如 [CQ:at,qq=123456]、[CQ:image,file=...]）。")]
    public Task<string> QChat(
        [Description("消息类型：group 或 private（可省略，自动推断）")] string type,
        [Description("目标群号或对方 QQ 号")] long targetId,
        [Description("要发送的文本或 CQ 码内容")] string message,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QChat", Pack(("type", type), ("targetId", targetId), ("message", message)), ct);

    [McpServerTool]
    [Description("按自然节奏批量连发多条 QQ 消息（一次调用替代多次串行 QChat）。")]
    public Task<string> QChatBatch(
        [Description("消息类型：group 或 private（可省略，自动推断）")] string type,
        [Description("目标群号或对方 QQ 号")] long targetId,
        [Description("要依次发送的短句数组")] string[] messages,
        [Description("句间间隔毫秒数（0~3000，默认 350）")] int delayMs = 350,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QChatBatch", Pack(("type", type), ("targetId", targetId), ("messages", messages), ("delayMs", delayMs)), ct);

    [McpServerTool]
    [Description("发送图片到 QQ（支持网址 url、本地绝对路径、或 Emotes 表情库名称/分类名随机发图）。")]
    public Task<string> QImage(
        [Description("消息类型：group 或 private（可省略，自动推断）")] string type,
        [Description("目标群号或对方 QQ 号")] long targetId,
        [Description("图片 URL、本地绝对路径或表情库名称/分类名")] string image,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QImage", Pack(("type", type), ("targetId", targetId), ("image", image)), ct);

    [McpServerTool]
    [Description("发送本地文件到 QQ 群聊或私聊。")]
    public Task<string> QFile(
        [Description("消息类型：group 或 private（可省略，自动推断）")] string type,
        [Description("目标群号或对方 QQ 号")] long targetId,
        [Description("本地文件绝对路径")] string file,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QFile", Pack(("type", type), ("targetId", targetId), ("file", file)), ct);

    [McpServerTool]
    [Description("查看合并转发消息的详细内容。")]
    public Task<string> QForward(
        [Description("合并转发消息 ID")] string id,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QForward", Pack(("id", id)), ct);

    [McpServerTool]
    [Description("获取最近的群聊消息记录（格式化可读版）。")]
    public Task<string> QGroupHistory(
        [Description("目标 QQ 群号")] long groupId,
        [Description("拉取条数，1-50，默认20")] int count = 20,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QGroupHistory", Pack(("groupId", groupId), ("count", count)), ct);

    [McpServerTool]
    [Description("给群消息贴表情回应（免ID一步到位；仅群聊支持）。常用：201=点赞 264=捂脸 182=笑哭 271=吃瓜 179=doge 268=问号脸；传 emojiId=0 查看完整对照表。")]
    public Task<string> SetEmojiRecent(
        [Description("目标用户QQ号或昵称，\"我\"表示自己")] string target = "",
        [Description("表情ID，默认201=点赞；传 0 查看完整表情ID对照表")] int emojiId = 201,
        [Description("贴倒数第几条，默认1=最近一条")] int index = 1,
        [Description("真实消息ID（传入则直接对该消息贴，忽略 target/index/list）")] long messageId = 0,
        [Description("目标群号（可省略，自动推断最近会话）")] long targetId = 0,
        [Description("消息类型：group或private，可省略")] string messageType = "",
        [Description("true=只列出 target 最近10条候选（不贴）")] bool list = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("SetEmojiRecent", Pack(
            ("target", target), ("emojiId", emojiId), ("index", index), ("messageId", messageId),
            ("targetId", targetId), ("messageType", messageType), ("list", list)), ct);

    [McpServerTool]
    [Description("给某人 QQ 资料卡点赞（好友/陌生人均可，默认50次，5×10分块调用）。")]
    public Task<string> SendQQLikes(
        [Description("目标 QQ 号")] long qq,
        [Description("点赞次数，1-50，默认50")] int times = 50,
        CancellationToken ct = default) =>
        backend.InvokeAsync("SendQQLikes", Pack(("qq", qq), ("times", times)), ct);

    [McpServerTool]
    [Description("撤回 QQ 消息（一步到位：默认撤 target 倒数第 index 条；或传 messageId 直接撤；或 list=true 先列候选）。")]
    public Task<string> DeleteMsgRecent(
        [Description("目标群号或对方QQ（可省略，自动推断）")] long targetId = 0,
        [Description("撤回谁的消息，默认\"我\"")] string target = "我",
        [Description("消息类型：group或private，可省略")] string messageType = "",
        [Description("撤回倒数第几条，默认1=最近一条")] int index = 1,
        [Description("真实消息ID（传入则直接撤该条）")] long messageId = 0,
        [Description("true=只列出最近10条候选（不撤回）")] bool list = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("DeleteMsgRecent", Pack(
            ("targetId", targetId), ("target", target), ("messageType", messageType),
            ("index", index), ("messageId", messageId), ("list", list)), ct);

    [McpServerTool]
    [Description("禁言或解除禁言 QQ 群成员（duration 秒，0 为解除禁言）。")]
    public Task<string> GroupBan(
        [Description("群号")] long groupId,
        [Description("QQ 号")] long userId,
        [Description("禁言时长(秒)，默认600，0为解除")] int duration = 600,
        CancellationToken ct = default) =>
        backend.InvokeAsync("GroupBan", Pack(("groupId", groupId), ("userId", userId), ("duration", duration)), ct);

    [McpServerTool]
    [Description("在 QQ 群聊中戳一戳指定成员（支持传自己 QQ 进行自戳）。")]
    public Task<string> PokeGroupMember(
        [Description("群号")] long groupId,
        [Description("QQ 号")] long userId,
        CancellationToken ct = default) =>
        backend.InvokeAsync("PokeGroupMember", Pack(("groupId", groupId), ("userId", userId)), ct);

    [McpServerTool]
    [Description("私聊戳一戳指定用户（支持传自己 QQ 进行自戳）。")]
    public Task<string> PokePrivateMember(
        [Description("QQ 号")] long userId,
        CancellationToken ct = default) =>
        backend.InvokeAsync("PokePrivateMember", Pack(("userId", userId)), ct);

    [McpServerTool]
    [Description("回应最近一次被戳：decide=\"yes\" 回戳 / \"no\" 忽略；多会话同时被戳时可传 target 指定 QQ。")]
    public Task<string> PokeBack(
        [Description("yes=回戳，no=忽略")] string decide = "yes",
        [Description("可选：指定回戳对象 QQ")] long target = 0,
        CancellationToken ct = default) =>
        backend.InvokeAsync("PokeBack", Pack(("decide", decide), ("target", target)), ct);

    [McpServerTool]
    [Description("引用回复消息（一步到位：默认引用 target 倒数第 index 条；或传 replyToId 直接引用；或 list=true 先列候选）。")]
    public Task<string> ReplyRecent(
        [Description("回复内容")] string message,
        [Description("目标用户QQ号或昵称，\"我\"表示自己")] string target = "",
        [Description("引用倒数第几条，默认1=最近一条")] int index = 1,
        [Description("被回复消息的真实ID")] long replyToId = 0,
        [Description("目标群号或对方QQ（可省略）")] long targetId = 0,
        [Description("消息类型：group或private，可省略")] string messageType = "",
        [Description("true=只列出候选（不发送）")] bool list = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("ReplyRecent", Pack(
            ("message", message), ("target", target), ("index", index), ("replyToId", replyToId),
            ("targetId", targetId), ("messageType", messageType), ("list", list)), ct);

    [McpServerTool]
    [Description("把某群或私聊最近 N 条消息混排合并转发（纯文本/图片/表情走CQ内容节点，文件/卡片/嵌套转发走ID节点）。")]
    public Task<string> ForwardRecent(
        [Description("目标群号或对方QQ")] long targetId,
        [Description("转发条数，1-50，默认5")] int count = 5,
        [Description("消息类型：group 或 private（私聊务必传 private）")] string messageType = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("ForwardRecent", Pack(("targetId", targetId), ("count", count), ("messageType", messageType)), ct);

    [McpServerTool]
    [Description("转发一条已有的合并转发消息到指定群或私聊。")]
    public Task<string> SendForwardById(
        [Description("目标群号或对方QQ")] long targetId,
        [Description("合并转发消息的消息ID（来自 QGetMessages，可为负）")] long forwardId,
        [Description("消息类型：group 或 private")] string messageType = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("SendForwardById", Pack(("targetId", targetId), ("forwardId", forwardId), ("messageType", messageType)), ct);

    [McpServerTool]
    [Description("构造并发送新的合并转发消息。nodesJson 为 JSON 数组：[{\"name\":\"昵称\",\"uin\":123456,\"content\":\"内容\"},{\"id\":-12345}]。")]
    public Task<string> SendForwardNew(
        [Description("目标群号或对方QQ")] long targetId,
        [Description("节点 JSON 数组")] string nodesJson,
        [Description("消息类型：group 或 private")] string messageType = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("SendForwardNew", Pack(("targetId", targetId), ("nodesJson", nodesJson), ("messageType", messageType)), ct);

    [McpServerTool]
    [Description("把任意公网网页链接做成 QQ 分享卡片发送（标题/描述/预览图留空时自动抓取 OG 信息，含 SSRF 防护）。")]
    public Task<string> SendShareCard(
        [Description("跳转链接（http/https）")] string url,
        [Description("目标群号或对方QQ")] long targetId,
        [Description("卡片标题（可留空自动抓取）")] string? title = null,
        [Description("卡片描述（可留空自动抓取）")] string? desc = null,
        [Description("预览图URL（可留空自动抓取）")] string? preview = null,
        [Description("消息类型：group或private")] string messageType = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("SendShareCard", Pack(
            ("url", url), ("targetId", targetId), ("title", title), ("desc", desc), ("preview", preview), ("messageType", messageType)), ct);

    [McpServerTool]
    [Description("点歌或发 B站视频卡片到 QQ。platform=search/163/qq/kugou/kuwo/migu/bilibili；style=163/custom/record（留空按配置）。")]
    public Task<string> SendMusicCard(
        [Description("目标群号或对方QQ")] long targetId,
        [Description("消息类型：private或group，可省略")] string type = "",
        [Description("平台：search（网易云搜索）/163/qq/kugou/kuwo/migu/bilibili")] string platform = "search",
        [Description("歌名关键词、平台音乐ID或B站BV号/链接")] string musicId = "",
        [Description("样式：163=原生卡 / custom=自定义卡 / record=语音条")] string style = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("SendMusicCard", Pack(
            ("targetId", targetId), ("type", type), ("platform", platform), ("musicId", musicId), ("style", style)), ct);

    [McpServerTool]
    [Description("查询群聊/私聊最近消息及每条真实 [消息ID:xxx]（可为负，带已撤回标记；15秒内同会话限查2次）。")]
    public Task<string> QGetMessages(
        [Description("群号（私聊时传0）")] long groupId = 0,
        [Description("QQ号（仅私聊时需要）")] long userId = 0,
        [Description("获取条数，1-50，默认10")] int count = 10,
        CancellationToken ct = default) =>
        backend.InvokeAsync("QGetMessages", Pack(("groupId", groupId), ("userId", userId), ("count", count)), ct);

    [McpServerTool]
    [Description("写入或更新分层持久记忆存档（按 level-name 存放在工作区 Memory 目录）。")]
    public Task<string> MemMemorize(
        [Description("记忆等级（如 1=日常、10=重要偏好、100=核心契约）")] int level,
        [Description("记忆名称")] string name,
        [Description("简述（始终可见，方便检索）")] string synopsis,
        [Description("具体记忆内容")] string content,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemMemorize", Pack(("level", level), ("name", name), ("synopsis", synopsis), ("content", content)), ct);

    [McpServerTool]
    [Description("按索引（如 1-命名纪念）读取持久记忆存档的完整内容。")]
    public Task<string> MemRecall(
        [Description("存档索引（格式 level-name）")] string index,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemRecall", Pack(("index", index)), ct);

    [McpServerTool]
    [Description("删除指定的持久记忆存档。")]
    public Task<string> MemForget(
        [Description("存档索引（格式 level-name）")] string index,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemForget", Pack(("index", index)), ct);

    [McpServerTool]
    [Description("列出持久记忆存档目录与简述列表。")]
    public Task<string> MemList(
        [Description("可选：按等级过滤（不传则列全部）")] int? level = null,
        [Description("最多返回条数，默认50")] int maxCount = 50,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemList", Pack(("level", level), ("maxCount", maxCount)), ct);

    [McpServerTool]
    [Description("按关键词搜索持久记忆存档的简述与正文。")]
    public Task<string> MemSearch(
        [Description("搜索关键词")] string query,
        [Description("最多返回条数，默认20")] int maxCount = 20,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemSearch", Pack(("query", query), ("maxCount", maxCount)), ct);

    [McpServerTool]
    [Description("从外部配置的 AlifeMemoryFallbackDir 目录增量同步历史 L1~L100 记忆存档到当前工作区 Memory。")]
    public Task<string> MemSyncAlife(
        [Description("是否覆盖已存在的同名记忆，默认 false")] bool overwrite = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemSyncAlife", Pack(("overwrite", overwrite)), ct);

    [McpServerTool]
    [Description("查看记忆压缩流水线状态：索引条目、各层数量、待压缩缓冲、阈值与上次压缩时间。")]
    public Task<string> MemStatus(CancellationToken ct = default) =>
        backend.InvokeAsync("MemStatus", Pack(), ct);

    [McpServerTool]
    [Description("把磁盘上已有的 L1~L100 记忆存档重建进向量索引。force=true 会清空索引并用当前嵌入模型全量重算（换模型或维度变化后必须用）。")]
    public Task<string> MemReindex(
        [Description("是否全量重算所有向量，默认 false 只补缺失条目")] bool force = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemReindex", Pack(("force", force)), ct);

    [McpServerTool]
    [Description("立即执行一次记忆压缩：封存当前切面并按阈值与层级归并，返回产出条目。")]
    public Task<string> MemCompress(CancellationToken ct = default) =>
        backend.InvokeAsync("MemCompress", Pack(), ct);

    [McpServerTool]
    [Description("拉取待 Gemini 精压的记忆批次（优先取 pending_compress.json 队列，否则按层级挑待合并条目），返回源条目名与截断正文供总结。")]
    public Task<string> MemPendingCompress(
        [Description("指定源层级（1~7）；0=自动优先队列或最高待合层级")] int level = 0,
        [Description("最多返回条目数，1~50，默认 12")] int maxItems = 12,
        [Description("每条正文最大字符数，120~4000，默认 1200")] int maxCharsPerItem = 1200,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemPendingCompress", Pack(
            ("level", level), ("maxItems", maxItems), ("maxCharsPerItem", maxCharsPerItem)), ct);

    [McpServerTool]
    [Description("将 T3/Gemini 亲自写好的记忆总结写入目标层级存档（支持新建或覆写已有粗压条目），自动更新向量索引并清理待精压队列。")]
    public Task<string> MemCommitSummary(
        [Description("源层级，如 1")] int sourceLevel,
        [Description("源条目名列表，英文逗号分隔（来自 mem_pending_compress）")] string sourceNames,
        [Description("高质量中文结构化总结正文")] string summary,
        [Description("目标层级（0=sourceLevel+1）")] int targetLevel = 0,
        [Description("可选：要覆写精修的已有存档名（如 L2/L8 粗压条目）")] string replaceTargetName = "",
        [Description("可选：ISO-8601 起始时间，留空自动取源条目范围")] string startTime = "",
        [Description("可选：ISO-8601 结束时间，留空自动取源条目范围")] string endTime = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemCommitSummary", Pack(
            ("sourceLevel", sourceLevel), ("sourceNames", sourceNames), ("summary", summary),
            ("targetLevel", targetLevel), ("replaceTargetName", replaceTargetName),
            ("startTime", startTime), ("endTime", endTime)), ct);

    [McpServerTool]
    [Description("随机召回若干条早期旧时光记忆片段，供自由遐想与自然回味（借鉴 Azuma.MemoryReverie）。")]
    public Task<string> MemReverie(
        [Description("至少多少天前的旧记忆，-1=用配置默认")] int minAgeDays = -1,
        [Description("召回条数（1~5），-1=用配置默认")] int count = -1,
        [Description("最高层级（1~10），-1=用配置默认")] int maxLevel = -1,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemReverie", Pack(
            ("minAgeDays", minAgeDays), ("count", count), ("maxLevel", maxLevel)), ct);

    [McpServerTool]
    [Description("轻量结构化事实卡（持久化至 Memory/facts.json，同 key 原地更新并保留最近 5 条变更留痕）。action=list / set / get / remove / digest / categories。")]
    public Task<string> MemFact(
        [Description("操作：list / set / get / remove / digest / categories")] string action = "list",
        [Description("事实卡编号 #ID（get/remove 可选）")] int? id = null,
        [Description("分类：学业 / 健康 / 偏好 / 设备 / 作息 / 工程 / 关系 / 其他")] string category = "",
        [Description("唯一短键（set 必填，get/remove 可选，如「毕设课题」「面部护理」）")] string key = "",
        [Description("当前权威值（set 必填）")] string value = "",
        [Description("来源备注（set 可选，如「2026-01-01 用户确认」）")] string source = "",
        [Description("是否置顶进 digest 速览（set 可选）")] bool? pinned = null,
        [Description("关键词过滤（list 可选）")] string keyword = "",
        [Description("list 时是否仅看置顶条目")] bool pinnedOnly = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemFact", Pack(
            ("action", action), ("id", id), ("category", category), ("key", key),
            ("value", value), ("source", source), ("pinned", pinned),
            ("keyword", keyword), ("pinnedOnly", pinnedOnly)), ct);

    [McpServerTool]
    [Description("检索记忆存档，语义与 Alife 的 SearchMemoryArchive 一致：关键词硬过滤圈定范围，向量在范围内排序，命中关键词额外加分，支持层级、时间窗与分页。返回存档 id、层级、得分与摘要高亮行，正文可用 MemRecall 读。")]
    public Task<string> MemRecallVectors(
        [Description("向量检索提示词，为空则按时间排序")] string query = "",
        [Description("精准匹配关键词（只有一个，不要带空格；为空则不做关键词过滤）")] string keyword = "",
        [Description("存档层级，如 1、2、3；不传或 -1 表示不限层级")] int level = -1,
        [Description("页码，从 1 开始")] int page = 1,
        [Description("每页条数，默认 5")] int count = 5,
        [Description("ISO-8601 起始时间（按存档结束时间过滤），不填则不限")] string startTime = "",
        [Description("ISO-8601 结束时间（按存档开始时间过滤），不填则不限")] string endTime = "",
        CancellationToken ct = default) =>
        backend.InvokeAsync("MemRecallVectors", Pack(
            ("query", query), ("keyword", keyword), ("level", level),
            ("page", page), ("count", count),
            ("startTime", startTime), ("endTime", endTime)), ct);
}
