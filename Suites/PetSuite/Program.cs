using System.Text.Json;
using Elvi.Common;
using Elvi.PetSuite.Config;
using Elvi.PetSuite.Core;
using Elvi.PetSuite.Mcp;
using Elvi.PetSuite.Tests;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--http";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.PetSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string role = ElviLayout.FindRole(baseDir);
string configPath = ElviLayout.ResolveCharacterConfigPath(elviHome, baseDir, role, "PetSuite");
PetSuiteConfig config = PetSuiteConfig.LoadOrCreate(configPath);

if (mode == "--stdio")
{
    Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
    HostApplicationBuilder builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    HttpProxyPetBackend proxy = new(config, baseDir);
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<IPetBackend>(proxy);
    builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi PetSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi PetSuite (Live2D DeskPet)",
            Description = "独立于 Alife 的透明置顶 Live2D 桌宠控制与互动 MCP 服务。"
        };
    })
    .WithStdioServerTransport()
    .WithTools<PetMcpTools>();

    IHost host = builder.Build();
    _ = proxy.WarmUpAsync();
    await host.RunAsync();
    return 0;
}

// 默认 / --http 单例守护（含专属 STA WPF UI 线程）
string mutexName = $"Local\\Elvi_PetSuite_Daemon_{config.HttpPort}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.PetSuite] 守护进程已在运行 (port {config.HttpPort})，无需重复启动。");
    return 0;
}

TaskCompletionSource wpfReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
System.Windows.Application? wpfApp = null;
Thread staThread = new(() =>
{
    wpfApp = new System.Windows.Application
    {
        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
    };
    wpfApp.Startup += (_, _) => wpfReadyTcs.TrySetResult();
    wpfApp.Run();
});
staThread.SetApartmentState(ApartmentState.STA);
staThread.IsBackground = true;
staThread.Start();
await wpfReadyTcs.Task;

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, "PetSuite.log");

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new PetService(
    config,
    configPath,
    baseDir,
    sp.GetRequiredService<ILogger<PetService>>()));
webBuilder.Services.AddSingleton<LocalPetBackend>();
webBuilder.Services.AddSingleton<IPetBackend>(sp => sp.GetRequiredService<LocalPetBackend>());

webBuilder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi PetSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi PetSuite (Live2D DeskPet)",
        Description = "独立于 Alife 的透明置顶 Live2D 桌宠控制与互动 MCP 服务。"
    };
})
.WithHttpTransport(o => o.Stateless = true)
.WithTools<PetMcpTools>();

WebApplication app = webBuilder.Build();
app.Urls.Add($"http://{config.ListenHost}:{config.HttpPort}");

app.MapGet("/health", (PetService service) =>
{
    service.TouchListenerActivity();
    return Results.Ok(service.GetHealthSnapshot());
});

app.MapGet("/api/debug", async (PetService service) => Results.Ok(await service.GetDebugInfoAsync()));

app.MapGet("/api/wait-event", async (PetService service, int? timeoutSeconds, bool? consume, int? maxCount, CancellationToken ct) =>
{
    int clamped = Math.Clamp(timeoutSeconds ?? 30, 1, 120);
    bool hasEvent = await service.WaitForEventAsync(TimeSpan.FromSeconds(clamped), ct);
    if (consume == true && hasEvent)
    {
        List<PetInboxEvent> events = service.PollEvents(Math.Clamp(maxCount ?? 20, 1, 200), consume: true);
        return Results.Ok(new
        {
            hasEvent = events.Count > 0,
            inboxEvents = service.InboxCount,
            events
        });
    }
    return Results.Ok(new { hasEvent, inboxEvents = service.InboxCount });
});

app.MapPost("/api/mouth-envelope", (MouthEnvelopeRequest req, PetService service) =>
{
    service.ReceiveMouthEnvelope(req.On, req.Envelope, req.WindowMs, req.StartAtMs);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/bubble", async (BubbleRequest req, PetService service) =>
{
    string res = await service.InteractAsync(req.Subtitle ?? req.Message, req.Expression, req.Motion, req.AutoHideMs);
    return Results.Ok(new { ok = true, result = res });
});

app.MapPost("/api/invoke", async (InvokeRequest req, LocalPetBackend backend, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Tool))
        return Results.BadRequest(new { error = "tool is required" });
    Dictionary<string, JsonElement> converted = (req.Args ?? new()).ToDictionary(
        k => k.Key,
        v => v.Value is JsonElement el ? el : JsonSerializer.SerializeToElement(v.Value));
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

PetService petService = app.Services.GetRequiredService<PetService>();
await petService.StartAsync();

app.Lifetime.ApplicationStopping.Register(() =>
{
    petService.DisposeAsync().AsTask().GetAwaiter().GetResult();
    wpfApp?.Dispatcher.InvokeAsync(() => wpfApp.Shutdown());
});

await app.RunAsync();
return 0;

internal sealed record MouthEnvelopeRequest(bool On, float[]? Envelope, int WindowMs = 40, long StartAtMs = 0);
internal sealed record BubbleRequest(string? Subtitle, string? Message, string? Expression, string? Motion, int AutoHideMs = -1);
