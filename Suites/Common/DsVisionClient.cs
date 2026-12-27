using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elvi.Common;

public sealed class DsVisionConfig
{
    public bool Enabled { get; set; } = true;
    public string Endpoint { get; set; } = "https://wk.sbai.shop/v1/chat/completions";
    public string Model { get; set; } = "deepseek-v4.1-flash";
    public string ReasoningEffort { get; set; } = "none";
    public int MaxTokens { get; set; } = 300;
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxDimension { get; set; } = 1280;
    public int JpegQuality { get; set; } = 85;
    /// <summary>摄像头/归座核验专用的内存压缩上限（实测 480x360 q70 约 2.0s，硬盘原图不变）。</summary>
    public int CameraMaxDimension { get; set; } = 480;
    public int CameraJpegQuality { get; set; } = 70;
    public string DefaultImagePrompt { get; set; } =
        "请用简洁中文描述这张图片的核心内容、主要文字与值得注意的细节（约 100 字以内）。";
    /// <summary>可选直接填写 Key；留空则按环境变量 ELVI_DS_VISION_API_KEY 或 ApiKeyFile 自动读取。</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>自动提取 wbk_ bearer token 的本地配置文件（默认 ~/.codex-wk/config.toml）。</summary>
    public string ApiKeyFile { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Endpoint))
            Endpoint = "https://wk.sbai.shop/v1/chat/completions";
        Endpoint = Endpoint.Trim();
        if (string.IsNullOrWhiteSpace(Model))
            Model = "deepseek-v4.1-flash";
        Model = Model.Trim();
        if (string.IsNullOrWhiteSpace(ReasoningEffort))
            ReasoningEffort = "none";
        ReasoningEffort = ReasoningEffort.Trim();
        MaxTokens = Math.Clamp(MaxTokens, 32, 2000);
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 5, 120);
        MaxDimension = Math.Clamp(MaxDimension, 320, 4096);
        JpegQuality = Math.Clamp(JpegQuality, 40, 100);
        CameraMaxDimension = Math.Clamp(CameraMaxDimension, 240, 2048);
        CameraJpegQuality = Math.Clamp(CameraJpegQuality, 40, 100);
        if (string.IsNullOrWhiteSpace(DefaultImagePrompt))
            DefaultImagePrompt = "请用简洁中文描述这张图片的核心内容、主要文字与值得注意的细节（约 100 字以内）。";
        if (string.IsNullOrWhiteSpace(ApiKeyFile))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ApiKeyFile = Path.Combine(home, ".codex-wk", "config.toml");
        }
    }

    public static DsVisionConfig LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                string json = File.ReadAllText(path);
                DsVisionConfig? loaded = JsonSerializer.Deserialize<DsVisionConfig>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
            catch
            {
            }
        }

        DsVisionConfig defaults = new();
        defaults.Normalize();
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(defaults, JsonOptions));
        }
        catch
        {
        }
        return defaults;
    }
}

public sealed record DsVisionResult(
    bool Ok,
    string Text,
    string Model,
    double ElapsedSeconds,
    int PromptTokens,
    int CompletionTokens,
    double? Credit,
    string? Error)
{
    public string FormatReport()
    {
        if (Ok)
        {
            string creditPart = Credit.HasValue ? $"，{Credit.Value:0.####} credit" : "";
            return $"【DS 识图】（{Model}，{ElapsedSeconds:F2}s，{PromptTokens}+{CompletionTokens} tok{creditPart}）\n{Text}";
        }
        return $"【DS 识图失败】（{Model}，{ElapsedSeconds:F2}s）{Error ?? "未知错误"}（可回退使用 read_file 查看原图）";
    }
}

public sealed class DsVisionClient
{
    private readonly string _configPath;
    private readonly HttpClient _http;
    private readonly object _cfgLock = new();
    private DsVisionConfig _config;
    private DateTime _configMtimeUtc = DateTime.MinValue;

    public DsVisionClient(string? fallbackBaseDir = null, HttpMessageHandler? handler = null, DsVisionConfig? overrideConfig = null)
    {
        if (overrideConfig != null)
        {
            overrideConfig.Normalize();
            _configPath = "";
            _config = overrideConfig;
        }
        else
        {
            string? elviHome = ElviLayout.FindElviHome();
            string baseDir = string.IsNullOrWhiteSpace(fallbackBaseDir) ? AppContext.BaseDirectory : fallbackBaseDir;
            _configPath = ElviLayout.ResolveGlobalConfigPath(elviHome, baseDir, "DsVision");
            _config = DsVisionConfig.LoadOrCreate(_configPath);
            _configMtimeUtc = File.Exists(_configPath) ? File.GetLastWriteTimeUtc(_configPath) : DateTime.MinValue;
        }

        _http = handler != null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5)
            });
    }

    public string ConfigPath => _configPath;

    public DsVisionConfig GetConfig()
    {
        lock (_cfgLock)
        {
            if (!string.IsNullOrEmpty(_configPath) && File.Exists(_configPath))
            {
                DateTime mtime = File.GetLastWriteTimeUtc(_configPath);
                if (mtime != _configMtimeUtc)
                {
                    _config = DsVisionConfig.LoadOrCreate(_configPath);
                    _configMtimeUtc = mtime;
                }
            }
            return new DsVisionConfig
            {
                Enabled = _config.Enabled,
                Endpoint = _config.Endpoint,
                Model = _config.Model,
                ReasoningEffort = _config.ReasoningEffort,
                MaxTokens = _config.MaxTokens,
                TimeoutSeconds = _config.TimeoutSeconds,
                MaxDimension = _config.MaxDimension,
                JpegQuality = _config.JpegQuality,
                CameraMaxDimension = _config.CameraMaxDimension,
                CameraJpegQuality = _config.CameraJpegQuality,
                DefaultImagePrompt = _config.DefaultImagePrompt,
                ApiKey = _config.ApiKey,
                ApiKeyFile = _config.ApiKeyFile
            };
        }
    }

    public bool IsEnabled => GetConfig().Enabled;

    /// <summary>轻量 TLS/HTTP 连接预热（零 token 消耗），避免首次归座识图冷握手拖慢 1.3~4s。</summary>
    public async Task WarmUpAsync(CancellationToken cancellationToken = default)
    {
        DsVisionConfig cfg = GetConfig();
        if (!cfg.Enabled)
            return;

        string? apiKey = ResolveApiKey(cfg);
        if (string.IsNullOrWhiteSpace(apiKey))
            return;

        try
        {
            string baseModelsUrl = cfg.Endpoint.Replace("/chat/completions", "/models", StringComparison.OrdinalIgnoreCase);
            using HttpRequestMessage req = new(HttpMethod.Get, baseModelsUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch
        {
        }
    }

    public async Task<DsVisionResult> DescribeImageAsync(
        string imagePath,
        string? prompt = null,
        int? maxChars = null,
        int? maxDimensionOverride = null,
        int? jpegQualityOverride = null,
        int? maxTokensOverride = null,
        int? timeoutSecondsOverride = null,
        CancellationToken cancellationToken = default)
    {
        DsVisionConfig cfg = GetConfig();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (!cfg.Enabled)
        {
            return new DsVisionResult(false, "", cfg.Model, 0, 0, 0, null, "DsVision 已在配置中关闭");
        }

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return new DsVisionResult(false, "", cfg.Model, 0, 0, 0, null, $"图片文件不存在: {imagePath}");
        }

        string? apiKey = ResolveApiKey(cfg);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new DsVisionResult(false, "", cfg.Model, 0, 0, 0, null,
                $"未找到 DS 识图 API Key（检查环境变量 ELVI_DS_VISION_API_KEY 或 {cfg.ApiKeyFile}）");
        }

        string effectivePrompt = string.IsNullOrWhiteSpace(prompt) ? cfg.DefaultImagePrompt : prompt.Trim();
        if (maxChars.HasValue && maxChars.Value > 0 && !effectivePrompt.Contains("字", StringComparison.Ordinal))
        {
            effectivePrompt = $"{effectivePrompt}（控制在 {maxChars.Value} 字以内）";
        }

        try
        {
            int targetMaxDim = maxDimensionOverride.HasValue ? Math.Clamp(maxDimensionOverride.Value, 240, 4096) : cfg.MaxDimension;
            int targetQuality = jpegQualityOverride.HasValue ? Math.Clamp(jpegQualityOverride.Value, 40, 100) : cfg.JpegQuality;
            int targetMaxTokens = maxTokensOverride.HasValue ? Math.Clamp(maxTokensOverride.Value, 32, 2000) : cfg.MaxTokens;
            int targetTimeoutSec = timeoutSecondsOverride.HasValue ? Math.Clamp(timeoutSecondsOverride.Value, 3, 120) : cfg.TimeoutSeconds;
            DsVisionConfig reqCfg = new()
            {
                Model = cfg.Model,
                ReasoningEffort = cfg.ReasoningEffort,
                MaxTokens = targetMaxTokens
            };
            (byte[] imageBytes, string mimeType) = PrepareImagePayload(imagePath, targetMaxDim, targetQuality);
            string base64 = Convert.ToBase64String(imageBytes);
            string jsonBody = BuildRequestPayloadJson(reqCfg, effectivePrompt, mimeType, base64);

            using HttpRequestMessage req = new(HttpMethod.Post, cfg.Endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(targetTimeoutSec));

            using HttpResponseMessage resp = await _http.SendAsync(req, cts.Token);
            string respText = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                string snippet = respText.Length > 240 ? respText[..240] : respText;
                return new DsVisionResult(false, "", cfg.Model, sw.Elapsed.TotalSeconds, 0, 0, null,
                    $"HTTP {(int)resp.StatusCode}: {snippet}");
            }

            return ParseResponseJson(respText, cfg.Model, sw.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            int usedTimeout = timeoutSecondsOverride.HasValue ? Math.Clamp(timeoutSecondsOverride.Value, 3, 120) : cfg.TimeoutSeconds;
            return new DsVisionResult(false, "", cfg.Model, sw.Elapsed.TotalSeconds, 0, 0, null,
                $"请求超时（>{usedTimeout}s）");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DsVisionResult(false, "", cfg.Model, sw.Elapsed.TotalSeconds, 0, 0, null, ex.Message);
        }
    }

    public static string? ResolveApiKey(DsVisionConfig cfg)
    {
        string? envKey = Environment.GetEnvironmentVariable("ELVI_DS_VISION_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
            return envKey.Trim();

        if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
            return cfg.ApiKey.Trim();

        if (!string.IsNullOrWhiteSpace(cfg.ApiKeyFile) && File.Exists(cfg.ApiKeyFile))
        {
            try
            {
                string content = File.ReadAllText(cfg.ApiKeyFile);
                return ExtractApiKeyFromToml(content);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    public static string? ExtractApiKeyFromToml(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        Match m = Regex.Match(content, @"experimental_bearer_token\s*=\s*""([^""]+)""");
        if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
            return m.Groups[1].Value.Trim();

        Match m2 = Regex.Match(content, @"(wbk_[A-Za-z0-9_\-]+)");
        if (m2.Success)
            return m2.Groups[1].Value.Trim();

        return null;
    }

    public static string BuildRequestPayloadJson(
        DsVisionConfig cfg,
        string prompt,
        string mimeType,
        string base64Data)
    {
        var payload = new
        {
            model = cfg.Model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new
                        {
                            type = "image_url",
                            image_url = new { url = $"data:{mimeType};base64,{base64Data}" }
                        }
                    }
                }
            },
            max_tokens = cfg.MaxTokens,
            temperature = 0,
            reasoning_effort = cfg.ReasoningEffort,
            stream = false
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public static DsVisionResult ParseResponseJson(string responseJson, string fallbackModel, double elapsedSeconds)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseJson);
            JsonElement root = doc.RootElement;
            string model = root.TryGetProperty("model", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
                ? (mEl.GetString() ?? fallbackModel)
                : fallbackModel;

            string text = "";
            if (root.TryGetProperty("choices", out JsonElement choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                JsonElement first = choices[0];
                if (first.TryGetProperty("message", out JsonElement msg) &&
                    msg.TryGetProperty("content", out JsonElement content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    text = (content.GetString() ?? "").Trim();
                }
            }

            int pTok = 0;
            int cTok = 0;
            double? credit = null;
            if (root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out JsonElement pt) && pt.TryGetInt32(out int p)) pTok = p;
                if (usage.TryGetProperty("completion_tokens", out JsonElement ct) && ct.TryGetInt32(out int c)) cTok = c;
                if (usage.TryGetProperty("credit", out JsonElement cr) && cr.TryGetDouble(out double crVal)) credit = crVal;
            }

            if (string.IsNullOrWhiteSpace(text))
                return new DsVisionResult(false, "", model, elapsedSeconds, pTok, cTok, credit, "响应正文为空");

            return new DsVisionResult(true, text, model, elapsedSeconds, pTok, cTok, credit, null);
        }
        catch (Exception ex)
        {
            return new DsVisionResult(false, "", fallbackModel, elapsedSeconds, 0, 0, null, $"解析响应失败: {ex.Message}");
        }
    }

    public static (byte[] Bytes, string MimeType) PrepareImagePayload(string imagePath, int maxDimension = 1280, int jpegQuality = 85)
    {
        byte[] raw = File.ReadAllBytes(imagePath);
        string ext = Path.GetExtension(imagePath).ToLowerInvariant();
        string rawMime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "application/octet-stream"
        };

        // 避免对动图或未知格式重编码
        if (ext is ".gif" or ".webp" || rawMime == "application/octet-stream")
            return (raw, rawMime);

        try
        {
            using MemoryStream ms = new(raw);
            using Image src = Image.FromStream(ms);
            int maxSide = Math.Max(src.Width, src.Height);
            bool needResize = maxSide > maxDimension;
            bool needTranscode = (ext is ".png" or ".bmp" && (needResize || raw.Length > 300 * 1024))
                                 || (ext is ".jpg" or ".jpeg" && jpegQuality < 85 && raw.Length > 40 * 1024);

            if (!needResize && !needTranscode && ext is ".jpg" or ".jpeg")
                return (raw, "image/jpeg");

            if (!needResize && !needTranscode)
                return (raw, rawMime);

            int targetW = src.Width;
            int targetH = src.Height;
            if (needResize)
            {
                double scale = (double)maxDimension / maxSide;
                targetW = Math.Max(1, (int)Math.Round(src.Width * scale));
                targetH = Math.Max(1, (int)Math.Round(src.Height * scale));
            }

            using Bitmap dst = new(targetW, targetH, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.CompositingQuality = CompositingQuality.HighSpeed;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.SmoothingMode = SmoothingMode.HighSpeed;
                g.Clear(Color.Black);
                g.DrawImage(src, 0, 0, targetW, targetH);
            }

            ImageCodecInfo? jpegCodec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (jpegCodec == null)
                return (raw, rawMime);

            using EncoderParameters encParams = new(1);
            encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(jpegQuality, 40, 100));
            using MemoryStream outMs = new();
            dst.Save(outMs, jpegCodec, encParams);
            return (outMs.ToArray(), "image/jpeg");
        }
        catch
        {
            return (raw, rawMime);
        }
    }
}
