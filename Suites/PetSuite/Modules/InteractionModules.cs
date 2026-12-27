using System.Drawing;
using System.Text.Json;
using Elvi.PetSuite.Config;
using Elvi.PetSuite.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elvi.PetSuite.Modules;

public sealed class MouseThroughModule : IPetModule, IDisposable
{
    public string CssCode => """
        #lock-btn {
            position:fixed; top:8px;
            width:28px; height:28px;
            background:rgba(0,0,0,0.4);
            backdrop-filter:blur(10px); border-radius:50%;
            display:flex; justify-content:center; align-items:center;
            color:white; cursor:pointer; z-index:2100;
            box-shadow:0 4px 10px rgba(0,0,0,0.2);
            border:1px solid rgba(255,255,255,0.2);
            opacity:0; transition:opacity 0.3s, background 0.3s, border-color 0.3s;
        }
        #lock-btn.passthrough-hover, #lock-btn:hover { opacity:1; }
        #lock-btn.faded.passthrough-hover, #lock-btn.faded:hover { opacity:0.6; }
        #lock-btn.left { left:8px; }
        #lock-btn.right { right:8px; }
        """;

    public string HtmlCode => """
        <div id='lock-btn' class='right' title='鼠标穿透'>
            <svg id='lock-open' viewBox='0 0 24 24' width='16' height='16' fill='currentColor'>
                <path d='M12 17c1.1 0 2-.9 2-2s-.9-2-2-2-2 .9-2 2 .9 2 2 2zm6-9h-1V6c0-2.76-2.24-5-5-5S7 3.24 7 6h2c0-1.66 1.34-3 3-3s3 1.34 3 3v2H6c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V10c0-1.1-.9-2-2-2z'/>
            </svg>
            <svg id='lock-closed' viewBox='0 0 24 24' width='16' height='16' fill='currentColor' style='display:none'>
                <path d='M18 8h-1V6c0-2.76-2.24-5-5-5S7 3.24 7 6v2H6c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V10c0-1.1-.9-2-2-2zm-6 9c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm3.1-9H8.9V6c0-1.71 1.39-3.1 3.1-3.1 1.71 0 3.1 1.39 3.1 3.1v2z'/>
            </svg>
        </div>
        """;

    public string JsCode => """
        (function() {
            var btn = document.getElementById('lock-btn');
            function corner() {
                var isLeft = window.screenX < (screen.width - window.innerWidth) / 2;
                btn.classList.toggle('right', isLeft);
                btn.classList.toggle('left', !isLeft);
            }
            var lockedMode = false;
            function setState(on) {
                lockedMode = !!on;
                btn.classList.toggle('faded', on);
                document.getElementById('lock-open').style.display = on ? 'none' : 'block';
                document.getElementById('lock-closed').style.display = on ? 'block' : 'none';
                publishRegions();
            }
            btn.addEventListener('click', function() { postMessage({type:'lock_toggle'}); });
            messageBus.on('lock_state', function(msg) {
                setState(!!msg.on);
                if (!msg.on) {
                    clearHover();
                    window.__hitInteractive = null;
                    window.__hitOverModel = null;
                }
            });
            window.addEventListener('resize', corner);
            setInterval(corner, 500);
            corner();

            var lastRegions = '';
            // 穿透锁定模式下仅保留顶角小锁 #lock-btn 作为解锁入口，避免居中的隐形 #input-container (220px) 与侧边按钮误拦游戏点击；
            // 若用户已聚焦输入框正在打字，则临时保留 #input-container。
            var FULL_SELECTOR = '#lock-btn, #input-container, #input-toggle-btn';
            function interactiveTargets() {
                var list = [];
                if (btn) list.push(btn);
                if (!lockedMode) {
                    var ic = document.getElementById('input-container');
                    var it = document.getElementById('input-toggle-btn');
                    if (ic) list.push(ic);
                    if (it) list.push(it);
                } else {
                    var icLocked = document.getElementById('input-container');
                    if (icLocked && icLocked.matches(':focus-within')) list.push(icLocked);
                }
                return list;
            }
            function publishRegions() {
                var regions = interactiveTargets()
                    .filter(el => el && getComputedStyle(el).display !== 'none' && getComputedStyle(el).visibility !== 'hidden')
                    .map(el => { var r = el.getBoundingClientRect();
                        return [Math.floor(r.left), Math.floor(r.top), Math.ceil(r.right), Math.ceil(r.bottom)]; })
                    .filter(r => r[2] > r[0] && r[3] > r[1]);
                var json = JSON.stringify(regions);
                if (json !== lastRegions) { lastRegions = json; postMessage({type:'mouse_input_regions', regions:regions}); }
            }
            new MutationObserver(publishRegions).observe(document, {subtree:true, childList:true, attributes:true});
            new ResizeObserver(publishRegions).observe(document.documentElement);
            window.addEventListener('resize', publishRegions);
            document.addEventListener('focusin', publishRegions);
            document.addEventListener('focusout', function() { setTimeout(publishRegions, 50); });
            publishRegions();

            var hovered = null;
            function clearHover() {
                if (hovered) { hovered.classList.remove('passthrough-hover'); hovered = null; }
            }
            messageBus.on('pointer_at', function(msg) {
                var x = msg.sx - window.screenX;
                var y = msg.sy - window.screenY;
                var inside = x >= 0 && y >= 0 && x <= window.innerWidth && y <= window.innerHeight;
                var el = inside ? document.elementFromPoint(x, y) : null;
                var sel = lockedMode ? '#lock-btn' : FULL_SELECTOR;
                var hit = (el && el.closest(sel)) || null;
                if (hovered !== hit) {
                    clearHover();
                    if (hit) { hit.classList.add('passthrough-hover'); hovered = hit; }
                }
                var interactive = !!hit;
                var overModel = !interactive && inside
                    && typeof window.isOverModelAt === 'function' && window.isOverModelAt(x, y);
                if (interactive === window.__hitInteractive && overModel === window.__hitOverModel) return;
                window.__hitInteractive = interactive;
                window.__hitOverModel = overModel;
                postMessage({type:'pointer_hit', interactive: interactive, overModel: overModel});
            });
            postMessage({type:'lock_ready'});
        })();
        """;

    public bool IsMouseThrough => _mouseThrough;
    public bool IsCursorOverModel { get; private set; }

    private const int IdlePushIntervalMs = 200;
    private readonly PetWindow _window;
    private readonly PetSuiteConfig _config;
    private readonly string _configPath;
    private CancellationTokenSource? _cts;
    private bool _mouseThrough;
    private Rectangle[] _inputRegions = [];

    public MouseThroughModule(PetWindow window, PetSuiteConfig config, string configPath)
    {
        _window = window;
        _config = config;
        _configPath = configPath;
        _mouseThrough = config.MouseThrough;
        _window.OnMessage += OnBridgeMessage;
        _window.MouseMoved += PushPointerPosition;
        StartLoop();
    }

    public void SetMouseThrough(bool enabled)
    {
        _mouseThrough = enabled;
        _config.MouseThrough = enabled;
        try { PetSuiteConfig.Save(_configPath, _config); } catch { }

        _window.SendMessage("lock_state", new { on = _mouseThrough });
        _window.SetInputRegions(_mouseThrough, _mouseThrough ? _inputRegions : null);

        if (!enabled)
            IsCursorOverModel = false;
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        switch (type)
        {
            case "lock_ready":
                _window.SendMessage("lock_state", new { on = _mouseThrough });
                if (_mouseThrough)
                    _window.SetInputRegions(true, _inputRegions);
                break;
            case "lock_toggle":
                SetMouseThrough(!_mouseThrough);
                break;
            case "mouse_input_regions":
                JsonElement rectangles = data.GetProperty("regions");
                _inputRegions = new Rectangle[rectangles.GetArrayLength()];
                int idx = 0;
                foreach (JsonElement r in rectangles.EnumerateArray())
                    _inputRegions[idx++] = Rectangle.FromLTRB(r[0].GetInt32(), r[1].GetInt32(), r[2].GetInt32(), r[3].GetInt32());
                if (_mouseThrough)
                    _window.SetInputRegions(true, _inputRegions);
                break;
            case "pointer_hit":
                if (!_mouseThrough) break;
                if (data.TryGetProperty("overModel", out JsonElement overModelProp))
                    IsCursorOverModel = overModelProp.GetBoolean();
                break;
        }
    }

    private void StartLoop()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _ = PointerPushLoopAsync(_cts.Token);
    }

    private void StopLoop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task PointerPushLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                PushPointerPosition();
                await Task.Delay(IdlePushIntervalMs, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void PushPointerPosition()
    {
        Point cursor = _window.CursorScreenPoint;
        _window.SendMessage("pointer_at", new { sx = cursor.X, sy = cursor.Y });
    }

    public void Dispose()
    {
        _window.OnMessage -= OnBridgeMessage;
        _window.MouseMoved -= PushPointerPosition;
        StopLoop();
    }
}

public sealed class HoverFadeModule : IPetModule, IDisposable
{
    public string CssCode => """
        #canvas { transition:opacity 0.18s ease; }
        #canvas.hover-faded { opacity:0.4; }
        """;

    public string JsCode => """
        (function() {
            var canvas = document.getElementById('canvas');
            messageBus.on('hover_fade', function(msg) {
                canvas.classList.toggle('hover-faded', !!msg.on);
            });
        })();
        """;

    private readonly PetWindow _window;
    private readonly MouseThroughModule _mouseThroughModule;
    private bool _isFaded;

    public HoverFadeModule(PetWindow window, MouseThroughModule mouseThroughModule)
    {
        _window = window;
        _mouseThroughModule = mouseThroughModule;
        _window.OnMessage += OnBridgeMessage;
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        if (type != "pointer_hit" || !data.TryGetProperty("overModel", out JsonElement overModelProp))
            return;

        bool faded = _mouseThroughModule.IsMouseThrough && overModelProp.GetBoolean();
        if (faded == _isFaded) return;
        _isFaded = faded;
        _window.SendMessage("hover_fade", new { on = faded });
    }

    public void Dispose() => _window.OnMessage -= OnBridgeMessage;
}

public sealed class MoveScaleModule : IPetModule, IDisposable
{
    public string CssCode => """
        #pet-controls {
            position:fixed; right:15px; bottom:52px;
            display:flex; flex-direction:row; align-items:center; gap:6px;
            z-index:2100;
        }
        #pet-btn {
            width:28px; height:28px;
            background:rgba(0,0,0,0.4);
            backdrop-filter:blur(10px); border-radius:50%;
            display:flex; justify-content:center; align-items:center;
            color:white; cursor:pointer;
            box-shadow:0 4px 10px rgba(0,0,0,0.2);
            border:1px solid rgba(255,255,255,0.15);
            opacity:0; transition:opacity 0.3s, background 0.2s, transform 0.1s;
        }
        #pet-btn.passthrough-hover, #pet-btn:hover { opacity:1; }
        #pet-btn:hover { background:rgba(0,0,0,0.6); }
        #pet-btn:active { transform:scale(0.9); }
        #pet-menu {
            display:flex; flex-direction:row; align-items:center; gap:6px;
            opacity:0; pointer-events:none; transition:opacity 0.2s;
        }
        #pet-controls:hover #pet-menu, body.pet-dragging #pet-menu {
            opacity:1; pointer-events:auto;
        }
        .pet-item {
            width:28px; height:28px;
            background:rgba(0,0,0,0.4);
            backdrop-filter:blur(10px); border-radius:50%;
            display:flex; justify-content:center; align-items:center;
            color:white; cursor:pointer;
            box-shadow:0 4px 10px rgba(0,0,0,0.2);
            border:1px solid rgba(255,255,255,0.15);
            transition:background 0.2s, transform 0.1s;
        }
        .pet-item:hover { background:rgba(0,0,0,0.6); }
        .pet-item:active { transform:scale(0.9); }
        #pet-move-btn { cursor:move; }
        #pet-scale-btn { cursor:nwse-resize; }
        #pet-guide {
            position:fixed; right:88px; bottom:8px; width:190px;
            background:rgba(0,0,0,0.65);
            backdrop-filter:blur(8px); color:white;
            border-radius:8px; padding:10px 12px; font-size:12px; line-height:1.7;
            border:1px solid rgba(255,255,255,0.15);
            box-shadow:0 4px 12px rgba(0,0,0,0.3);
            opacity:0; pointer-events:none; transition:opacity 0.2s; z-index:2200;
        }
        #pet-guide.show { opacity:1; }
        """;

    public string HtmlCode => """
        <div id='pet-controls'>
            <div id='pet-menu'>
                <div id='pet-help-btn' class='pet-item' title='操作指南'>
                    <svg viewBox='0 0 24 24' width='14' height='14' fill='currentColor'>
                        <path d='M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 17h-2v-2h2v2zm2.07-7.75l-.9.92C13.45 12.9 13 13.5 13 15h-2v-.5c0-1.1.45-2.1 1.17-2.83l1.24-1.26c.37-.36.59-.86.59-1.41 0-1.1-.9-2-2-2s-2 .9-2 2H8c0-2.21 1.79-4 4-4s4 1.79 4 4c0 .88-.36 1.68-.93 2.25z'/>
                    </svg>
                </div>
                <div id='pet-scale-btn' class='pet-item' title='拖动缩放，双击重置缩放'>
                    <svg viewBox='0 0 24 24' width='14' height='14' fill='currentColor'>
                        <path d='M7 14H5v5h5v-2H7v-3zm-2-4h2V7h3V5H5v5zm12 7h-3v2h5v-5h-2v3zM14 5v2h3v3h2V5h-5z'/>
                    </svg>
                </div>
                <div id='pet-move-btn' class='pet-item' title='拖动移动，双击重置位移'>
                    <svg viewBox='0 0 24 24' width='14' height='14' fill='currentColor'>
                        <path d='M13 6.83V2h-2v4.83L8.66 4.5 7.25 5.91 12 10.66l4.75-4.75-1.41-1.41L13 6.83zM2 11h4.83L4.5 8.66l1.41-1.41L10.66 12l-4.75 4.75-1.41-1.41L6.83 13H2v-2zm9 9.17V22h2v-4.83l2.34 2.34 1.41-1.41L12 13.34l-4.75 4.75 1.41 1.41L11 17.17zM14 11h4.83l-2.34-2.34 1.41-1.41L22 12l-4.1 4.1-1.41-1.41L18.83 13H14v-2z'/>
                    </svg>
                </div>
            </div>
            <div id='pet-btn' title='移动 / 缩放'>
                <svg viewBox='0 0 24 24' width='16' height='16' fill='currentColor'>
                    <path d='M12 1l-3 3h2v4h2V4h2l-3-3zM3 12l3 3v-2h4v-2H6V9l-3 3zM12 23l3-3h-2v-4h-2v4H9l3 3zM21 12l-3-3v2h-4v2h4v2l3-3z'/>
                </svg>
            </div>
        </div>
        <div id='pet-guide'>
            <b>操作指南</b>
            <div>&#9995; 移动按钮：拖拽移动桌宠，双击重置位移</div>
            <div>&#8657; 缩放按钮：拖拽缩放桌宠，双击重置缩放</div>
            <div>&#10067; 帮助按钮：查看本指南</div>
        </div>
        """;

    public string JsCode => """
        (function() {
            var guide = document.getElementById('pet-guide');
            var helpBtn = document.getElementById('pet-help-btn');
            var guideHover = false;
            if (helpBtn) {
                helpBtn.addEventListener('mouseenter', function() { guideHover = true; guide.classList.add('show'); });
                helpBtn.addEventListener('mouseleave', function() { guideHover = false; if (!guideHover) guide.classList.remove('show'); });
            }
            function sendEnd(type) { postMessage({type:type, scale:userScale, offsetX:userOffsetX, offsetY:userOffsetY}); }

            var moveBtn = document.getElementById('pet-move-btn');
            if (moveBtn) {
                var moved = false, moveX = 0, moveY = 0;
                moveBtn.addEventListener('pointerdown', function(e) {
                    moved = false; moveX = e.clientX; moveY = e.clientY;
                    moveBtn.setPointerCapture(e.pointerId);
                    document.body.classList.add('pet-dragging');
                });
                moveBtn.addEventListener('pointermove', function(e) {
                    if (moveBtn.hasPointerCapture(e.pointerId)) {
                        moved = true; userOffsetX += e.clientX - moveX; userOffsetY += e.clientY - moveY;
                        moveX = e.clientX; moveY = e.clientY; applyTransform();
                    }
                });
                moveBtn.addEventListener('pointerup', function(e) {
                    document.body.classList.remove('pet-dragging');
                    moveBtn.releasePointerCapture(e.pointerId);
                    if (moved) sendEnd('pet_move_end');
                });
                moveBtn.addEventListener('pointercancel', function() { document.body.classList.remove('pet-dragging'); if (moved) sendEnd('pet_move_end'); });
                moveBtn.addEventListener('dblclick', function() {
                    userOffsetX = 0; userOffsetY = 0; applyTransform(); postMessage({type:'pet_move_reset'});
                });
            }

            var scaleBtn = document.getElementById('pet-scale-btn');
            if (scaleBtn) {
                var smoved = false, scaleX = 0;
                scaleBtn.addEventListener('pointerdown', function(e) {
                    smoved = false; scaleX = e.clientX;
                    scaleBtn.setPointerCapture(e.pointerId);
                    document.body.classList.add('pet-dragging');
                });
                scaleBtn.addEventListener('pointermove', function(e) {
                    if (scaleBtn.hasPointerCapture(e.pointerId)) {
                        smoved = true; userScale = Math.max(0.1, userScale * (1 + (e.clientX - scaleX) / 200));
                        scaleX = e.clientX; applyTransform();
                    }
                });
                scaleBtn.addEventListener('pointerup', function(e) {
                    document.body.classList.remove('pet-dragging');
                    scaleBtn.releasePointerCapture(e.pointerId);
                    if (smoved) sendEnd('pet_scale_end');
                });
                scaleBtn.addEventListener('pointercancel', function() { document.body.classList.remove('pet-dragging'); if (smoved) sendEnd('pet_scale_end'); });
                scaleBtn.addEventListener('dblclick', function() {
                    userScale = 1; applyTransform(); postMessage({type:'pet_scale_reset'});
                });
            }

            messageBus.on('pet_state', function(msg) {
                userScale = msg.scale; userOffsetX = msg.offsetX; userOffsetY = msg.offsetY; applyTransform();
            });
            postMessage({type:'pet_ready'});
        })();
        """;

    private readonly PetWindow _window;
    private readonly PetSuiteConfig _config;
    private readonly string _configPath;

    public MoveScaleModule(PetWindow window, PetSuiteConfig config, string configPath)
    {
        _window = window;
        _config = config;
        _configPath = configPath;
        _window.OnMessage += OnBridgeMessage;
    }

    public void Reset()
    {
        _config.MoveScale = new PetMoveScaleState();
        try { PetSuiteConfig.Save(_configPath, _config); } catch { }
        _window.SendMessage("pet_state", new { scale = 1.0, offsetX = 0.0, offsetY = 0.0 });
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        switch (type)
        {
            case "pet_ready":
                _window.SendMessage("pet_state", new
                {
                    scale = _config.MoveScale.Scale,
                    offsetX = _config.MoveScale.OffsetX,
                    offsetY = _config.MoveScale.OffsetY
                });
                break;
            case "pet_move_end":
            case "pet_scale_end":
                _config.MoveScale.Scale = data.GetProperty("scale").GetDouble();
                _config.MoveScale.OffsetX = data.GetProperty("offsetX").GetDouble();
                _config.MoveScale.OffsetY = data.GetProperty("offsetY").GetDouble();
                try { PetSuiteConfig.Save(_configPath, _config); } catch { }
                break;
            case "pet_move_reset":
                _config.MoveScale.OffsetX = 0;
                _config.MoveScale.OffsetY = 0;
                try { PetSuiteConfig.Save(_configPath, _config); } catch { }
                break;
            case "pet_scale_reset":
                _config.MoveScale.Scale = 1.0;
                try { PetSuiteConfig.Save(_configPath, _config); } catch { }
                break;
        }
    }

    public void Dispose() => _window.OnMessage -= OnBridgeMessage;
}

public sealed class InputModule : IPetModule, IDisposable
{
    public string CssCode => """
        #input-container {
            position:fixed; top:50%; left:50%;
            transform:translate(-50%, -50%) scale(var(--ui-scale));
            transform-origin:center center;
            width:220px; background:rgba(0,0,0,0.4);
            backdrop-filter:blur(10px); border-radius:20px;
            padding:4px 12px; display:flex; align-items:center;
            border:1px solid rgba(255,255,255,0.15);
            z-index:2000;
            box-shadow:0 4px 10px rgba(0,0,0,0.2);
            opacity:0; transition:opacity 0.3s;
        }
        #input-container.passthrough-hover, #input-container:hover, #input-container:focus-within { opacity:1; }
        #input-container.off { display:none; }
        #chat-input {
            flex:1; background:transparent; border:none; outline:none;
            color:white; font-size:13px; padding:6px;
        }
        #chat-input::placeholder { color:rgba(255,255,255,0.5); }
        #send-btn {
            background:#ffb7c5; border:none; border-radius:50%;
            width:26px; height:26px; cursor:pointer; margin-left:5px;
            display:flex; align-items:center; justify-content:center;
            color:white;
        }
        #input-toggle-btn {
            position:fixed; right:15px; bottom:88px;
            width:28px; height:28px;
            background:rgba(0,0,0,0.4);
            backdrop-filter:blur(10px); border-radius:50%;
            display:flex; justify-content:center; align-items:center;
            color:white; cursor:pointer; z-index:2000;
            box-shadow:0 4px 10px rgba(0,0,0,0.2);
            border:1px solid rgba(255,255,255,0.15);
            opacity:0; transition:opacity 0.3s, background 0.3s;
        }
        #input-toggle-btn.passthrough-hover, #input-toggle-btn:hover { opacity:1; }
        #input-toggle-btn:hover { background:rgba(0,0,0,0.6); }
        #input-toggle-btn.faded {
            filter:grayscale(1);
            background:rgba(0,0,0,0.22);
            border-color:rgba(255,255,255,0.1);
        }
        #input-toggle-btn.faded:hover { background:rgba(0,0,0,0.35); }
        """;

    public string HtmlCode => """
        <div id='input-container'>
            <input type='text' id='chat-input' placeholder='来聊聊吧...' autocomplete='off'>
            <button id='send-btn'>
                <svg viewBox='0 0 24 24' width='14' height='14' fill='currentColor'>
                    <path d='M2.01 21L23 12 2.01 3 2 10l15 2-15 2z'/>
                </svg>
            </button>
        </div>
        <div id='input-toggle-btn' title='输入框开关'>
            <svg id='input-toggle-on' viewBox='0 0 24 24' width='16' height='16' fill='currentColor'>
                <path d='M20 2H4c-1.1 0-1.99.9-1.99 2L2 22l4-4h14c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zm-2 12H6v-2h12v2zm0-3H6V9h12v2zm0-3H6V6h12v2z'/>
            </svg>
            <svg id='input-toggle-off' viewBox='0 0 24 24' width='16' height='16' fill='currentColor' style='display:none'>
                <path d='M20 2H4c-1.1 0-1.99.9-1.99 2L2 22l4-4h14c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zm-2 12H6v-2h12v2zm0-3H6V9h12v2zm0-3H6V6h12v2z'/>
                <line x1='3.5' y1='3.5' x2='20.5' y2='20.5' stroke='rgba(0,0,0,0.65)' stroke-width='2.4' stroke-linecap='round'/>
            </svg>
        </div>
        """;

    public string JsCode => """
        (function() {
            var input = document.getElementById('chat-input');
            window.addEventListener('blur', () => input.blur());
            var btn = document.getElementById('send-btn');
            var container = document.getElementById('input-container');
            var toggleBtn = document.getElementById('input-toggle-btn');
            var toggleOn = document.getElementById('input-toggle-on');
            var toggleOff = document.getElementById('input-toggle-off');
            var onSend = function() {
                var text = input.value.trim();
                if (text) { postMessage({type:'input', text:text}); input.value = ''; }
            };
            btn.onclick = onSend;
            input.onkeydown = function(e) { if (e.key === 'Enter') onSend(); };
            messageBus.on('input_state', function(msg) {
                container.classList.toggle('off', !msg.on);
                toggleBtn.classList.toggle('faded', !msg.on);
                toggleOn.style.display = msg.on ? 'block' : 'none';
                toggleOff.style.display = msg.on ? 'none' : 'block';
            });
            toggleBtn.addEventListener('click', function() { postMessage({type:'input_toggle'}); });
            postMessage({type:'input_toggle_ready'});
        })();
        """;

    private readonly PetWindow _window;
    private readonly PetSuiteConfig _config;
    private readonly string _configPath;
    private readonly Action<string> _onInput;
    private bool _inputEnabled;

    public InputModule(PetWindow window, PetSuiteConfig config, string configPath, Action<string> onInput)
    {
        _window = window;
        _config = config;
        _configPath = configPath;
        _onInput = onInput;
        _inputEnabled = config.InputEnabled;
        _window.OnMessage += OnBridgeMessage;
    }

    public void SetInputEnabled(bool enabled)
    {
        _inputEnabled = enabled;
        _config.InputEnabled = enabled;
        try { PetSuiteConfig.Save(_configPath, _config); } catch { }
        _window.SendMessage("input_state", new { on = enabled });
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        switch (type)
        {
            case "input":
                if (_inputEnabled)
                    _onInput(data.GetProperty("text").GetString() ?? "");
                break;
            case "input_toggle_ready":
                _window.SendMessage("input_state", new { on = _inputEnabled });
                break;
            case "input_toggle":
                SetInputEnabled(!_inputEnabled);
                break;
        }
    }

    public void Dispose() => _window.OnMessage -= OnBridgeMessage;
}

public sealed class PokeInteractionModule : IPetModule, IDisposable
{
    public string JsCode => """
        window.addEventListener('dblclick', async function(e) {
            if (e.target.tagName !== 'CANVAS' || !model) return;
            var areas = await model.hitTest(e.clientX, e.clientY);
            if (areas && areas.length > 0) postMessage({type:'poke', areas:areas});
        });
        """;

    private readonly PetWindow _window;
    private readonly PetModelMetadata _metadata;
    private readonly SubtitleModule _subtitleModule;
    private readonly ExpressionModule _expressionModule;
    private readonly Action<string> _onInteracted;
    private int _comboCount;
    private long _lastHitTime;

    public PokeInteractionModule(
        PetWindow window,
        PetModelMetadata metadata,
        SubtitleModule subtitleModule,
        ExpressionModule expressionModule,
        Action<string> onInteracted)
    {
        _window = window;
        _metadata = metadata;
        _subtitleModule = subtitleModule;
        _expressionModule = expressionModule;
        _onInteracted = onInteracted;
        _window.OnMessage += OnBridgeMessage;
    }

    private void OnBridgeMessage(string type, JsonElement data)
    {
        if (type != "poke") return;
        List<string> areas = [];
        if (data.TryGetProperty("areas", out JsonElement areasProp))
        {
            foreach (JsonElement area in areasProp.EnumerateArray())
                areas.Add(area.GetString() ?? "");
        }

        string? category = null;
        if (areas.Any(a => a.Contains("Head", StringComparison.OrdinalIgnoreCase) ||
                           a.Contains("face", StringComparison.OrdinalIgnoreCase) ||
                           a.Contains("hair", StringComparison.OrdinalIgnoreCase)))
            category = "head";
        else if (areas.Any(a => a.Contains("Body", StringComparison.OrdinalIgnoreCase) ||
                                a.Contains("xiongbu", StringComparison.OrdinalIgnoreCase) ||
                                a.Contains("qunzi", StringComparison.OrdinalIgnoreCase) ||
                                a.Contains("leg", StringComparison.OrdinalIgnoreCase)))
            category = "body";

        if (category == null) return;

        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        _comboCount = (now - _lastHitTime < 2500) ? _comboCount + 1 : 1;
        _lastHitTime = now;

        if (_comboCount > 0 && _comboCount % 3 == 0)
        {
            _onInteracted($"桌宠被连续触摸：{category}");
            TriggerInteraction("mouse_combo");
            return;
        }

        TriggerInteraction(category);
    }

    private void TriggerInteraction(string type)
    {
        if (!_metadata.Interactions.TryGetValue(type, out List<InteractionItem>? pool) || pool.Count == 0)
            return;

        InteractionItem item = pool[Random.Shared.Next(pool.Count)];
        if (!string.IsNullOrEmpty(item.Text)) _subtitleModule.Show(item.Text);
        if (!string.IsNullOrEmpty(item.Exp)) _expressionModule.PlayExpression(item.Exp);
        if (item.Mtn != null) _expressionModule.PlayMotion(item.Mtn.Group, item.Mtn.Index);
    }

    public void Dispose() => _window.OnMessage -= OnBridgeMessage;
}

public sealed class WindowInteractionModule : IPetModule, IDisposable
{
    private readonly MotionDetector _detector = new();
    private readonly PetWindow _window;
    private readonly PetModelMetadata _metadata;
    private readonly SubtitleModule _subtitleModule;
    private readonly ExpressionModule _expressionModule;
    private readonly Action<string> _onInteracted;

    public WindowInteractionModule(
        PetWindow window,
        PetModelMetadata metadata,
        SubtitleModule subtitleModule,
        ExpressionModule expressionModule,
        Action<string> onInteracted)
    {
        _window = window;
        _metadata = metadata;
        _subtitleModule = subtitleModule;
        _expressionModule = expressionModule;
        _onInteracted = onInteracted;

        _window.MouseMoved += OnMouseMoved;
        _detector.WindowShaken += () => Play("window_shake", "大幅晃动");
        _detector.WindowMoved += () => Play("window_move", "快速移动");
        _detector.MouseShaken += () => Play("mouse_shake", "鼠标快速转圈");
    }

    public void OnStart() => Play("startup", "启动", notify: false);

    private void OnMouseMoved()
    {
        _detector.Update(
            _window.CursorScreenPoint.X, _window.CursorScreenPoint.Y,
            _window.Position.X, _window.Bounds.Y + _window.Bounds.Height * 0.3f,
            _window.Bounds.X, _window.Bounds.Y);
    }

    private void Play(string type, string description, bool notify = true)
    {
        if (notify)
            _onInteracted($"桌宠被{description}");

        if (!_metadata.Interactions.TryGetValue(type, out List<InteractionItem>? pool) || pool.Count == 0)
            return;

        InteractionItem item = pool[Random.Shared.Next(pool.Count)];
        if (!string.IsNullOrEmpty(item.Text)) _subtitleModule.Show(item.Text);
        if (!string.IsNullOrEmpty(item.Exp)) _expressionModule.PlayExpression(item.Exp);
        if (item.Mtn != null) _expressionModule.PlayMotion(item.Mtn.Group, item.Mtn.Index);
    }

    public void Dispose() => _window.MouseMoved -= OnMouseMoved;
}

public sealed class MotionDetector
{
    public event Action? WindowShaken;
    public event Action? WindowMoved;
    public event Action? MouseShaken;

    private const double ShakePathThreshold = 600;
    private const int ShakeDirectionChanges = 4;
    private const double MovePathThreshold = 1200;
    private const int ResetTimeWindow = 400;
    private const double MouseSensitiveRadius = 6000;
    private const double RotationThreshold = 5.0 * 2.0 * Math.PI;

    private double _lastLeft, _lastTop, _startLeft, _startTop, _totalPath, _lastDx, _lastDy;
    private int _directionChanges;
    private long _lastTime;
    private bool _isFirstWindowSample = true;

    private double _lastMouseAngle, _accumulatedRotation;
    private long _lastMouseTime;
    private bool _isFirstMouseSample = true;

    public void Update(double mouseX, double mouseY, double centerX, double centerY, double windowLeft, double windowTop)
    {
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();

        if (now - _lastTime > ResetTimeWindow)
            Reset();

        if (_isFirstWindowSample)
        {
            _lastLeft = _startLeft = windowLeft;
            _lastTop = _startTop = windowTop;
            _isFirstWindowSample = false;
        }
        else
        {
            double dx = windowLeft - _lastLeft;
            double dy = windowTop - _lastTop;
            double stepDist = Math.Sqrt(dx * dx + dy * dy);
            if (stepDist >= 2)
            {
                _totalPath += stepDist;
                if (_lastDx != 0 && dx != 0 && Math.Sign(dx) != Math.Sign(_lastDx)) _directionChanges++;
                if (_lastDy != 0 && dy != 0 && Math.Sign(dy) != Math.Sign(_lastDy)) _directionChanges++;

                _lastLeft = windowLeft;
                _lastTop = windowTop;
                _lastDx = dx;
                _lastDy = dy;

                double netDisplacement = Math.Sqrt(Math.Pow(windowLeft - _startLeft, 2) + Math.Pow(windowTop - _startTop, 2));
                if (_totalPath > MovePathThreshold && netDisplacement > _totalPath * 0.8)
                {
                    Reset();
                    WindowMoved?.Invoke();
                }
                else if (_totalPath > ShakePathThreshold &&
                         (_directionChanges >= ShakeDirectionChanges || (_totalPath > 1000 && netDisplacement < _totalPath * 0.4)))
                {
                    Reset();
                    WindowShaken?.Invoke();
                }
            }
        }
        _lastTime = now;

        double dxMouse = mouseX - centerX;
        double dyMouse = mouseY - centerY;
        if (Math.Sqrt(dxMouse * dxMouse + dyMouse * dyMouse) > MouseSensitiveRadius)
            return;

        if (now - _lastMouseTime > ResetTimeWindow)
            ResetMouseTrack();

        double currentAngle = Math.Atan2(dyMouse, dxMouse);
        if (_isFirstMouseSample)
        {
            _lastMouseAngle = currentAngle;
            _isFirstMouseSample = false;
        }
        else
        {
            double delta = currentAngle - _lastMouseAngle;
            if (delta > Math.PI) delta -= 2 * Math.PI;
            else if (delta < -Math.PI) delta += 2 * Math.PI;

            _accumulatedRotation += delta;
            if (Math.Abs(_accumulatedRotation) >= RotationThreshold)
            {
                ResetMouseTrack();
                MouseShaken?.Invoke();
            }
        }
        _lastMouseAngle = currentAngle;
        _lastMouseTime = now;
    }

    private void Reset()
    {
        _totalPath = 0;
        _directionChanges = 0;
        _lastDx = 0;
        _lastDy = 0;
        _isFirstWindowSample = true;
    }

    private void ResetMouseTrack()
    {
        _accumulatedRotation = 0;
        _isFirstMouseSample = true;
    }
}

/// <summary>
/// 维持桌宠置顶：任务栏被点击或全屏程序退出后窗口会被挤到别的置顶窗口后面，
/// 这里每秒把窗口重新压回置顶带顶端（不抢焦点），只有真的丢了置顶位时才记一条日志。
/// </summary>
public sealed class TopmostModule : IPetModule, IDisposable
{
    private readonly PetWindow _window;
    private readonly ILogger<TopmostModule> _logger = NullLogger<TopmostModule>.Instance;
    private readonly CancellationTokenSource _cts = new();
    private const int KeepOnTopIntervalMs = 1000;

    public TopmostModule(PetWindow window, ILogger<TopmostModule>? logger = null)
    {
        _window = window;
        if (logger != null)
            _logger = logger;
        _ = Task.Run(KeepOnTopLoopAsync);
    }

    private async Task KeepOnTopLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_window.EnsureTopmost())
                    _logger.LogInformation("桌宠窗口置顶丢失，已重新压回置顶层");
                await Task.Delay(KeepOnTopIntervalMs, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // 维持置顶失败不影响桌宠主链路
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}
