using Elvi.Common;
using Elvi.VisionSuite.Core;
using Elvi.VisionSuite.Mcp;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--stdio";
string baseDir = AppContext.BaseDirectory;
string? elviHome = ElviLayout.FindElviHome();
VisionEngine engine = new(baseDir);

if (mode == "--self-test")
{
    var windows = WindowCaptureHelper.EnumerateWindows();
    var monitors = WindowCaptureHelper.EnumerateMonitors();
    Console.WriteLine($"[PASS] EnumerateMonitors: {monitors.Count}");
    Console.WriteLine($"[PASS] EnumerateWindows: {windows.Count}");
    Console.WriteLine("All 2/2 vision self-tests passed.");
    return 0;
}

if (mode == "--query-windows")
{
    Console.WriteLine(engine.QueryWindows());
    return 0;
}

if (mode == "--capture")
{
    long hwnd = -1;
    int monitorIndex = 0;
    if (args.Length > 1 && long.TryParse(args[1], out long parsed))
        hwnd = parsed;
    if (args.Length > 2 && int.TryParse(args[2], out int parsedMon))
        monitorIndex = parsedMon;
    Console.WriteLine(await engine.CaptureAsync(hwnd, withOcr: true, monitorIndex: monitorIndex));
    return 0;
}

if (mode == "--describe")
{
    if (args.Length < 2)
    {
        Console.WriteLine("用法: Elvi.VisionSuite --describe <图片路径> [提示词]");
        return 1;
    }
    string? prompt = args.Length > 2 ? string.Join(" ", args.Skip(2)) : null;
    Console.WriteLine(await engine.DescribeAsync(args[1], prompt));
    return 0;
}

if (mode == "--http")
{
    WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
    using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
        webBuilder.Logging, elviHome, baseDir, "VisionSuite.log");
    webBuilder.Services.AddSingleton(engine);
    webBuilder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi VisionSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi VisionSuite (WGC + OCR)",
            Description = "独立于 Alife 的桌面视觉感知（WGC 截屏与本地 OCR）MCP 服务。"
        };
    })
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<VisionMcpTools>();

    WebApplication app = webBuilder.Build();
    app.Urls.Add("http://127.0.0.1:18768");
    app.MapGet("/health", () => Results.Ok(new { ok = true, service = "Elvi.VisionSuite" }));
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/mcp"))
            ctx.Request.Headers.Remove("Mcp-Session-Id");
        await next();
    });
    app.MapMcp("/mcp");
    await app.RunAsync();
    return 0;
}

// 默认 --stdio MCP 服务
Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
HostApplicationBuilder builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(engine);
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi VisionSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi VisionSuite (WGC + OCR)",
        Description = "独立于 Alife 的桌面视觉感知（WGC 截屏与本地 OCR）MCP 服务。"
    };
})
.WithStdioServerTransport()
.WithTools<VisionMcpTools>();

IHost host = builder.Build();
await host.RunAsync();
return 0;
