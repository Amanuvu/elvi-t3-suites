using Elvi.Common;
using Elvi.QQSuite.Bot;
using Elvi.QQSuite.Config;
using Elvi.QQSuite.Core;
using Elvi.QQSuite.Mcp;
using Elvi.QQSuite.Tests;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--http";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.QQSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string role = ElviLayout.FindRole(baseDir);
string configPath = ElviLayout.ResolveCharacterConfigPath(elviHome, baseDir, role, "QQSuite");
QQSuiteConfig config = QQSuiteConfig.LoadOrCreate(configPath);

if (mode == "--stdio")
{
    Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
    // Stdio 模式：stdout 专用于 MCP JSON-RPC，所有日志强制输出到 stderr，并通过本机单例守护共享 WS 状态
    HostApplicationBuilder builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<IQQBackend>(new HttpProxyQQBackend(config, baseDir));
    builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi QQSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi QQSuite (QChat + QQEnhance)",
            Description = "独立于 Alife 的 QQ聊天与 QQ增强 全功能 MCP 服务（OneBot v11）。"
        };
    })
    .WithStdioServerTransport()
    .WithTools<QQMcpTools>();

    IHost host = builder.Build();
    await host.RunAsync();
    return 0;
}

// 默认 / --http 模式：单例守护进程（互斥锁防止重复拉起占端口）
string mutexName = $"Local\\Elvi_QQSuite_Daemon_{config.McpHost.Port}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.QQSuite] 守护进程已在运行 (port {config.McpHost.Port})，无需重复启动。");
    return 0;
}

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
string logFileName = $"QQSuite_{role}.log";
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, logFileName);

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new QQSuiteEngine(
    config,
    baseDir,
    sp.GetRequiredService<ILogger<QQSuiteEngine>>(),
    sp.GetRequiredService<ILogger<CardServices>>(),
    sp.GetRequiredService<ILogger<MessageStore>>()));
webBuilder.Services.AddSingleton<LocalQQBackend>();
webBuilder.Services.AddSingleton<IQQBackend>(sp => sp.GetRequiredService<LocalQQBackend>());
webBuilder.Services.AddSingleton(sp => new AutoReplyWorker(
    sp.GetRequiredService<QQSuiteEngine>(),
    sp.GetRequiredService<LocalQQBackend>(),
    baseDir,
    sp.GetRequiredService<ILogger<AutoReplyWorker>>()));

webBuilder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi QQSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi QQSuite (QChat + QQEnhance)",
        Description = "独立于 Alife 的 QQ聊天与 QQ增强 全功能 MCP 服务（OneBot v11）。"
    };
})
.WithHttpTransport(o => o.Stateless = true)
.WithTools<QQMcpTools>();

WebApplication app = webBuilder.Build();
string listenUrl = $"http://{config.McpHost.ListenHost}:{config.McpHost.Port}";
app.Urls.Add(listenUrl);

app.MapGet("/health", (QQSuiteEngine engine) =>
{
    engine.TouchListenerActivity();
    long lastOwnerMs = engine.LastOwnerOutboundAtMs;
    long lastInboundMs = engine.LastOwnerInboundAtMs;
    return Results.Ok(new
    {
        ok = true,
        connected = engine.IsConnected,
        botId = engine.Store.GetBotId(),
        nickname = engine.Store.SelfName,
        cachedMessages = engine.Store.CachedCount,
        inboxEvents = engine.Buffers.InboxCount,
        lastOwnerOutboundAtMs = lastOwnerMs,
        lastOwnerOutboundAt = lastOwnerMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(lastOwnerMs).ToString("O")
            : null,
        lastOwnerInboundAtMs = lastInboundMs,
        lastOwnerInboundAt = lastInboundMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(lastInboundMs).ToString("O")
            : null,
        factDigest = engine.Pipeline.Facts.BuildCompactDigest(180)
    });
});

app.MapGet("/api/emotes/recent", (QQSuiteEngine engine, int? limit) =>
    Results.Ok(engine.GetEmoteLruSnapshot(limit ?? 30)));

app.MapGet("/api/wait-event", async (QQSuiteEngine engine, int? timeoutSeconds, bool? consume, int? maxCount, CancellationToken ct) =>
{
    engine.BeginWaiter();
    try
    {
        int clamped = Math.Clamp(timeoutSeconds ?? 30, 1, 120);
        bool hasEvent = await engine.Buffers.WaitForEventAsync(TimeSpan.FromSeconds(clamped), ct);
        if (consume == true && hasEvent)
        {
            var events = engine.PollEvents(Math.Clamp(maxCount ?? 20, 1, 100), consume: true);
            return Results.Ok(new
            {
                hasEvent = events.Count > 0,
                inboxEvents = engine.Buffers.InboxCount,
                events
            });
        }
        return Results.Ok(new
        {
            hasEvent,
            inboxEvents = engine.Buffers.InboxCount
        });
    }
    finally
    {
        engine.EndWaiter();
    }
});

app.MapPost("/api/invoke", async (HttpRequest httpReq, InvokeRequest req, QQSuiteEngine engine, LocalQQBackend backend, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Tool))
        return Results.BadRequest(new { error = "tool is required" });
    engine.TouchListenerActivity();
    Dictionary<string, System.Text.Json.JsonElement> converted = (req.Args ?? new()).ToDictionary(
        k => k.Key,
        v => v.Value is System.Text.Json.JsonElement el
            ? el
            : System.Text.Json.JsonSerializer.SerializeToElement(v.Value));
    if (string.Equals(httpReq.Headers["X-Elvi-Origin"].ToString(), "event", StringComparison.OrdinalIgnoreCase))
        converted["_systemPush"] = System.Text.Json.JsonSerializer.SerializeToElement(true);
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

QQSuiteEngine engine = app.Services.GetRequiredService<QQSuiteEngine>();
AutoReplyWorker autoReply = app.Services.GetRequiredService<AutoReplyWorker>();
await engine.StartAsync();
autoReply.Start();

if (!string.IsNullOrEmpty(elviHome))
{
    _ = Task.Run(async () =>
    {
        try
        {
            string bridgeExe = Path.Combine(elviHome, "Live", "T3Bridge", "Elvi.T3Bridge.exe");
            if (!File.Exists(bridgeExe))
                return;
            using HttpClient probe = new() { Timeout = TimeSpan.FromMilliseconds(800) };
            try
            {
                using HttpResponseMessage resp = await probe.GetAsync("http://127.0.0.1:18776/health");
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch { }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bridgeExe, "--http")
            {
                WorkingDirectory = Path.GetDirectoryName(bridgeExe) ?? elviHome,
                UseShellExecute = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            });
        }
        catch { }
    });
}

app.Lifetime.ApplicationStopping.Register(() =>
{
    autoReply.DisposeAsync().AsTask().GetAwaiter().GetResult();
    engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

await app.RunAsync();
return 0;
