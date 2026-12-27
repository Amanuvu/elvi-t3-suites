using System.Drawing;
using System.Text.Json;
using Elvi.PetSuite.Config;
using Elvi.PetSuite.Protocol;

namespace Elvi.PetSuite.Modules;

public sealed class SubtitleModule : IPetModule, IDisposable
{
    public string CssCode => """
        #bubble-container {
            position:fixed; top:2%; left:50%;
            transform:translateX(-50%) scale(var(--ui-scale));
            transform-origin:top center; width:250px;
            pointer-events:none; z-index:1000;
            opacity:0; transition:opacity 0.3s ease;
        }
        #bubble-container.show { opacity:1; }
        #bubble {
            background:rgba(255,255,255,0.9);
            backdrop-filter:blur(8px); border-radius:18px;
            padding:12px 16px; font-family:'Microsoft YaHei',sans-serif;
            font-size:14px; color:#444;
            box-shadow:0 4px 15px rgba(0,0,0,0.1);
            border:1px solid rgba(255,255,255,0.5);
            position:relative; line-height:1.5;
        }
        #bubble::after {
            content:''; position:absolute; bottom:-8px; left:50%;
            transform:translateX(-50%);
            border-left:8px solid transparent;
            border-right:8px solid transparent;
            border-top:8px solid rgba(255,255,255,0.9);
        }
        """;

    public string HtmlCode => "<div id='bubble-container'><div id='bubble'></div></div>";

    public string JsCode => """
        messageBus.on('bubble', (msg) => {
            document.getElementById('bubble').innerText = msg.text;
            document.getElementById('bubble-container').classList.add('show');
        });
        messageBus.on('hide-bubble', () => {
            document.getElementById('bubble-container').classList.remove('show');
        });
        """;

    public event Action? Showed;
    public event Action? Hid;

    private readonly PetWindow _bridge;
    private readonly PetSuiteConfig _config;
    private readonly CancellationTokenSource _cts = new();
    private DateTime? _lastShowingTime;
    private int _maxShowingTime;
    private bool _isShowing;

    public SubtitleModule(PetWindow bridge, PetSuiteConfig config)
    {
        _bridge = bridge;
        _config = config;
        _ = AutoHideLoopAsync(_cts.Token);
    }

    public void Show(string text, int autoHideMs = -1)
    {
        _bridge.SendMessage("bubble", new { text });
        if (autoHideMs == 0)
        {
            _lastShowingTime = null;
        }
        else
        {
            _lastShowingTime = DateTime.Now;
            _maxShowingTime = autoHideMs > 0
                ? autoHideMs
                : Math.Max(text.Length * Math.Max(50, _config.BubbleDurationPerCharMs), 1500);
        }

        if (!_isShowing)
        {
            _isShowing = true;
            Showed?.Invoke();
        }
    }

    public void Hide()
    {
        _bridge.SendMessage("hide-bubble");
        _lastShowingTime = null;
        if (_isShowing)
        {
            _isShowing = false;
            Hid?.Invoke();
        }
    }

    private async Task AutoHideLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                if (_lastShowingTime == null)
                    continue;
                if (DateTime.Now - _lastShowingTime > TimeSpan.FromMilliseconds(_maxShowingTime))
                    Hide();
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

public sealed class ExpressionModule : IPetModule, IDisposable
{
    public string JsCode => """
        messageBus.on('expression', (msg) => model && model.expression(msg.id));
        messageBus.on('motion', (msg) => model && model.motion(msg.group, msg.index, PIXI.live2d.MotionPriority.FORCE));
        """;

    private readonly PetWindow _bridge;
    private readonly PetModelMetadata _metadata;
    private readonly CancellationTokenSource _cts = new();
    private DateTime? _lastPlayExpressionTime;

    public ExpressionModule(PetWindow bridge, PetModelMetadata metadata)
    {
        _bridge = bridge;
        _metadata = metadata;
        if (_metadata.Expressions.Count > 0)
            _ = AutoRevertLoopAsync(_cts.Token);
    }

    public void PlayExpression(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        _bridge.SendMessage("expression", new { id });
        _lastPlayExpressionTime = DateTime.Now;
    }

    public void PlayMotion(string group, int index)
    {
        _bridge.SendMessage("motion", new { group, index });
    }

    private async Task AutoRevertLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                if (_lastPlayExpressionTime == null)
                    continue;
                if (DateTime.Now - _lastPlayExpressionTime.Value > TimeSpan.FromSeconds(3))
                {
                    if (_metadata.Expressions.Count > 0)
                        _bridge.SendMessage("expression", new { id = _metadata.Expressions[0] });
                    _lastPlayExpressionTime = null;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

public sealed class UsingModule(PetWindow bridge) : IPetModule
{
    public string CssCode => """
        #thinking-indicator {
            position:fixed; top:50px; right:30px;
            display:flex; gap:4px;
            padding:8px 12px;
            background:rgba(255,255,255,0.8);
            backdrop-filter:blur(4px); border-radius:15px;
            box-shadow:0 2px 8px rgba(0,0,0,0.1);
            opacity:0;
            transform:scale(calc(0.8 * var(--ui-scale)));
            transform-origin:top right;
            transition:all 0.3s cubic-bezier(0.175, 0.885, 0.32, 1.275);
            z-index:1500;
        }
        #thinking-indicator.show { opacity:1; transform:scale(var(--ui-scale)); }
        .dot {
            width:6px; height:6px;
            background-color:#1890ff; border-radius:50%;
            animation:bounce 1.4s infinite ease-in-out both;
            animation-play-state:paused;
        }
        #thinking-indicator.show .dot { animation-play-state:running; }
        .dot:nth-child(1) { animation-delay:-0.32s; }
        .dot:nth-child(2) { animation-delay:-0.16s; }
        @keyframes bounce {
            0%, 80%, 100% { transform:scale(0); }
            40% { transform:scale(1); }
        }
        """;

    public string HtmlCode => "<div id='thinking-indicator'><div class='dot'></div><div class='dot'></div><div class='dot'></div></div>";

    public string JsCode => """
        messageBus.on('status', (msg) => {
            if (msg.working) document.getElementById('thinking-indicator').classList.add('show');
            else document.getElementById('thinking-indicator').classList.remove('show');
        });
        """;

    public void Send(bool working) => bridge.SendMessage("status", new { working });
}

public sealed class GazeModule : IPetModule, IDisposable
{
    public string JsCode => """
        messageBus.on('look', (msg) => {
            if (typeof model !== 'undefined' && model)
                model.focus(msg.x, msg.y, msg.instant);
        });
        """;

    private readonly PetWindow _window;
    private readonly SubtitleModule _subtitleModule;
    private readonly CancellationTokenSource _cts = new();
    private DateTime? _lastMouseMoveTime;

    public GazeModule(PetWindow window, SubtitleModule subtitleModule)
    {
        _window = window;
        _subtitleModule = subtitleModule;
        _window.MouseMoved += OnMouseMoved;
        _subtitleModule.Showed += OnSubtitleShowed;
        _subtitleModule.Hid += OnSubtitleHid;
        _ = FocusResetLoopAsync(_cts.Token);
    }

    private void OnSubtitleShowed()
    {
        _window.MouseMoved -= OnMouseMoved;
        LookCenter();
    }

    private void OnSubtitleHid()
    {
        _window.MouseMoved -= OnMouseMoved;
        _window.MouseMoved += OnMouseMoved;
    }

    private void OnMouseMoved()
    {
        Point point = _window.CursorScreenPoint;
        Rectangle rect = _window.Bounds;
        _window.SendMessage("look", new
        {
            x = point.X - rect.X,
            y = point.Y - rect.Y,
            instant = false
        });
        _lastMouseMoveTime = DateTime.Now;
    }

    private async Task FocusResetLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                if (_lastMouseMoveTime == null)
                    continue;
                if (DateTime.Now - _lastMouseMoveTime.Value > TimeSpan.FromSeconds(3))
                {
                    LookCenter();
                    _lastMouseMoveTime = null;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void LookCenter()
    {
        _window.SendMessage("look", new
        {
            x = _window.Bounds.Width / 2.0f,
            y = _window.Bounds.Height / 2.0f,
            instant = false
        });
    }

    public void Dispose()
    {
        _window.MouseMoved -= OnMouseMoved;
        _subtitleModule.Showed -= OnSubtitleShowed;
        _subtitleModule.Hid -= OnSubtitleHid;
        _cts.Cancel();
        _cts.Dispose();
    }
}

public sealed class DragModule : IPetModule, IDisposable
{
    public string JsCode => """
        (() => {
            let drag = null;
            window.addEventListener('pointerdown', e => {
                if (!e.isPrimary || e.button !== 0 || !e.target.closest('[data-drag]')) return;
                drag = { id: e.pointerId, x: e.screenX, y: e.screenY, target: e.target };
                e.target.setPointerCapture(e.pointerId);
                postMessage({type:'drag_start'});
            });
            window.addEventListener('pointermove', e => {
                if (!drag || drag.id !== e.pointerId) return;
                postMessage({type:'drag_move', dx:Math.round(e.screenX-drag.x), dy:Math.round(e.screenY-drag.y)});
            });
            function end(e) { if (drag && drag.id === e.pointerId) drag = null; }
            window.addEventListener('pointerup', e => {
                if (drag && drag.id === e.pointerId)
                    postMessage({type:'drag_move',dx:Math.round(e.screenX-drag.x),dy:Math.round(e.screenY-drag.y)});
                end(e);
            });
            window.addEventListener('pointercancel', end);
            window.addEventListener('lostpointercapture', end);
        })();
        """;

    private readonly PetWindow _window;
    private Rectangle _startBounds;

    public DragModule(PetWindow window)
    {
        _window = window;
        _window.OnMessage += OnBridgeMessage;
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        switch (type)
        {
            case "drag_start":
                _startBounds = _window.Bounds;
                break;
            case "drag_move":
                Rectangle moved = _startBounds;
                moved.X += data.GetProperty("dx").GetInt32();
                moved.Y += data.GetProperty("dy").GetInt32();
                _ = _window.SetBoundsAsync(moved);
                break;
        }
    }

    public void Dispose() => _window.OnMessage -= OnBridgeMessage;
}

public sealed class ResizeModule : IPetModule, IDisposable
{
    public string CssCode => """
        #resize-btn {
            position:fixed; right:15px; bottom:15px;
            width:28px; height:28px;
            background:rgba(0,0,0,0.4);
            backdrop-filter:blur(10px); border-radius:50%;
            display:flex; justify-content:center; align-items:center;
            color:white; cursor:nwse-resize; z-index:2000;
            box-shadow:0 4px 10px rgba(0,0,0,0.2);
            border:1px solid rgba(255,255,255,0.15);
            opacity:0; transition:opacity 0.3s, transform 0.1s;
        }
        #resize-btn.passthrough-hover, #resize-btn:hover { opacity:1; }
        #resize-btn:active { transform:scale(0.9); }
        """;

    public string HtmlCode => """
        <div id='resize-btn'>
            <svg viewBox='0 0 24 24' width='16' height='16' fill='currentColor'>
                <path d='M22 22H2v-2h18V2h2v20z'/>
            </svg>
        </div>
        """;

    public string JsCode => """
        (function() {
            var btn = document.getElementById('resize-btn');
            var start = null;
            btn.addEventListener('pointerdown', function(e) {
                if (!e.isPrimary || e.button !== 0) return;
                start = { id:e.pointerId, x:e.screenX, y:e.screenY };
                btn.setPointerCapture(e.pointerId);
                postMessage({type:'resize_start'});
            });
            btn.addEventListener('pointermove', function(e) {
                if (start && start.id === e.pointerId) {
                    postMessage({type:'resize_delta',dx:Math.round(e.screenX-start.x),dy:Math.round(e.screenY-start.y)});
                }
            });
            function end(e) { if (start && start.id === e.pointerId) start = null; }
            btn.addEventListener('pointerup', function(e) {
                if (start && start.id === e.pointerId)
                    postMessage({type:'resize_delta',dx:Math.round(e.screenX-start.x),dy:Math.round(e.screenY-start.y)});
                end(e);
            });
            btn.addEventListener('pointercancel', end);
            btn.addEventListener('lostpointercapture', end);
        })();
        """;

    private const int MinSize = 150;
    private readonly PetWindow _window;
    private Rectangle _startBounds;

    public ResizeModule(PetWindow window)
    {
        _window = window;
        _window.OnMessage += OnBridgeMessage;
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        switch (type)
        {
            case "resize_start":
                _startBounds = _window.Bounds;
                break;
            case "resize_delta":
                Rectangle resized = _startBounds;
                resized.Width = Math.Max(_startBounds.Width + data.GetProperty("dx").GetInt32(), MinSize);
                resized.Height = Math.Max(_startBounds.Height + data.GetProperty("dy").GetInt32(), MinSize);
                _ = _window.SetBoundsAsync(resized);
                break;
        }
    }

    public void Dispose() => _window.OnMessage -= OnBridgeMessage;
}
