using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Elvi.SpeechSuite.Mcp;

[McpServerToolType]
public sealed class SpeechMcpTools(ISpeechBackend backend)
{
    private static Dictionary<string, JsonElement> Pack(params (string Key, object? Val)[] pairs)
    {
        Dictionary<string, JsonElement> dict = new();
        foreach (var (k, v) in pairs)
        {
            if (v is not null)
                dict[k] = JsonSerializer.SerializeToElement(v);
        }
        return dict;
    }

    [McpServerTool]
    [Description("将指定文本合成为本地 VITS 语音并通过声卡队列播报（脱离 Alife 独立运行）；支持同步等待、打断排队、导出 WAV 及可选外放静音护栏。")]
    public Task<string> SpeechSpeak(
        [Description("要朗读的文本内容（1~4000字符）")] string text,
        [Description("是否阻塞等待本句播放完毕后再返回，默认 false")] bool wait = false,
        [Description("可选临时覆盖说话人 ID（如 119=胡桃, 551=派蒙）")] int? speakerId = null,
        [Description("可选临时覆盖语速倍率 LengthScale（越小越快，如 0.9）")] float? lengthScale = null,
        [Description("是否立即通过本机声卡播放，默认 true；false 时仅合成文件")] bool playAudio = true,
        [Description("可选同时导出修剪静音后的 WAV 绝对路径")] string? outputWavPath = null,
        [Description("可选：若当前音频端点为扬声器外放则拦截公放（默认按配置）")] bool? respectHeadphoneGuard = null,
        [Description("可选情绪/场景预设：normal（默认）/ soft_night（晚安轻缓低音量）/ brisk（轻快），仅作用于单次播报不改配置")] string? preset = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("SpeechSpeak", Pack(
            ("text", text),
            ("wait", wait),
            ("speakerId", speakerId),
            ("lengthScale", lengthScale),
            ("playAudio", playAudio),
            ("outputWavPath", outputWavPath),
            ("respectHeadphoneGuard", respectHeadphoneGuard),
            ("preset", preset)), ct);

    [McpServerTool]
    [Description("仅将文本合成为离线 VITS WAV 音频文件并返回路径（不发声播放，适合发 QQ 语音条或前端播放）。")]
    public Task<string> SpeechSynthesize(
        [Description("要合成的文本内容")] string text,
        [Description("可选临时覆盖说话人 ID")] int? speakerId = null,
        [Description("可选临时覆盖语速倍率 LengthScale")] float? lengthScale = null,
        [Description("可选自定义输出 WAV 绝对路径；留空自动保存到 Storage/exports")] string? outputWavPath = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("SpeechSynthesize", Pack(
            ("text", text),
            ("speakerId", speakerId),
            ("lengthScale", lengthScale),
            ("outputWavPath", outputWavPath)), ct);

    [McpServerTool]
    [Description("立即停止当前正在播放的语音并清空后续排队。")]
    public Task<string> SpeechStop(CancellationToken ct = default) =>
        backend.InvokeAsync("SpeechStop", Pack(), ct);

    [McpServerTool]
    [Description("查看 Elvi.SpeechSuite 模型加载状态、当前说话人音色、合成参数、缓存数量与音频输出设备状态。")]
    public Task<string> SpeechStatus(CancellationToken ct = default) =>
        backend.InvokeAsync("SpeechStatus", Pack(), ct);

    [McpServerTool]
    [Description("持久化修改 VITS 说话人 ID、语速(lengthScale)、噪声(noiseScale/noiseScaleW)、音量(volume)、首尾静音裁剪与外放防误放默认护栏。")]
    public Task<string> SpeechConfigure(
        [Description("说话人 ID（如 119=胡桃, 551=派蒙），留空不改")] int? speakerId = null,
        [Description("语速缩放 LengthScale（0.2~3.0，越小越快），留空不改")] float? lengthScale = null,
        [Description("音色波动 NoiseScale（>=0），留空不改")] float? noiseScale = null,
        [Description("停顿波动 NoiseScaleW（>=0），留空不改")] float? noiseScaleW = null,
        [Description("播放音量倍率（0.0~1.5），留空不改")] float? volume = null,
        [Description("是否自动裁剪首尾静音，留空不改")] bool? trimSilence = null,
        [Description("静音裁剪阈值（0.0~0.2），留空不改")] float? silenceThreshold = null,
        [Description("默认是否启用扬声器外放拦截护栏，留空不改")] bool? respectHeadphoneGuardByDefault = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("SpeechConfigure", Pack(
            ("speakerId", speakerId),
            ("lengthScale", lengthScale),
            ("noiseScale", noiseScale),
            ("noiseScaleW", noiseScaleW),
            ("volume", volume),
            ("trimSilence", trimSilence),
            ("silenceThreshold", silenceThreshold),
            ("respectHeadphoneGuardByDefault", respectHeadphoneGuardByDefault)), ct);

    [McpServerTool]
    [Description("检索并分页列出 VITS 模型支持的全部说话人 ID 与角色名。")]
    public Task<string> SpeechListSpeakers(
        [Description("按角色名或编号关键词模糊筛选，留空列出全部")] string? keyword = null,
        [Description("页码，从 1 开始")] int page = 1,
        [Description("每页条数（1~100），默认 25")] int pageSize = 25,
        CancellationToken ct = default) =>
        backend.InvokeAsync("SpeechListSpeakers", Pack(
            ("keyword", keyword),
            ("page", page),
            ("pageSize", pageSize)), ct);
}
