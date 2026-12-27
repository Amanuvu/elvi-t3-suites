using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Elvi.BlackBoxSuite.Core;

public partial class BlackBoxEngine
{
    // 6. 外设与音频端点状态
    private bool _lastGamepadConnected = false;
    private bool _isFirstDeviceCheck = true;
    private string? _lastAudioDeviceId = null;
    private string _lastAudioDeviceFriendlyName = string.Empty;
    private DateTime _lastAudioSwitchAt = DateTime.MinValue;
    private string _lastAudioSwitchNorm = string.Empty;
    private readonly List<(DateTime At, string DeviceName, string Norm, bool Connected)> _pendingBtAudioDevices = [];
    private HashSet<string>? _lastConnectedBtDevices = null;

    /// <summary>归一化蓝牙/音频设备名，便于把 "StarRing Ultra 2026" 与 "耳机 (StarRing Ultra_BLE)" 识别为同一设备。</summary>
    public static string NormalizeBtAudioName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string s = name.Trim();
        // 若形如 "耳机 (StarRing Ultra_BLE)"，优先取括号内主体
        var m = System.Text.RegularExpressions.Regex.Match(s, @"[（(]([^）)]+)[）)]");
        if (m.Success) s = m.Groups[1].Value;
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(_BLE|\bBLE\b|\bLE\b|\b20\d{2}\b|\bStereo\b|\bHands[- ]?Free\b|\bAG Audio\b|耳机|耳麦)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[\s\-_()（）]+", "");
        return s.ToLowerInvariant();
    }

    public static bool IsSameBtAudioDevice(string? devName, string? audioNorm)
    {
        string dn = NormalizeBtAudioName(devName);
        if (dn.Length < 3 || string.IsNullOrEmpty(audioNorm) || audioNorm.Length < 3)
            return false;
        return dn.Contains(audioNorm, StringComparison.Ordinal) || audioNorm.Contains(dn, StringComparison.Ordinal);
    }

    private string? _lastLoggedSuspiciousAudio;

    private void LogSuspiciousAudioEndpointOnce(string normalizedName, string reason)
    {
        string key = $"{reason}|{normalizedName}";
        if (string.Equals(_lastLoggedSuspiciousAudio, key, StringComparison.Ordinal))
            return;
        _lastLoggedSuspiciousAudio = key;
        _storage.AddTransientEvent(new BlackBoxEvent
        {
            Time = DateTime.Now,
            Category = "AudioEndpoint",
            Summary = $"音频端点异常已按非耳机处理：{normalizedName}",
            Details = $"fail-closed 拦截原因: {reason}",
            DurationSeconds = 0
        }, _config.MaxTransientEventsCount);
    }

    public string CurrentAudioDeviceFriendlyName => DeviceDetectorNative.NormalizeAudioEndpointName(_lastAudioDeviceFriendlyName);
    public string ConnectedBluetoothDevicesSummary => _lastConnectedBtDevices != null && _lastConnectedBtDevices.Count > 0
        ? string.Join(", ", _lastConnectedBtDevices)
        : "无已连接蓝牙设备";


    #region 6. 外设与音频输出端点切换
    private void CheckDeviceChanges()
    {
        LoadDeviceBaselineIfNeeded();
        bool gamepadConnected = DeviceDetectorNative.IsGamepadConnected();
        if (_isFirstDeviceCheck)
        {
            _lastGamepadConnected = gamepadConnected;
        }
        else if (gamepadConnected != _lastGamepadConnected)
        {
            _lastGamepadConnected = gamepadConnected;
            string desc = gamepadConnected ? "游戏手柄已连接 (Xbox/兼容手柄)" : "游戏手柄已断开连接";

            _storage.AddTransientEvent(new BlackBoxEvent
            {
                Time = DateTime.Now,
                Category = "Device",
                Summary = desc,
                Details = "输入外设状态变化",
                DurationSeconds = 0
            }, _config.MaxTransientEventsCount);

            NoteTriggerEvent(gamepadConnected ? TriggerSignal.DeviceAttached : TriggerSignal.DeviceDetached);

            if (_config.DeviceNotifyPrompt)
            {
                DispatchNotification($"【外设变动提醒】{desc}", false, BlackBoxNotificationType.Device);
            }
        }

        var (audioId, rawAudioFriendly) = DeviceDetectorNative.GetDefaultAudioEndpointInfo();
        string audioFriendly = DeviceDetectorNative.NormalizeAudioEndpointName(rawAudioFriendly);
        if (!string.IsNullOrEmpty(audioId))
        {
            if (_lastAudioDeviceId == null)
            {
                _lastAudioDeviceId = audioId;
                _lastAudioDeviceFriendlyName = audioFriendly;
                DeviceDetectorNative.EvaluateHeadphoneDevice(audioFriendly, out _, out string initReason);
                if (initReason is "corrupted_or_placeholder" or "suspicious_headphone_label")
                    LogSuspiciousAudioEndpointOnce(audioFriendly, initReason);
            }
            else if (!audioId.Equals(_lastAudioDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                string oldName = DeviceDetectorNative.NormalizeAudioEndpointName(_lastAudioDeviceFriendlyName);
                if (string.IsNullOrEmpty(oldName)) oldName = "未知设备";
                string newName = audioFriendly;
                _lastAudioDeviceId = audioId;
                _lastAudioDeviceFriendlyName = audioFriendly;
                DateTime switchNow = DateTime.Now;
                string switchNorm = NormalizeBtAudioName(newName);
                string oldNorm = NormalizeBtAudioName(oldName);
                _lastAudioSwitchAt = switchNow;
                bool oldIsHeadphone = DeviceDetectorNative.EvaluateHeadphoneDevice(oldName, out _, out _);
                bool newIsHeadphone = DeviceDetectorNative.EvaluateHeadphoneDevice(newName, out _, out string newReason);
                if (newReason is "corrupted_or_placeholder" or "suspicious_headphone_label")
                    LogSuspiciousAudioEndpointOnce(newName, newReason);
                _lastAudioSwitchNorm = !string.IsNullOrEmpty(switchNorm) && newIsHeadphone
                    ? switchNorm
                    : oldNorm;
                // 若刚刚已先检测到同设备的蓝牙 Device 事件，直接丢弃以免双响
                _pendingBtAudioDevices.RemoveAll(p =>
                    IsSameBtAudioDevice(p.DeviceName, switchNorm) || IsSameBtAudioDevice(p.DeviceName, oldNorm));

                string desc = $"默认音频输出设备已切换为：{newName}";
                string reasonNote = newReason is "corrupted_or_placeholder" or "suspicious_headphone_label"
                    ? $", fail-closed拦截={newReason}"
                    : "";
                _storage.AddTransientEvent(new BlackBoxEvent
                {
                    Time = DateTime.Now,
                    Category = "AudioEndpoint",
                    Summary = desc,
                    Details = $"物理音频输出端点切换: {oldName} -> {newName} (切为耳机: {newIsHeadphone}{reasonNote})",
                    DurationSeconds = 0
                }, _config.MaxTransientEventsCount);
                NoteTriggerEvent(TriggerSignal.AudioEndpointChanged);

                if (_config.EnableAudioEndpointNotifyPrompt)
                {
                    string prompt;
                    if (newIsHeadphone && !oldIsHeadphone)
                    {
                        prompt = (_config.HeadphonePluggedPromptTemplate ?? "已连接/切换到耳机（{DeviceName}），私密听音模式已就绪，可正常进行语音互动。")
                            .Replace("{DeviceName}", newName);
                    }
                    else if (!newIsHeadphone && oldIsHeadphone)
                    {
                        prompt = (_config.HeadphoneUnpluggedPromptTemplate ?? "已切换为扬声器外放（{DeviceName}），请注意周围环境，建议转为静默纯文本模式防外放打扰。")
                            .Replace("{DeviceName}", newName);
                    }
                    else
                    {
                        prompt = (_config.AudioEndpointGenericPromptTemplate ?? "默认音频输出设备已切换为：{DeviceName}。")
                            .Replace("{DeviceName}", newName);
                    }
                    DispatchNotification(prompt, false, BlackBoxNotificationType.AudioEndpoint);
                }
            }
        }

        var currentBtDevs = DeviceDetectorNative.GetConnectedBluetoothDevices();
        int mergeWinSec = Math.Max(0, _config.BtAudioMergeWindowSeconds);
        DateTime btNow = DateTime.Now;
        if (_lastConnectedBtDevices == null)
        {
            _lastConnectedBtDevices = currentBtDevs;
        }
        else
        {
            foreach (var dev in currentBtDevs)
            {
                if (!_lastConnectedBtDevices.Contains(dev))
                {
                    string desc = $"蓝牙外设已连接：{dev}";
                    _storage.AddTransientEvent(new BlackBoxEvent
                    {
                        Time = btNow,
                        Category = "Device",
                        Summary = desc,
                        Details = "蓝牙外设连入系统",
                        DurationSeconds = 0
                    }, _config.MaxTransientEventsCount);
                    NoteTriggerEvent(TriggerSignal.DeviceAttached);

                    if (_config.DeviceNotifyPrompt)
                    {
                        if (ShouldSuppressOrDeferBtDevice(dev, connected: true, btNow, mergeWinSec))
                            continue;
                        DispatchNotification($"【蓝牙设备已连接】连接了蓝牙设备：{dev}", false, BlackBoxNotificationType.Device);
                    }
                }
            }

            foreach (var dev in _lastConnectedBtDevices)
            {
                if (!currentBtDevs.Contains(dev))
                {
                    string desc = $"蓝牙外设已断开：{dev}";
                    _storage.AddTransientEvent(new BlackBoxEvent
                    {
                        Time = btNow,
                        Category = "Device",
                        Summary = desc,
                        Details = "蓝牙外设断开连接",
                        DurationSeconds = 0
                    }, _config.MaxTransientEventsCount);
                    NoteTriggerEvent(TriggerSignal.DeviceDetached);

                    if (_config.DeviceNotifyPrompt)
                    {
                        if (ShouldSuppressOrDeferBtDevice(dev, connected: false, btNow, mergeWinSec))
                            continue;
                        DispatchNotification($"【蓝牙设备已断开】断开了蓝牙设备：{dev}", false, BlackBoxNotificationType.Device);
                    }
                }
            }

            _lastConnectedBtDevices = currentBtDevs;
        }

        FlushExpiredPendingBtDevices(btNow, mergeWinSec);

        if (_isFirstDeviceCheck)
        {
            _isFirstDeviceCheck = false;
        }

        SaveDeviceBaselineIfChanged();
    }

    private bool ShouldSuppressOrDeferBtDevice(string dev, bool connected, DateTime now, int mergeWinSec)
    {
        if (mergeWinSec <= 0) return false;

        // 1. 若近期（mergeWinSec 内）已有匹配的 AudioEndpoint 切换，直接静默合并
        if (_lastAudioSwitchAt != DateTime.MinValue
            && (now - _lastAudioSwitchAt).TotalSeconds <= mergeWinSec
            && IsSameBtAudioDevice(dev, _lastAudioSwitchNorm))
        {
            return true;
        }

        // 2. 若判定为已知耳机/蓝牙音频设备（或名字与当前默认耳机相同），短暂等待 AudioEndpoint 接管防反序双响
        bool isKnownAudio = DeviceDetectorNative.IsHeadphoneDevice(dev)
                            || IsSameBtAudioDevice(dev, NormalizeBtAudioName(_lastAudioDeviceFriendlyName))
                            || dev.Contains("StarRing", StringComparison.OrdinalIgnoreCase);
        if (isKnownAudio)
        {
            _pendingBtAudioDevices.Add((now, dev, NormalizeBtAudioName(dev), connected));
            return true;
        }

        return false;
    }

    private void FlushExpiredPendingBtDevices(DateTime now, int mergeWinSec)
    {
        if (_pendingBtAudioDevices.Count == 0) return;
        for (int i = _pendingBtAudioDevices.Count - 1; i >= 0; i--)
        {
            var p = _pendingBtAudioDevices[i];
            if (_lastAudioSwitchAt != DateTime.MinValue
                && _lastAudioSwitchAt >= p.At.AddSeconds(-mergeWinSec)
                && IsSameBtAudioDevice(p.DeviceName, _lastAudioSwitchNorm))
            {
                _pendingBtAudioDevices.RemoveAt(i);
                continue;
            }
            if ((now - p.At).TotalSeconds >= mergeWinSec)
            {
                _pendingBtAudioDevices.RemoveAt(i);
                if (_config.DeviceNotifyPrompt)
                {
                    string action = p.Connected ? "连接" : "断开";
                    DispatchNotification($"【蓝牙设备已{action}】{action}了蓝牙设备：{p.DeviceName}", false, BlackBoxNotificationType.Device);
                }
            }
        }
    }
    #endregion
}

#region 原生外设、音频端点与蓝牙 SetupAPI 辅助类
internal static class DeviceDetectorNative
{
    private static readonly System.Text.RegularExpressions.Regex UnresolvedPlaceholderRegex =
        new(@"%\d", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly string[] KnownHeadphoneWhitelist =
    [
        "starring ultra_ble", "starring ultra 2026", "starring",
        "headset", "wh-1000", "freebuds", "quietcomfort", "airpods",
        "arctis", "buds", "pods"
    ];

    public static string NormalizeAudioEndpointName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        string cleaned = name.Replace("\r", "").Replace("\n", "").Trim();
        if (cleaned.Length == 0) return string.Empty;
        return System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ");
    }

    public static bool ContainsCorruptedOrPlaceholder(string? rawOrNormalized)
    {
        if (string.IsNullOrEmpty(rawOrNormalized)) return false;
        if (rawOrNormalized.Contains('\uFFFD')) return true;
        if (UnresolvedPlaceholderRegex.IsMatch(rawOrNormalized)) return true;
        foreach (char ch in rawOrNormalized)
        {
            if (char.IsControl(ch)) return true;
        }
        return false;
    }

    public static bool IsSpeakerLikeDevice(string? name)
    {
        string normalized = NormalizeAudioEndpointName(name);
        if (string.IsNullOrEmpty(normalized)) return false;
        string n = normalized.ToLowerInvariant();
        return n.Contains("小爱") || n.Contains("音箱") || n.Contains("音响") ||
               n.Contains("扬声器") || n.Contains("喇叭") || n.Contains("显示器") ||
               n.Contains("monitor") || n.Contains("hdmi") || n.Contains("displayport") ||
               n.Contains("speaker") || n.Contains("soundbar") || n.Contains("homepod") ||
               n.Contains("soundlink");
    }

    /// <summary>fail-closed 耳机判定：任何空串、占位符/乱码、控制字符、外放关键词或可疑括号标签均判为 false。</summary>
    public static bool EvaluateHeadphoneDevice(string? rawName, out string normalizedName, out string reason)
    {
        normalizedName = NormalizeAudioEndpointName(rawName);
        if (string.IsNullOrEmpty(normalizedName))
        {
            reason = "empty";
            return false;
        }

        if (ContainsCorruptedOrPlaceholder(normalizedName))
        {
            reason = "corrupted_or_placeholder";
            return false;
        }

        if (IsSpeakerLikeDevice(normalizedName))
        {
            reason = "speaker_like";
            return false;
        }

        string lower = normalizedName.ToLowerInvariant();
        foreach (string known in KnownHeadphoneWhitelist)
        {
            if (lower.Contains(known, StringComparison.OrdinalIgnoreCase))
            {
                reason = "known_headphone";
                return true;
            }
        }

        bool hasHeadphoneKeyword =
            lower.Contains("headphone") || lower.Contains("headset") || lower.Contains("earphone") ||
            lower.Contains("耳机") || lower.Contains("耳麦");
        if (!hasHeadphoneKeyword)
        {
            reason = "not_headphone";
            return false;
        }

        // 若形如 "耳机 (...)"，括号内标签异常/过短/无有效字母汉字时 fail-closed
        var paren = System.Text.RegularExpressions.Regex.Match(normalizedName, @"[（(]([^）)]*)[）)]");
        if (paren.Success)
        {
            string inner = paren.Groups[1].Value.Trim();
            if (inner.Length < 2 || inner.Contains('%') || inner.Contains('?') || inner.Contains('\uFFFD'))
            {
                reason = "suspicious_headphone_label";
                return false;
            }
            bool hasMeaningfulChar = inner.Any(c => char.IsLetter(c) || c > 0x2E80);
            if (!hasMeaningfulChar)
            {
                reason = "suspicious_headphone_label";
                return false;
            }
        }

        reason = "headphone_keyword";
        return true;
    }

    public static bool IsHeadphoneDevice(string? name) =>
        EvaluateHeadphoneDevice(name, out _, out _);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState_1_4(int dwUserIndex, ref XINPUT_STATE pState);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState_9_1_0(int dwUserIndex, ref XINPUT_STATE pState);

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    public static bool IsGamepadConnected()
    {
        for (int i = 0; i < 4; i++)
        {
            var state = new XINPUT_STATE();
            try
            {
                if (XInputGetState_1_4(i, ref state) == 0) return true;
            }
            catch
            {
                try
                {
                    if (XInputGetState_9_1_0(i, ref state) == 0) return true;
                }
                catch { }
            }
        }
        return false;
    }

    public static (string Id, string FriendlyName) GetDefaultAudioEndpointInfo()
    {
        try
        {
            return AudioMeterNativeHelper.GetDefaultEndpointIdAndName();
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    public static HashSet<string> GetConnectedBluetoothDevices()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return SetupApiNative.GetCurrentlyConnectedBluetoothNames();
        }
        catch { }
        return result;
    }
}

internal static class AudioMeterNativeHelper
{
    public static (string Id, string Name) GetDefaultEndpointIdAndName()
    {
        return AudioMeterNative.GetDefaultEndpointInfo();
    }

    internal static string LookupEndpointNameFromRegistry(string deviceId)
    {
        try
        {
            int braceIdx = deviceId.LastIndexOf('{');
            string guidPart = braceIdx >= 0 ? deviceId.Substring(braceIdx) : deviceId;
            string regPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guidPart}\Properties";

            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(regPath);
            if (key != null)
            {
                string? devDesc = key.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2")?.ToString();
                string? ifaceName = key.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6")?.ToString();
                devDesc = DeviceDetectorNative.NormalizeAudioEndpointName(devDesc);
                ifaceName = DeviceDetectorNative.NormalizeAudioEndpointName(ifaceName);

                if (!string.IsNullOrEmpty(devDesc) && !string.IsNullOrEmpty(ifaceName))
                    return DeviceDetectorNative.NormalizeAudioEndpointName($"{devDesc} ({ifaceName})");
                if (!string.IsNullOrEmpty(devDesc))
                    return devDesc;
                if (!string.IsNullOrEmpty(ifaceName))
                    return ifaceName;
            }
        }
        catch { }
        return "AudioOutput";
    }
}

internal static class SetupApiNative
{
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_ALLCLASSES = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc = new()
    {
        fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"),
        pid = 4
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_IsConnected = new()
    {
        fmtid = new Guid("83da6326-97a6-4088-9453-a1923f573b29"),
        pid = 15
    };

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        ref DEVPROPKEY PropertyKey,
        out uint PropertyType,
        byte[]? PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize,
        uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    public static HashSet<string> GetCurrentlyConnectedBluetoothNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        QueryEnumerator("BTHENUM", names);
        QueryEnumerator("BTHLE", names);
        return names;
    }

    private static void QueryEnumerator(string enumerator, HashSet<string> results)
    {
        IntPtr hDevInfo = SetupDiGetClassDevsW(IntPtr.Zero, enumerator, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1)) return;

        try
        {
            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            uint index = 0;
            while (SetupDiEnumDeviceInfo(hDevInfo, index++, ref devData))
            {
                var keyConnected = DEVPKEY_Device_IsConnected;
                byte[] boolBuf = new byte[4];
                if (SetupDiGetDevicePropertyW(hDevInfo, ref devData, ref keyConnected, out uint propType, boolBuf, 4, out _, 0))
                {
                    if (propType == 17 && boolBuf[0] != 0)
                    {
                        string name = GetStringProperty(hDevInfo, ref devData, DEVPKEY_Device_FriendlyName);
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            name = GetStringProperty(hDevInfo, ref devData, DEVPKEY_Device_BusReportedDeviceDesc);
                        }
                        if (!string.IsNullOrWhiteSpace(name) &&
                            !name.Contains("Enumerator", StringComparison.OrdinalIgnoreCase) &&
                            !name.Contains("枚举器") &&
                            !name.Contains("Service", StringComparison.OrdinalIgnoreCase) &&
                            !name.Contains("服务") &&
                            !name.Contains("Avrcp", StringComparison.OrdinalIgnoreCase) &&
                            !name.Contains("传输"))
                        {
                            results.Add(name.Trim());
                        }
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }
    }

    private static string GetStringProperty(IntPtr hDevInfo, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
    {
        byte[] buf = new byte[512];
        if (SetupDiGetDevicePropertyW(hDevInfo, ref devData, ref key, out uint propType, buf, (uint)buf.Length, out uint reqSize, 0))
        {
            if (propType == 18 && reqSize > 2)
            {
                return Encoding.Unicode.GetString(buf, 0, (int)reqSize - 2);
            }
        }
        return string.Empty;
    }
}
#endregion

