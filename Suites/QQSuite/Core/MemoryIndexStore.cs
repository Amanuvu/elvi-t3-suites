using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 记忆向量索引，字段与 Alife 的 memory_index.duckdb 表 MemoryStorage 一一对应：
/// Name / Level / Summary / Content / StartTime / EndTime / Vector。
/// 检索语义对齐 Alife 的 MemoryStorage.SearchAsync：关键词硬过滤 + 向量排序 + 命中加分 + 单层 + 时间窗 + 分页。
/// </summary>
public sealed class MemoryIndexStore
{
    public sealed class IndexEntry
    {
        public string Name { get; set; } = "";
        public int Level { get; set; }
        public string Summary { get; set; } = "";
        /// <summary>正文文件相对路径（相对记忆根目录）。</summary>
        public string Content { get; set; } = "";
        /// <summary>毫秒时间戳，与 Alife 一致。</summary>
        public long StartTime { get; set; }
        public long EndTime { get; set; }
        public float[] Vector { get; set; } = [];
    }

    public sealed class SearchRequest
    {
        /// <summary>向量排序提示词；为空则退化成按时间排序（对齐 Alife）。</summary>
        public string? Prompt { get; set; }
        /// <summary>关键词硬过滤；为空则不过滤。</summary>
        public string? Keyword { get; set; }
        /// <summary>存档层级；null 表示不限层级。</summary>
        public int? Level { get; set; }
        /// <summary>EndTime 下界（毫秒）。</summary>
        public long? MinEndTime { get; set; }
        /// <summary>StartTime 上界（毫秒）。</summary>
        public long? MaxStartTime { get; set; }
        public int Page { get; set; } = 1;
        public int Count { get; set; } = 5;
    }

    public sealed record SearchHit(IndexEntry Entry, double Score);

    public sealed record SearchPage(List<SearchHit> Hits, int Total, int DimMismatch, bool Degraded);

    private sealed class IndexFile
    {
        public string Version { get; set; } = "2";
        public int Dim { get; set; } = MemoryVectors.DefaultDim;
        public string UpdatedAt { get; set; } = "";
        public List<IndexEntry> Entries { get; set; } = [];
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly object _lock = new();
    private readonly EmbeddingService? _embedder;
    private IndexFile _index = new();

    public MemoryIndexStore(string memoryRootDir, EmbeddingService? embedder = null)
    {
        _path = Path.Combine(memoryRootDir, "memory_index.json");
        _embedder = embedder;
        Load();
    }

    public string IndexPath => _path;
    public int Count { get { lock (_lock) return _index.Entries.Count; } }
    public int Dim { get { lock (_lock) return _index.Dim; } }
    public bool NeedsRebuild { get; private set; }

    public IReadOnlyList<IndexEntry> Snapshot()
    {
        lock (_lock) return _index.Entries.ToList();
    }

    public Dictionary<int, int> CountByLevel()
    {
        lock (_lock)
        {
            Dictionary<int, int> map = new();
            foreach (IndexEntry e in _index.Entries)
                map[e.Level] = map.TryGetValue(e.Level, out int c) ? c + 1 : 1;
            return map;
        }
    }

    public void Upsert(IndexEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) return;
        lock (_lock)
        {
            if (entry.Vector.Length > 0) _index.Dim = entry.Vector.Length;
            int i = _index.Entries.FindIndex(e => e.Name == entry.Name);
            if (i >= 0) _index.Entries[i] = entry;
            else _index.Entries.Add(entry);
            _index.UpdatedAt = DateTime.Now.ToString("O");
            NeedsRebuild = false;
            SaveUnsafe();
        }
    }

    /// <summary>批量写入，只落盘一次（重建索引时避免每条都重写整份 JSON）。</summary>
    public void UpsertMany(IEnumerable<IndexEntry> entries)
    {
        List<IndexEntry> list = entries.Where(e => !string.IsNullOrWhiteSpace(e.Name)).ToList();
        if (list.Count == 0) return;
        lock (_lock)
        {
            foreach (IndexEntry entry in list)
            {
                if (entry.Vector.Length > 0) _index.Dim = entry.Vector.Length;
                int i = _index.Entries.FindIndex(e => e.Name == entry.Name);
                if (i >= 0) _index.Entries[i] = entry;
                else _index.Entries.Add(entry);
            }
            _index.UpdatedAt = DateTime.Now.ToString("O");
            NeedsRebuild = false;
            SaveUnsafe();
        }
    }

    public void Remove(string name)    {
        lock (_lock)
        {
            if (_index.Entries.RemoveAll(e => e.Name == name) > 0) SaveUnsafe();
        }
    }

    /// <summary>重建开始时清空索引并锁定新维度。</summary>
    public void ResetForRebuild(int dim)
    {
        lock (_lock)
        {
            _index = new IndexFile { Dim = dim > 0 ? dim : MemoryVectors.DefaultDim };
            NeedsRebuild = false;
            SaveUnsafe();
        }
    }

    /// <summary>
    /// 检索：关键词硬过滤圈定范围，向量在范围内排序，命中关键词额外 +1.0（与 Alife 同构）。
    /// Prompt 为空时退化为纯时间排序（EndTime 升序）。
    /// </summary>
    public SearchPage Search(SearchRequest req)
    {
        int count = Math.Clamp(req.Count, 1, 100);
        int page = req.Page < 1 ? 1 : req.Page;
        int offset = (page - 1) * count;

        string keyword = (req.Keyword ?? "").Trim();
        string prompt = (req.Prompt ?? "").Trim();

        float[] queryVector = [];
        bool degraded = false;
        if (prompt.Length > 0 && _embedder != null)
        {
            queryVector = _embedder.Embed(prompt);
            degraded = !_embedder.SidecarReady;
        }

        List<IndexEntry> filtered = [];
        int dimMismatch = 0;
        lock (_lock)
        {
            foreach (IndexEntry e in _index.Entries)
            {
                if (req.Level.HasValue && e.Level != req.Level.Value) continue;
                if (req.MinEndTime.HasValue && e.EndTime < req.MinEndTime.Value) continue;
                if (req.MaxStartTime.HasValue && e.StartTime > req.MaxStartTime.Value) continue;
                if (keyword.Length > 0 && !e.Summary.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
                if (queryVector.Length > 0 && e.Vector.Length != queryVector.Length) { dimMismatch++; continue; }
                filtered.Add(e);
            }
        }

        List<SearchHit> hits = [];
        if (queryVector.Length > 0)
        {
            foreach (IndexEntry e in filtered)
            {
                double score = MemoryVectors.Cosine(queryVector, e.Vector);
                if (keyword.Length > 0 && e.Summary.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    score += 1.0; // 与 Alife 的 Summary ILIKE 加分一致
                hits.Add(new SearchHit(e, score));
            }
            hits = hits.OrderByDescending(h => h.Score).ToList();
        }
        else
        {
            hits = filtered.OrderBy(h => h.EndTime).Select(h => new SearchHit(h, 0)).ToList();
        }

        List<SearchHit> pageHits = hits.Skip(offset).Take(count).ToList();
        return new SearchPage(pageHits, hits.Count, dimMismatch, degraded);
    }

    /// <summary>摘出含关键词的行，一行都没命中就退回前 3 行（与 Alife 的 HighlightKeyword 一致）。</summary>
    public static string HighlightKeyword(string text, string keyword)
    {
        string[] lines = (text ?? "").Replace("\r", "").Split('\n');
        if (string.IsNullOrWhiteSpace(keyword)) return string.Join("\n", lines.Take(3));
        List<string> matched = lines.Where(l => l.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        return matched.Count > 0
            ? string.Join("\n", matched)
            : $"…（未显示含“{keyword}”的匹配行）…\n" + string.Join("\n", lines.Take(3));
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            IndexFile? loaded = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(_path, Encoding.UTF8), JsonOptions);
            if (loaded != null && loaded.Entries != null)
                _index = loaded;
        }
        catch
        {
            _index = new IndexFile();
        }
    }

    private void SaveUnsafe()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_index, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // 索引写盘失败不影响主流程，下轮会重试
        }
    }
}
