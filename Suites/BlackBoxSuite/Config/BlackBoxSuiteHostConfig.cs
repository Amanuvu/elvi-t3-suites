using System.Text;
using System.Text.Json;
using Elvi.BlackBoxSuite.Core;

namespace Elvi.BlackBoxSuite.Config;

public sealed class BlackBoxSuiteHostConfig
{
    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18773;
    public int EventInboxMaxSize { get; set; } = 150;
    public string RoleName { get; set; } = "Default";

    // 跨套件主动推送（EventSuite 18772 + QQ 18769）
    public bool ForwardToEventHub { get; set; } = true;
    public string EventHubUrl { get; set; } = "http://127.0.0.1:18772/api/emit";
    public string QQSuiteUrl { get; set; } = "http://127.0.0.1:18769";
    public long DirectPushOwnerId { get; set; } = 0;
    /// <summary>off / offline / all</summary>
    public string DirectPushQQMode { get; set; } = "off";
    public string WebhookUrl { get; set; } = "";

    // 原版 BlackBoxConfig（完整保留全部感知、提醒与规则配置项）
    public BlackBoxConfig BlackBox { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static BlackBoxSuiteHostConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            BlackBoxSuiteHostConfig? loaded = JsonSerializer.Deserialize<BlackBoxSuiteHostConfig>(json, JsonOpts);
            if (loaded != null)
            {
                loaded.Normalize();
                return loaded;
            }
        }

        BlackBoxSuiteHostConfig cfg = new();
        // 默认关闭摄像头在座感知（需用户显式开启）
        cfg.BlackBox.EnableCameraSense = false;
        cfg.Normalize();
        cfg.Save(path);
        return cfg;
    }

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(ListenHost)) ListenHost = "127.0.0.1";
        if (HttpPort <= 0 || HttpPort > 65535) HttpPort = 18773;
        EventInboxMaxSize = Math.Clamp(EventInboxMaxSize, 20, 1000);
        if (string.IsNullOrWhiteSpace(RoleName)) RoleName = "Default";
        if (string.IsNullOrWhiteSpace(EventHubUrl)) EventHubUrl = "http://127.0.0.1:18772/api/emit";
        EventHubUrl = EventHubUrl.Trim();
        if (string.IsNullOrWhiteSpace(QQSuiteUrl)) QQSuiteUrl = "http://127.0.0.1:18769";
        QQSuiteUrl = QQSuiteUrl.Trim().TrimEnd('/');
        if (DirectPushOwnerId < 0) DirectPushOwnerId = 0;
        string qqMode = DirectPushQQMode?.Trim().ToLowerInvariant() ?? "off";
        DirectPushQQMode = qqMode is "off" or "offline" or "all" ? qqMode : "off";
        WebhookUrl = WebhookUrl?.Trim() ?? "";
        BlackBox ??= new BlackBoxConfig();
    }

    public void Save(string path)
    {
        Normalize();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}
