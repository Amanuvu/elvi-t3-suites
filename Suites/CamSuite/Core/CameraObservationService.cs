using System.Text;
using System.Text.RegularExpressions;
using Elvi.CamSuite.Config;
using Elvi.Common;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace Elvi.CamSuite.Core;

public sealed class CameraObservationService
{
    private readonly ICameraCapture _camera;
    private readonly ICameraDeviceProvider _deviceProvider;
    private readonly CamSuiteConfig _config;
    private readonly string _configPath;
    private readonly string _captureDir;
    private readonly DsVisionClient _dsVision;
    private readonly object _configLock = new();

    public CameraObservationService(
        ICameraCapture camera,
        ICameraDeviceProvider deviceProvider,
        CamSuiteConfig config,
        string configPath,
        string baseDir,
        DsVisionClient? dsVision = null)
    {
        _camera = camera;
        _deviceProvider = deviceProvider;
        _config = config;
        _configPath = configPath;
        _captureDir = ResolveCaptureDir(baseDir);
        _dsVision = dsVision ?? new DsVisionClient(baseDir);
        Directory.CreateDirectory(_captureDir);
    }

    public CamSuiteConfig GetConfigSnapshot()
    {
        lock (_configLock)
        {
            return new CamSuiteConfig
            {
                DeviceId = _config.DeviceId,
                ReplyLength = _config.ReplyLength,
                DefaultPrompt = _config.DefaultPrompt,
                WarmupMs = _config.WarmupMs,
                DarkFrameRetryCount = _config.DarkFrameRetryCount,
                DarkFrameRetryDelayMs = _config.DarkFrameRetryDelayMs,
                MinLumaThreshold = _config.MinLumaThreshold,
                JpegQuality = _config.JpegQuality,
                MaxRetainedCaptures = _config.MaxRetainedCaptures,
                PreferBlackBoxBridge = _config.PreferBlackBoxBridge,
                BlackBoxHttpUrl = _config.BlackBoxHttpUrl,
                BridgeUrl = _config.BridgeUrl,
                ListenHost = _config.ListenHost,
                HttpPort = _config.HttpPort
            };
        }
    }

    public CamSuiteConfig UpdateConfig(
        string? deviceId = null,
        bool clearDeviceId = false,
        string? defaultPrompt = null,
        int? replyLength = null,
        int? warmupMs = null,
        double? minLumaThreshold = null,
        int? maxRetainedCaptures = null,
        bool? preferBlackBoxBridge = null)
    {
        lock (_configLock)
        {
            if (clearDeviceId) _config.DeviceId = null;
            else if (deviceId != null) _config.DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();

            if (!string.IsNullOrWhiteSpace(defaultPrompt)) _config.DefaultPrompt = defaultPrompt.Trim();
            if (replyLength.HasValue) _config.ReplyLength = replyLength.Value;
            if (warmupMs.HasValue) _config.WarmupMs = warmupMs.Value;
            if (minLumaThreshold.HasValue) _config.MinLumaThreshold = minLumaThreshold.Value;
            if (maxRetainedCaptures.HasValue) _config.MaxRetainedCaptures = maxRetainedCaptures.Value;
            if (preferBlackBoxBridge.HasValue) _config.PreferBlackBoxBridge = preferBlackBoxBridge.Value;

            _config.Save(_configPath);
            return GetConfigSnapshot();
        }
    }

    public async Task<string> ListDevicesReportAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<CameraDeviceOption> devices = await _deviceProvider.GetDevicesAsync(cancellationToken);
        CamSuiteConfig cfg = GetConfigSnapshot();
        CameraDeviceOption? selected = CameraDeviceSelection.ResolveSelectedDevice(devices, cfg.DeviceId);

        StringBuilder sb = new();
        sb.AppendLine($"=== 摄像头设备列表（共 {devices.Count} 台）===");
        if (devices.Count == 0)
        {
            sb.AppendLine("- 未检测到物理摄像头设备（若黑盒桥接在线，拍照时将自动尝试桥接取帧）");
        }
        else
        {
            for (int i = 0; i < devices.Count; i++)
            {
                CameraDeviceOption d = devices[i];
                bool isSel = selected != null && selected.Id == d.Id;
                sb.AppendLine($"[{i}] {d.Name}{(isSel ? "  <-- 当前默认" : "")}");
                sb.AppendLine($"    DeviceId: {d.Id}");
            }
        }
        sb.AppendLine($"- 配置路径: {_configPath}");
        sb.AppendLine($"- 默认预热: {cfg.WarmupMs}ms | 暗帧阈值: {cfg.MinLumaThreshold} | 黑盒优先: {cfg.PreferBlackBoxBridge} | 保留张数: {cfg.MaxRetainedCaptures}");
        return sb.ToString().TrimEnd();
    }

    public async Task<CameraObservationResult> ObserveAsync(
        string? prompt = null,
        int? replyLength = null,
        string? deviceSelector = null,
        string? savePath = null,
        bool withOcr = false,
        int? warmupMs = null,
        bool? withDsVision = null,
        CancellationToken cancellationToken = default)
    {
        CamSuiteConfig cfg = GetConfigSnapshot();
        int effectiveReplyLength = replyLength ?? cfg.ReplyLength;
        if (effectiveReplyLength <= 0)
            throw new CameraCaptureException("视觉分析结果长度必须大于 0。");

        string effectivePrompt = string.IsNullOrWhiteSpace(prompt)
            ? cfg.DefaultPrompt
            : prompt.Trim();

        bool isAutoPath = string.IsNullOrWhiteSpace(savePath);
        string outputPath = isAutoPath
            ? Path.Combine(_captureDir, $"camera_capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.jpg")
            : Path.GetFullPath(savePath!.Trim());

        CameraCaptureOutput capture = await _camera.CaptureAsync(
            outputPath,
            cfg,
            deviceSelector,
            warmupMs,
            cancellationToken);

        FileInfo info = new(capture.ImagePath);
        if (!info.Exists || info.Length == 0)
            throw new CameraCaptureException("摄像头没有生成有效的照片文件。");

        if (isAutoPath)
            PruneOldCaptures(_captureDir, cfg.MaxRetainedCaptures);

        string? ocrText = withOcr ? await RunOcrAsync(capture.ImagePath) : null;
        bool useDs = withDsVision ?? _dsVision.IsEnabled;
        DsVisionResult? vision = null;
        if (useDs)
        {
            DsVisionConfig dsCfg = _dsVision.GetConfig();
            vision = await _dsVision.DescribeImageAsync(
                capture.ImagePath,
                effectivePrompt,
                effectiveReplyLength,
                maxDimensionOverride: dsCfg.CameraMaxDimension,
                jpegQualityOverride: dsCfg.CameraJpegQuality,
                cancellationToken: cancellationToken);
        }
        return new CameraObservationResult(capture, effectivePrompt, effectiveReplyLength, ocrText, vision);
    }

    public static string FormatObservationReport(CameraObservationResult result)
    {
        CameraCaptureOutput c = result.Capture;
        StringBuilder sb = new();
        sb.AppendLine($"摄像头抓拍成功: {c.ImagePath}");
        sb.AppendLine($"- 设备: {c.DeviceName} | 来源: {c.Source}");
        sb.AppendLine($"- 分辨率: {(c.Width > 0 ? $"{c.Width}x{c.Height}" : "未知")} | 大小: {c.Bytes} bytes | 平均亮度: {c.MeanLuma}");
        if (c.IsLowLight)
            sb.AppendLine("- [告警] 画面平均亮度极低（可能处于暗环境、冷曝光不足或镜头被物理遮挡），切勿臆测画面内容。");
        sb.AppendLine($"- 观察聚焦提示 (建议 {result.EffectiveReplyLength} 字内): {result.EffectivePrompt}");
        if (result.Vision != null)
        {
            sb.AppendLine(result.Vision.FormatReport());
            if (result.Vision.Ok)
                sb.AppendLine("- 以上描述已由 DS 无思考识图生成（如需核对原图细节或发图，再用 read_file / q_image 读取上述路径）。");
        }
        else
        {
            sb.AppendLine("- 请直接用 read_file 读取上述图片路径进行多模态视觉观察（必要时可用 q_image 发送）。");
        }
        if (result.OcrText != null)
        {
            sb.AppendLine(string.IsNullOrWhiteSpace(result.OcrText)
                ? "【OCR 文字识别】\n(未识别到文字)"
                : $"【OCR 文字识别】\n{result.OcrText}");
        }
        return sb.ToString().TrimEnd();
    }

    internal static void PruneOldCaptures(string captureDir, int maxRetained)
    {
        if (maxRetained <= 0 || !Directory.Exists(captureDir))
            return;
        try
        {
            List<FileInfo> files = new DirectoryInfo(captureDir)
                .GetFiles("camera_capture_*.jpg", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.CreationTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();

            for (int i = maxRetained; i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch
        {
        }
    }

    private static string ResolveCaptureDir(string baseDir)
    {
        if (ElviLayout.IsTempDirectory(baseDir))
            return Path.GetFullPath(Path.Combine(baseDir, "captures"));

        string? elviHome = ElviLayout.FindElviHome();
        if (elviHome != null)
            return ElviLayout.ResolveTempDir(elviHome, baseDir, "CamCaptures");

        string? dir = baseDir;
        for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "Elvi.CamSuite.csproj")) ||
                File.Exists(Path.Combine(dir, "config.json")))
                return Path.GetFullPath(Path.Combine(dir, "captures"));
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.GetFullPath(Path.Combine(baseDir, "captures"));
    }

    private static async Task<string> RunOcrAsync(string path)
    {
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);

            BitmapTransform transform = new()
            {
                ScaledWidth = decoder.PixelWidth * 2,
                ScaledHeight = decoder.PixelHeight * 2,
                InterpolationMode = BitmapInterpolationMode.Cubic
            };
            using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
                decoder.BitmapPixelFormat,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb);

            OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
                return "OCR 引擎初始化失败";

            OcrResult result = await engine.RecognizeAsync(bitmap);
            string text = string.Join("\n", result.Lines.Select(line => line.Text));
            return Regex.Replace(text, @"(?<=[\u4e00-\u9fa5])\s+(?=[\u4e00-\u9fa5])", "");
        }
        catch (Exception ex)
        {
            return $"OCR 识别出错: {ex.Message}";
        }
    }
}
