using System.Collections.Concurrent;
using System.Drawing;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Elvi.Common;
using Elvi.PetSuite.Config;
using Elvi.PetSuite.Modules;
using Elvi.PetSuite.Protocol;
using Microsoft.Extensions.Logging;

namespace Elvi.PetSuite.Core;

public sealed record PetInboxEvent(
    long Sequence,
    string Kind,
    string Content,
    DateTime Timestamp);

/// <summary>
/// 独立桌宠服务总控：管理 Live2D 模型加载、13 个交互模块注入、MCP/HTTP 操控接口及上行交互事件队列。
/// </summary>
public sealed class PetService : IAsyncDisposable
{
    private const string AlifeDefaultModelsRoot = "";

    private readonly PetSuiteConfig _config;
    private readonly string _configPath;
    private readonly string _baseDir;
    private readonly ILogger<PetService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private readonly ConcurrentQueue<PetInboxEvent> _inbox = new();
    private event Action<PetInboxEvent>? EventEmitted;
    private long _seq;
    private long _lastListenerTicks;

    private PetModelMetadata _metadata = new();
    private PetWindow? _window;
    private SubtitleModule? _subtitle;
    private ExpressionModule? _expression;
    private UsingModule? _using;
    private MouthModule? _mouth;
    private MouseThroughModule? _mouseThrough;
    private MoveScaleModule? _moveScale;
    private InputModule? _input;
    private readonly List<IDisposable> _disposables = [];
    private bool _started;
    private bool _ready;
    private bool _workingIndicator;
    private string? _lastError;

    public int InboxCount => _inbox.Count;
    public PetModelMetadata Metadata => _metadata;
    public bool IsReady => _ready;

    public PetService(PetSuiteConfig config, string configPath, string baseDir, ILogger<PetService> logger)
    {
        _config = config;
        _configPath = configPath;
        _baseDir = baseDir;
        _logger = logger;
    }

    public void TouchListenerActivity() => Volatile.Write(ref _lastListenerTicks, DateTime.UtcNow.Ticks);

    public Task<object> GetDebugInfoAsync() => _window != null ? _window.GetDebugInfoAsync() : Task.FromResult<object>(new { hasWindow = false });

    public string ResolveModelsRoot()
    {
        if (!string.IsNullOrWhiteSpace(_config.ModelRoot) && Directory.Exists(_config.ModelRoot))
            return Path.GetFullPath(_config.ModelRoot);

        string localModels = Path.Combine(_baseDir, "Models");
        if (Directory.Exists(localModels) && Directory.GetDirectories(localModels).Length > 0)
            return localModels;

        string? parent = Directory.GetParent(_baseDir)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            string sharedRuntime = Path.Combine(parent, "Runtime", "Live2D", "Models");
            if (Directory.Exists(sharedRuntime) && Directory.GetDirectories(sharedRuntime).Length > 0)
                return sharedRuntime;
        }

        string? runtimeModels = ElviLayout.ResolveRuntimePath(ElviLayout.FindElviHome(), "Live2D", "Models");
        if (!string.IsNullOrEmpty(runtimeModels) && Directory.Exists(runtimeModels) && Directory.GetDirectories(runtimeModels).Length > 0)
            return runtimeModels;

        if (Directory.Exists(AlifeDefaultModelsRoot))
            return AlifeDefaultModelsRoot;

        return localModels;
    }

    public List<string> ListAvailableModels()
    {
        string root = ResolveModelsRoot();
        if (!Directory.Exists(root))
            return [];
        return Directory.GetDirectories(root)
            .Select(d => Path.GetFileName(d) ?? "")
            .Where(n => !string.IsNullOrEmpty(n))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_started) return;
        _started = true;

        try
        {
            string modelsRoot = ResolveModelsRoot();
            string modelName = string.IsNullOrWhiteSpace(_config.ModelName) ? "" : _config.ModelName.Trim();
            string modelDir = Path.Combine(modelsRoot, modelName);
            if (!Directory.Exists(modelDir))
            {
                string? fallback = ListAvailableModels().FirstOrDefault();
                if (fallback != null)
                {
                    modelName = fallback;
                    modelDir = Path.Combine(modelsRoot, modelName);
                    _config.ModelName = modelName;
                }
            }

            _metadata = PetModelMetadata.Load(modelDir);

            string wwwRoot = Path.Combine(_baseDir, "Resources", "Live2DDeskPet");
            if (!Directory.Exists(wwwRoot))
                wwwRoot = Path.Combine(AppContext.BaseDirectory, "Resources", "Live2DDeskPet");
            _window = new PetWindow(_config, _configPath, _baseDir, _logger);
            await _window.CreateAsync(wwwRoot, modelsRoot, ct);

            ApplyRenderConfig();

            // 构建并注册全部 13 个交互模块
            _subtitle = new SubtitleModule(_window, _config);
            _expression = new ExpressionModule(_window, _metadata);
            _using = new UsingModule(_window);
            _mouth = new MouthModule(_window, _metadata, _config, _subtitle);
            _mouseThrough = new MouseThroughModule(_window, _config, _configPath);
            _moveScale = new MoveScaleModule(_window, _config, _configPath);
            _input = new InputModule(_window, _config, _configPath, text => EnqueueInboundEvent("pet_input", text));

            GazeModule gaze = new(_window, _subtitle);
            DragModule drag = new(_window);
            ResizeModule resize = new(_window);
            HoverFadeModule hoverFade = new(_window, _mouseThrough);
            PokeInteractionModule poke = new(_window, _metadata, _subtitle, _expression, desc => EnqueueInboundEvent("pet_interacted", desc));
            WindowInteractionModule winInteract = new(_window, _metadata, _subtitle, _expression, desc => EnqueueInboundEvent("pet_interacted", desc));
            TopmostModule topmost = new(_window);

            IPetModule[] modules =
            [
                _subtitle, _expression, _using, _mouth, _mouseThrough, _moveScale,
                _input, gaze, drag, resize, hoverFade, poke, winInteract, topmost
            ];
            foreach (IPetModule m in modules)
            {
                if (m is IDisposable d) _disposables.Add(d);
            }

            await LoadModelIntoWindowAsync(modelsRoot, ct);
            await InjectModulesAsync(modules);
            foreach (IPetModule m in modules)
                m.OnStart();

            _ready = true;
            _logger.LogInformation("[Elvi.PetSuite] Live2D 桌宠就绪 (Model={Model}, Expressions={Exp}, Motions={Mtn}, LipSync={Lip})",
                modelName, _metadata.Expressions.Count, _metadata.Motions.Count, string.Join(",", _metadata.LipSyncParameterIds));
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _logger.LogError(ex, "[Elvi.PetSuite] Live2D 桌宠启动失败");
        }
    }

    private void ApplyRenderConfig()
    {
        _window?.SendMessage("render_config", new
        {
            renderResolution = _config.RenderScale,
            maxFrameRate = _config.MaxFrameRate
        });
    }

    private async Task LoadModelIntoWindowAsync(string modelsRoot, CancellationToken ct)
    {
        if (_window == null || string.IsNullOrEmpty(_metadata.ModelPath))
            return;

        TaskCompletionSource loadedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(string type, JsonElement _)
        {
            if (type == "loaded")
            {
                _window.OnMessage -= Handler;
                loadedTcs.TrySetResult();
            }
        }
        _window.OnMessage += Handler;

        string rel = Path.GetRelativePath(modelsRoot, _metadata.ModelPath).Replace('\\', '/');
        string modelUrl = $"https://{PetWindow.ModelsVirtualHost}/{Uri.EscapeDataString(rel).Replace("%2F", "/")}";
        _window.SendMessage("load", new { url = modelUrl });

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await loadedTcs.Task.WaitAsync(timeout.Token);
    }

    private async Task InjectModulesAsync(IPetModule[] modules)
    {
        if (_window == null) return;

        List<string> cssList = modules.Where(m => m.CssCode != null).Select(m => m.CssCode!).ToList();
        if (cssList.Count > 0)
        {
            string css = string.Join("\n", cssList);
            await _window.ExecuteJavaScriptAsync($"injectCSS({JsonSerializer.Serialize(css)})");
        }
        foreach (IPetModule m in modules.Where(m => m.HtmlCode != null))
            await _window.ExecuteJavaScriptAsync($"injectHTML({JsonSerializer.Serialize(m.HtmlCode!)})");
        foreach (IPetModule m in modules.Where(m => m.JsCode != null))
            await _window.ExecuteJavaScriptAsync(m.JsCode!);
    }

    public object GetHealthSnapshot()
    {
        Rectangle b = _window?.Bounds ?? new Rectangle();
        return new
        {
            ok = _ready,
            service = "Elvi.PetSuite",
            modelName = _config.ModelName,
            ready = _ready,
            error = _lastError,
            mouseThrough = _mouseThrough?.IsMouseThrough ?? _config.MouseThrough,
            inputEnabled = _config.InputEnabled,
            mouthEnabled = _config.MouthEnabled,
            topmost = _window?.IsActuallyTopmost ?? false,
            hwnd = _window?.Handle ?? 0,
            bounds = new { b.X, b.Y, b.Width, b.Height },
            workingIndicator = _workingIndicator,
            inboxEvents = _inbox.Count,
            cursorInside = _window?.IsCursorInsideBounds ?? false
        };
    }

    public string GetStatusText()
    {
        if (!_ready && _lastError != null)
            return $"[Elvi.PetSuite 未就绪] {_lastError}";

        Rectangle b = _window?.Bounds ?? new Rectangle();
        Point p = _window?.Position ?? new Point();
        StringBuilder sb = new();
        sb.AppendLine($"=== Elvi.PetSuite 独立 Live2D 桌宠状态 [{_config.ModelName}] ===");
        sb.AppendLine($"- 就绪状态: Ready={_ready} | 可用模型: {string.Join(", ", ListAvailableModels())}");
        sb.AppendLine($"- 屏幕中心坐标: X={p.X}, Y={p.Y} | 窗口: ({b.X}, {b.Y}, {b.Width}x{b.Height}) | DPI={_window?.Dpi:F2}");
        sb.AppendLine($"- 模型变换: Scale={_config.MoveScale.Scale:F2} | Offset=({_config.MoveScale.OffsetX:F0}, {_config.MoveScale.OffsetY:F0})");
        sb.AppendLine($"- 交互选项: MouseThrough={_mouseThrough?.IsMouseThrough ?? _config.MouseThrough} | InputEnabled={_config.InputEnabled} | MouthEnabled={_config.MouthEnabled}");
        sb.AppendLine($"- 口型参数 ({_metadata.LipSyncParameterIds.Count}): {string.Join(", ", _metadata.LipSyncParameterIds)}");
        sb.AppendLine($"- 支持表情 ({_metadata.Expressions.Count}): {string.Join(", ", _metadata.Expressions)}");
        sb.AppendLine($"- 支持动作 ({_metadata.Motions.Count}): {string.Join(", ", _metadata.Motions.Keys)}");
        sb.AppendLine($"- 收件箱未读交互数: {_inbox.Count}");
        return sb.ToString().TrimEnd();
    }

    public Task<string> InteractAsync(string? subtitle = null, string? expression = null, string? motion = null, int autoHideMs = -1)
    {
        if (!_ready || _subtitle == null || _expression == null)
            return Task.FromResult("Live2D 桌宠窗口尚未就绪。");

        List<string> done = [];

        if (!string.IsNullOrWhiteSpace(expression))
        {
            string exp = expression.Trim();
            if (_metadata.Expressions.Count > 0 && !_metadata.Expressions.Contains(exp))
                return Task.FromResult($"表情 '{exp}' 不存在；可用：{string.Join(", ", _metadata.Expressions)}");
            _expression.PlayExpression(exp);
            done.Add($"表情={exp}");
        }

        if (!string.IsNullOrWhiteSpace(motion))
        {
            string mtn = motion.Trim();
            if (!_metadata.Motions.TryGetValue(mtn, out (string Group, int Index) target))
                return Task.FromResult($"动作 '{mtn}' 不存在；可用：{string.Join(", ", _metadata.Motions.Keys)}");
            _expression.PlayMotion(target.Group, target.Index);
            done.Add($"动作={mtn}");
        }

        if (subtitle != null)
        {
            if (string.IsNullOrEmpty(subtitle))
            {
                _subtitle.Hide();
                done.Add("气泡已隐藏");
            }
            else
            {
                _subtitle.Show(subtitle, autoHideMs);
                done.Add($"气泡=\"{subtitle}\"");
            }
        }

        return Task.FromResult(done.Count == 0
            ? $"桌宠 [{_config.ModelName}] 未指定操作（subtitle/expression/motion 均为空）。"
            : $"桌宠 [{_config.ModelName}] 执行成功：{string.Join("，", done)}");
    }

    public async Task<string> MoveAsync(double x = 0, double y = 0, float seconds = 0.6f, bool relative = true, bool reset = false)
    {
        if (!_ready || _window == null)
            return "Live2D 桌宠窗口尚未就绪。";

        if (reset)
        {
            await _window.ResetBoundsAsync();
            _moveScale?.Reset();
            Point rp = _window.Position;
            return $"已重置桌宠位置与缩放，当前中心坐标: X={rp.X}, Y={rp.Y}";
        }

        Rectangle start = _window.Bounds;
        double startX = start.X;
        double startY = start.Y;
        double targetX = relative ? startX + x : x - start.Width / 2.0;
        double targetY = relative ? startY + y : y - start.Height / 2.0;
        int durationMs = Math.Max(1, (int)(Math.Clamp(seconds, 0f, 5f) * 1000));
        long t0 = Environment.TickCount64;

        while (true)
        {
            double t = Math.Min(1.0, (double)(Environment.TickCount64 - t0) / durationMs);
            double ease = t * (2.0 - t);
            Rectangle cur = start;
            cur.X = (int)Math.Round(startX + (targetX - startX) * ease);
            cur.Y = (int)Math.Round(startY + (targetY - startY) * ease);
            await _window.SetBoundsAsync(cur);
            if (t >= 1.0) break;
            await Task.Delay(16);
        }

        Point p = _window.Position;
        return $"移动成功，当前中心坐标: X={p.X}, Y={p.Y}";
    }

    public string SetWorking(bool working)
    {
        if (!_ready || _using == null)
            return "Live2D 桌宠窗口尚未就绪。";
        _using.Send(working);
        _workingIndicator = working;
        return working ? "已开启桌宠思考动画指示器。" : "已关闭桌宠思考动画指示器。";
    }

    public void ReceiveMouthEnvelope(bool on, float[]? envelope = null, int windowMs = 40, long startAtMs = 0)
    {
        if (!_ready || _mouth == null) return;
        _mouth.PushAudioEnvelope(on, envelope, windowMs, startAtMs);
    }

    public async Task<string> ConfigureAsync(Dictionary<string, JsonElement> args)
    {
        static bool TryBool(Dictionary<string, JsonElement> a, string k, out bool v)
        {
            v = false;
            if (!a.TryGetValue(k, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return false;
            if (el.ValueKind == JsonValueKind.True) { v = true; return true; }
            if (el.ValueKind == JsonValueKind.False) { v = false; return true; }
            return bool.TryParse(el.GetString(), out v);
        }
        static bool TryInt(Dictionary<string, JsonElement> a, string k, out int v)
        {
            v = 0;
            if (!a.TryGetValue(k, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return false;
            return el.ValueKind == JsonValueKind.Number ? el.TryGetInt32(out v) : int.TryParse(el.GetString(), out v);
        }
        static bool TryDouble(Dictionary<string, JsonElement> a, string k, out double v)
        {
            v = 0;
            if (!a.TryGetValue(k, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return false;
            return el.ValueKind == JsonValueKind.Number ? el.TryGetDouble(out v) : double.TryParse(el.GetString(), out v);
        }

        if (TryBool(args, "mouseThrough", out bool mt))
            _mouseThrough?.SetMouseThrough(mt);
        if (TryBool(args, "inputEnabled", out bool ie))
            _input?.SetInputEnabled(ie);
        if (TryBool(args, "mouthEnabled", out bool me))
            _config.MouthEnabled = me;
        if (TryDouble(args, "renderScale", out double rs))
            _config.RenderScale = Math.Clamp(rs, 0.5, 4.0);
        if (TryInt(args, "maxFrameRate", out int fps))
            _config.MaxFrameRate = Math.Clamp(fps, 15, 144);
        if (TryBool(args, "resetWindow", out bool rw) && rw && _window != null)
        {
            await _window.ResetBoundsAsync();
            _moveScale?.Reset();
        }

        ApplyRenderConfig();

        if (args.TryGetValue("modelName", out JsonElement mnProp) && mnProp.ValueKind == JsonValueKind.String)
        {
            string? nextModel = mnProp.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(nextModel) && !string.Equals(nextModel, _config.ModelName, StringComparison.OrdinalIgnoreCase))
            {
                string root = ResolveModelsRoot();
                string nextDir = Path.Combine(root, nextModel);
                if (!Directory.Exists(nextDir))
                    return $"模型 '{nextModel}' 不存在；可用：{string.Join(", ", ListAvailableModels())}";
                _config.ModelName = nextModel;
                _metadata = PetModelMetadata.Load(nextDir);
                await LoadModelIntoWindowAsync(root, CancellationToken.None);
            }
        }

        PetSuiteConfig.Save(_configPath, _config);
        return GetStatusText();
    }

    public List<PetInboxEvent> PollEvents(int maxCount = 20, bool consume = true)
    {
        TouchListenerActivity();
        maxCount = Math.Clamp(maxCount, 1, 200);
        if (!consume)
            return _inbox.TakeLast(maxCount).ToList();

        List<PetInboxEvent> taken = [];
        while (taken.Count < maxCount && _inbox.TryDequeue(out PetInboxEvent? ev))
            taken.Add(ev);
        return taken;
    }

    public string PollEventsJson(int maxCount = 20, bool consume = true)
    {
        List<PetInboxEvent> list = PollEvents(maxCount, consume);
        if (list.Count == 0)
            return "当前桌宠收件箱没有新事件。";
        return JsonSerializer.Serialize(list, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public async Task<bool> WaitForEventAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        TouchListenerActivity();
        if (!_inbox.IsEmpty)
            return true;

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(PetInboxEvent _) => tcs.TrySetResult(true);
        EventEmitted += Handler;
        try
        {
            if (!_inbox.IsEmpty) return true;
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using CancellationTokenRegistration reg = timeoutCts.Token.Register(() => tcs.TrySetResult(false));
            return await tcs.Task;
        }
        finally
        {
            EventEmitted -= Handler;
            TouchListenerActivity();
        }
    }

    private void EnqueueInboundEvent(string kind, string content)
    {
        PetInboxEvent ev = new(Interlocked.Increment(ref _seq), kind, content, DateTime.Now);
        _inbox.Enqueue(ev);
        int max = Math.Max(20, _config.EventInboxMaxSize);
        while (_inbox.Count > max)
            _inbox.TryDequeue(out _);
        EventEmitted?.Invoke(ev);

        if (_config.ForwardToEventHub && !string.IsNullOrWhiteSpace(_config.EventHubUrl))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _http.PostAsJsonAsync(_config.EventHubUrl, new
                    {
                        source = "deskpet",
                        kind,
                        priority = kind == "pet_input" ? "P0" : "P1",
                        title = kind == "pet_input" ? "桌宠输入框消息" : "桌宠互动触发",
                        content,
                        pushTarget = "inbox"
                    });
                }
                catch { }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IDisposable d in _disposables)
            try { d.Dispose(); } catch { }
        _disposables.Clear();

        if (_window != null)
            await _window.DisposeAsync();
        _http.Dispose();
    }
}
