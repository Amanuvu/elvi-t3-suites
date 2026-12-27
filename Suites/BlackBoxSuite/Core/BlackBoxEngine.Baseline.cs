using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Elvi.BlackBoxSuite.Core;

public partial class BlackBoxEngine
{
    /// <summary>
    /// 外设与音频端点基线落盘：黑盒重启后第一次采样不再“只当基线”，
    /// 而是先跟盘上基线比对一遍，把停机期间发生的连接/切换变化补发出去。
    /// </summary>
    private sealed class DeviceBaselineState
    {
        public string? AudioDeviceId { get; set; }
        public string AudioDeviceName { get; set; } = string.Empty;
        public List<string> BluetoothDevices { get; set; } = [];
        public DateTime SavedAt { get; set; }
    }

    private bool _baselineLoaded;
    private string _baselineSnapshot = string.Empty;

    private string DeviceBaselinePath =>
        Path.Combine(BlackBoxStorage.EffectiveStorageDir, "device_baseline.json");

    private void LoadDeviceBaselineIfNeeded()
    {
        if (_baselineLoaded) return;
        _baselineLoaded = true;
        if (!_config.EnableDeviceBaselineCatchUp) return;
        try
        {
            string path = DeviceBaselinePath;
            if (!File.Exists(path)) return;
            DeviceBaselineState? state = JsonSerializer.Deserialize<DeviceBaselineState>(File.ReadAllText(path));
            if (state == null) return;

            if (!string.IsNullOrWhiteSpace(state.AudioDeviceId))
            {
                _lastAudioDeviceId = state.AudioDeviceId;
                _lastAudioDeviceFriendlyName = state.AudioDeviceName ?? string.Empty;
            }
            if (state.BluetoothDevices.Count > 0 || state.SavedAt != default)
            {
                _lastConnectedBtDevices = new HashSet<string>(state.BluetoothDevices, StringComparer.OrdinalIgnoreCase);
            }
            _baselineSnapshot = BuildBaselineSnapshot();
        }
        catch { }
    }

    private void SaveDeviceBaselineIfChanged()
    {
        if (!_config.EnableDeviceBaselineCatchUp) return;
        try
        {
            string snapshot = BuildBaselineSnapshot();
            if (string.Equals(snapshot, _baselineSnapshot, StringComparison.Ordinal)) return;
            _baselineSnapshot = snapshot;

            DeviceBaselineState state = new()
            {
                AudioDeviceId = _lastAudioDeviceId,
                AudioDeviceName = _lastAudioDeviceFriendlyName ?? string.Empty,
                BluetoothDevices = _lastConnectedBtDevices != null ? [.. _lastConnectedBtDevices] : [],
                SavedAt = DateTime.Now
            };
            string path = DeviceBaselinePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private string BuildBaselineSnapshot()
    {
        string bt = _lastConnectedBtDevices != null
            ? string.Join("|", new SortedSet<string>(_lastConnectedBtDevices, StringComparer.OrdinalIgnoreCase))
            : "";
        return $"{_lastAudioDeviceId ?? ""}§{_lastAudioDeviceFriendlyName ?? ""}§{bt}";
    }
}
