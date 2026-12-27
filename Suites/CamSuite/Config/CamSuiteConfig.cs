using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elvi.CamSuite.Config;

public sealed class CamSuiteConfig
{
    public string? DeviceId { get; set; }
    public int ReplyLength { get; set; } = 64;
    public string DefaultPrompt { get; set; } =
        "请详细描述工位画面中的人物特征（是否佩戴眼镜、发型、体态衣着）及当前在做什么，以及画面中值得注意的内容。";
    public int WarmupMs { get; set; } = 500;
    public int DarkFrameRetryCount { get; set; } = 2;
    public int DarkFrameRetryDelayMs { get; set; } = 350;
    public double MinLumaThreshold { get; set; } = 10.0;
    public int JpegQuality { get; set; } = 90;
    public int MaxRetainedCaptures { get; set; } = 50;
    public bool PreferBlackBoxBridge { get; set; } = false;
    public int FrameCacheSeconds { get; set; } = 2;
    public string BlackBoxHttpUrl { get; set; } = "http://127.0.0.1:18773";
    public string BridgeUrl { get; set; } = "http://127.0.0.1:18766/mcp";
    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18770;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public void Normalize()
    {
        if (ReplyLength <= 0) ReplyLength = 64;
        if (string.IsNullOrWhiteSpace(DefaultPrompt))
            DefaultPrompt = "请详细描述工位画面中的人物特征（是否佩戴眼镜、发型、体态衣着）及当前在做什么，以及画面中值得注意的内容。";
        WarmupMs = Math.Clamp(WarmupMs, 0, 5000);
        DarkFrameRetryCount = Math.Clamp(DarkFrameRetryCount, 0, 5);
        DarkFrameRetryDelayMs = Math.Clamp(DarkFrameRetryDelayMs, 50, 2000);
        MinLumaThreshold = Math.Clamp(MinLumaThreshold, 0.0, 128.0);
        JpegQuality = Math.Clamp(JpegQuality, 10, 100);
        MaxRetainedCaptures = Math.Clamp(MaxRetainedCaptures, 1, 500);
        FrameCacheSeconds = Math.Clamp(FrameCacheSeconds, 0, 30);
        if (string.IsNullOrWhiteSpace(BlackBoxHttpUrl)) BlackBoxHttpUrl = "http://127.0.0.1:18773";
        BlackBoxHttpUrl = BlackBoxHttpUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(BridgeUrl)) BridgeUrl = "http://127.0.0.1:18766/mcp";
        if (string.IsNullOrWhiteSpace(ListenHost)) ListenHost = "127.0.0.1";
        if (HttpPort <= 0 || HttpPort > 65535) HttpPort = 18770;
    }

    public static CamSuiteConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path);
            CamSuiteConfig? loaded = JsonSerializer.Deserialize<CamSuiteConfig>(json, JsonOptions);
            if (loaded != null)
            {
                loaded.Normalize();
                return loaded;
            }
        }

        CamSuiteConfig defaults = new();
        defaults.Normalize();
        defaults.Save(path);
        return defaults;
    }

    public void Save(string path)
    {
        Normalize();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
