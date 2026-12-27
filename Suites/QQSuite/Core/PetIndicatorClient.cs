using System.Net.Http.Json;
using System.Text.Json;
using Elvi.QQSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 把角色的"正在思考/正在回复"状态推给 Elvi.PetSuite 的思考气泡。
/// 与 QQ 输入中状态同源：开始处理私聊消息时点亮，回复发出或超时后熄灭。
/// 桌宠没起来时静默失败，不影响 QQ 主链路。
/// </summary>
public sealed class PetIndicatorClient : IDisposable
{
    private readonly PetIndicatorConfig _config;
    private readonly ILogger _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly object _sync = new();
    private bool _working;
    private DateTime _lastOnTime = DateTime.MinValue;
    private DateTime _lastPushTime = DateTime.MinValue;

    public PetIndicatorClient(PetIndicatorConfig config, ILogger logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>当前是否处于思考态（供状态查询与测试使用）。</summary>
    public bool IsWorking
    {
        get { lock (_sync) return _working; }
    }

    public void SetWorking(bool working)
    {
        if (!_config.Enabled || string.IsNullOrWhiteSpace(_config.PetUrl))
            return;

        bool changed;
        lock (_sync)
        {
            changed = _working != working;
            // 已在思考态时，重复点亮只在超过 AutoOffSeconds 的兜底窗口时才重推，避免刷屏
            if (working == _working && working && (DateTime.UtcNow - _lastPushTime).TotalSeconds < 15)
                return;
            _working = working;
            _lastOnTime = working ? DateTime.UtcNow : DateTime.MinValue;
            _lastPushTime = DateTime.UtcNow;
        }

        _ = PushAsync(working, changed);
    }

    /// <summary>兜底：思考态持续超过 AutoOffSeconds 就自动熄灭，防止异常路径让气泡常亮。</summary>
    public void TickWatchdog()
    {
        if (!_config.Enabled || _config.AutoOffSeconds <= 0)
            return;
        bool expired;
        lock (_sync)
        {
            expired = _working && _lastOnTime != DateTime.MinValue &&
                      (DateTime.UtcNow - _lastOnTime).TotalSeconds >= _config.AutoOffSeconds;
            if (expired)
            {
                _working = false;
                _lastOnTime = DateTime.MinValue;
                _lastPushTime = DateTime.UtcNow;
            }
        }
        if (expired)
            _ = PushAsync(false, true);
    }

    private async Task PushAsync(bool working, bool changed)
    {
        try
        {
            string url = _config.PetUrl.TrimEnd('/') + "/api/invoke";
            using HttpResponseMessage resp = await _http.PostAsJsonAsync(url, new
            {
                Tool = "DeskPetWorking",
                Args = new { working }
            });
            if (!resp.IsSuccessStatusCode)
                _logger.LogDebug("[PetIndicator] 桌宠思考态推送失败: HTTP {Code}", (int)resp.StatusCode);
            else if (changed)
                _logger.LogInformation("[PetIndicator] 桌宠思考气泡 -> {State}", working ? "亮" : "灭");
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[PetIndicator] 桌宠未就绪或推送异常: {Msg}", ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
