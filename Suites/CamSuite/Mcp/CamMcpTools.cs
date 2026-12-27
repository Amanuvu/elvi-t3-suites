using System.ComponentModel;
using System.Text.Json;
using Elvi.CamSuite.Config;
using Elvi.CamSuite.Core;
using ModelContextProtocol.Server;

namespace Elvi.CamSuite.Mcp;

[McpServerToolType]
public sealed class CamMcpTools(CameraObservationService service)
{
    [McpServerTool]
    [Description("列出本机所有可用摄像头设备（含序号、名称、DeviceId）及当前默认配置。")]
    public Task<string> CameraListDevices(CancellationToken ct = default) =>
        service.ListDevicesReportAsync(ct);

    [McpServerTool]
    [Description("拍摄一张本机摄像头当前画面保存为 JPG，带冷启动防黑帧重拍与 Alife 黑盒冲突回落，默认直接调用 DS 无思考快速识图返回画面描述（约 3s），可选附带 2x 本地 OCR。")]
    public async Task<string> CameraCapture(
        [Description("可选：希望重点观察的问题/提示词，留空使用配置中的默认工位观察提示")] string? prompt = null,
        [Description("可选：建议观察描述字数上限，默认 64")] int? replyLength = null,
        [Description("可选：指定摄像头 DeviceId、序号(如 \"0\") 或设备名称关键词，留空使用默认配置")] string? deviceId = null,
        [Description("可选：自定义输出 JPG 路径，留空自动保存到 captures 目录")] string? savePath = null,
        [Description("是否附带 2x 本地 Windows OCR 文字识别（拍纸质文档/白板时可开），默认 false")] bool withOcr = false,
        [Description("可选：覆盖摄像头预热毫秒数（0~5000），默认按配置 500ms")] int? warmupMs = null,
        [Description("可选：是否调用 DS 无思考快速识图（留空按全局 DsVision.json 默认 true）")] bool? withDsVision = null,
        CancellationToken ct = default)
    {
        try
        {
            CameraObservationResult res = await service.ObserveAsync(
                prompt, replyLength, deviceId, savePath, withOcr, warmupMs, withDsVision, ct);
            return CameraObservationService.FormatObservationReport(res);
        }
        catch (CameraCaptureException ex)
        {
            return $"摄像头观察失败：{ex.Message}";
        }
    }

    [McpServerTool]
    [Description("查看或持久化更新摄像头观察配置（如默认设备 DeviceId、默认观察提示词、预热延迟、暗帧阈值、黑盒桥接优先开关）。")]
    public string CameraConfigure(
        [Description("设置默认 DeviceId（或名称/序号）；留空不改")] string? deviceId = null,
        [Description("true=清空固定设备绑定，恢复自动选第一台摄像头")] bool clearDeviceId = false,
        [Description("更新默认观察提示词；留空不改")] string? defaultPrompt = null,
        [Description("更新默认建议结果字数上限；留空不改")] int? replyLength = null,
        [Description("更新默认预热毫秒数(0~5000)；留空不改")] int? warmupMs = null,
        [Description("更新暗帧告警/重拍亮度阈值(0~128)；留空不改")] double? minLumaThreshold = null,
        [Description("更新 captures 自动保留最大张数(1~500)；留空不改")] int? maxRetainedCaptures = null,
        [Description("true=优先尝试 Alife 黑盒桥接零冲突抓帧；false=优先本机直采、被占再回落")] bool? preferBlackBoxBridge = null)
    {
        CamSuiteConfig updated = service.UpdateConfig(
            deviceId, clearDeviceId, defaultPrompt, replyLength, warmupMs,
            minLumaThreshold, maxRetainedCaptures, preferBlackBoxBridge);
        return JsonSerializer.Serialize(updated, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }
}
