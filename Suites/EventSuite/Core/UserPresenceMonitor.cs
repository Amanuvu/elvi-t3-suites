using System.Runtime.InteropServices;

namespace Elvi.EventSuite.Core;

public sealed class UserPresenceMonitor(Func<double>? idleSecondsProvider = null)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private readonly Func<double> _idleProvider = idleSecondsProvider ?? GetSystemIdleSeconds;

    public bool IsPresent { get; private set; } = true;
    public double LastIdleSeconds { get; private set; }
    public DateTime LastActivityTime { get; private set; } = DateTime.Now;

    /// <summary>采样并检测是否在刚结束的 tick 中从离席/在场发生切换</summary>
    public (bool Changed, bool NowPresent, double IdleSeconds) Sample(int awayThresholdSeconds)
    {
        double idle = Math.Max(0, _idleProvider());
        LastIdleSeconds = idle;
        if (idle < 2.0)
            LastActivityTime = DateTime.Now;
        else
            LastActivityTime = DateTime.Now.AddSeconds(-idle);

        bool nowPresent = idle < Math.Max(15, awayThresholdSeconds);
        bool changed = nowPresent != IsPresent;
        IsPresent = nowPresent;
        return (changed, nowPresent, idle);
    }

    /// <summary>
    /// 启动时先按当前空闲时长对齐一次在场状态：否则进程刚起来第一次采样就会把"本来就在离席"当成一次状态切换，
    /// 白白推一条离席事件出去。
    /// </summary>
    public void Prime(int awayThresholdSeconds)
    {
        double idle = Math.Max(0, _idleProvider());
        LastIdleSeconds = idle;
        IsPresent = idle < Math.Max(15, awayThresholdSeconds);
    }

    private static double GetSystemIdleSeconds()
    {
        if (!OperatingSystem.IsWindows())
            return 0;
        try
        {
            LASTINPUTINFO lii = new() { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref lii))
                return 0;
            uint elapsedMs = unchecked((uint)Environment.TickCount - lii.dwTime);
            return elapsedMs / 1000.0;
        }
        catch
        {
            return 0;
        }
    }
}
