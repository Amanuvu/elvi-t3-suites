using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elvi.QQSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 文本向量化服务。默认走本机 bge-m3-int8 的 Python sidecar（真语义），
/// sidecar 不可用时退回特征哈希（同维度），保证检索链路不中断。
/// </summary>
public sealed class EmbeddingService
{
    private readonly MemoryConfig _cfg;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly object _lock = new();

    private int _dim;
    private bool _sidecarReady;
    private DateTime _lastSpawnAt = DateTime.MinValue;
    private DateTime _lastWarmupAt = DateTime.MinValue;
    private string _status = "未初始化";

    public EmbeddingService(MemoryConfig cfg, ILogger logger)
    {
        _cfg = cfg;
        _logger = logger;
        _dim = cfg.EmbeddingDim > 0 ? cfg.EmbeddingDim : MemoryVectors.DefaultDim;
        _http = new HttpClient
        {
            BaseAddress = new Uri(cfg.EmbeddingEndpoint),
            Timeout = TimeSpan.FromSeconds(cfg.EmbeddingTimeoutSeconds > 0 ? cfg.EmbeddingTimeoutSeconds : 20)
        };
    }

    public bool ProviderIsSidecar => string.Equals(_cfg.EmbeddingProvider, "sidecar", StringComparison.OrdinalIgnoreCase);
    public bool SidecarReady { get { lock (_lock) return _sidecarReady; } }
    public int Dim { get { lock (_lock) return _dim; } }
    public string Status { get { lock (_lock) return _status; } }

    /// <summary>健康检查；sidecar 没起就尝试拉起一次。</summary>
    public bool Warmup()
    {
        if (!ProviderIsSidecar) return false;

        lock (_lock)
        {
            if (_sidecarReady) return true;
            _lastWarmupAt = DateTime.Now;
        }

        if (!TryHealth(out int dim))
        {
            // sidecar 掉线后允许重拉，两次拉起至少间隔 60 秒
            if (_cfg.EmbeddingAutoStart && (DateTime.Now - _lastSpawnAt).TotalSeconds > 60)
            {
                _lastSpawnAt = DateTime.Now;
                TrySpawnSidecar();
                for (int i = 0; i < 40 && !TryHealth(out dim); i++)
                    Thread.Sleep(400);
            }
            else
            {
                return false;
            }
        }

        if (dim <= 0 || !TryHealth(out dim)) return false;

        lock (_lock)
        {
            _dim = dim;
            _sidecarReady = true;
            _status = $"sidecar(dim={dim}) 在线";
        }
        _logger.LogInformation("[Memory] 嵌入服务就绪：bge-m3 sidecar，维度 {Dim}", dim);
        return true;
    }

    public float[] Embed(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return MemoryVectors.Embed(text, Dim);
        if (ProviderIsSidecar)
        {
            if (!SidecarReady && !Warmup())
                return HashFallback(text);

            try
            {
                return CallEmbed(text);
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _sidecarReady = false;
                    _status = "sidecar 异常，已退回特征哈希：" + ex.Message;
                }
                _logger.LogWarning(ex, "[Memory] 嵌入调用失败，退回特征哈希");
            }
        }
        return HashFallback(text);
    }

    /// <summary>批量嵌入，批量失败时逐条退回。</summary>
    public List<float[]> EmbedBatch(IReadOnlyList<string> texts)
    {
        List<float[]> result = new(texts.Count);
        if (texts.Count == 0) return result;

        if (ProviderIsSidecar && (SidecarReady || Warmup()))
        {
            try
            {
                using HttpResponseMessage resp = PostEmbed(texts);
                resp.EnsureSuccessStatusCode();
                using JsonDocument doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                JsonElement arr = doc.RootElement.GetProperty("vectors");
                int dim = doc.RootElement.TryGetProperty("dim", out JsonElement d) ? d.GetInt32() : Dim;
                if (arr.GetArrayLength() == texts.Count)
                {
                    if (dim > 0) { lock (_lock) { _dim = dim; } }
                    foreach (JsonElement vec in arr.EnumerateArray())
                    {
                        float[] v = new float[vec.GetArrayLength()];
                        int i = 0;
                        foreach (JsonElement f in vec.EnumerateArray()) v[i++] = (float)f.GetDouble();
                        result.Add(v);
                    }
                    return result;
                }
            }
            catch (Exception ex)
            {
                lock (_lock) { _sidecarReady = false; _status = "批量嵌入失败，已退回特征哈希：" + ex.Message; }
                _logger.LogWarning(ex, "[Memory] 批量嵌入失败，逐条退回特征哈希");
                result.Clear();
            }
        }

        foreach (string t in texts) result.Add(Embed(t));
        return result;
    }

    private float[] HashFallback(string text) => MemoryVectors.Embed(text, Dim);

    private HttpResponseMessage PostEmbed(IReadOnlyList<string> texts)
    {
        // 注意：不要用 PostAsJsonAsync 传匿名对象，在本项目里会序列化成 {}（空对象），
        // 服务端于是只收到空文本，向量退化成常量。显式构造 JSON 载荷最稳。
        string payload = JsonSerializer.Serialize(new Dictionary<string, object?> { ["texts"] = texts });
        StringContent content = new(payload, Encoding.UTF8, "application/json");
        return _http.PostAsync("/embed", content, CancellationToken.None).GetAwaiter().GetResult();
    }

    private float[] CallEmbed(string text)
    {
        using HttpResponseMessage resp = PostEmbed([text]);
        resp.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        JsonElement vectors = doc.RootElement.GetProperty("vectors");
        if (vectors.GetArrayLength() == 0) return HashFallback(text);
        JsonElement vec = vectors[0];
        float[] v = new float[vec.GetArrayLength()];
        int i = 0;
        foreach (JsonElement f in vec.EnumerateArray()) v[i++] = (float)f.GetDouble();
        return v;
    }

    private bool TryHealth(out int dim)
    {
        dim = 0;
        try
        {
            using HttpResponseMessage resp = _http.GetAsync("/health", CancellationToken.None)
                .GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return false;
            using JsonDocument doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("ok", out JsonElement ok) || !ok.GetBoolean()) return false;
            if (root.TryGetProperty("dim", out JsonElement d)) dim = d.GetInt32();
            return dim > 0;
        }
        catch
        {
            return false;
        }
    }

    private void TrySpawnSidecar()
    {
        try
        {
            if (!File.Exists(_cfg.EmbeddingScriptPath))
            {
                lock (_lock) { _status = "找不到 sidecar 脚本：" + _cfg.EmbeddingScriptPath; }
                return;
            }

            ProcessStartInfo psi = new()
            {
                FileName = string.IsNullOrWhiteSpace(_cfg.EmbeddingPython) ? "python" : _cfg.EmbeddingPython,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(_cfg.EmbeddingScriptPath) ?? "."
            };
            psi.ArgumentList.Add(_cfg.EmbeddingScriptPath);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(new Uri(_cfg.EmbeddingEndpoint).Port.ToString());
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            Process? proc = Process.Start(psi);
            if (proc != null)
            {
                proc.OutputDataReceived += (_, _) => { };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                        _logger.LogWarning("[Memory] embed sidecar: {Line}", e.Data);
                };
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                _logger.LogInformation("[Memory] 已拉起 embed sidecar（PID {Pid}）", proc.Id);
            }
        }
        catch (Exception ex)
        {
            lock (_lock) { _status = "拉起 sidecar 失败：" + ex.Message; }
            _logger.LogWarning(ex, "[Memory] 拉起 embed sidecar 失败");
        }
    }
}
