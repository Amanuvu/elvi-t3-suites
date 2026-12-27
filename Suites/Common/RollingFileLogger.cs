using System.Text;
using Microsoft.Extensions.Logging;

namespace Elvi.Common;

/// <summary>
/// 轻量级 UTF-8 本地滚动文件日志提供器（默认单文件 2 MB，保留 1 份 .prev 备份）。
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private readonly string _logFilePath;
    private readonly string _prevFilePath;
    private readonly long _maxBytes;
    private readonly object _lock = new();

    public string LogFilePath => _logFilePath;

    public static RollingFileLoggerProvider ConfigureHttpLogging(
        ILoggingBuilder logging,
        string? elviHome,
        string fallbackBaseDir,
        string fileName,
        string tempSubDir = "Logs")
    {
        string logDir = ElviLayout.ResolveTempDir(elviHome, Path.Combine(fallbackBaseDir, "Logs"), tempSubDir);
        RollingFileLoggerProvider provider = new(logDir, fileName);
        logging.ClearProviders();
        logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });
        logging.AddProvider(provider);
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        return provider;
    }

    public RollingFileLoggerProvider(string logDir, string fileName, long maxBytes = 2 * 1024 * 1024)
    {
        Directory.CreateDirectory(logDir);
        _logFilePath = Path.Combine(logDir, fileName);
        _prevFilePath = Path.Combine(logDir, Path.GetFileNameWithoutExtension(fileName) + ".prev" + Path.GetExtension(fileName));
        _maxBytes = Math.Max(64 * 1024, maxBytes);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void WriteLine(string line)
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length >= _maxBytes)
                {
                    File.Move(_logFilePath, _prevFilePath, overwrite: true);
                }
                File.AppendAllText(_logFilePath, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 忽略单次写日志失败以免影响主服务链路
            }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger(RollingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            string level = logLevel switch
            {
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "DBG"
            };
            string shortCat = category.Contains('.') ? category[(category.LastIndexOf('.') + 1)..] : category;
            string msg = formatter(state, exception);
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{shortCat}] {msg}";
            if (exception != null)
                line += Environment.NewLine + exception;
            owner.WriteLine(line);
        }
    }
}
