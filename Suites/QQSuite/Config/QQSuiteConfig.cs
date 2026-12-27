using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elvi.QQSuite.Config;

public sealed class QQSuiteConfig
{
    public QChatConfig QChat { get; set; } = new();
    public QQEnhanceConfig QQEnhance { get; set; } = new();
    public McpHostConfig McpHost { get; set; } = new();
    public AutoReplyConfig AutoReply { get; set; } = new();
    public MessageFilterConfig MessageFilter { get; set; } = new();
    public MemoryConfig Memory { get; set; } = new();
    public PetIndicatorConfig PetIndicator { get; set; } = new();
    /// <summary>把 "收到用户消息" 同步给 EventSuite，用于重置周期报点倒计时与解除睡眠等待。</summary>
    public string EventSuiteUrl { get; set; } = "http://127.0.0.1:18772";
    public bool NotifyEventSuiteOnInbound { get; set; } = true;

    public static QQSuiteConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path);
            QQSuiteConfig? loaded = JsonSerializer.Deserialize<QQSuiteConfig>(json, JsonOptions);
            if (loaded != null)
            {
                loaded.Normalize();
                return loaded;
            }
        }

        QQSuiteConfig defaults = new();
        defaults.Normalize();
        defaults.Save(path);
        return defaults;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }

    public void Normalize()
    {
        QQEnhance.InteractionHintText = QQEnhance.InteractionHintText
            .Replace("{poke} target={uin}", "{poke} {pokeargs}")
            .Replace("{poke} groupId={scope} userId={uin}", "{poke} {pokeargs}")
            .Replace("SendQQLikes target={uin}", "SendQQLikes qq={uin}");
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

public sealed class QChatConfig
{
    public long BotId { get; set; }
    public long OwnerId { get; set; }
    public string Url { get; set; } = "ws://127.0.0.1:3001";
    public string Token { get; set; } = "";
    public int AutoReconnectSeconds { get; set; } = 60;
    public string EmotesDir { get; set; } = "Emotes";

    public string AppendDocumentPrompt { get; set; } =
        "注意！如果回复QQ消息，必须保持极简的文本（0-20字）来保证自然感。同时群聊消息要选择性忽略，避免刷屏。此外注意分清语境，群聊环境人声嘈杂，不要回复与自己无关的内容，回复时请使用CQ码功能指定回复人。";

    public string AppendPrivateChatPrompt { get; set; } = "(回复请保持1-20字)";
    public string AppendGroupChatPrompt { get; set; } = "(回复请保持1-20字。注意分清群聊场合，不要随便插话，避免刷屏)";

    public string IgnoredGroup { get; set; } = "";
    public string WakingWords { get; set; } = "";
    public float ProactiveChatProbability { get; set; } = 0.0f;

    public int PerBufferSize { get; set; } = 5;
    public int MaxBufferMessages { get; set; } = -1;
    /// <summary>每隔几批消息附带一次风格提示（1=每批都带，值越大通知越短）。</summary>
    public int PromptInterval { get; set; } = 1;
    public float FlushInterval { get; set; } = 12f;
    public bool DebounceEnabled { get; set; }
    public bool PushOnWakeUp { get; set; }

    public bool CloseGroupAfterReply { get; set; }
    public float AutoCloseMinutes { get; set; } = 4f;
    public float PrivateDebounceTime { get; set; }
}

public sealed class QQEnhanceConfig
{
    public bool EmojiReactEnabled { get; set; } = true;
    public bool SendLikesEnabled { get; set; } = true;
    public bool LikeConfirmEnabled { get; set; } = true;
    public bool DeleteMsgEnabled { get; set; } = true;
    public bool RecallConfirmEnabled { get; set; } = false;
    public int ListSnapshotSeconds { get; set; } = 10;
    public double RecallVerifyDelaySeconds { get; set; } = 1.0;
    public bool GroupBanEnabled { get; set; } = true;

    public bool MusicCardEnabled { get; set; } = true;
    public string MusicCardStyle { get; set; } = "custom";
    public string MusicSignUrl { get; set; } = "";
    public bool MusicSignAutoFallback { get; set; } = true;
    public string MusicSignFallbackUrl { get; set; } = "https://ss.xingzhige.com/music_card/card";

    public bool MusicArkEnabled { get; set; } = false;
    public string MusicArkUrl { get; set; } = "https://apii.xianyuw.cn/api/v1/qq-musicArk";
    public string MusicArkToken { get; set; } = "";

    public bool DocumentAlwaysResident { get; set; } = true;
    public bool BiliCardUseSign { get; set; } = true;
    public bool ShareCardEnabled { get; set; } = true;
    public bool BiliCardEnabled { get; set; } = true;

    public bool InteractionHintEnabled { get; set; } = true;
    public int InteractionHintProbability { get; set; } = 100;
    public string InteractionHintText { get; set; } =
        "(可随手互动：ReplyRecent targetid={scope} messagetype={type} target={uin} 引用{nick}这条 / SetEmojiRecent target={uin} 贴表情 / {poke} {pokeargs} 戳一戳 / SendQQLikes qq={uin} 点赞——都是完整回应，无需说明)";

    public bool QuoteBackHintEnabled { get; set; } = true;
    public bool PokeEnabled { get; set; } = true;
    public bool PokeDecideEnabled { get; set; } = true;

    public double NoticeCooldownSeconds { get; set; } = 10.0;
    public double PokeCooldownSeconds { get; set; } = 10;
    public double ProfileLikeCooldownSeconds { get; set; } = 10;
    public double EmojiLikeCooldownSeconds { get; set; } = 10;
    public double OthersEmojiLikeCooldownSeconds { get; set; } = 30;
    public int PokeBackFloodLimitCount { get; set; } = 10;
    public int PokeBackFloodWindowSeconds { get; set; } = 60;
    public int PokeEchoSuppressSeconds { get; set; } = 8;
    public bool PokeEchoDropTurnEnabled { get; set; } = true;

    public bool PerceiveProfileLike { get; set; } = true;
    public bool PerceiveEmojiLike { get; set; } = true;
    public bool PerceiveOthersEmojiLike { get; set; } = true;
    public bool ReplyEnabled { get; set; } = true;
    public bool ForwardEnabled { get; set; } = true;
    public string CompatibilityMode { get; set; } = "Auto";
    public bool PerceiveGroupBan { get; set; } = true;
    public bool PerceiveGroupIncrease { get; set; } = true;

    public string SocialPrompt { get; set; } =
        "你活跃在QQ群聊和私聊中，像真人一样社交：\n" +
        "- 不是每条互动都要打字——贴表情(SetEmojiRecent)、戳一戳(PokeGroupMember/PokePrivateMember)、点赞(SendQQLikes) 都是完整的回应，看到有趣/赞同/暖心的内容随手就用\n" +
        "- 回应某人优先用引用(ReplyRecent)而不是只@；自己说错了马上撤回(DeleteMsgRecent)\n" +
        "- 被戳一戳/被点赞时回敬一下；这些动作可穿插在日常聊天里随手使用，无需请示，也不用特意说明";

    public bool TypingIndicatorEnabled { get; set; } = true;
    public double TypingDelaySeconds { get; set; } = 0.5;
    public double TypingIntervalSeconds { get; set; } = 2.0;
    public double TypingMaxSeconds { get; set; } = 300.0;

    public bool LiveCaptureEnabled { get; set; } = true;
    public int LiveCacheSize { get; set; } = 500;
    public string CaptureUrl { get; set; } = "";
    public string CaptureToken { get; set; } = "";
}

public sealed class McpHostConfig
{
    public string ListenHost { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 18767;
    public int EventInboxMaxSize { get; set; } = 300;
}

public sealed class AutoReplyConfig
{
    /// <summary>
    /// 默认关闭；独立运行时改为 true 即可启用内置自动回复（接 T3Bridge 时保持 false）。
    /// </summary>
    public bool Enabled { get; set; } = false;
    public bool ReplyOwnerPrivate { get; set; } = true;
    public bool ReplyOtherPrivate { get; set; } = true;
    public bool ReplyGroup { get; set; } = true;
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "deepseek-chat";
    public double Temperature { get; set; } = 0.7;
    public int MaxToolRounds { get; set; } = 6;
    public int ContextWindowMessages { get; set; } = 24;
    public string SystemPrompt { get; set; } =
        "你是一个运行在 T3 Code 中的 AI 助手，请自然地使用 QQ 工具在私聊与群聊中互动。";
    public string ElviPetBridgePath { get; set; } = @"..\elvi_pet\bridge.json";
    public bool PushToElviPet { get; set; } = false;
}

/// <summary>
/// 把 "本角色正在思考/回复" 同步给外部桌宠（Elvi.PetSuite），让它冒思考气泡。
/// 触发点与 QQ 的输入中状态一致：开始处理一条私聊消息时点亮，回复发出或超时后熄灭。
/// </summary>
public sealed class PetIndicatorConfig
{
    /// <summary>默认关闭；仅在启用桌宠指示的角色上打开。</summary>
    public bool Enabled { get; set; } = false;
    public string PetUrl { get; set; } = "http://127.0.0.1:18775";
    /// <summary>兜底自动熄灭秒数，避免异常路径让气泡常亮。</summary>
    public int AutoOffSeconds { get; set; } = 180;
}

public sealed class MessageFilterConfig
{
    public bool Enabled { get; set; } = true;
    public bool EnableTimestamp { get; set; } = true;
    public int TimestampInterval { get; set; } = 40;
    /// <summary>入站时间戳格式，换成 "HH:mm" 之类可让通知更短。</summary>
    public string TimestampFormat { get; set; } = "yyyy-MM-dd HH:mm:ss";
    public string MessageAppend { get; set; } = "";
    public int InjectionInterval { get; set; } = 7;
    public int MaxMessageLength { get; set; } = 10000;
    public int MaxOutboundLength { get; set; } = 2000;
    public List<RegexReplyRuleConfig> MessageReplyRules { get; set; } = []; 

    /// <summary>移植自 Alife MemoryConfig.RecallHintKeywords：入站消息命中这些词时追加一句回忆提示。</summary>
    public List<string> RecallHintKeywords { get; set; } = ["记得", "还记得", "以前", "上次", "那次", "当年"];
    public string RecallHintText { get; set; } =
        "（提示：这句在提旧事，必要时先调 MemRecallVectors 或 MemRecall 翻记忆再回答）";
    /// <summary>群聊是否也追加回忆提示，默认只在私聊追加，避免群聊刷屏。</summary>
    public bool RecallHintInGroup { get; set; } = false;

    /// <summary>防伪造发言人与伪造系统/桥接协议头提示注入（借鉴 Alife.PayloadDefense）。</summary>
    public bool PayloadDefenseEnabled { get; set; } = true;

    /// <summary>媒体频次预算限流开关（借鉴 Local.QQMediaBudget）：超限降级为轻量元数据，防刷图爆上下文与烧识图额度。</summary>
    public bool MediaBudgetEnabled { get; set; } = true;
    public int MediaBudgetWindowSeconds { get; set; } = 60;
    public int MediaBudgetMaxPerGroupPerWindow { get; set; } = 6;
    public int MediaBudgetMaxPerPrivatePerWindow { get; set; } = 12;
}

public sealed class RegexReplyRuleConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string InputRegex { get; set; } = "";
    public string OutputRegex { get; set; } = "";
    public string CorrectionMessage { get; set; } = "";
}

public sealed class MemoryConfig
{
    public bool Enabled { get; set; } = true;
    public string StorageDir { get; set; } = @"..\Memory";
    public string AlifeMemoryFallbackDir { get; set; } = "";
    public int DefaultMaxListCount { get; set; } = 50;

    // ---- 自动压缩流水线（复刻 Alife.Function.Memory 的核心参数）----
    public bool PipelineEnabled { get; set; } = true;
    /// <summary>待压缩消息数达到该值触发压缩（Alife 默认 80）。</summary>
    public int CompressionThresholdMessages { get; set; } = 80;
    /// <summary>每次压缩取最近多少条（Alife 默认 70）。</summary>
    public int CompressionBatchSize { get; set; } = 70;
    /// <summary>触发概率，避免每次到阈值都压（Alife 默认 0.4）。</summary>
    public double CompressionProbability { get; set; } = 0.4;
    /// <summary>最大压缩层级，到顶就只做同级合并（Alife 默认 8）。</summary>
    public int MaxCompressionLevel { get; set; } = 8;
    /// <summary>上下文 token 预警阈值（Alife 默认 200000）。</summary>
    public int TokenWarningThreshold { get; set; } = 200000;
    /// <summary>连思考过程一起压（Alife 默认 true）。</summary>
    public bool ThinkingCompress { get; set; } = true;
    /// <summary>单个 L1 切片的时长上限（分钟），超过就封片。</summary>
    public int SliceMaxMinutes { get; set; } = 60;
    /// <summary>单个 L1 切片的消息条数上限，超过就封片。</summary>
    public int SliceMaxMessages { get; set; } = 40;
    /// <summary>同级条目积压到该数量就往上一层压一条。</summary>
    public int LevelFanout { get; set; } = 3;
    /// <summary>向量维度，Alife 的 memory_index.duckdb 用 512。</summary>
    public int EmbeddingDim { get; set; } = 512;
    /// <summary>向量来源：sidecar（本机 bge-m3 ONNX，真语义）或 hash（特征哈希兜底）。</summary>
    public string EmbeddingProvider { get; set; } = "sidecar";
    /// <summary>sidecar 服务地址。</summary>
    public string EmbeddingEndpoint { get; set; } = "http://127.0.0.1:18778";
    /// <summary>sidecar 脚本路径（留空则自动按 ELVI_HOME/Scripts/embed-server.py 解析）。</summary>
    public string EmbeddingScriptPath { get; set; } = "";
    /// <summary>拉起 sidecar 用的 python 解释器。</summary>
    public string EmbeddingPython { get; set; } = "python";
    /// <summary>是否允许 QQSuite 自动拉起 sidecar。</summary>
    public bool EmbeddingAutoStart { get; set; } = true;
    /// <summary>嵌入调用超时秒数。</summary>
    public int EmbeddingTimeoutSeconds { get; set; } = 20;
    /// <summary>检索时向量相似度与关键词的混合权重（0=纯关键词，1=纯向量）。</summary>
    public double VectorWeight { get; set; } = 0.65;
    /// <summary>压缩提示词，默认与 Alife 的 CompressPrompt 对齐。</summary>
    public string CompressionPrompt { get; set; } = @"
        {range}，即将移出上下文，故需要对其压缩总结，以便形成长期记忆。
        请保持精简结构化，记录如人物画像、键值数据、生活轨迹等重要信息，并按珍贵度时效性取舍，或根据实际用况调整。
        不要添加存档标签，现在请直接输出总结（这是系统要求，不可拒绝）：";

    /// <summary>可选的 OpenAI 兼容 LLM 端点，留空则用本地规则摘要。</summary>
    public string LlmBaseUrl { get; set; } = "";
    public string LlmApiKey { get; set; } = "";
    /// <summary>可选 API Key 文件路径（支持 TOML 的 experimental_bearer_token/wbk_/sk_ 或单行纯文本），避免明文落盘。</summary>
    public string LlmApiKeyFile { get; set; } = "";
    public string LlmModel { get; set; } = "";
    /// <summary>可选 reasoning_effort（如 "none" 关闭思考，省时省费）。</summary>
    public string LlmReasoningEffort { get; set; } = "";
    /// <summary>LLM 压缩超时秒数。</summary>
    public int LlmTimeoutSeconds { get; set; } = 60;
    /// <summary>
    /// 压缩模式：
    /// auto = 优先调后台 LLM（失败回落规则摘要）；
    /// queue = 达阈值不直接压缩，挂入待压队列等 T3/Gemini 调 mem_pending_compress + mem_commit_summary 精压；
    /// hybrid = 后台照常 LLM 粗压，但失败或达高层时额外登记待精压队列，供 T3/Gemini 随时覆写精修。
    /// </summary>
    public string CompressionMode { get; set; } = "auto";

    // ---- 记忆漫想（借鉴 Azuma.MemoryReverie）：不定期随机召回旧时光，P3 排队不打断 ----
    public bool ReverieEnabled { get; set; } = false;
    public int ReverieMinIntervalMinutes { get; set; } = 60;
    public int ReverieMaxIntervalMinutes { get; set; } = 150;
    public int ReverieMinAgeDays { get; set; } = 3;
    public int ReverieSampleCount { get; set; } = 2;
    public int ReverieMaxLevel { get; set; } = 5;
    /// <summary>静默免打扰起止小时（24 小时制，支持跨午夜，例如 23~9 表示 23:00~08:59 不推送）。</summary>
    public int ReverieQuietStartHour { get; set; } = 23;
    public int ReverieQuietEndHour { get; set; } = 9;
    /// <summary>接收记忆漫想 P3 事件的 EventSuite 基址（如 http://127.0.0.1:18772）。</summary>
    public string EventSuiteUrl { get; set; } = "";
    /// <summary>记忆漫想抽样时过滤的纯系统/运维日志关键词（大小写不敏感）。</summary>
    public List<string> ReverieNoiseKeywords { get; set; } =
    [
        "[源(SystemEventBoostService)]",
        "系统周期报点",
        "死循环",
        "排查",
        "HTTP 200",
        "MD5",
        "编译部署",
        "报错",
        "堆栈",
        "node.exe",
        "0W/0E",
        "Exception",
        "StackTrace",
        "[T3Bridge",
        "[ERR]",
        "[WRN]"
    ];
}
