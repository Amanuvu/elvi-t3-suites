using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Elvi.Common;

/// <summary>
/// stdio 模式下的父进程守卫：宿主进程（编辑器 / agent）退出或被强杀后，
/// 本进程若继续存活就会变成孤儿，还可能与守护实例抢同一份存储与索引。
/// 这里轮询父进程存活状态，父进程消失即自行退出。
/// </summary>
public static class ProcessWatchdog
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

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
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>取当前进程的父进程 PID，取不到返回 0。</summary>
    public static int GetParentProcessId()
    {
        int myPid = Environment.ProcessId;
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;
        try
        {
            PROCESSENTRY32W entry = new() { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry)) return 0;
            do
            {
                if ((int)entry.th32ProcessID == myPid) return (int)entry.th32ParentProcessID;
            } while (Process32NextW(snap, ref entry));
            return 0;
        }
        finally { CloseHandle(snap); }
    }

    /// <summary>
    /// 启动后台监护线程：父进程消失后延时 <paramref name="graceSeconds"/> 秒退出本进程。
    /// 父进程取不到时不做任何事（例如手工从命令行直接运行时）。
    /// </summary>
    public static void ExitWhenParentExits(int graceSeconds = 0)
    {
        int parentPid = GetParentProcessId();
        if (parentPid <= 0) return;

        Thread t = new(() =>
        {
            while (true)
            {
                try
                {
                    Process parent = Process.GetProcessById(parentPid);
                    if (parent.HasExited) break;
                }
                catch (ArgumentException)
                {
                    break; // 父进程已不存在
                }
                catch
                {
                    // 权限等异常时保守继续观察
                }
                Thread.Sleep(2000);
            }

            if (graceSeconds > 0)
            {
                try { Thread.Sleep(graceSeconds * 1000); } catch { }
            }
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "ParentWatchdog"
        };
        t.Start();
    }
}
