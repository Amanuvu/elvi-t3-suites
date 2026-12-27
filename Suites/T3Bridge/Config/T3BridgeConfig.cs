using System.Text.Json;

namespace Elvi.T3Bridge.Config;

public sealed class BridgeRouteConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string SourceUrl { get; set; } = "";
    public string SourceKind { get; set; } = "qq"; // "qq" | "event"
    public string ProjectPath { get; set; } = "";
    public string PreferredTitle { get; set; } = "";
    public string PinnedThreadId { get; set; } = "";
    public int MaxBatchCount { get; set; } = 20;

    /// <summary>该路由收到消息时是否打断正在跑的回合；null 表示默认打断，显式 false 才排队。</summary>
    public bool? InterruptWhenBusy { get; set; }

    /// <summary>是否在入站推送消息顶部自动附带一行精简环境状态（天气/在座/前台/专注）。</summary>
    public bool AttachContextLine { get; set; }

    /// <summary>状态行策略：always（每次都带）或 onChange（变化或超 10 分钟兜底才带）。</summary>
    public string ContextLineMode { get; set; } = "always";

    /// <summary>天气 /health 地址（留空跳过）。</summary>
    public string WeatherHealthUrl { get; set; } = "http://127.0.0.1:18771/health";

    /// <summary>黑盒 /health 地址（留空跳过）。</summary>
    public string BlackBoxHealthUrl { get; set; } = "http://127.0.0.1:18773/health";

    /// <summary>对应角色 EventSuite /health 地址（留空跳过）。</summary>
    public string EventHealthUrl { get; set; } = "";
}

public sealed class T3BridgeConfig
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18776;
    public string T3BaseDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
    public string T3ExePath { get; set; } = "";
    public string T3Entrypoint { get; set; } = "";
    public int WaitTimeoutSeconds { get; set; } = 60;
    public int ThreadCacheSeconds { get; set; } = 10;

    /// <summary>总开关：投递前若目标线程正在跑，先请求 T3 取消当前回合再投。</summary>
    public bool AutoInterruptBusyTurn { get; set; } = true;

    /// <summary>两次打断之间的最小间隔秒数；0 表示不设冷却，来一条打断一次。</summary>
    public int AutoInterruptCooldownSeconds { get; set; }

    /// <summary>打断后等待回合落定的秒数，超时也照常投递。</summary>
    public int AutoInterruptSettleSeconds { get; set; } = 6;

    /// <summary>QQ 路由收到首条消息后的连发合并防抖窗口（毫秒），0 表示不合并。</summary>
    public int QqMergeDebounceMs { get; set; } = 1500;

    /// <summary>MCP 凭据续签扫描间隔（秒）：从 provider 进程环境块读凭据写进共享文件。</summary>
    public int McpCredentialRefreshSeconds { get; set; } = 30;

    /// <summary>凭据最长保留小时数；超过就剔除，避免拿着早就失效的令牌。</summary>
    public int McpCredentialTtlHours { get; set; } = 12;

    /// <summary>provider 进程名（不带扩展名，支持逗号分隔多个），续签时按此集合找会话进程。</summary>
    public string ProviderProcessName { get; set; } = "vibe-acp,agy,codex,claude";

    /// <summary>宿主进程名（父链根），用来确认 provider 进程确实属于这个 T3。</summary>
    public string AgentHostProcessName { get; set; } = "T3 Code (Beta)";

    /// <summary>优先通过常驻 HTTP MCP 的 t3_thread_send（~20ms，自动附带来源标签）投递，失败无缝回落原生 CLI。</summary>
    public bool UseMcpHttpSend { get; set; } = true;

    /// <summary>允许打断的路由（QQ）在目标线程正忙时，优先走 mode="steer" 软暂停插话（保留进度、先回消息）；失败再回落硬打断。</summary>
    public bool PreferSteerPauseWhenBusy { get; set; } = true;

    public List<BridgeRouteConfig> Routes { get; set; } = [];

    public static T3BridgeConfig CreateDefault() => new()
    {
        Routes =
        [
            new BridgeRouteConfig
            {
                Name = "assistant-qq",
                Enabled = true,
                SourceUrl = "http://127.0.0.1:18767",
                SourceKind = "qq",
                ProjectPath = "",
                PreferredTitle = "Assistant",
                MaxBatchCount = 20
            },
            new BridgeRouteConfig
            {
                Name = "assistant-event",
                Enabled = true,
                SourceUrl = "http://127.0.0.1:18772",
                SourceKind = "event",
                ProjectPath = "",
                PreferredTitle = "Assistant",
                MaxBatchCount = 20
            }
        ]
    };

    public static T3BridgeConfig LoadOrCreate(string path)
    {
        if (!File.Exists(path))
        {
            T3BridgeConfig created = CreateDefault();
            created.Save(path);
            return created;
        }

        string json = File.ReadAllText(path);
        T3BridgeConfig? loaded = JsonSerializer.Deserialize<T3BridgeConfig>(json, JsonOpts);
        if (loaded == null)
        {
            loaded = CreateDefault();
            loaded.Save(path);
            return loaded;
        }

        if (loaded.Routes.Count == 0)
            loaded.Routes = CreateDefault().Routes;

        return loaded;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }
}
