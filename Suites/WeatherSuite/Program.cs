using Elvi.Common;
using Elvi.WeatherSuite.Config;
using Elvi.WeatherSuite.Core;
using Elvi.WeatherSuite.Mcp;
using Elvi.WeatherSuite.Tests;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--stdio";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.WeatherSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string configPath = ElviLayout.ResolveGlobalConfigPath(elviHome, baseDir, "WeatherSuite");
string statePath = elviHome != null
    ? Path.Combine(elviHome, "Storage", "Global", "Weather", "state.json")
    : Path.Combine(baseDir, "state.json");
WeatherConfig config = WeatherConfig.LoadOrCreate(configPath);

if (mode == "--stdio")
{
    Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
    HostApplicationBuilder builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    HttpProxyWeatherBackend proxy = new(config, baseDir);
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<IWeatherBackend>(proxy);
    builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi WeatherSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi WeatherSuite (chuxin.Weather)",
            Description = "独立于 Alife 的天气服务 MCP 服务（和风v1/v7 + wttr.in + 中央气象台预警 + 规则引擎 + CacheHub + 晨报/静默收件箱）。"
        };
    })
    .WithStdioServerTransport()
    .WithTools<WeatherMcpTools>();

    IHost host = builder.Build();
    _ = proxy.WarmUpAsync();
    await host.RunAsync();
    return 0;
}

if (mode == "--query")
{
    using ILoggerFactory lf = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Warning));
    await using WeatherSuiteEngine cliEngine = new(config, configPath, statePath, lf.CreateLogger<WeatherSuiteEngine>());
    string? city = args.Length > 1 ? string.Join(" ", args.Skip(1)) : null;
    Console.WriteLine(await cliEngine.QueryWeatherAsync(city, CancellationToken.None));
    Console.WriteLine();
    Console.WriteLine(cliEngine.GetStatusText());
    return 0;
}

// --http 单例守护模式
string mutexName = $"Local\\Elvi_WeatherSuite_Daemon_{config.HttpPort}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.WeatherSuite] 守护进程已在运行 (port {config.HttpPort})，无需重复启动。");
    return 0;
}

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, "WeatherSuite.log");

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new WeatherSuiteEngine(
    config,
    configPath,
    statePath,
    sp.GetRequiredService<ILogger<WeatherSuiteEngine>>()));
webBuilder.Services.AddSingleton<LocalWeatherBackend>();
webBuilder.Services.AddSingleton<IWeatherBackend>(sp => sp.GetRequiredService<LocalWeatherBackend>());

webBuilder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi WeatherSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi WeatherSuite (chuxin.Weather)",
        Description = "独立于 Alife 的天气服务 MCP 服务（和风v1/v7 + wttr.in + 中央气象台预警 + 规则引擎 + CacheHub + 晨报/静默收件箱）。"
    };
})
.WithHttpTransport(o => o.Stateless = true)
.WithTools<WeatherMcpTools>();

WebApplication app = webBuilder.Build();
app.Urls.Add($"http://{config.ListenHost}:{config.HttpPort}");

app.MapGet("/health", (WeatherSuiteEngine engine) =>
{
    engine.Monitor.TouchListenerActivity();
    var (warnCycle, changeCycle, briefDate, pendingCount) = engine.Monitor.GetCycleInfo();
    return Results.Ok(new
    {
        ok = true,
        service = "Elvi.WeatherSuite",
        defaultCity = engine.Config.DefaultCity,
        querySource = engine.Config.QuerySource,
        warningSource = engine.Config.WarningSource,
        monthRequests = CacheHub.MonthRequests(),
        inboxEvents = engine.Monitor.InboxCount,
        pendingQuietEvents = pendingCount,
        lastWarningCycle = warnCycle,
        lastChangeCycle = changeCycle,
        briefDate,
        listenerActive = engine.Monitor.IsListenerActive,
        contextLine = engine.Monitor.LastContextLine
    });
});

app.MapGet("/api/wait-event", async (WeatherSuiteEngine engine, int? timeoutSeconds, bool? consume, int? maxCount, CancellationToken ct) =>
{
    int clamped = Math.Clamp(timeoutSeconds ?? 30, 1, 120);
    bool hasEvent = await engine.Monitor.WaitForEventAsync(TimeSpan.FromSeconds(clamped), ct);
    if (consume == true && hasEvent)
    {
        List<WeatherEventItem> events = engine.Monitor.PollEvents(Math.Clamp(maxCount ?? 20, 1, 100), consume: true);
        return Results.Ok(new
        {
            hasEvent = events.Count > 0,
            inboxEvents = engine.Monitor.InboxCount,
            events
        });
    }
    return Results.Ok(new
    {
        hasEvent,
        inboxEvents = engine.Monitor.InboxCount
    });
});

app.MapPost("/api/invoke", async (InvokeRequest req, LocalWeatherBackend backend, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Tool))
        return Results.BadRequest(new { error = "tool is required" });
    Dictionary<string, System.Text.Json.JsonElement> converted = (req.Args ?? new()).ToDictionary(
        k => k.Key,
        v => v.Value is System.Text.Json.JsonElement el
            ? el
            : System.Text.Json.JsonSerializer.SerializeToElement(v.Value));
    try
    {
        string result = await backend.InvokeAsync(req.Tool, converted, ct);
        return Results.Ok(new { result });
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Ok(new { result = $"[天气服务超时] 调用 {req.Tool} 时上游 HTTP 请求超时，请稍后重试" });
    }
    catch (HttpRequestException ex)
    {
        return Results.Ok(new { result = $"[天气服务网络异常] 调用 {req.Tool} 失败：{ex.Message}" });
    }
});

app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/mcp"))
        ctx.Request.Headers.Remove("Mcp-Session-Id");
    await next();
});
app.MapMcp("/mcp");

WeatherSuiteEngine engine = app.Services.GetRequiredService<WeatherSuiteEngine>();
await engine.StartAsync();

app.Lifetime.ApplicationStopping.Register(() =>
{
    engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

await app.RunAsync();
return 0;
