using System.Text.Json;

namespace Elvi.PetSuite.Config;

public sealed class PetBoundsState
{
    /// <summary>是否已经记录过窗口位置；X/Y 允许为负（副屏在主屏左/上方时就是这样）。</summary>
    public bool HasBounds { get; set; }
    public int X { get; set; } = -1;
    public int Y { get; set; } = -1;
    public int Width { get; set; } = 320;
    public int Height { get; set; } = 480;
}

public sealed class PetMoveScaleState
{
    public double Scale { get; set; } = 1.0;
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
}

public sealed class PetSuiteConfig
{
    public string ListenHost { get; set; } = "127.0.0.1";
    public int HttpPort { get; set; } = 18775;
    public int EventInboxMaxSize { get; set; } = 150;
    public string EventHubUrl { get; set; } = "http://127.0.0.1:18772/api/emit";
    public bool ForwardToEventHub { get; set; } = true;

    public string ModelName { get; set; } = "";
    public string ModelRoot { get; set; } = "";
    public bool MouthEnabled { get; set; } = true;
    public double RenderScale { get; set; } = 2.0;
    public int MaxFrameRate { get; set; } = 60;
    public int BubbleDurationPerCharMs { get; set; } = 200;

    public bool MouseThrough { get; set; } = false;
    public bool InputEnabled { get; set; } = false;
    public PetBoundsState WindowBounds { get; set; } = new();
    public PetMoveScaleState MoveScale { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static PetSuiteConfig LoadOrCreate(string path)
    {
        PetSuiteConfig cfg;
        if (File.Exists(path))
        {
            try
            {
                cfg = JsonSerializer.Deserialize<PetSuiteConfig>(File.ReadAllText(path), JsonOpts) ?? new PetSuiteConfig();
                return cfg;
            }
            catch
            {
                cfg = new PetSuiteConfig();
            }
        }
        else
        {
            cfg = new PetSuiteConfig();
        }

        Save(path, cfg);
        return cfg;
    }

    public static void Save(string path, PetSuiteConfig cfg)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }
}
