using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Elvi.Common;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace Elvi.VisionSuite.Core;

public sealed class VisionEngine
{
    private readonly string _captureDir;
    private readonly DsVisionClient _dsVision;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    public VisionEngine(string baseDir, DsVisionClient? dsVision = null)
    {
        _captureDir = ResolveCaptureDir(baseDir);
        _dsVision = dsVision ?? new DsVisionClient(baseDir);
        Directory.CreateDirectory(_captureDir);
    }

    private static string ResolveCaptureDir(string baseDir)
    {
        if (ElviLayout.IsTempDirectory(baseDir))
            return Path.GetFullPath(Path.Combine(baseDir, "captures"));

        string? elviHome = ElviLayout.FindElviHome();
        if (elviHome != null)
            return ElviLayout.ResolveTempDir(elviHome, baseDir, "VisionCaptures");

        string? dir = baseDir;
        for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "Elvi.VisionSuite.csproj")))
                return Path.GetFullPath(Path.Combine(dir, "captures"));
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.GetFullPath(Path.Combine(baseDir, "captures"));
    }

    public string QueryWindows()
    {
        var windows = WindowCaptureHelper.EnumerateWindows()
            .Where(w => !string.IsNullOrWhiteSpace(w.Title))
            .ToList();
        var monitors = WindowCaptureHelper.EnumerateMonitors();

        StringBuilder sb = new();
        sb.AppendLine($"【显示器列表（共 {monitors.Count} 块）】");
        for (int i = 0; i < monitors.Count; i++)
            sb.AppendLine($"monitorIndex: {i} | hMonitor: {monitors[i].ToInt64()}");
        sb.AppendLine("【可见窗口列表】");
        foreach (var info in windows)
            sb.AppendLine($"hwnd: {info.Handle.ToInt64()} | {(info.IsMinimized ? "(最小化) " : "")}标题: {info.Title}");
        sb.AppendLine("hwnd: -1 | 直接截取全屏内容（可配合 monitorIndex 指定主/副屏）");
        sb.AppendLine($"【当前用户聚焦】\n{GetActiveWindowTitle()}");
        return sb.ToString().TrimEnd();
    }

    public async Task<string> CaptureAsync(
        long hwnd = -1,
        bool withOcr = true,
        int monitorIndex = 0,
        bool? withDsVision = null,
        string? prompt = null,
        CancellationToken cancellationToken = default)
    {
        if (hwnd != -1 && !WindowCaptureHelper.EnumerateWindows().Any(w => w.Handle.ToInt64() == hwnd))
            return $"hwnd {hwnd} 不存在，请先调用 vision_query_windows 查询。";

        IntPtr hMonitor = IntPtr.Zero;
        if (hwnd == -1)
        {
            var monitors = WindowCaptureHelper.EnumerateMonitors();
            if (monitors.Count == 0)
                return "未找到任何显示器";
            if (monitorIndex < 0 || monitorIndex >= monitors.Count)
                return $"monitorIndex {monitorIndex} 超出范围（当前共有 {monitors.Count} 块显示器，索引 0~{monitors.Count - 1}）";
            hMonitor = monitors[monitorIndex];
        }

        string filePath = Path.Combine(_captureDir, $"vision_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.png");
        using var bitmap = hwnd == -1
            ? await WindowCaptureHelper.CaptureFullscreenAsync(hMonitor)
            : await WindowCaptureHelper.CaptureWindowAsync(new IntPtr(hwnd));
        bitmap.Save(filePath, ImageFormat.Png);

        StringBuilder sb = new();
        sb.AppendLine($"截图已保存: {filePath}");

        bool useDs = withDsVision ?? _dsVision.IsEnabled;
        if (useDs)
        {
            DsVisionResult vision = await _dsVision.DescribeImageAsync(filePath, prompt, null, cancellationToken: cancellationToken);
            sb.AppendLine(vision.FormatReport());
        }

        if (withOcr)
        {
            string ocr = await OcrAsync(filePath);
            sb.AppendLine(string.IsNullOrWhiteSpace(ocr)
                ? "(OCR 未识别到文字)"
                : $"【OCR 文字内容】\n{ocr}");
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<string> DescribeAsync(string path, string? prompt = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return $"图片文件不存在: {path}";

        DsVisionResult vision = await _dsVision.DescribeImageAsync(Path.GetFullPath(path), prompt, null, cancellationToken: cancellationToken);
        return $"图片路径: {Path.GetFullPath(path)}\n{vision.FormatReport()}";
    }

    public async Task<string> OcrAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return $"图片文件不存在: {path}";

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

    private static string GetActiveWindowTitle()
    {
        StringBuilder buff = new(256);
        IntPtr handle = GetForegroundWindow();
        return GetWindowText(handle, buff, 256) > 0 ? buff.ToString() : "Unknown";
    }
}
