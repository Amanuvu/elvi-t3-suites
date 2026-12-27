using System.Text.Json;

namespace Elvi.SpeechSuite.Config;

public sealed class VitsConfig
{
    public string ModelDirectory { get; set; } = "";
    public int SpeakerId { get; set; } = 119;
    public float NoiseScale { get; set; } = 0.7f;
    public float NoiseScaleW { get; set; } = 0.9f;
    public float LengthScale { get; set; } = 0.9f;
    public int WorkerThreads { get; set; } = 0; // 0 = 自动使用 Environment.ProcessorCount
}

public sealed class AudioPlaybackConfig
{
    public bool TrimSilence { get; set; } = true;
    public float SilenceThreshold { get; set; } = 0.01f;
    public float Volume { get; set; } = 1.0f;
    public int MaxCacheFiles { get; set; } = 200;
}

public sealed class SpeechSuiteConfig
{
    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18774;
    public string BlackBoxUrl { get; set; } = "http://127.0.0.1:18773";
    public string PetSuiteUrl { get; set; } = "http://127.0.0.1:18775";
    public bool RespectHeadphoneGuardByDefault { get; set; } = false;
    public VitsConfig Vits { get; set; } = new();
    public AudioPlaybackConfig Audio { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static SpeechSuiteConfig LoadOrCreate(string path)
    {
        SpeechSuiteConfig cfg;
        if (File.Exists(path))
        {
            try
            {
                string json = File.ReadAllText(path);
                cfg = JsonSerializer.Deserialize<SpeechSuiteConfig>(json, JsonOpts) ?? new SpeechSuiteConfig();
                return cfg;
            }
            catch
            {
                cfg = new SpeechSuiteConfig();
            }
        }
        else
        {
            cfg = new SpeechSuiteConfig();
        }

        Save(path, cfg);
        return cfg;
    }

    public static void Save(string path, SpeechSuiteConfig cfg)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonOpts));
    }
}
