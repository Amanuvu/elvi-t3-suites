using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elvi.Common;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using Size = OpenCvSharp.Size;

namespace Elvi.BlackBoxSuite.Core;

public sealed class FaceTemplateItem
{
    public string Source { get; set; } = "";
    public string AddedAt { get; set; } = "";
    public float[] Vector { get; set; } = [];
}

public sealed class OwnerFaceStore
{
    public string OwnerName { get; set; } = "Owner";
    public double Threshold { get; set; } = 0.42;
    public string UpdatedAt { get; set; } = "";
    public List<FaceTemplateItem> Templates { get; set; } = [];
    public float[] MeanVector { get; set; } = [];
}

public sealed record FaceVerifyResult(
    bool ModelAvailable,
    bool HasTemplates,
    bool HasFace,
    int FaceCount,
    bool IsOwner,
    double Score,
    double MeanScore,
    string BestTemplate,
    double ElapsedMs,
    string? Error = null);

/// <summary>
/// 本地 YuNet + SFace（OpenCV Zoo ONNX）人脸特征比对器。
/// 线程安全、懒加载、零云端费用；缺模型或无模板时优雅降级返回 ModelAvailable/HasTemplates=false。
/// </summary>
public sealed class BlackBoxFaceRecognizer : IDisposable
{
    private readonly string _storageDir;
    private readonly string _templatePath;
    private readonly object _lock = new();

    private FaceDetectorYN? _detector;
    private Net? _sfaceNet;
    private static readonly Point2f[] SFaceRefPoints =
    [
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f)
    ];
    private bool _initAttempted;
    private string? _initError;
    private OwnerFaceStore? _store;
    private DateTime _storeMtimeUtc = DateTime.MinValue;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public BlackBoxFaceRecognizer(string storageDir)
    {
        _storageDir = storageDir;
        _templatePath = Path.Combine(storageDir, "owner_face_templates.json");
    }

    public string TemplatePath => _templatePath;

    public static string? LocateYuNetModel()
    {
        string? elviHome = ElviLayout.FindElviHome();
        string[] candidates =
        [
            ElviLayout.ResolveRuntimePath(elviHome, "YuNet", "face_detection_yunet_2023mar.onnx") ?? "",
            Path.Combine(AppContext.BaseDirectory, "models", "face_detection_yunet_2023mar.onnx")
        ];
        return candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }

    public static string? LocateSFaceModel()
    {
        string? elviHome = ElviLayout.FindElviHome();
        string[] candidates =
        [
            ElviLayout.ResolveRuntimePath(elviHome, "SFace", "face_recognition_sface_2021dec.onnx") ?? "",
            Path.Combine(AppContext.BaseDirectory, "models", "face_recognition_sface_2021dec.onnx")
        ];
        return candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }

    private bool EnsureInitializedUnsafe(out string? error)
    {
        if (_detector != null && _sfaceNet != null)
        {
            error = null;
            return true;
        }
        if (_initAttempted)
        {
            error = _initError ?? "SFace 模型未就绪";
            return false;
        }

        _initAttempted = true;
        string? yunet = LocateYuNetModel();
        string? sface = LocateSFaceModel();
        if (string.IsNullOrEmpty(yunet))
        {
            _initError = "未找到 YuNet 模型 face_detection_yunet_2023mar.onnx";
            error = _initError;
            return false;
        }
        if (string.IsNullOrEmpty(sface))
        {
            _initError = "未找到 SFace 模型 face_recognition_sface_2021dec.onnx";
            error = _initError;
            return false;
        }

        try
        {
            _detector = FaceDetectorYN.Create(yunet, "", new Size(640, 480), 0.6f, 0.3f, 5000);
            _sfaceNet = CvDnn.ReadNetFromOnnx(sface);
            if (_sfaceNet == null || _sfaceNet.Empty())
                throw new InvalidOperationException("ONNX 网络加载为空");
            _initError = null;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            _initError = $"初始化 YuNet/SFace 失败: {ex.Message}";
            _detector?.Dispose();
            _sfaceNet?.Dispose();
            _detector = null;
            _sfaceNet = null;
            error = _initError;
            return false;
        }
    }

    private OwnerFaceStore? LoadStoreUnsafe()
    {
        if (!File.Exists(_templatePath))
        {
            _store = null;
            _storeMtimeUtc = DateTime.MinValue;
            return null;
        }
        DateTime mtime = File.GetLastWriteTimeUtc(_templatePath);
        if (_store != null && mtime == _storeMtimeUtc)
            return _store;

        try
        {
            OwnerFaceStore? loaded = JsonSerializer.Deserialize<OwnerFaceStore>(File.ReadAllText(_templatePath, Encoding.UTF8), JsonOpts);
            if (loaded != null && loaded.Templates.Count > 0)
            {
                if (loaded.MeanVector.Length == 0)
                    loaded.MeanVector = ComputeNormalizedMean(loaded.Templates.Select(t => t.Vector));
                _store = loaded;
                _storeMtimeUtc = mtime;
                return _store;
            }
        }
        catch
        {
        }
        _store = null;
        _storeMtimeUtc = mtime;
        return null;
    }

    public int GetTemplateCount()
    {
        lock (_lock)
        {
            return LoadStoreUnsafe()?.Templates.Count ?? 0;
        }
    }

    public FaceVerifyResult VerifyFile(string imagePath, double threshold = 0.42)
    {
        Stopwatch sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return new FaceVerifyResult(false, false, false, 0, false, 0, 0, "", 0, $"图片不存在: {imagePath}");

        using Mat? img = Cv2.ImRead(imagePath, ImreadModes.Color);
        if (img == null || img.Empty())
            return new FaceVerifyResult(false, false, false, 0, false, 0, 0, "", sw.Elapsed.TotalMilliseconds, "读取图片失败");

        return VerifyMat(img, threshold);
    }

    public FaceVerifyResult VerifyMat(Mat bgrFrame, double threshold = 0.42)
    {
        Stopwatch sw = Stopwatch.StartNew();
        if (bgrFrame == null || bgrFrame.Empty())
            return new FaceVerifyResult(false, false, false, 0, false, 0, 0, "", 0, "空图像帧");

        lock (_lock)
        {
            if (!EnsureInitializedUnsafe(out string? initErr))
                return new FaceVerifyResult(false, false, false, 0, false, 0, 0, "", sw.Elapsed.TotalMilliseconds, initErr);

            OwnerFaceStore? store = LoadStoreUnsafe();
            if (store == null || store.Templates.Count == 0)
                return new FaceVerifyResult(true, false, false, 0, false, 0, 0, "", sw.Elapsed.TotalMilliseconds, "尚未录入本人人脸特征模板");

            double effectiveThresh = threshold > 0 ? threshold : store.Threshold;
            (bool ok, int faceCount, float[]? vec, string? err) = ExtractFeatureUnsafe(bgrFrame);
            if (!ok)
                return new FaceVerifyResult(true, true, false, faceCount, false, 0, 0, "", sw.Elapsed.TotalMilliseconds, err);
            if (vec == null || vec.Length == 0)
                return new FaceVerifyResult(true, true, false, 0, false, 0, 0, "", sw.Elapsed.TotalMilliseconds);

            double bestScore = -1.0;
            string bestName = "";
            foreach (FaceTemplateItem t in store.Templates)
            {
                double sim = ComputeCosine(vec, t.Vector);
                if (sim > bestScore)
                {
                    bestScore = sim;
                    bestName = t.Source;
                }
            }
            double meanScore = store.MeanVector.Length == vec.Length ? ComputeCosine(vec, store.MeanVector) : bestScore;
            double finalScore = Math.Max(bestScore, meanScore);
            bool isOwner = finalScore >= effectiveThresh;

            sw.Stop();
            return new FaceVerifyResult(true, true, true, faceCount, isOwner, finalScore, meanScore, bestName, sw.Elapsed.TotalMilliseconds);
        }
    }

    public bool EnrollFromFiles(IEnumerable<string> imagePaths, bool reset, double threshold, out string summary)
    {
        StringBuilder sb = new();
        lock (_lock)
        {
            if (!EnsureInitializedUnsafe(out string? initErr))
            {
                summary = $"录入失败：{initErr}";
                return false;
            }

            OwnerFaceStore store = (!reset ? LoadStoreUnsafe() : null) ?? new OwnerFaceStore
            {
                OwnerName = "Owner",
                Threshold = threshold > 0 ? threshold : 0.42
            };
            if (threshold > 0)
                store.Threshold = threshold;

            int added = 0;
            foreach (string raw in imagePaths)
            {
                string path = raw.Trim();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    sb.AppendLine($"- [跳过] 不存在: {path}");
                    continue;
                }

                using Mat? img = Cv2.ImRead(path, ImreadModes.Color);
                if (img == null || img.Empty())
                {
                    sb.AppendLine($"- [跳过] 读取失败: {path}");
                    continue;
                }

                (bool ok, int faceCount, float[]? vec, string? err) = ExtractFeatureUnsafe(img);
                if (!ok || vec == null)
                {
                    sb.AppendLine($"- [跳过] 未检测到人脸({faceCount}): {Path.GetFileName(path)} {(err ?? "")}");
                    continue;
                }

                string label = Path.GetFileName(path);
                store.Templates.RemoveAll(t => string.Equals(t.Source, label, StringComparison.OrdinalIgnoreCase));
                store.Templates.Add(new FaceTemplateItem
                {
                    Source = label,
                    AddedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Vector = vec
                });
                added++;
                sb.AppendLine($"- [录入] {label} (dim={vec.Length}, faces={faceCount})");
            }

            if (store.Templates.Count == 0)
            {
                summary = "录入失败：没有任何有效人脸特征\n" + sb.ToString().TrimEnd();
                return false;
            }

            store.MeanVector = ComputeNormalizedMean(store.Templates.Select(t => t.Vector));
            store.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            Directory.CreateDirectory(_storageDir);
            File.WriteAllText(_templatePath, JsonSerializer.Serialize(store, JsonOpts), new UTF8Encoding(false));
            _store = store;
            _storeMtimeUtc = File.GetLastWriteTimeUtc(_templatePath);

            sb.Insert(0, $"特征库已更新（本次录入 {added} 张，总模板 {store.Templates.Count} 张，阈值 {store.Threshold:F2}）\n- 文件: {_templatePath}\n");
            summary = sb.ToString().TrimEnd();
            return added > 0;
        }
    }

    public string ResetTemplates()
    {
        lock (_lock)
        {
            _store = null;
            _storeMtimeUtc = DateTime.MinValue;
            if (File.Exists(_templatePath))
            {
                File.Delete(_templatePath);
                return $"已清空人脸特征库: {_templatePath}";
            }
            return "人脸特征库本就为空";
        }
    }

    private (bool Ok, int FaceCount, float[]? Feature, string? Error) ExtractFeatureUnsafe(Mat bgrFrame)
    {
        try
        {
            using Mat resized = new();
            if (bgrFrame.Width == 640 && bgrFrame.Height == 480)
                bgrFrame.CopyTo(resized);
            else
                Cv2.Resize(bgrFrame, resized, new Size(640, 480));

            using Mat faces = new();
            _detector!.Detect(resized, faces);
            if (faces.Rows <= 0)
                return (true, 0, null, null);

            int bestRow = SelectLargestFaceRow(faces);
            using Mat aligned = AlignFace112(resized, faces, bestRow);
            using Mat blob = CvDnn.BlobFromImage(aligned, 1.0, new Size(112, 112), new Scalar(0, 0, 0), swapRB: false, crop: false);
            _sfaceNet!.SetInput(blob);
            using Mat feature = _sfaceNet.Forward();
            int featCols = feature.Cols;
            if (feature.Empty() || featCols <= 0)
                return (false, faces.Rows, null, "SFace 特征提取为空");

            float[] vec = new float[featCols];
            double normSq = 0;
            for (int i = 0; i < featCols; i++)
            {
                float v = feature.At<float>(0, i);
                vec[i] = v;
                normSq += v * v;
            }
            double norm = Math.Sqrt(normSq);
            if (norm > 1e-8)
            {
                for (int i = 0; i < vec.Length; i++)
                    vec[i] = (float)(vec[i] / norm);
            }
            return (true, faces.Rows, vec, null);
        }
        catch (Exception ex)
        {
            return (false, 0, null, ex.Message);
        }
    }

    public static int SelectLargestFaceRow(Mat faces)
    {
        int best = 0;
        float bestArea = -1;
        int rows = faces.Rows;
        for (int r = 0; r < rows; r++)
        {
            float w = faces.At<float>(r, 2);
            float h = faces.At<float>(r, 3);
            float score = faces.At<float>(r, 14);
            float weighted = w * h * Math.Max(0.1f, score);
            if (weighted > bestArea)
            {
                bestArea = weighted;
                best = r;
            }
        }
        return best;
    }

    public static double ComputeCosine(float[] a, float[] b)
    {
        if (a.Length == 0 || a.Length != b.Length)
            return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        double denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom > 1e-12 ? dot / denom : 0;
    }

    public static float[] ComputeNormalizedMean(IEnumerable<float[]> vectors)
    {
        List<float[]> list = vectors.Where(v => v.Length > 0).ToList();
        if (list.Count == 0)
            return [];
        int dim = list[0].Length;
        float[] mean = new float[dim];
        foreach (float[] v in list)
        {
            if (v.Length != dim) continue;
            for (int i = 0; i < dim; i++)
                mean[i] += v[i];
        }
        double normSq = 0;
        for (int i = 0; i < dim; i++)
        {
            mean[i] /= list.Count;
            normSq += mean[i] * mean[i];
        }
        double norm = Math.Sqrt(normSq);
        if (norm > 1e-8)
        {
            for (int i = 0; i < dim; i++)
                mean[i] = (float)(mean[i] / norm);
        }
        return mean;
    }

    private static Mat AlignFace112(Mat bgr640x480, Mat faces, int row)
    {
        Point2f[] srcPts =
        [
            new(faces.At<float>(row, 4), faces.At<float>(row, 5)),
            new(faces.At<float>(row, 6), faces.At<float>(row, 7)),
            new(faces.At<float>(row, 8), faces.At<float>(row, 9)),
            new(faces.At<float>(row, 10), faces.At<float>(row, 11)),
            new(faces.At<float>(row, 12), faces.At<float>(row, 13))
        ];

        using Mat? m = Cv2.EstimateAffinePartial2D(
            InputArray.Create(srcPts),
            InputArray.Create(SFaceRefPoints));

        Mat aligned = new();
        if (m != null && !m.Empty())
        {
            Cv2.WarpAffine(bgr640x480, aligned, m, new Size(112, 112), InterpolationFlags.Linear, BorderTypes.Constant);
            return aligned;
        }

        // 兜底：按 YuNet 检测框裁剪并缩放到 112x112
        int x = Math.Clamp((int)faces.At<float>(row, 0), 0, Math.Max(0, bgr640x480.Width - 1));
        int y = Math.Clamp((int)faces.At<float>(row, 1), 0, Math.Max(0, bgr640x480.Height - 1));
        int w = Math.Clamp((int)faces.At<float>(row, 2), 1, bgr640x480.Width - x);
        int h = Math.Clamp((int)faces.At<float>(row, 3), 1, bgr640x480.Height - y);
        using Mat crop = new(bgr640x480, new Rect(x, y, w, h));
        Cv2.Resize(crop, aligned, new Size(112, 112));
        return aligned;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _detector?.Dispose();
            _sfaceNet?.Dispose();
            _detector = null;
            _sfaceNet = null;
        }
    }
}
