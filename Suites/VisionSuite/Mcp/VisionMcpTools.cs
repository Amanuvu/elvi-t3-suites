using System.ComponentModel;
using Elvi.VisionSuite.Core;
using ModelContextProtocol.Server;

namespace Elvi.VisionSuite.Mcp;

[McpServerToolType]
public sealed class VisionMcpTools(VisionEngine engine)
{
    [McpServerTool]
    [Description("查询当前所有可见桌面窗口的 hwnd、标题、最小化状态及当前聚焦窗口。")]
    public string VisionQueryWindows() => engine.QueryWindows();

    [McpServerTool]
    [Description("基于 WGC + Direct3D11 截取全屏（hwnd=-1，可用 monitorIndex 指定主/副屏）或指定 hwnd 窗口，保存为 PNG，默认调用 DS 无思考快速识图并返回可选 2x 本地 OCR 文字识别。")]
    public Task<string> VisionCapture(
        [Description("窗口句柄（-1 表示截取全屏，默认 -1）")] long hwnd = -1,
        [Description("是否附带 2x 本地 OCR 文字识别，默认 true")] bool withOcr = true,
        [Description("显示器索引（仅 hwnd=-1 全屏截图时有效，0=主屏，1=副屏，默认 0）")] int monitorIndex = 0,
        [Description("可选：是否调用 DS 无思考快速识图（留空按全局 DsVision.json 默认 true）")] bool? withDsVision = null,
        [Description("可选：重点观察问题/提示词")] string? prompt = null,
        CancellationToken ct = default) =>
        engine.CaptureAsync(hwnd, withOcr, monitorIndex, withDsVision, prompt, ct);

    [McpServerTool]
    [Description("使用 DS 无思考快速识图（deepseek-v4.1-flash，reasoning_effort=none，约 3s）直接识别任意本地图片文件（QQ 收到的图片、截图、黑盒抓拍等）。")]
    public Task<string> VisionDescribe(
        [Description("本地图片绝对路径")] string path,
        [Description("可选：要询问图片的问题或观察提示词")] string? prompt = null,
        CancellationToken ct = default) =>
        engine.DescribeAsync(path, prompt, ct);

    [McpServerTool]
    [Description("对指定本地图片文件执行 2x 放大本地 Windows OCR 文字识别。")]
    public Task<string> VisionOcr(
        [Description("本地图片绝对路径")] string path) =>
        engine.OcrAsync(path);
}
