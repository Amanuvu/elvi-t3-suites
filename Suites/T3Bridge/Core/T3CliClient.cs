using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elvi.T3Bridge.Config;

namespace Elvi.T3Bridge.Core;

public sealed record T3ThreadInfo(
    string ThreadId,
    string? Title,
    string? Status,
    bool Archived,
    bool Settled,
    string? ParentThreadId,
    string? CreatedBy,
    DateTimeOffset UpdatedAt,
    DateTimeOffset CreatedAt);

public sealed class T3CliClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly T3BridgeConfig _cfg;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sendLocks = new(StringComparer.Ordinal);

    public T3CliClient(T3BridgeConfig cfg)
    {
        _cfg = cfg;
    }

    public async Task<string?> ResolveThreadIdAsync(BridgeRouteConfig route, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(route.PinnedThreadId))
            return route.PinnedThreadId.Trim();

        if (string.IsNullOrWhiteSpace(route.ProjectPath))
            return null;

        List<T3ThreadInfo> threads = await ListThreadsAsync(route.ProjectPath, ct);
        return SelectBestThreadId(threads, route.PreferredTitle);
    }

    public static string? SelectBestThreadId(IEnumerable<T3ThreadInfo> threads, string? preferredTitle)
    {
        string pref = preferredTitle?.Trim() ?? "";
        return threads
            .Where(t => !string.IsNullOrWhiteSpace(t.ThreadId)
                        && !t.Archived
                        && !t.Settled
                        && string.IsNullOrWhiteSpace(t.ParentThreadId)
                        && !string.Equals(t.CreatedBy, "subagent", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => TitleMatchScore(t.Title, pref))
            .ThenByDescending(t => StatusHealthScore(t.Status))
            .ThenByDescending(t => t.UpdatedAt)
            .ThenByDescending(t => t.CreatedAt)
            .Select(t => t.ThreadId)
            .FirstOrDefault();
    }

    private static int TitleMatchScore(string? title, string preferred)
    {
        if (string.IsNullOrEmpty(preferred) || string.IsNullOrWhiteSpace(title))
            return 0;
        string trimmed = title.Trim();
        if (trimmed.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            return 2;
        if (trimmed.Contains(preferred, StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private static int StatusHealthScore(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return 0;
        return status.Trim().ToLowerInvariant() switch
        {
            "idle" or "running" or "waiting" or "completed" => 2,
            "preparing" or "queued" or "starting" => 1,
            _ => 0
        };
    }

    public async Task<List<T3ThreadInfo>> ListThreadsAsync(string projectPath, CancellationToken ct)
    {
        (int exitCode, string stdout, string stderr) = await RunT3Async(
            ["thread", "list", "--base-dir", _cfg.T3BaseDir, "--project", projectPath, "--json"],
            stdinContent: null,
            timeoutSeconds: 15,
            ct);

        if (exitCode != 0)
            throw new InvalidOperationException($"t3 thread list failed (exit={exitCode}): {stderr.Trim()}");

        if (string.IsNullOrWhiteSpace(stdout))
            return [];

        return JsonSerializer.Deserialize<List<T3ThreadInfo>>(stdout, JsonOpts) ?? [];
    }

    public async Task<string?> GetThreadStatusAsync(string threadId, CancellationToken ct)
    {
        (int exitCode, string stdout, string stderr) = await RunT3Async(
            ["thread", "show", "--base-dir", _cfg.T3BaseDir, "--json", "--messages", "1", threadId],
            stdinContent: null,
            timeoutSeconds: 15,
            ct);

        if (exitCode != 0)
            throw new InvalidOperationException($"t3 thread show failed (exit={exitCode}): {stderr.Trim()}");
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        JsonNode? node = JsonNode.Parse(stdout);
        return node?["thread"]?["status"]?.GetValue<string>();
    }

    public async Task SendToThreadAsync(string threadId, string message, CancellationToken ct)
    {
        SemaphoreSlim gate = _sendLocks.GetOrAdd(threadId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            (int exitCode, string stdout, string stderr) = await RunT3Async(
                ["thread", "send", "--base-dir", _cfg.T3BaseDir, threadId, "-"],
                stdinContent: message,
                timeoutSeconds: 20,
                ct);

            if (exitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new InvalidOperationException($"t3 thread send failed (exit={exitCode}): {detail.Trim()}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunT3Async(
        IReadOnlyList<string> subArgs,
        string? stdinContent,
        int timeoutSeconds,
        CancellationToken ct)
    {
        if (!File.Exists(_cfg.T3ExePath))
            throw new FileNotFoundException($"找不到 T3 可执行文件: {_cfg.T3ExePath}");

        ProcessStartInfo psi = new()
        {
            FileName = _cfg.T3ExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinContent != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (stdinContent != null)
            psi.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        psi.Environment["ELECTRON_RUN_AS_NODE"] = "1";
        psi.Environment["T3CODE_HOME"] = _cfg.T3BaseDir;

        if (!string.IsNullOrWhiteSpace(_cfg.T3Entrypoint))
            psi.ArgumentList.Add(_cfg.T3Entrypoint);

        foreach (string arg in subArgs)
            psi.ArgumentList.Add(arg);

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 T3 CLI 进程");

        if (stdinContent != null)
        {
            await proc.StandardInput.WriteAsync(stdinContent);
            await proc.StandardInput.FlushAsync();
            proc.StandardInput.Close();
        }

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"T3 CLI 执行超时 ({timeoutSeconds}s)");
        }

        string stdout = await outTask;
        string stderr = await errTask;
        return (proc.ExitCode, stdout, stderr);
    }
}
