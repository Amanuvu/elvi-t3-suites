using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elvi.T3Bridge.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.T3Bridge.Core;

/// <summary>
/// 免维护凭据续签：定时从活着的 provider 进程环境块里直接读 T3 编排 MCP 凭据，
/// 写进 t3-mcp-credentials.json 供 TurnInterrupter 使用。
///
/// 凭据是 T3 在拉起 provider 时通过环境变量注入的（T3_ACP_MCP_AUTHORIZATION /
/// T3_ACP_MCP_ENDPOINT / T3CODE_THREAD_ID），所以 T3 重启、provider 换进程之后，
/// 这里下一轮扫描就能拿到新凭据，不需要 agent 动手，也不需要有人手动续签。
/// 只读，不碰 provider 进程本身。
/// </summary>
public sealed class McpCredentialRefresher
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_VM_READ = 0x0010;
    private const int PEB_PROCESS_PARAMETERS_OFFSET = 0x20;
    private const int PARAMETERS_ENVIRONMENT_OFFSET = 0x80;
    private const int ENVIRONMENT_BLOCK_BYTES = 512 * 1024;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, IntPtr lpBuffer, IntPtr dwSize, out IntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr hProcess, int infoClass, IntPtr pbi, int cb, out int returned);

    private readonly T3BridgeConfig _cfg;
    private readonly string _credentialPath;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    private int _refreshCount;
    private int _lastThreadCount;
    private DateTimeOffset? _lastRefreshAt;
    private string? _lastError;

    public McpCredentialRefresher(T3BridgeConfig cfg, string credentialPath, ILogger logger)
    {
        _cfg = cfg;
        _credentialPath = credentialPath;
        _logger = logger;
    }

    public int RefreshCount => Volatile.Read(ref _refreshCount);
    public int LastThreadCount => Volatile.Read(ref _lastThreadCount);
    public DateTimeOffset? LastRefreshAt => _lastRefreshAt;
    public string? LastError => _lastError;
    public string CredentialPath => _credentialPath;

    public async Task RunAsync(CancellationToken ct)
    {
        int interval = Math.Clamp(_cfg.McpCredentialRefreshSeconds, 10, 600);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                RefreshOnce();
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _logger.LogWarning(ex, "[T3Bridge] MCP 凭据续签失败");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>扫描一轮 provider 进程并同步凭据文件，返回本次写入的线程数。</summary>
    public int RefreshOnce()
    {
        if (!Environment.Is64BitProcess)
        {
            _lastError = "仅支持 64 位进程";
            return 0;
        }

        List<(int Pid, int ParentId, string Name)> processes = SnapshotProcesses();
        if (processes.Count == 0)
            return 0;

        Dictionary<int, int> parents = processes.ToDictionary(p => p.Pid, p => p.ParentId);
        HashSet<string> providerNames = ParseProviderProcessNames(_cfg.ProviderProcessName);
        string hostName = _cfg.AgentHostProcessName.Trim();

        Dictionary<string, JsonObject> found = new(StringComparer.Ordinal);
        foreach ((int pid, int parentId, string name) in processes)
        {
            if (!providerNames.Contains(StripExe(name)))
                continue;
            if (!IsUnderHost(pid, parents, processes, hostName))
                continue;

            Dictionary<string, string>? env = TryReadEnvironment(pid);
            if (env == null)
                continue;

            string? threadId = Get(env, "T3CODE_THREAD_ID");
            string? endpoint = Get(env, "T3_ACP_MCP_ENDPOINT");
            string? authorization = Get(env, "T3_ACP_MCP_AUTHORIZATION");
            if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(authorization))
                continue;

            found[threadId] = new JsonObject
            {
                ["endpoint"] = endpoint,
                ["authorization"] = authorization
            };
        }

        int written = MergeIntoFile(found);
        lock (_gate)
        {
            _lastThreadCount = found.Count;
            _lastRefreshAt = DateTimeOffset.Now;
            if (written > 0)
                _refreshCount++;
            _lastError = found.Count == 0 ? "未发现可读的 provider 会话" : null;
        }

        return written;
    }

    /// <summary>把本轮读到的凭据合并进文件；只有变化时才落盘，并把值未变条目的时间戳保留住。</summary>
    private int MergeIntoFile(Dictionary<string, JsonObject> found)
    {
        JsonObject threads = LoadThreads();
        int changed = 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long ttl = Math.Clamp(_cfg.McpCredentialTtlHours, 1, 168) * 3600L;

        foreach ((string threadId, JsonObject value) in found)
        {
            string? endpoint = value["endpoint"]?.GetValue<string>();
            string? authorization = value["authorization"]?.GetValue<string>();
            JsonNode? existing = threads[threadId];
            bool same = existing is JsonObject obj
                        && string.Equals(obj["endpoint"]?.GetValue<string>(), endpoint, StringComparison.Ordinal)
                        && string.Equals(obj["authorization"]?.GetValue<string>(), authorization, StringComparison.Ordinal);

            threads[threadId] = new JsonObject
            {
                ["endpoint"] = endpoint,
                ["authorization"] = authorization,
                ["issuedAt"] = same ? existing!["issuedAt"]?.GetValue<long>() ?? now : now
            };

            if (!same)
            {
                changed++;
                _logger.LogInformation("[T3Bridge] MCP 凭据已续签：{Thread}", threadId);
            }
        }

        foreach (string key in threads.Select(kv => kv.Key).ToList())
        {
            long issuedAt = threads[key]?["issuedAt"]?.GetValue<long>() ?? 0;
            if (now - issuedAt > ttl)
            {
                threads.Remove(key);
                _logger.LogInformation("[T3Bridge] MCP 凭据已过期移除：{Thread}", key);
            }
        }

        if (changed == 0)
            return 0;

        JsonObject root = new() { ["threads"] = threads };
        string json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        WriteAtomically(json);
        return changed;
    }

    private JsonObject LoadThreads()
    {
        try
        {
            if (!File.Exists(_credentialPath))
                return new JsonObject();
            JsonNode? root = JsonNode.Parse(File.ReadAllText(_credentialPath));
            if (root?["threads"] is JsonObject threads)
                return (JsonObject)threads.DeepClone();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[T3Bridge] 读取凭据文件失败，重建：{Path}", _credentialPath);
        }
        return new JsonObject();
    }

    private void WriteAtomically(string json)
    {
        string? dir = Path.GetDirectoryName(_credentialPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string temp = _credentialPath + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, _credentialPath, overwrite: true);
    }

    public static HashSet<string> ParseProviderProcessNames(string? raw)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (string part in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string stripped = StripExe(part);
                if (!string.IsNullOrWhiteSpace(stripped))
                    names.Add(stripped);
            }
        }
        return names;
    }

    private static string? Get(Dictionary<string, string> env, string key) =>
        env.TryGetValue(key, out string? value) ? value : null;

    private Dictionary<string, string>? TryReadEnvironment(int pid)
    {
        IntPtr handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        IntPtr pbi = IntPtr.Zero;
        IntPtr block = IntPtr.Zero;
        try
        {
            pbi = Marshal.AllocHGlobal(48);
            for (int i = 0; i < 48; i++)
                Marshal.WriteByte(pbi, i, 0);

            if (NtQueryInformationProcess(handle, 0, pbi, 48, out _) != 0)
                return null;

            long peb = Marshal.ReadInt64(pbi, 8);
            if (peb == 0)
                return null;

            long parameters = ReadPointer(handle, peb + PEB_PROCESS_PARAMETERS_OFFSET);
            if (parameters == 0)
                return null;

            long environment = ReadPointer(handle, parameters + PARAMETERS_ENVIRONMENT_OFFSET);
            if (environment == 0)
                return null;

            block = Marshal.AllocHGlobal(ENVIRONMENT_BLOCK_BYTES);
            if (!ReadProcessMemory(handle, (IntPtr)environment, block, ENVIRONMENT_BLOCK_BYTES, out IntPtr read))
            {
                if (read == IntPtr.Zero)
                    return null;
            }

            int length = (int)read;
            if (length <= 0)
                return null;

            byte[] raw = new byte[length];
            Marshal.Copy(block, raw, 0, length);
            string text = Encoding.Unicode.GetString(raw);

            Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in text.Split('\0'))
            {
                int eq = entry.IndexOf('=');
                if (eq <= 0)
                    continue;
                env[entry[..eq]] = entry[(eq + 1)..];
            }
            return env;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (block != IntPtr.Zero)
                Marshal.FreeHGlobal(block);
            if (pbi != IntPtr.Zero)
                Marshal.FreeHGlobal(pbi);
            CloseHandle(handle);
        }
    }

    private static long ReadPointer(IntPtr handle, long address)
    {
        IntPtr buffer = Marshal.AllocHGlobal(8);
        try
        {
            if (!ReadProcessMemory(handle, (IntPtr)address, buffer, 8, out IntPtr read) || read == IntPtr.Zero)
                return 0;
            return Marshal.ReadInt64(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsUnderHost(int pid, Dictionary<int, int> parents, List<(int Pid, int ParentId, string Name)> processes, string hostName)
    {
        Dictionary<int, string> names = processes.ToDictionary(p => p.Pid, p => p.Name);
        int current = pid;
        for (int depth = 0; depth < 16; depth++)
        {
            if (!names.TryGetValue(current, out string? name))
                return false;
            if (name.Contains(hostName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!parents.TryGetValue(current, out int parent) || parent <= 0 || parent == current)
                return false;
            current = parent;
        }
        return false;
    }

    private static string StripExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static List<(int Pid, int ParentId, string Name)> SnapshotProcesses()
    {
        List<(int, int, string)> table = [];
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            return table;

        try
        {
            PROCESSENTRY32W entry = new() { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry))
                return table;
            do
            {
                table.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? ""));
            } while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return table;
    }
}
