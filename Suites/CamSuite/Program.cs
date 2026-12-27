using Elvi.CamSuite.Config;
using Elvi.CamSuite.Core;
using Elvi.CamSuite.Mcp;
using Elvi.CamSuite.Tests;
using Elvi.Common;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--stdio";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.CamSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string configPath = ElviLayout.ResolveGlobalConfigPath(elviHome, baseDir, "CamSuite");
CamSuiteConfig config = CamSuiteConfig.LoadOrCreate(configPath);
WindowsCameraCapture camera = new();
CameraObservationService service = new(camera, camera, config, configPath, baseDir);

if (mode == "--devices")
{
    Console.WriteLine(await service.ListDevicesReportAsync(CancellationToken.None));
    return 0;
}

if (mode == "--capture")
{
    string? prompt = args.Length > 1 ? string.Join(" ", args.Skip(1)) : null;
    CameraObservationResult result = await service.ObserveAsync(prompt: prompt);
    Console.WriteLine(CameraObservationService.FormatObservationReport(result));
    return 0;
}

if (mode == "--http")
{
    WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
    using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
        webBuilder.Logging, elviHome, baseDir, "CamSuite.log");
    webBuilder.Services.AddSingleton(service);
    webBuilder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi CamSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi CamSuite (Camera Observation)",
            Description = "独立于 Alife 的摄像头观察 MCP 服务（移植自 Itrica.Plugin.CamCapture，含防黑帧重拍、设备选择与 Alife 黑盒冲突回落）。"
        };
    })
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<CamMcpTools>();

    WebApplication app = webBuilder.Build();
    app.Urls.Add($"http://{config.ListenHost}:{config.HttpPort}");
    app.MapGet("/health", () => Results.Ok(new { ok = true, service = "Elvi.CamSuite", port = config.HttpPort }));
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

Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
HostApplicationBuilder builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(service);
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi CamSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi CamSuite (Camera Observation)",
        Description = "独立于 Alife 的摄像头观察 MCP 服务（移植自 Itrica.Plugin.CamCapture，含防黑帧重拍、设备选择与 Alife 黑盒冲突回落）。"
    };
})
.WithStdioServerTransport()
.WithTools<CamMcpTools>();

IHost host = builder.Build();
await host.RunAsync();
return 0;
