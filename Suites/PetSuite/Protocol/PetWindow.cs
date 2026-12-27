using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Elvi.Common;
using Elvi.PetSuite.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using DrawingColor = System.Drawing.Color;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;
using WpfWindow = System.Windows.Window;

namespace Elvi.PetSuite.Protocol;

/// <summary>
/// 基于 WPF AllowsTransparency + WebView2CompositionControl 的透明置顶 Live2D 桌宠宿主窗口，
/// 实现像素级透明、window.alifeWindow 消息总线桥接与可控区域点击穿透（WS_EX_TRANSPARENT 动态切换）。
/// </summary>
public sealed class PetWindow : IAsyncDisposable
{
    public const string UiVirtualHost = "pet-ui.elvi.local";
    public const string ModelsVirtualHost = "pet-models.elvi.local";

    public event Action<string, JsonElement>? OnMessage;
    public event Action? MouseMoved;

    private readonly PetSuiteConfig _config;
    private readonly string _configPath;
    private readonly string _baseDir;
    private readonly ILogger _logger;

    private WpfWindow? _window;
    private WebView2CompositionControl? _webView;
    private IntPtr _hwnd;
    private CancellationTokenSource? _loopCts;
    private DrawingRectangle _bounds;
    private DrawingRectangle _defaultBounds;
    private DrawingPoint _position;
    private DrawingPoint _cursorScreenPoint;
    private bool _cursorInsideBounds;
    private float _dpi = 1.0f;

    private volatile bool _mouseThrough;
    private volatile DrawingRectangle[] _inputRegions = [];
    private bool _currentlyTransparentStyle;
    private bool _hasAppliedStyleOnce;
    private int _lastTransparentChildCount = -1;
    private bool _disposed;
    private readonly object _boundsSaveLock = new();
    private System.Threading.Timer? _boundsSaveTimer;
    private const int BoundsSaveDebounceMs = 1200;

    public async Task<object> GetDebugInfoAsync()
    {
        if (_window == null) return new { hasWindow = false };
        return await _window.Dispatcher.InvokeAsync(async () =>
        {
            if (_window == null) return (object)new { hasWindow = false };
            string? jsState = null;
            if (_webView?.CoreWebView2 != null)
            {
                try
                {
                    jsState = await _webView.CoreWebView2.ExecuteScriptAsync(
                        "JSON.stringify({w:window.innerWidth,h:window.innerHeight,sx:window.screenX,sy:window.screenY,hasModel:(typeof model!=='undefined'&&!!model),stageChildren:(typeof app!=='undefined'?app.stage.children.length:-1),modelW:(typeof model!=='undefined'&&model?model.width:0),modelH:(typeof model!=='undefined'&&model?model.height:0),bubbleShow:!!document.querySelector('#bubble-container.show'),canvasW:document.getElementById('canvas')?.width,canvasH:document.getElementById('canvas')?.height})");
                }
                catch (Exception ex) { jsState = ex.Message; }
            }
            return (object)new
            {
                hasWindow = true,
                hwnd = _hwnd.ToInt64(),
                isVisible = _window.IsVisible,
                left = _window.Left,
                top = _window.Top,
                actualW = _window.ActualWidth,
                actualH = _window.ActualHeight,
                opacity = _window.Opacity,
                topmost = _window.Topmost,
                jsState
            };
        }).Task.Unwrap();
    }

    public DrawingRectangle Bounds => _bounds;
    public DrawingPoint Position => _position;
    public float Dpi => _dpi;
    public DrawingPoint CursorScreenPoint => _cursorScreenPoint;

    public PetWindow(PetSuiteConfig config, string configPath, string baseDir, ILogger logger)
    {
        _config = config;
        _configPath = configPath;
        _baseDir = baseDir;
        _logger = logger;
    }

    public async Task CreateAsync(string wwwRoot, string modelsRoot, CancellationToken ct = default)
    {
        _dpi = ReadSystemDpiScale();
        int screenW = (int)Math.Round(SystemParameters.PrimaryScreenWidth);
        int screenH = (int)Math.Round(SystemParameters.PrimaryScreenHeight);
        int defW = Math.Min(320, screenW);
        int defH = Math.Min(480, screenH);
        _defaultBounds = new DrawingRectangle(
            Math.Max(0, screenW - defW - 24),
            Math.Max(0, screenH - defH - 48),
            defW,
            defH);

        // 用虚拟桌面（所有显示器）判定，副屏在主屏左侧或上方时坐标本来就为负
        DrawingRectangle virtualScreen = new(
            (int)Math.Round(SystemParameters.VirtualScreenLeft),
            (int)Math.Round(SystemParameters.VirtualScreenTop),
            (int)Math.Round(SystemParameters.VirtualScreenWidth),
            (int)Math.Round(SystemParameters.VirtualScreenHeight));

        PetBoundsState saved = _config.WindowBounds;
        bool hasSaved = saved.Width >= 150 && saved.Height >= 150
            && (saved.HasBounds || (saved.X >= 0 && saved.Y >= 0));
        DrawingRectangle initial = hasSaved
            ? new DrawingRectangle(saved.X, saved.Y, saved.Width, saved.Height)
            : _defaultBounds;
        // 防止那次保存所在的显示器已经拔掉后窗口跑到看不见的地方：至少要有 60x60 露在虚拟桌面内
        bool visible = initial.X < virtualScreen.Right - 60 && initial.Right > virtualScreen.Left + 60
            && initial.Y < virtualScreen.Bottom - 60 && initial.Bottom > virtualScreen.Top + 60;
        if (!visible)
            initial = _defaultBounds;

        // 允许用户把桌宠拖到屏幕边缘/下方只露一部分（对齐 Alife 行为，不强制夹回工作区）
        _bounds = initial;
        _position = new DrawingPoint(initial.X + initial.Width / 2, initial.Y + initial.Height / 2);
        _cursorScreenPoint = ReadCursorDipPosition();

        TaskCompletionSource initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnInit(string type, JsonElement _)
        {
            if (type == "init")
            {
                OnMessage -= OnInit;
                initTcs.TrySetResult();
            }
        }
        OnMessage += OnInit;

        System.Windows.Application app = System.Windows.Application.Current
            ?? throw new InvalidOperationException("WPF Application 未初始化。");

        await app.Dispatcher.InvokeAsync(async () =>
        {
            _webView = new WebView2CompositionControl
            {
                DefaultBackgroundColor = DrawingColor.Transparent,
                CreationProperties = new CoreWebView2CreationProperties
                {
                    UserDataFolder = ElviLayout.ResolveRuntimePath(ElviLayout.FindElviHome(), "WebView2Data")
                        ?? Path.Combine(_baseDir, "Storage", "WebView2Data")
                }
            };

            _window = new WpfWindow
            {
                Title = "Elvi Live2D 桌宠",
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize,
                Left = _bounds.X,
                Top = _bounds.Y,
                Width = _bounds.Width,
                Height = _bounds.Height,
                Content = _webView
            };

            _window.SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(_window).Handle;
                if (_hwnd != IntPtr.Zero)
                {
                    nint ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
                    SetWindowLongPtr(_hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_TOOLWINDOW));
                }
                UpdateDpiFromWindow();
            };

            _window.LocationChanged += (_, _) => SyncActualBounds();
            _window.SizeChanged += (_, _) => SyncActualBounds();
            _window.Show();

            await _webView.EnsureCoreWebView2Async();
            CoreWebView2 core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = true;

            core.SetVirtualHostNameToFolderMapping(
                UiVirtualHost,
                wwwRoot,
                CoreWebView2HostResourceAccessKind.Allow);

            if (Directory.Exists(modelsRoot))
            {
                core.SetVirtualHostNameToFolderMapping(
                    ModelsVirtualHost,
                    modelsRoot,
                    CoreWebView2HostResourceAccessKind.Allow);
            }

            await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildBridgeScript());
            core.WebMessageReceived += (_, e) => OnIpcMessage(e.TryGetWebMessageAsString());
            core.Navigate($"https://{UiVirtualHost}/index.html");
        }).Task.Unwrap();

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await initTcs.Task.WaitAsync(timeout.Token);

        _loopCts = new CancellationTokenSource();
        _ = CursorAndHitLoopAsync(_loopCts.Token);
    }

    public void UpdateModelsVirtualHost(string modelsRoot)
    {
        if (_window == null || _webView == null || !Directory.Exists(modelsRoot))
            return;
        _window.Dispatcher.InvokeAsync(() =>
        {
            _webView?.CoreWebView2?.SetVirtualHostNameToFolderMapping(
                ModelsVirtualHost,
                modelsRoot,
                CoreWebView2HostResourceAccessKind.Allow);
        });
    }

    public Task ResetBoundsAsync() => SetBoundsAsync(_defaultBounds);

    public async Task SetBoundsAsync(DrawingRectangle bounds)
    {
        _bounds = bounds;
        _position = new DrawingPoint(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        if (_window == null)
            return;

        await _window.Dispatcher.InvokeAsync(() =>
        {
            if (_window == null) return;
            _window.Left = bounds.X;
            _window.Top = bounds.Y;
            _window.Width = bounds.Width;
            _window.Height = bounds.Height;
        });
    }

    /// <summary>
    /// 把窗口重新压回置顶层顶端。任务栏、其他置顶窗口、全屏程序退出都会把桌宠挤到后面，
    /// 单看 WS_EX_TOPMOST 样式位并不能反映真实层级，所以这里每次都重声明一次（SWP_NOACTIVATE，不抢焦点）。
    /// 返回调用前是否已经丢了置顶位，便于只在这种情况下记日志。
    /// </summary>
    public bool EnsureTopmost()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return false;

        bool lost = (GetWindowLongPtr(_hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        return lost;
    }

    /// <summary>当前窗口是否仍带 WS_EX_TOPMOST 样式（用于状态查询与自检）。</summary>
    public bool IsActuallyTopmost => _hwnd != IntPtr.Zero && (GetWindowLongPtr(_hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    /// <summary>光标当前是否落在桌宠窗口矩形内（悬浮控件唤醒依据）。</summary>
    public bool IsCursorInsideBounds => _cursorInsideBounds;

    public long Handle => _hwnd.ToInt64();

    public void SetInputRegions(bool mouseThrough, DrawingRectangle[]? regions)    {
        _mouseThrough = mouseThrough;
        _inputRegions = regions ?? [];
        RefreshTransparentHitTest();
    }

    public void SendMessage(string type, object? payload = null)
    {
        if (_disposed || _window == null || _webView == null)
            return;

        try
        {
            Dictionary<string, object?> envelope = new() { ["type"] = type };
            if (payload != null)
            {
                string jsonPayload = JsonSerializer.Serialize(payload);
                using JsonDocument doc = JsonDocument.Parse(jsonPayload);
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                    envelope[prop.Name] = prop.Value.Clone();
            }

            string json = JsonSerializer.Serialize(envelope);
            string script = $"window.alifeWindow && window.alifeWindow._dispatch({json});";
            _window.Dispatcher.InvokeAsync(() =>
            {
                if (!_disposed && _webView?.CoreWebView2 != null)
                    _ = _webView.CoreWebView2.ExecuteScriptAsync(script);
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "发送桌宠消息失败 ({Type})", type);
        }
    }

    public async Task<string?> ExecuteJavaScriptAsync(string script)
    {
        if (_disposed || _window == null || _webView == null)
            return null;

        try
        {
            return await _window.Dispatcher.InvokeAsync(async () =>
            {
                if (_disposed || _webView?.CoreWebView2 == null)
                    return (string?)null;
                return await _webView.CoreWebView2.ExecuteScriptAsync(script);
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "执行桌宠脚本失败");
            return null;
        }
    }

    private void SyncActualBounds()
    {
        if (_window == null)
            return;
        UpdateDpiFromWindow();
        _bounds = new DrawingRectangle(
            (int)Math.Round(_window.Left),
            (int)Math.Round(_window.Top),
            (int)Math.Round(_window.Width),
            (int)Math.Round(_window.Height));
        _position = new DrawingPoint(_bounds.X + _bounds.Width / 2, _bounds.Y + _bounds.Height / 2);
        ScheduleBoundsPersist();
    }

    /// <summary>
    /// 窗口位置/尺寸稳定后把坐标写回配置，避免只在正常退出时才记录导致强杀进程后位置丢失。
    /// </summary>
    private void ScheduleBoundsPersist()
    {
        _boundsSaveTimer ??= new System.Threading.Timer(_ => PersistBounds(), null, Timeout.Infinite, Timeout.Infinite);
        _boundsSaveTimer.Change(BoundsSaveDebounceMs, Timeout.Infinite);
    }

    /// <summary>立即把当前窗口坐标写入配置；坐标未变化或尺寸异常时直接返回。</summary>
    public void PersistBounds()
    {
        if (_disposed)
            return;

        lock (_boundsSaveLock)
        {
            DrawingRectangle b = _bounds;
            if (b.Width < 150 || b.Height < 150)
                return;

            PetBoundsState saved = _config.WindowBounds;
            if (saved.X == b.X && saved.Y == b.Y && saved.Width == b.Width && saved.Height == b.Height)
                return;

            _config.WindowBounds = new PetBoundsState { HasBounds = true, X = b.X, Y = b.Y, Width = b.Width, Height = b.Height };
            try
            {
                PetSuiteConfig.Save(_configPath, _config);
                _logger.LogDebug("桌宠窗口位置已保存: ({X}, {Y}) {W}x{H}", b.X, b.Y, b.Width, b.Height);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "保存桌宠窗口位置失败");
            }
        }
    }

    private void UpdateDpiFromWindow()
    {
        if (_window == null) return;
        try
        {
            PresentationSource? src = PresentationSource.FromVisual(_window);
            if (src?.CompositionTarget != null)
                _dpi = (float)src.CompositionTarget.TransformToDevice.M11;
        }
        catch { }
    }

    private async Task CursorAndHitLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(30, ct);
                DrawingPoint next = ReadCursorDipPosition();
                if (next.X != _cursorScreenPoint.X || next.Y != _cursorScreenPoint.Y)
                {
                    _cursorScreenPoint = next;
                    RefreshTransparentHitTest();
                    MouseMoved?.Invoke();
                }
                else if (_mouseThrough)
                {
                    RefreshTransparentHitTest();
                }
                UpdateCursorHover();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "CursorAndHitLoop 退出");
        }
    }

    private void UpdateCursorHover()    {
        DrawingRectangle b = _bounds;
        bool inside = b.Width > 0 && b.Height > 0
            && _cursorScreenPoint.X >= b.Left && _cursorScreenPoint.X <= b.Right
            && _cursorScreenPoint.Y >= b.Top && _cursorScreenPoint.Y <= b.Bottom;
        _cursorInsideBounds = inside;
    }

    /// <summary>纯判定：给定穿透开关、光标 DIP 坐标、窗口矩形和有效热区，返回当前是否应穿透。</summary>
    public static bool ShouldBeTransparent(
        bool mouseThrough,
        DrawingPoint cursorDip,
        DrawingRectangle bounds,
        DrawingRectangle[] inputRegions)
    {
        if (!mouseThrough)
            return false;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return true;
        if (cursorDip.X < bounds.Left || cursorDip.X > bounds.Right || cursorDip.Y < bounds.Top || cursorDip.Y > bounds.Bottom)
            return true;

        int relX = cursorDip.X - bounds.X;
        int relY = cursorDip.Y - bounds.Y;
        for (int i = 0; i < inputRegions.Length; i++)
        {
            DrawingRectangle r = inputRegions[i];
            if (r.Width <= 0 || r.Height <= 0) continue;
            if (relX >= r.Left && relX <= r.Right && relY >= r.Top && relY <= r.Bottom)
                return false;
        }
        return true;
    }

    private void RefreshTransparentHitTest()
    {
        if (_hwnd == IntPtr.Zero || _window == null)
            return;

        bool wantTransparent = ShouldBeTransparent(_mouseThrough, _cursorScreenPoint, _bounds, _inputRegions);
        int childCount = CountChildWindows(_hwnd);
        bool needsSync = !_hasAppliedStyleOnce
            || wantTransparent != _currentlyTransparentStyle
            || (wantTransparent && childCount != _lastTransparentChildCount);

        if (!needsSync)
            return;

        _hasAppliedStyleOnce = true;
        _currentlyTransparentStyle = wantTransparent;
        _lastTransparentChildCount = childCount;
        _window.Dispatcher.InvokeAsync(() =>
        {
            if (_hwnd == IntPtr.Zero) return;
            ApplyTransparentStyleToTree(_hwnd, wantTransparent);
        });
    }

    private static int CountChildWindows(IntPtr rootHwnd)
    {
        int count = 0;
        EnumChildWindows(rootHwnd, (_, _) =>
        {
            count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    private static void ApplyTransparentStyleToTree(IntPtr rootHwnd, bool transparent)
    {
        ApplyTransparentStyleSingle(rootHwnd, transparent);
        EnumChildWindows(rootHwnd, (child, _) =>
        {
            ApplyTransparentStyleSingle(child, transparent);
            return true;
        }, IntPtr.Zero);
    }

    private static void ApplyTransparentStyleSingle(IntPtr hwnd, bool transparent)
    {
        nint ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        bool has = (ex & WS_EX_TRANSPARENT) != 0;
        if (has == transparent)
            return;

        nint next = transparent ? (nint)(ex | WS_EX_TRANSPARENT) : (nint)(ex & ~WS_EX_TRANSPARENT);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, next);
        SetWindowPos(hwnd, 0, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    private void OnIpcMessage(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement typeProp))
                return;

            string? type = typeProp.GetString();
            if (type == null)
                return;

            if (type == "log")
            {
                string level = root.TryGetProperty("level", out JsonElement lp) ? (lp.GetString() ?? "info") : "info";
                string txt = root.TryGetProperty("text", out JsonElement tp) ? (tp.GetString() ?? "") : "";
                _logger.LogInformation("[PetJS:{Level}] {Text}", level, txt);
                return;
            }

            OnMessage?.Invoke(type, root.Clone());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "解析桌宠前端消息失败");
        }
    }

    private DrawingPoint ReadCursorDipPosition()
    {
        if (!GetCursorPos(out POINT pt))
            return _cursorScreenPoint;
        float d = _dpi <= 0 ? 1.0f : _dpi;
        return new DrawingPoint((int)Math.Round(pt.X / d), (int)Math.Round(pt.Y / d));
    }

    private static float ReadSystemDpiScale()
    {
        try
        {
            using System.Drawing.Graphics g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
            return g.DpiX / 96.0f;
        }
        catch
        {
            return 1.0f;
        }
    }

    private static string BuildBridgeScript() => """
        (() => {
            const listeners = [];
            window.alifeWindow = {
                onMessage: (cb) => { if (typeof cb === 'function') listeners.push(cb); },
                postMessage: (data) => {
                    try {
                        const payload = typeof data === 'string' ? data : JSON.stringify(data);
                        if (window.chrome && window.chrome.webview)
                            window.chrome.webview.postMessage(payload);
                    } catch (e) {}
                },
                _dispatch: (msg) => {
                    for (const cb of listeners) {
                        try { cb(msg); } catch (e) {}
                    }
                }
            };
        })();
        """;

    public async ValueTask DisposeAsync()
    {
        PersistBounds();
        _disposed = true;
        _boundsSaveTimer?.Dispose();
        _boundsSaveTimer = null;
        _config.WindowBounds = new PetBoundsState
        {
            HasBounds = true,
            X = _bounds.X,
            Y = _bounds.Y,
            Width = _bounds.Width,
            Height = _bounds.Height
        };
        try { PetSuiteConfig.Save(_configPath, _config); } catch { }

        if (_loopCts != null)
        {
            try { await _loopCts.CancelAsync(); } catch { }
            _loopCts.Dispose();
            _loopCts = null;
        }

        if (_window != null)
        {
            try
            {
                await _window.Dispatcher.InvokeAsync(() =>
                {
                    try { _webView?.Dispose(); } catch { }
                    try { _window?.Close(); } catch { }
                });
            }
            catch { }
            _webView = null;
            _window = null;
        }
    }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const int HWND_TOPMOST = -1;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, int hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong);
}
