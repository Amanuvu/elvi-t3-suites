using System.Drawing;
using System.Runtime.InteropServices.WindowsRuntime;
using Elvi.CamSuite.Config;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace Elvi.CamSuite.Core;

public sealed class WindowsCameraCapture : ICameraCapture, ICameraDeviceProvider
{
    private static readonly object FrameCacheLock = new();
    private static byte[]? _cacheBytes;
    private static int _cacheWidth;
    private static int _cacheHeight;
    private static double _cacheLuma = -1;
    private static long _cacheTimestamp;
    private static string _cacheDeviceName = "";
    private static string _cacheDeviceId = "";

    public async Task<IReadOnlyList<CameraDeviceOption>> GetDevicesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
            throw new CameraCaptureException("摄像头采集仅支持 Windows 平台。");

        try
        {
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(
                MediaDevice.GetVideoCaptureSelector());

            return devices
                .Select((device, index) => new CameraDeviceOption(
                    device.Id,
                    string.IsNullOrWhiteSpace(device.Name) ? $"Camera {index + 1}" : device.Name))
                .ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CameraCaptureException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CameraCaptureException(
                "无法枚举摄像头设备，请检查系统相机权限与 Windows Runtime 环境。",
                ex);
        }
    }

    public async Task<CameraCaptureOutput> CaptureAsync(
        string outputPath,
        CamSuiteConfig config,
        string? deviceSelector,
        int? warmupMsOverride,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
            throw new CameraCaptureException("摄像头采集仅支持 Windows 平台。");

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        // 帧缓存：新鲜度内直接复用上一张，省掉桥往返或设备握手。
        int cacheSeconds = Math.Clamp(config.FrameCacheSeconds, 0, 30);
        if (cacheSeconds > 0 && TryGetFreshFrame(cacheSeconds, out byte[] cachedBytes, out int cachedWidth,
                out int cachedHeight, out double cachedLuma, out string cachedDevice, out string cachedDeviceId))
        {
            await File.WriteAllBytesAsync(outputPath, cachedBytes, cancellationToken);
            return new CameraCaptureOutput(
                ImagePath: Path.GetFullPath(outputPath),
                DeviceName: cachedDevice,
                DeviceId: cachedDeviceId,
                Source: $"Elvi.CamSuite 帧缓存（{cacheSeconds}s 内）",
                Width: cachedWidth,
                Height: cachedHeight,
                Bytes: cachedBytes.LongLength,
                MeanLuma: Math.Round(Math.Max(0, cachedLuma), 2),
                IsLowLight: cachedLuma >= 0 && cachedLuma < config.MinLumaThreshold);
        }

        if (config.PreferBlackBoxBridge)
        {
            CameraCaptureOutput? bridged = await TryCaptureFromBridgeAsync(outputPath, config, cancellationToken);
            if (bridged != null)
                return Remember(bridged);
        }

        try
        {
            return Remember(await CaptureNativeAsync(outputPath, config, deviceSelector, warmupMsOverride, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception nativeEx)
        {
            if (!config.PreferBlackBoxBridge)
            {
                CameraCaptureOutput? bridged = await TryCaptureFromBridgeAsync(outputPath, config, cancellationToken);
                if (bridged != null)
                    return Remember(bridged);
            }

            if (nativeEx is CameraCaptureException)
                throw;

            throw new CameraCaptureException(
                $"摄像头抓拍失败（若 Alife 黑盒正占用硬件，请确认其桥接服务 {config.BridgeUrl} 或关闭占用软件后重试）：{nativeEx.Message}",
                nativeEx);
        }
    }

    /// <summary>把刚抓到的帧记进缓存，成功与否都不影响本次返回。</summary>
    private static CameraCaptureOutput Remember(CameraCaptureOutput output)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(output.ImagePath) && File.Exists(output.ImagePath))
            {
                byte[] bytes = File.ReadAllBytes(output.ImagePath);
                if (bytes.Length > 0)
                    StoreFrame(bytes, output.Width, output.Height, output.MeanLuma, output.DeviceName, output.DeviceId);
            }
        }
        catch
        {
            // 缓存只是加速，失败直接忽略
        }

        return output;
    }

    internal static void StoreFrame(byte[] bytes, int width, int height, double luma, string deviceName, string deviceId)
    {
        lock (FrameCacheLock)
        {
            _cacheBytes = bytes;
            _cacheWidth = width;
            _cacheHeight = height;
            _cacheLuma = luma;
            _cacheDeviceName = deviceName;
            _cacheDeviceId = deviceId;
            _cacheTimestamp = Environment.TickCount64;
        }
    }

    internal static bool TryGetFreshFrame(
        int ttlSeconds,
        out byte[] bytes,
        out int width,
        out int height,
        out double luma,
        out string deviceName,
        out string deviceId) =>
        TryGetFreshFrameAt(ttlSeconds, Environment.TickCount64, out bytes, out width, out height, out luma, out deviceName, out deviceId);

    internal static bool TryGetFreshFrameAt(
        int ttlSeconds,
        long nowTicks,
        out byte[] bytes,
        out int width,
        out int height,
        out double luma,
        out string deviceName,
        out string deviceId)
    {
        bytes = [];
        width = 0;
        height = 0;
        luma = -1;
        deviceName = "";
        deviceId = "";

        lock (FrameCacheLock)
        {
            if (_cacheBytes == null || _cacheBytes.Length == 0)
                return false;
            if ((nowTicks - _cacheTimestamp) > ttlSeconds * 1000L)
                return false;

            bytes = _cacheBytes;
            width = _cacheWidth;
            height = _cacheHeight;
            luma = _cacheLuma;
            deviceName = _cacheDeviceName;
            deviceId = _cacheDeviceId;
            return true;
        }
    }

    private async Task<CameraCaptureOutput> CaptureNativeAsync(
        string outputPath,
        CamSuiteConfig config,
        string? deviceSelector,
        int? warmupMsOverride,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CameraDeviceOption> devices = await GetDevicesAsync(cancellationToken);
        string? effectiveSelector = string.IsNullOrWhiteSpace(deviceSelector) ? config.DeviceId : deviceSelector;
        CameraDeviceOption? selected = CameraDeviceSelection.ResolveSelectedDevice(devices, effectiveSelector);

        if (selected == null)
        {
            string msg = string.IsNullOrWhiteSpace(effectiveSelector)
                ? "未检测到可用摄像头设备。"
                : $"未找到匹配的摄像头设备: {effectiveSelector}";
            throw new CameraCaptureException(msg);
        }

        using MediaCapture capture = new();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = selected.Id,
            StreamingCaptureMode = StreamingCaptureMode.Video,
        });

        cancellationToken.ThrowIfCancellationRequested();

        int warmupMs = warmupMsOverride.HasValue ? Math.Clamp(warmupMsOverride.Value, 0, 5000) : config.WarmupMs;
        DateTimeOffset warmupDeadline = DateTimeOffset.Now.AddMilliseconds(warmupMs);

        byte[]? bestBytes = null;
        int bestWidth = 0;
        int bestHeight = 0;
        double bestLuma = -1;

        // 预热期：边抓边等。传感器一给出亮度达标的帧就立刻采用，不再死等满 warmupMs。
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (byte[]? bytes, int width, int height, double luma) = await GrabJpegAsync(capture, cancellationToken);
            if (bytes != null && bytes.Length > 0)
            {
                if (bestBytes == null || luma > bestLuma)
                {
                    bestBytes = bytes;
                    bestWidth = width;
                    bestHeight = height;
                    bestLuma = luma;
                }

                if (luma >= config.MinLumaThreshold)
                    break;
            }

            if (DateTimeOffset.Now >= warmupDeadline)
                break;

            int remainingMs = (int)(warmupDeadline - DateTimeOffset.Now).TotalMilliseconds;
            await Task.Delay(Math.Min(60, Math.Max(20, remainingMs)), cancellationToken);
        }

        // 预热期没拿到达标帧，按配置补拍若干次，仍取最亮的一张。
        for (int attempt = 0; attempt < config.DarkFrameRetryCount && bestLuma < config.MinLumaThreshold; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(config.DarkFrameRetryDelayMs, cancellationToken);

            (byte[]? bytes, int width, int height, double luma) = await GrabJpegAsync(capture, cancellationToken);
            if (bytes == null || bytes.Length == 0)
                continue;

            if (bestBytes == null || luma > bestLuma)
            {
                bestBytes = bytes;
                bestWidth = width;
                bestHeight = height;
                bestLuma = luma;
            }
        }

        if (bestBytes == null || bestBytes.Length == 0)
            throw new CameraCaptureException("摄像头返回了空照片数据。");

        await File.WriteAllBytesAsync(outputPath, bestBytes, cancellationToken);
        bool isLowLight = bestLuma >= 0 && bestLuma < config.MinLumaThreshold;

        return new CameraCaptureOutput(
            ImagePath: Path.GetFullPath(outputPath),
            DeviceName: selected.Name,
            DeviceId: selected.Id,
            Source: "Windows.Media.Capture",
            Width: bestWidth,
            Height: bestHeight,
            Bytes: bestBytes.LongLength,
            MeanLuma: Math.Round(Math.Max(0, bestLuma), 2),
            IsLowLight: isLowLight);
    }

    /// <summary>抓一张 JPEG 并测量亮度；空的或坏的返回 null 字节。</summary>
    private static async Task<(byte[]? Bytes, int Width, int Height, double MeanLuma)> GrabJpegAsync(
        MediaCapture capture,
        CancellationToken cancellationToken)
    {
        using InMemoryRandomAccessStream imageStream = new();
        await capture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), imageStream);
        cancellationToken.ThrowIfCancellationRequested();

        imageStream.Seek(0);
        using Stream input = imageStream.AsStreamForRead();
        using MemoryStream ms = new();
        await input.CopyToAsync(ms, cancellationToken);
        byte[] bytes = ms.ToArray();
        if (bytes.Length == 0)
            return (null, 0, 0, -1);

        var (w, h, luma) = InspectJpegMetrics(bytes);
        return (bytes, w, h, luma);
    }

    private static async Task<CameraCaptureOutput?> TryCaptureFromBridgeAsync(
        string outputPath,
        CamSuiteConfig config,
        CancellationToken cancellationToken)
    {
        // 优先 1：独立 Elvi.BlackBoxSuite (18773) 内存帧复用
        if (!string.IsNullOrWhiteSpace(config.BlackBoxHttpUrl))
        {
            try
            {
                using CancellationTokenSource bbCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                bbCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
                using HttpClient http = new() { Timeout = TimeSpan.FromMilliseconds(1600) };
                using HttpResponseMessage resp = await http.GetAsync(
                    $"{config.BlackBoxHttpUrl}/api/camera-frame?quality={config.JpegQuality}",
                    bbCts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    byte[] bbBytes = await resp.Content.ReadAsByteArrayAsync(bbCts.Token);
                    if (bbBytes.Length > 0)
                    {
                        await File.WriteAllBytesAsync(outputPath, bbBytes, bbCts.Token);
                        var (w, h, luma) = InspectJpegMetrics(bbBytes);
                        return new CameraCaptureOutput(
                            ImagePath: Path.GetFullPath(outputPath),
                            DeviceName: "BlackBox Shared Camera",
                            DeviceId: "blackbox://18773",
                            Source: "Elvi.BlackBoxSuite (18773)",
                            Width: w,
                            Height: h,
                            Bytes: bbBytes.LongLength,
                            MeanLuma: Math.Round(Math.Max(0, luma), 2),
                            IsLowLight: luma >= 0 && luma < config.MinLumaThreshold);
                    }
                }
            }
            catch { }
        }

        // 回落 2：Alife Elvi.McpBridge (18766)
        if (string.IsNullOrWhiteSpace(config.BridgeUrl) || !Uri.TryCreate(config.BridgeUrl, UriKind.Absolute, out Uri? endpoint))
            return null;

        try
        {
            using CancellationTokenSource bridgeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bridgeCts.CancelAfter(TimeSpan.FromSeconds(4));

            HttpClientTransport transport = new(new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                ConnectionTimeout = TimeSpan.FromSeconds(2)
            });

            await using McpClient client = await McpClient.CreateAsync(transport, cancellationToken: bridgeCts.Token);
            CallToolResult statusResult = await client.CallToolAsync(
                "alife_bridge_status",
                new Dictionary<string, object?>(),
                cancellationToken: bridgeCts.Token);
            string statusText = ExtractText(statusResult);
            if (statusText.Contains("当前活跃角色数: 0", StringComparison.Ordinal) ||
                statusText.Contains("BlackBoxEngine 全局单例: 未就绪", StringComparison.Ordinal))
                return null;

            CallToolResult capResult = await client.CallToolAsync(
                "camera_capture",
                new Dictionary<string, object?> { ["savePath"] = outputPath },
                cancellationToken: bridgeCts.Token);
            string capText = ExtractText(capResult);
            if (!File.Exists(outputPath))
                return null;

            byte[] bytes = await File.ReadAllBytesAsync(outputPath, bridgeCts.Token);
            if (bytes.Length == 0)
                return null;

            var (w, h, luma) = InspectJpegMetrics(bytes);
            string source = capText.Contains("BlackBoxCameraMonitor", StringComparison.Ordinal)
                ? "Elvi.McpBridge (BlackBoxCameraMonitor)"
                : "Elvi.McpBridge";

            return new CameraCaptureOutput(
                ImagePath: Path.GetFullPath(outputPath),
                DeviceName: "BlackBox Shared Camera",
                DeviceId: "bridge://blackbox",
                Source: source,
                Width: w,
                Height: h,
                Bytes: bytes.LongLength,
                MeanLuma: Math.Round(Math.Max(0, luma), 2),
                IsLowLight: luma >= 0 && luma < config.MinLumaThreshold);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractText(CallToolResult result)
    {
        if (result.Content == null)
            return "";
        return string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }

    internal static (int Width, int Height, double MeanLuma) InspectJpegMetrics(byte[] imageBytes)
    {
        try
        {
            using MemoryStream ms = new(imageBytes);
            using Bitmap bmp = new(ms);
            return (bmp.Width, bmp.Height, ComputeMeanLuma(bmp));
        }
        catch
        {
            return (0, 0, -1);
        }
    }

    internal static double ComputeMeanLuma(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0)
            return 0;

        int stepX = Math.Max(1, w / 40);
        int stepY = Math.Max(1, h / 30);
        double sum = 0;
        int count = 0;

        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                Color c = bmp.GetPixel(x, y);
                sum += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                count++;
            }
        }

        return count == 0 ? 0 : sum / count;
    }
}
