using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Elvi.PetSuite.Mcp;

[McpServerToolType]
public sealed class PetMcpTools(IPetBackend backend)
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
    [Description("查询独立 Live2D 桌宠（Elvi.PetSuite）支持的全部表情名称、动作名称、口型参数、屏幕坐标及交互配置状态。")]
    public Task<string> DeskPetStatus(CancellationToken ct = default) =>
        backend.InvokeAsync("DeskPetStatus", Pack(), ct);

    [McpServerTool]
    [Description("零延迟直接驱动独立 Live2D 桌宠显示气泡字幕（同步口型）、切换表情或播放动作。")]
    public Task<string> DeskPetInteract(
        [Description("要在桌宠头顶气泡显示的文字；传入空字符串可清空隐藏气泡，留 null 则不动气泡")] string? subtitle = null,
        [Description("表情名称（可先用 desk_pet_status 查询）")] string? expression = null,
        [Description("动作名称（可先用 desk_pet_status 查询）")] string? motion = null,
        [Description("气泡自动隐藏延时（毫秒）；-1=按文本长度自动，0=常驻不自动隐藏")] int autoHideMs = -1,
        CancellationToken ct = default) =>
        backend.InvokeAsync("DeskPetInteract", Pack(
            ("subtitle", subtitle),
            ("expression", expression),
            ("motion", motion),
            ("autoHideMs", autoHideMs)), ct);

    [McpServerTool]
    [Description("在桌面上平滑移动 Live2D 桌宠窗口位置，或一键重置回默认位置与缩放。")]
    public Task<string> DeskPetMove(
        [Description("水平偏移量（relative=true）或目标屏幕中心 X（relative=false）")] double x = 0,
        [Description("垂直偏移量（relative=true）或目标屏幕中心 Y（relative=false）")] double y = 0,
        [Description("移动缓动耗时（秒），默认 0.6")] double seconds = 0.6,
        [Description("true=相对当前位置偏移；false=移动到绝对中心坐标")] bool relative = true,
        [Description("true=恢复默认屏幕角落位置并重置缩放")] bool reset = false,
        CancellationToken ct = default) =>
        backend.InvokeAsync("DeskPetMove", Pack(
            ("x", x),
            ("y", y),
            ("seconds", seconds),
            ("relative", relative),
            ("reset", reset)), ct);

    [McpServerTool]
    [Description("动态配置并持久化独立 Live2D 桌宠：切换模型（填入 Runtime/Live2D 下的模型目录名）、鼠标穿透、输入框显示、口型开关、渲染倍率或重置窗口。")]
    public Task<string> DeskPetConfigure(
        [Description("切换 Live2D 模型名（填入 Runtime/Live2D 下的模型目录名），留空不改")] string? modelName = null,
        [Description("开启/关闭鼠标点击穿透，留空不改")] bool? mouseThrough = null,
        [Description("开启/关闭桌宠聊天输入框，留空不改")] bool? inputEnabled = null,
        [Description("开启/关闭说话口型同步，留空不改")] bool? mouthEnabled = null,
        [Description("画布渲染分辨率倍率（0.5~4.0），留空不改")] double? renderScale = null,
        [Description("最大渲染帧率（15~144），留空不改")] int? maxFrameRate = null,
        [Description("true=重置窗口位置与缩放")] bool? resetWindow = null,
        CancellationToken ct = default) =>
        backend.InvokeAsync("DeskPetConfigure", Pack(
            ("modelName", modelName),
            ("mouseThrough", mouseThrough),
            ("inputEnabled", inputEnabled),
            ("mouthEnabled", mouthEnabled),
            ("renderScale", renderScale),
            ("maxFrameRate", maxFrameRate),
            ("resetWindow", resetWindow)), ct);

    [McpServerTool]
    [Description("控制桌宠右上角思考/忙碌三点动画指示器开关。")]
    public Task<string> DeskPetWorking(
        [Description("true=显示忙碌动画，false=隐藏")] bool working,
        CancellationToken ct = default) =>
        backend.InvokeAsync("DeskPetWorking", Pack(("working", working)), ct);

    [McpServerTool]
    [Description("拉取或查看桌宠前端收集到的用户互动与输入框上行消息（连续触摸、晃动/逗弄、桌宠聊天输入）。")]
    public Task<string> DeskPetPollEvents(
        [Description("最多返回条数（1~200），默认 20")] int maxCount = 20,
        [Description("true=取出并消费；false=仅查看不移除")] bool consume = true,
        CancellationToken ct = default) =>
        backend.InvokeAsync("DeskPetPollEvents", Pack(("maxCount", maxCount), ("consume", consume)), ct);
}
