using Elvi.BlackBoxSuite.Config;
using Elvi.BlackBoxSuite.Core;
using Elvi.BlackBoxSuite.Mcp;
using Elvi.BlackBoxSuite.Tests;
using Elvi.Common;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--http";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.BlackBoxSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string storageDir = elviHome != null
    ? ElviLayout.ResolveGlobalDataDir(elviHome, baseDir, "BlackBox")
    : Path.Combine(baseDir, "Storage");
BlackBoxStorage.StorageRootOverride = storageDir;
BlackBoxStorage.SeedFromAlifeIfEmpty(storageDir);

string configPath = ElviLayout.ResolveGlobalConfigPath(elviHome, baseDir, "BlackBoxSuite");
BlackBoxSuiteHostConfig config = BlackBoxSuiteHostConfig.LoadOrCreate(configPath);

if (mode == "--stdio")
{
    Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
    HostApplicationBuilder builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    HttpProxyBlackBoxBackend proxy = new(config, baseDir);
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<IBlackBoxBackend>(proxy);
    builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi BlackBoxSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi BlackBoxSuite (Holographic Telemetry)",
            Description = "独立于 Alife 的全息感知黑盒 MCP 服务（六维体征、剪贴板/截图闪存库、每日专注画像、YuNet 在座检测与自定义触发规则）。"
        };
    })
    .WithStdioServerTransport()
    .WithTools<BlackBoxMcpTools>();

    IHost host = builder.Build();
    _ = proxy.WarmUpAsync();
    await host.RunAsync();
    return 0;
}

if (mode == "--enroll-face")
{
    BlackBoxFaceRecognizer rec = new(storageDir);
    bool reset = args.Any(a => a.Equals("--reset", StringComparison.OrdinalIgnoreCase));
    List<string> files = args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
    bool ok = rec.EnrollFromFiles(files, reset, config.BlackBox.ReturnFaceThreshold, out string summary);
    Console.WriteLine(summary);
    return ok ? 0 : 1;
}

if (mode == "--reset-face")
{
    BlackBoxFaceRecognizer rec = new(storageDir);
    Console.WriteLine(rec.ResetTemplates());
    return 0;
}

if (mode == "--verify-face")
{
    BlackBoxFaceRecognizer rec = new(storageDir);
    foreach (string file in args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)))
    {
        FaceVerifyResult fv = rec.VerifyFile(file, config.BlackBox.ReturnFaceThreshold);
        Console.WriteLine($"{Path.GetFileName(file)} | model={fv.ModelAvailable} templates={fv.HasTemplates} hasFace={fv.HasFace} faces={fv.FaceCount} isOwner={fv.IsOwner} score={fv.Score:F4} mean={fv.MeanScore:F4} best={fv.BestTemplate} elapsed={fv.ElapsedMs:F1}ms err={fv.Error}");
    }
    return 0;
}

if (mode == "--snapshot")
{
    // 轻量只读快照导出（不安装全局钩子）
    using ILoggerFactory lf = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Warning));
    BlackBoxService cliSvc = new(config, configPath, lf.CreateLogger<BlackBoxService>());
    Console.WriteLine(cliSvc.QueryFocusTrend(7));
    Console.WriteLine();
    Console.WriteLine(cliSvc.ListTriggers());
    return 0;
}

// 默认 / --http 单例守护
string mutexName = $"Local\\Elvi_BlackBoxSuite_Daemon_{config.HttpPort}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.BlackBoxSuite] 守护进程已在运行 (port {config.HttpPort})，无需重复启动。");
    return 0;
}

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, "BlackBoxSuite.log");

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new BlackBoxService(
    config,
    configPath,
    sp.GetRequiredService<ILogger<BlackBoxService>>()));
webBuilder.Services.AddSingleton<LocalBlackBoxBackend>();
webBuilder.Services.AddSingleton<IBlackBoxBackend>(sp => sp.GetRequiredService<LocalBlackBoxBackend>());

webBuilder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi BlackBoxSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi BlackBoxSuite (Holographic Telemetry)",
        Description = "独立于 Alife 的全息感知黑盒 MCP 服务。"
    };
})
.WithHttpTransport(o => o.Stateless = true)
.WithTools<BlackBoxMcpTools>();

WebApplication app = webBuilder.Build();
app.Urls.Add($"http://{config.ListenHost}:{config.HttpPort}");

app.MapGet("/health", (BlackBoxService service) =>
{
    service.TouchListenerActivity();
    return Results.Ok(service.GetHealthSnapshot());
});

app.MapGet("/api/wait-event", async (BlackBoxService service, int? timeoutSeconds, bool? consume, int? maxCount, CancellationToken ct) =>
{
    int clamped = Math.Clamp(timeoutSeconds ?? 30, 1, 120);
    bool hasEvent = await service.WaitForEventAsync(TimeSpan.FromSeconds(clamped), ct);
    if (consume == true && hasEvent)
    {
        List<BlackBoxEventInboxItem> events = service.PollEvents(Math.Clamp(maxCount ?? 20, 1, 200), consume: true);
        return Results.Ok(new
        {
            hasEvent = events.Count > 0,
            inboxEvents = service.InboxCount,
            events
        });
    }
    return Results.Ok(new
    {
        hasEvent,
        inboxEvents = service.InboxCount
    });
});

app.MapGet("/api/camera-frame", (BlackBoxService service, int? quality) =>
{
    byte[]? jpeg = service.TryGetCameraFrameJpeg(Math.Clamp(quality ?? 85, 10, 100));
    if (jpeg == null || jpeg.Length == 0)
        return Results.NotFound(new { error = "BlackBox camera sense disabled or frame unavailable" });
    return Results.File(jpeg, "image/jpeg");
});

app.MapPost("/api/invoke", async (InvokeRequest req, LocalBlackBoxBackend backend, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Tool))
        return Results.BadRequest(new { error = "tool is required" });
    Dictionary<string, System.Text.Json.JsonElement> converted = (req.Args ?? new()).ToDictionary(
        k => k.Key,
        v => v.Value is System.Text.Json.JsonElement el
            ? el
            : System.Text.Json.JsonSerializer.SerializeToElement(v.Value));
    string result = await backend.InvokeAsync(req.Tool, converted, ct);
    return Results.Ok(new { result });
});

app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/mcp"))
        ctx.Request.Headers.Remove("Mcp-Session-Id");
    await next();
});
app.MapMcp("/mcp");

BlackBoxService service = app.Services.GetRequiredService<BlackBoxService>();
service.Start();

app.Lifetime.ApplicationStopping.Register(() =>
{
    service.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

await app.RunAsync();
return 0;
