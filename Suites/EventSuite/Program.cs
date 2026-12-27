using Elvi.Common;
using Elvi.EventSuite.Config;
using Elvi.EventSuite.Core;
using Elvi.EventSuite.Mcp;
using Elvi.EventSuite.Tests;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--http";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.EventSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string role = ElviLayout.FindRole(baseDir);
string configPath = ElviLayout.ResolveCharacterConfigPath(elviHome, baseDir, role, "EventSuite");
string stateDir = elviHome != null
    ? Path.Combine(ElviLayout.ResolveCharacterDir(elviHome, baseDir, role), "EventState")
    : baseDir;
EventSuiteConfig config = EventSuiteConfig.LoadOrCreate(configPath);

if (mode == "--status")
{
    using ILoggerFactory lf = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Warning));
    await using EventSuiteEngine statusEngine = new(config, configPath, stateDir, lf.CreateLogger<EventSuiteEngine>());
    Console.WriteLine(statusEngine.GetStatusText());
    return 0;
}

if (mode == "--stdio")
{
    Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
    HostApplicationBuilder builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    HttpProxyEventBackend proxy = new(config, baseDir);
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<IEventBackend>(proxy);
    builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi EventSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi EventSuite (Proactive Hub)",
            Description = "独立于 Alife 的主动事件与跨套件触达中枢 MCP 服务（定时任务/Track B/连环催办/45+10专注/睡眠/在场感知/QQ直推/天气转发汇总）。"
        };
    })
    .WithStdioServerTransport()
    .WithTools<EventMcpTools>();

    IHost host = builder.Build();
    _ = proxy.WarmUpAsync();
    await host.RunAsync();
    return 0;
}

// 默认 / --http 单例守护
string mutexName = $"Local\\Elvi_EventSuite_Daemon_{config.HttpPort}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.EventSuite] 守护进程已在运行 (port {config.HttpPort})，无需重复启动。");
    return 0;
}

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, $"EventSuite_{config.HttpPort}.log");

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new EventSuiteEngine(
    config,
    configPath,
    stateDir,
    sp.GetRequiredService<ILogger<EventSuiteEngine>>()));
webBuilder.Services.AddSingleton<LocalEventBackend>();
webBuilder.Services.AddSingleton<IEventBackend>(sp => sp.GetRequiredService<LocalEventBackend>());

webBuilder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi EventSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi EventSuite (Proactive Hub)",
        Description = "独立于 Alife 的主动事件与跨套件触达中枢 MCP 服务。"
    };
})
.WithHttpTransport(o => o.Stateless = true)
.WithTools<EventMcpTools>();

WebApplication app = webBuilder.Build();
string listenUrl = $"http://{config.ListenHost}:{config.HttpPort}";
app.Urls.Add(listenUrl);

app.MapGet("/health", (EventSuiteEngine engine) =>
{
    engine.Dispatcher.TouchListenerActivity();
    return Results.Ok(engine.GetHealthSnapshot());
});

app.MapGet("/api/ecosystem-health", async (EventSuiteEngine engine, CancellationToken ct) =>
{
    engine.Dispatcher.TouchListenerActivity();
    return Results.Ok(await engine.Dispatcher.ProbeEcosystemHealthAsync(ct));
});

app.MapGet("/api/wait-event", async (EventSuiteEngine engine, int? timeoutSeconds, bool? consume, int? maxCount, CancellationToken ct) =>
{
    int clamped = Math.Clamp(timeoutSeconds ?? 30, 1, 120);
    bool hasEvent = await engine.Dispatcher.WaitForEventAsync(TimeSpan.FromSeconds(clamped), ct);
    if (consume == true && hasEvent)
    {
        List<EventInboxItem> events = engine.Dispatcher.PollEvents(Math.Clamp(maxCount ?? 20, 1, 200), consume: true);
        return Results.Ok(new
        {
            hasEvent = events.Count > 0,
            inboxEvents = engine.Dispatcher.InboxCount,
            events
        });
    }
    return Results.Ok(new
    {
        hasEvent,
        inboxEvents = engine.Dispatcher.InboxCount
    });
});

app.MapPost("/api/emit", async (EmitEventRequest req, EventSuiteEngine engine) =>
{
    if (string.IsNullOrWhiteSpace(req.Content))
        return Results.BadRequest(new { error = "content required" });

    string src = req.Source ?? "external";
    string kind = req.Kind ?? "emit";

    // mem_reverie 统一收口到同一套 AutonomyBudget 5 道门禁与退避，防打架
    if (engine.Config.Autonomy.Enabled &&
        string.Equals(src, "memory", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(kind, "reverie", StringComparison.OrdinalIgnoreCase))
    {
        bool isFs = await engine.IsBlackBoxFullscreenAsync();
        if (!engine.Autonomy.TryAllowExternalReverie(DateTimeOffset.Now, engine.IsSleeping, engine.IsStudyFocusPhaseActive(), isFs, out string skipReason))
            return Results.Ok(new { ok = true, skipped = true, reason = skipReason, inboxEvents = engine.Dispatcher.InboxCount });
    }

    string modeStr = req.Mode ?? (req.DirectQQ ? "Both" : "Poke");
    await engine.Dispatcher.DispatchAsync(
        src,
        kind,
        req.Priority ?? "P2",
        req.Title ?? "",
        req.Content,
        modeStr,
        req.TargetQQ);

    return Results.Ok(new { ok = true, inboxEvents = engine.Dispatcher.InboxCount });
});

app.MapGet("/api/autonomy/status", (EventSuiteEngine engine) =>
    Results.Ok(engine.Autonomy.GetStatusSnapshot()));

app.MapPost("/api/autonomy/owner-active", (EventSuiteEngine engine) =>
{
    engine.Autonomy.RecordOwnerActive();
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/autonomy/owner-outbound", (EventSuiteEngine engine) =>
{
    bool counted = engine.Autonomy.RecordOwnerOutbound();
    return Results.Ok(new { ok = true, counted });
});

app.MapPost("/api/autonomy/on-return", async (EventSuiteEngine engine) =>
{
    bool fired = await engine.TryTickAutonomyAsync(DateTimeOffset.Now, isReturnEvent: true);
    return Results.Ok(new { ok = true, fired });
});

app.MapPost("/api/invoke", async (InvokeRequest req, LocalEventBackend backend, CancellationToken ct) =>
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

EventSuiteEngine engine = app.Services.GetRequiredService<EventSuiteEngine>();
await engine.StartAsync();

app.Lifetime.ApplicationStopping.Register(() =>
{
    engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

await app.RunAsync();
return 0;
