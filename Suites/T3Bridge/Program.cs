using Elvi.Common;
using Elvi.T3Bridge.Config;
using Elvi.T3Bridge.Core;
using Elvi.T3Bridge.Tests;
using Microsoft.Extensions.Logging;

string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "--http";

if (mode == "--self-test")
{
    return SelfTestRunner.RunAll();
}

string baseDir = ElviLayout.FindBaseDir("Elvi.T3Bridge.csproj");
string? elviHome = ElviLayout.FindElviHome();
string configPath = ElviLayout.ResolveGlobalConfigPath(elviHome, baseDir, "T3Bridge");
T3BridgeConfig config = T3BridgeConfig.LoadOrCreate(configPath);

string mutexName = $"Local\\Elvi_T3Bridge_Daemon_{config.HttpPort}";
using Mutex singleInstanceMutex = new(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    Console.Error.WriteLine($"[Elvi.T3Bridge] 守护进程已在运行 (port {config.HttpPort})，无需重复启动。");
    return 0;
}

WebApplicationBuilder webBuilder = WebApplication.CreateBuilder();
using RollingFileLoggerProvider fileLogger = RollingFileLoggerProvider.ConfigureHttpLogging(
    webBuilder.Logging, elviHome, baseDir, "T3Bridge.log", "Logs");

webBuilder.Services.AddSingleton(config);
webBuilder.Services.AddSingleton(sp => new BridgeEngine(
    config,
    configPath,
    fileLogger.LogFilePath,
    sp.GetRequiredService<ILogger<BridgeEngine>>()));

WebApplication app = webBuilder.Build();
string listenUrl = $"http://{config.ListenHost}:{config.HttpPort}";
app.Urls.Add(listenUrl);

app.MapGet("/health", (BridgeEngine engine) => Results.Ok(engine.GetHealthSnapshot()));

app.MapGet("/api/routes", (BridgeEngine engine) => Results.Ok(new
{
    ok = true,
    routes = engine.GetRoutesSnapshot()
}));

app.MapPost("/api/routes/{name}/bind", (string name, BindRouteRequest req, BridgeEngine engine) =>
{
    if (!engine.TryBindRoute(name, req.ThreadId, req.Enabled, out RouteRuntimeStatus? updated))
        return Results.NotFound(new { error = $"route '{name}' not found" });
    return Results.Ok(new { ok = true, route = updated });
});

app.MapPost("/api/routes/{name}/refresh", (string name, BridgeEngine engine) =>
{
    if (!engine.InvalidateRoute(name))
        return Results.NotFound(new { error = $"route '{name}' not found" });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/routes/{name}/interrupt", async (string name, BridgeEngine engine, CancellationToken ct) =>
{
    (bool ok, bool interrupted, string? message) = await engine.InterruptNowAsync(name, ct);
    if (!ok)
        return Results.NotFound(new { error = message });
    return Results.Ok(new { ok = true, interrupted, message });
});

BridgeEngine engine = app.Services.GetRequiredService<BridgeEngine>();
engine.Start();

app.Lifetime.ApplicationStopping.Register(() =>
{
    engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

await app.RunAsync();
return 0;

public sealed record BindRouteRequest(string? ThreadId, bool? Enabled);
