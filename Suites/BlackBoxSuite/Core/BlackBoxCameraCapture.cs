using OpenCvSharp;

namespace Elvi.BlackBoxSuite.Core;

/// <summary>
/// 黑盒摄像头抓拍。设备由黑盒独占：
/// - 常驻在座感知（EnableCameraSense）开着时直接复用 BlackBoxCameraMonitor 的最新帧，零设备冲突；
/// - 没开时按需短暂打开 VideoCapture 抓一帧就释放，行为对齐 Alife 的 OneShot 抓拍。
/// 暗帧（亮度低于阈值）会自动延时补拍，保留最亮的一张。
/// </summary>
public sealed record CameraCaptureInfo(
    string Path,
    DateTime At,
    int Width,
    int Height,
    long Bytes,
    double MeanLuma,
    string Source,
    string Foreground,
    int Attempts);

public static class BlackBoxCameraCapture
{
    private static readonly object DeviceLock = new();
    private static long _lastCaptureMs;

    public static bool IsLiveFrameFresh(int maxAgeMs = 3000)
    {
        if (!BlackBoxCameraMonitor.IsFrameAvailable) return false;
        long stamp = BlackBoxCameraMonitor.LatestFrameTimestamp;
        if (stamp <= 0) return false;
        return Environment.TickCount64 - stamp <= maxAgeMs;
    }

    /// <summary>
    /// 抓一张照片落盘。成功返回信息，失败返回 null 并给出原因。
    /// </summary>
    public static CameraCaptureInfo? Capture(
        BlackBoxConfig config,
        string storageDir,
        string foreground,
        out string? error)
    {
        error = null;
        int quality = Math.Clamp(config.CameraCaptureJpegQuality, 50, 100);
        double minLuma = config.CameraCaptureMinLuma <= 0 ? 10 : config.CameraCaptureMinLuma;
        int retries = Math.Clamp(config.CameraCaptureRetryCount, 0, 5);
        int delayMs = Math.Clamp(config.CameraCaptureRetryDelayMs, 100, 2000);

        string dir = Path.Combine(storageDir, "Camera", DateTime.Now.ToString("yyyyMMdd"));
        string fileName = $"camera_{DateTime.Now:yyyyMMdd_HHmmss_fff}.jpg";
        string path = Path.Combine(dir, fileName);

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            error = "创建相机目录失败：" + ex.Message;
            return null;
        }

        // 1. 优先复用常驻感知的最新帧，避免和 YuNet 监测抢设备
        if (IsLiveFrameFresh())
        {
            try
            {
                if (BlackBoxCameraMonitor.SaveLatestFrame(path, quality))
                {
                    BlackBoxCameraMonitor.TryGetLatestFrameSize(out int lw, out int lh);
                    CameraCaptureInfo? live = BuildInfo(path, "live-buffer", foreground, 1, knownLuma: -1, knownWidth: lw, knownHeight: lh);
                    if (live != null) return live;
                }
            }
            catch { }
        }

        // 2. 按需开设备抓拍，暗帧补拍
        lock (DeviceLock)
        {
            if (Environment.TickCount64 - _lastCaptureMs < 400)
                Thread.Sleep(400); // 连拍时给设备一点喘息
            _lastCaptureMs = Environment.TickCount64;

            byte[]? best = null;
            double bestLuma = -1;
            int attempt = 0;

            for (int i = 0; i <= retries; i++)
            {
                attempt = i + 1;
                byte[]? jpeg = GrabOnce(config, quality, minLuma, out double luma, out string? grabError);
                if (jpeg == null)
                {
                    error = grabError;
                    if (i < retries) Thread.Sleep(delayMs);
                    continue;
                }
                if (luma > bestLuma)
                {
                    best = jpeg;
                    bestLuma = luma;
                }
                if (luma >= minLuma) break;
                if (i < retries) Thread.Sleep(delayMs);
            }

            if (best == null || best.Length == 0)
            {
                error ??= "摄像头没有返回画面";
                return null;
            }

            try
            {
                File.WriteAllBytes(path, best);
            }
            catch (Exception ex)
            {
                error = "写入照片失败：" + ex.Message;
                return null;
            }

            return BuildInfo(path, "on-demand", foreground, attempt, knownLuma: bestLuma);
        }
    }

    private static byte[]? GrabOnce(BlackBoxConfig config, int quality, double minLuma, out double luma, out string? error)
    {
        luma = 0;
        error = null;
        VideoCapture? cap = null;
        try
        {
            int deviceIndex = Math.Max(0, config.CameraDeviceIndex);
            try { cap = new VideoCapture(deviceIndex, VideoCaptureAPIs.MSMF); } catch { cap = null; }
            if (cap == null || !cap.IsOpened())
            {
                try { cap?.Dispose(); } catch { }
                try { cap = new VideoCapture(deviceIndex, VideoCaptureAPIs.ANY); } catch { cap = null; }
            }
            if (cap == null || !cap.IsOpened())
            {
                error = $"打不开摄像头设备 {deviceIndex}（可能被占用或没有权限）";
                return null;
            }

            try
            {
                cap.Set(VideoCaptureProperties.FrameWidth, 640);
                cap.Set(VideoCaptureProperties.FrameHeight, 480);
            }
            catch { }

            using Mat frame = new();
            // 冷启动预热：连读若干帧，直到亮度够或者次数用完
            for (int warm = 0; warm < 20; warm++)
            {
                if (!cap.Read(frame) || frame.Empty())
                {
                    Thread.Sleep(120);
                    continue;
                }
                using Mat gray = new();
                Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
                luma = Cv2.Mean(gray).Val0;
                if (luma >= minLuma) break;
                Thread.Sleep(120);
            }

            if (frame.Empty())
            {
                error = "摄像头已打开但读不到画面";
                return null;
            }

            using Mat grayFinal = new();
            Cv2.CvtColor(frame, grayFinal, ColorConversionCodes.BGR2GRAY);
            luma = Cv2.Mean(grayFinal).Val0;

            int[] parameters = [ (int)ImwriteFlags.JpegQuality, quality ];
            Cv2.ImEncode(".jpg", frame, out byte[] buffer, parameters);
            return buffer.Length == 0 ? null : buffer;
        }
        catch (Exception ex)
        {
            error = "抓拍异常：" + ex.Message;
            return null;
        }
        finally
        {
            try { cap?.Release(); } catch { }
            try { cap?.Dispose(); } catch { }
        }
    }

    private static CameraCaptureInfo? BuildInfo(
        string path,
        string source,
        string foreground,
        int attempts,
        double? knownLuma = null,
        int knownWidth = 0,
        int knownHeight = 0)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists || info.Length == 0) return null;

            int width = knownWidth, height = knownHeight;
            double luma = knownLuma ?? -1;

            // live-buffer 复用帧存图时跳过二次解码与灰度亮度计算；仅在未知尺寸且非 live-buffer 时才解码读取尺寸
            if (width <= 0 || height <= 0)
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    using Mat mat = Cv2.ImDecode(bytes, ImreadModes.Color);
                    if (!mat.Empty())
                    {
                        width = mat.Width;
                        height = mat.Height;
                    }
                }
                catch { }
            }

            return new CameraCaptureInfo(
                path, DateTime.Now, width, height, info.Length,
                luma >= 0 ? Math.Round(luma, 2) : -1, source, foreground ?? "", attempts);
        }
        catch
        {
            return null;
        }
    }
}
