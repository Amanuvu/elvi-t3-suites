using Elvi.Common;
using Elvi.SpeechSuite.Config;
using Elvi.SpeechSuite.Core;
using Elvi.SpeechSuite.Mcp;
using Elvi.SpeechSuite.Tests;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--http";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.SpeechSuite.csproj");
string? elviHome = ElviLayout.FindElviHome();
string role = ElviLayout.FindRole(baseDir);
string configPath = ElviLayout.ResolveCharacterConfigPath(elviHome, baseDir, role, "SpeechSuite");
SpeechSuiteConfig config = SpeechSuiteConfig.LoadOrCreate(configPath);

if (mode == "--stdio")
{
    Elvi.Common.ProcessWatchdog.ExitWhenParentExits();
    HostApplicationBuilder builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(opts => opts.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    HttpProxySpeechBackend proxy = new(config, baseDir);
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<ISpeechBackend>(proxy);
    builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "Elvi SpeechSuite MCP Server",
            Version = "1.0.0",
            Title = "Elvi SpeechSuite (VITS Offline TTS)",
            Description = "独立于 Alife 的本地 VITS ONNX 语音合成与播报 MCP 服务。"
        };
    })
    .WithStdioServerTransport()
    .WithTools<SpeechMcpTools>();

    IHost host = builder.Build();
    _ = proxy.WarmUpAsync();
    await host.RunAsync();
    return 0;
}

// 默认 / --http 单例守护
string mutexName = $"Local\\Elvi_SpeechSuite_Daemon_{config.HttpPort}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.SpeechSuite] 守护进程已在运行 (port {config.HttpPort})，无需重复启动。");
    return 0;
}

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, "SpeechSuite.log");

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new VitsSpeechEngine(
    config,
    baseDir,
    sp.GetRequiredService<ILogger<VitsSpeechEngine>>()));
webBuilder.Services.AddSingleton(sp => new SpeechService(
    config,
    configPath,
    baseDir,
    sp.GetRequiredService<VitsSpeechEngine>(),
    sp.GetRequiredService<ILogger<SpeechService>>()));
webBuilder.Services.AddSingleton<LocalSpeechBackend>();
webBuilder.Services.AddSingleton<ISpeechBackend>(sp => sp.GetRequiredService<LocalSpeechBackend>());

webBuilder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new Implementation
    {
        Name = "Elvi SpeechSuite MCP Server",
        Version = "1.0.0",
        Title = "Elvi SpeechSuite (VITS Offline TTS)",
        Description = "独立于 Alife 的本地 VITS ONNX 语音合成与播报 MCP 服务。"
    };
})
.WithHttpTransport(o => o.Stateless = true)
.WithTools<SpeechMcpTools>();

WebApplication app = webBuilder.Build();
app.Urls.Add($"http://{config.ListenHost}:{config.HttpPort}");

app.MapGet("/health", (SpeechService service) => Results.Ok(service.GetHealthSnapshot()));

app.MapPost("/api/invoke", async (InvokeRequest req, LocalSpeechBackend backend, CancellationToken ct) =>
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

SpeechService speechService = app.Services.GetRequiredService<SpeechService>();
speechService.Start();

app.Lifetime.ApplicationStopping.Register(() =>
{
    speechService.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

await app.RunAsync();
return 0;
