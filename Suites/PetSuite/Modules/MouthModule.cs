using Elvi.PetSuite.Config;
using Elvi.PetSuite.Protocol;

namespace Elvi.PetSuite.Modules;

/// <summary>
/// 说话口型模块：字幕噪声口型与外部语音服务（18774）推送的真实 PCM 包络口型叠加，播放期间优先覆盖噪声。
/// </summary>
public sealed class MouthModule : IPetModule, IDisposable
{
    private const int EnvelopeWindowMs = 40;

    private readonly PetWindow _bridge;
    private readonly PetModelMetadata _metadata;
    private readonly PetSuiteConfig _config;
    private readonly SubtitleModule _subtitleModule;
    private bool _speaking;
    private bool _envelopeActive;

    public string? JsCode => _metadata.LipSyncParameterIds.Count == 0 ? null : """
        (function() {
            var lip = { active: false, ids: [], startAt: 0, tick: null, hooked: null };
            var env = { active: false, data: [], windowMs: 40, startAt: 0, disp: 0, silent: 0 };
            var ENV_SCALE = 0.9;

            function coreModel() {
                if (typeof model === 'undefined' || !model) return null;
                if (model.internalModel && model.internalModel.coreModel) return model.internalModel.coreModel;
                if (model.internalModel && typeof model.internalModel.setParameterValueById === 'function') return model.internalModel;
                return null;
            }
            function writeValue(core, id, value) {
                try {
                    if (core && typeof core.setParameterValueById === 'function') {
                        core.setParameterValueById(id, Math.max(0, Math.min(1, value)));
                        return true;
                    }
                } catch (e) {}
                return false;
            }
            function hash1(i) {
                var x = Math.sin(i * 127.1) * 43758.5453;
                return x - Math.floor(x);
            }
            function noise1(t) {
                var step = 0.11;
                var i = Math.floor(t / step);
                var f = t / step - i;
                var u = f * f * (3 - 2 * f);
                var a = hash1(i);
                return a + (hash1(i + 1) - a) * u;
            }
            function mouthOpen(t) {
                var v = 0.2 + 0.7 * noise1(t);
                return Math.max(0.2, Math.min(0.9, v));
            }
            function noiseValue() {
                var t = (performance.now() / 1000 - lip.startAt) % 3600;
                if (t < 0) t += 3600;
                return mouthOpen(t);
            }
            function envelopeValue() {
                var elapsed = Date.now() - env.startAt;
                var idx = Math.floor(elapsed / env.windowMs);
                var target = (idx >= 0 && idx < env.data.length) ? env.data[idx] : 0;
                if (target < 0) target = 0;
                if (target > 1) target = 1;
                var k;
                if (target < 0.02) {
                    env.silent++;
                    k = env.silent >= 2 ? 0.55 : 0.4;
                } else {
                    env.silent = 0;
                    k = target > env.disp ? 0.35 : 0.28;
                }
                env.disp += (target - env.disp) * k;
                if (env.disp < 0.005) env.disp = 0;
                return env.disp * ENV_SCALE;
            }
            function frameValue() {
                if (env.active) return envelopeValue();
                if (lip.active) return noiseValue();
                return null;
            }
            function writeNow(value) {
                var core = coreModel();
                if (!core) return;
                for (var i = 0; i < lip.ids.length; i++) writeValue(core, lip.ids[i], value);
            }
            function onBeforeModelUpdate() {
                var v = frameValue();
                if (v !== null) writeNow(v);
            }
            function attachHook() {
                var im = null;
                try { im = (typeof model !== 'undefined' && model) ? model.internalModel : null; } catch (e) {}
                if (im === lip.hooked) return;
                var targets = [];
                try {
                    if (typeof model !== 'undefined' && model && typeof model.on === 'function') targets.push(model);
                    if (im && typeof im.on === 'function') targets.push(im);
                } catch (e) {}
                for (var i = 0; i < targets.length; i++) {
                    try { targets[i].on('beforeModelUpdate', onBeforeModelUpdate); } catch (e) {}
                }
                lip.hooked = im;
            }
            function stopTick() {
                writeNow(0);
                try {
                    if (lip.tick && app && app.ticker && typeof app.ticker.remove === 'function') app.ticker.remove(lip.tick);
                } catch (e) {}
                lip.tick = null;
            }
            function ensureTick() {
                if (lip.tick) return;
                var core = coreModel();
                if (!core || lip.ids.length === 0) return;
                attachHook();
                lip.tick = function() {
                    if (!lip.active && !env.active) return;
                    try {
                        var im = (typeof model !== 'undefined' && model) ? model.internalModel : null;
                        if (im !== lip.hooked) attachHook();
                    } catch (e) {}
                    var v = frameValue();
                    if (v !== null) writeNow(v);
                };
                try {
                    var priority = (typeof PIXI !== 'undefined' && PIXI.UPDATE_PRIORITY && typeof PIXI.UPDATE_PRIORITY.UTILITY !== 'undefined')
                        ? PIXI.UPDATE_PRIORITY.UTILITY : -50;
                    app.ticker.add(lip.tick, null, priority);
                } catch (e) { lip.tick = null; }
            }

            messageBus.on('mouth_speaking', function(msg) {
                var on = !!msg.on;
                if (msg.ids && msg.ids.length) lip.ids = msg.ids;
                if (on) {
                    if (!lip.active) lip.startAt = performance.now() / 1000;
                    lip.active = true;
                    ensureTick();
                } else {
                    lip.active = false;
                    if (!env.active) stopTick();
                }
            });
            messageBus.on('mouth_envelope', function(msg) {
                var on = !!msg.on;
                if (msg.ids && msg.ids.length) lip.ids = msg.ids;
                if (on) {
                    env.data = msg.envelope || [];
                    env.windowMs = msg.windowMs || 40;
                    env.startAt = msg.startAt || Date.now();
                    env.disp = 0;
                    env.silent = 0;
                    env.active = true;
                    ensureTick();
                } else {
                    env.active = false;
                    env.disp = 0;
                    if (lip.active) return;
                    stopTick();
                    writeNow(0);
                }
            });
        })();
        """;

    public MouthModule(PetWindow bridge, PetModelMetadata metadata, PetSuiteConfig config, SubtitleModule subtitleModule)
    {
        _bridge = bridge;
        _metadata = metadata;
        _config = config;
        _subtitleModule = subtitleModule;
        _subtitleModule.Showed += StartSpeaking;
        _subtitleModule.Hid += StopSpeaking;
    }

    public static float[] CreateEnvelope(float[] pcm, int windowMs = EnvelopeWindowMs)
    {
        if (pcm.Length == 0)
            return [];
        int step = Math.Max(1, 16000 * windowMs / 1000);
        int count = (pcm.Length + step - 1) / step;
        float[] result = new float[count];
        for (int i = 0; i < count; i++)
        {
            int start = i * step;
            int end = Math.Min(pcm.Length, start + step);
            double sum = 0;
            for (int j = start; j < end; j++)
                sum += (double)pcm[j] * pcm[j];
            double rms = Math.Sqrt(sum / (end - start));
            result[i] = (float)Math.Min(1.0, Math.Sqrt(rms) * 2.2);
        }
        return result;
    }

    public void PushAudioEnvelope(bool on, float[]? envelope = null, int windowMs = EnvelopeWindowMs, long startAtMs = 0)
    {
        if (!_config.MouthEnabled || _metadata.LipSyncParameterIds.Count == 0)
            return;

        if (on && envelope is { Length: > 0 })
        {
            _envelopeActive = true;
            _bridge.SendMessage("mouth_envelope", new
            {
                on = true,
                ids = _metadata.LipSyncParameterIds,
                envelope,
                windowMs = windowMs > 0 ? windowMs : EnvelopeWindowMs,
                startAt = startAtMs > 0 ? startAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            return;
        }

        if (_envelopeActive)
        {
            _envelopeActive = false;
            _bridge.SendMessage("mouth_envelope", new { on = false });
            if (_speaking)
            {
                _speaking = false;
                _bridge.SendMessage("mouth_speaking", new { on = false });
            }
        }
    }

    private void StartSpeaking()
    {
        if (!_config.MouthEnabled || _metadata.LipSyncParameterIds.Count == 0 || _speaking)
            return;
        _speaking = true;
        _bridge.SendMessage("mouth_speaking", new { on = true, ids = _metadata.LipSyncParameterIds });
    }

    private void StopSpeaking()
    {
        if (!_speaking)
            return;
        _speaking = false;
        _bridge.SendMessage("mouth_speaking", new { on = false });
    }

    public void Dispose()
    {
        _subtitleModule.Showed -= StartSpeaking;
        _subtitleModule.Hid -= StopSpeaking;
    }
}
