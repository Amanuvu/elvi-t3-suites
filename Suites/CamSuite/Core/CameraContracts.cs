using Elvi.CamSuite.Config;
using Elvi.Common;

namespace Elvi.CamSuite.Core;

public sealed record CameraDeviceOption(string Id, string Name);

public static class CameraDeviceSelection
{
    /// <summary>
    /// 支持精确设备 ID、0 基序号字符串（如 "0"）、精确名称或名称子串模糊匹配；
    /// 未指定或未匹配到时安全回落至列表第一台可用设备。
    /// </summary>
    public static CameraDeviceOption? ResolveSelectedDevice(
        IReadOnlyList<CameraDeviceOption> devices,
        string? selector)
    {
        if (devices.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(selector))
        {
            string trimmed = selector.Trim();

            foreach (CameraDeviceOption dev in devices)
            {
                if (string.Equals(dev.Id, trimmed, StringComparison.Ordinal))
                    return dev;
            }

            if (int.TryParse(trimmed, out int idx) && idx >= 0 && idx < devices.Count)
                return devices[idx];

            foreach (CameraDeviceOption dev in devices)
            {
                if (string.Equals(dev.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                    return dev;
            }

            foreach (CameraDeviceOption dev in devices)
            {
                if (dev.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                    return dev;
            }
        }

        return devices[0];
    }

    public static string? ResolveSelectedDeviceId(
        IReadOnlyList<CameraDeviceOption> devices,
        string? configuredDeviceId) =>
        ResolveSelectedDevice(devices, configuredDeviceId)?.Id;
}

public interface ICameraDeviceProvider
{
    Task<IReadOnlyList<CameraDeviceOption>> GetDevicesAsync(CancellationToken cancellationToken);
}

public interface ICameraCapture
{
    Task<CameraCaptureOutput> CaptureAsync(
        string outputPath,
        CamSuiteConfig config,
        string? deviceSelector,
        int? warmupMsOverride,
        CancellationToken cancellationToken);
}

public sealed record CameraCaptureOutput(
    string ImagePath,
    string DeviceName,
    string DeviceId,
    string Source,
    int Width,
    int Height,
    long Bytes,
    double MeanLuma,
    bool IsLowLight);

public sealed record CameraObservationResult(
    CameraCaptureOutput Capture,
    string EffectivePrompt,
    int EffectiveReplyLength,
    string? OcrText,
    DsVisionResult? Vision = null);

public sealed class CameraCaptureException : Exception
{
    public CameraCaptureException(string message) : base(message) { }

    public CameraCaptureException(string message, Exception innerException)
        : base(message, innerException) { }
}
