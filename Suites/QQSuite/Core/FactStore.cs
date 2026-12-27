using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elvi.QQSuite.Core;

public sealed class FactItem
{
    public int Id { get; set; }
    public string Category { get; set; } = "其他";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string Source { get; set; } = "";
    public bool Pinned { get; set; }
    public string UpdatedAt { get; set; } = "";
    public List<string> History { get; set; } = [];
}

/// <summary>
/// 轻量结构化事实卡存储（借鉴 Mao.Retromem / Nexus.Memory 的「事实卡」精髓，零重依赖、零额外进程）：
/// 按角色持久化于 Memory\facts.json，同一 Key 幂等原地更新并自动保留最近 5 条变更历史（可回溯）。
/// </summary>
public sealed class FactStore
{
    private const int MaxHistoryPerFact = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private List<FactItem> _items = [];
    private int _nextId = 1;

    public FactStore(string memoryRootDir)
    {
        _filePath = Path.Combine(memoryRootDir, "facts.json");
        Load();
    }

    public string FilePath => _filePath;

    public (int Total, int Pinned) GetCounts()
    {
        lock (_lock)
            return (_items.Count, _items.Count(x => x.Pinned));
    }

    public string Handle(
        string action,
        int? id = null,
        string? category = null,
        string? key = null,
        string? value = null,
        string? source = null,
        bool? pinned = null,
        string? keyword = null,
        bool pinnedOnly = false)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        return act switch
        {
            "set" or "add" or "update" or "upsert" => SetFact(category, key, value, source, pinned),
            "get" or "show" => GetFact(id, key),
            "remove" or "delete" or "del" => RemoveFact(id, key),
            "digest" or "summary" => BuildDigest(pinnedOnly: true, fallbackAll: true),
            "categories" or "cats" => ListCategories(),
            "list" => ListFacts(category, keyword, pinnedOnly),
            _ => $"未知操作 action={action}，支持：list / set / get / remove / digest / categories"
        };
    }

    public string SetFact(string? category, string? key, string? value, string? source = null, bool? pinned = null)
    {
        string k = (key ?? "").Trim();
        string v = (value ?? "").Trim();
        if (string.IsNullOrEmpty(k))
            return "写入失败：key 不能为空（如「毕设课题」「面部护理」）";
        if (string.IsNullOrEmpty(v))
            return "写入失败：value 不能为空";

        string cat = string.IsNullOrWhiteSpace(category) ? "其他" : category.Trim();
        string nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        string today = DateTime.Now.ToString("yyyy-MM-dd");

        lock (_lock)
        {
            FactItem? existing = _items.FirstOrDefault(x =>
                string.Equals(x.Key, k, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                bool valueChanged = !string.Equals(existing.Value, v, StringComparison.Ordinal);
                if (valueChanged)
                {
                    existing.History.Insert(0, $"{today}: {existing.Value}");
                    if (existing.History.Count > MaxHistoryPerFact)
                        existing.History.RemoveRange(MaxHistoryPerFact, existing.History.Count - MaxHistoryPerFact);
                }
                existing.Value = v;
                if (!string.IsNullOrWhiteSpace(category))
                    existing.Category = cat;
                if (!string.IsNullOrWhiteSpace(source))
                    existing.Source = source.Trim();
                if (pinned.HasValue)
                    existing.Pinned = pinned.Value;
                existing.UpdatedAt = nowIso;
                SaveLocked();
                return $"已更新事实卡 #{existing.Id} [{existing.Category}·{existing.Key}]{(existing.Pinned ? " [置顶]" : "")}: {existing.Value}"
                       + (valueChanged ? $"（已归档旧值，当前留痕 {existing.History.Count} 条）" : "（内容未变，已刷新元数据）");
            }

            FactItem created = new()
            {
                Id = _nextId++,
                Category = cat,
                Key = k,
                Value = v,
                Source = (source ?? "").Trim(),
                Pinned = pinned ?? false,
                UpdatedAt = nowIso
            };
            _items.Add(created);
            SaveLocked();
            return $"已新建事实卡 #{created.Id} [{created.Category}·{created.Key}]{(created.Pinned ? " [置顶]" : "")}: {created.Value}";
        }
    }

    public string GetFact(int? id, string? key)
    {
        lock (_lock)
        {
            FactItem? item = FindLocked(id, key);
            if (item == null)
                return "未找到匹配的事实卡。";

            StringBuilder sb = new();
            sb.AppendLine($"=== 事实卡 #{item.Id} [{item.Category}·{item.Key}]{(item.Pinned ? " [置顶]" : "")} ===");
            sb.AppendLine($"- 当前值: {item.Value}");
            if (!string.IsNullOrWhiteSpace(item.Source))
                sb.AppendLine($"- 来源: {item.Source}");
            sb.AppendLine($"- 更新时间: {item.UpdatedAt}");
            if (item.History.Count > 0)
            {
                sb.AppendLine("- 变更留痕:");
                foreach (string h in item.History)
                    sb.AppendLine($"  * {h}");
            }
            return sb.ToString().TrimEnd();
        }
    }

    public string RemoveFact(int? id, string? key)
    {
        lock (_lock)
        {
            FactItem? item = FindLocked(id, key);
            if (item == null)
                return "未找到要删除的事实卡。";
            _items.Remove(item);
            SaveLocked();
            return $"已删除事实卡 #{item.Id} [{item.Category}·{item.Key}]";
        }
    }

    public string ListFacts(string? category = null, string? keyword = null, bool pinnedOnly = false)
    {
        lock (_lock)
        {
            IEnumerable<FactItem> q = _items;
            if (!string.IsNullOrWhiteSpace(category))
            {
                string cat = category.Trim();
                q = q.Where(x => string.Equals(x.Category, cat, StringComparison.OrdinalIgnoreCase));
            }
            if (pinnedOnly)
                q = q.Where(x => x.Pinned);
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string kw = keyword.Trim();
                q = q.Where(x =>
                    x.Key.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Value.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Category.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    x.Source.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }

            List<FactItem> list = q
                .OrderByDescending(x => x.Pinned)
                .ThenByDescending(x => x.UpdatedAt, StringComparer.Ordinal)
                .ToList();

            if (list.Count == 0)
                return _items.Count == 0 ? "事实卡库目前为空（可用 mem_fact action=set 添加）。" : "未找到符合条件的事实卡。";

            StringBuilder sb = new();
            sb.AppendLine($"=== 事实卡清单（命中 {list.Count}/{_items.Count} 条）===");
            foreach (FactItem item in list)
            {
                string pin = item.Pinned ? "★" : " ";
                sb.AppendLine($"{pin} #{item.Id} [{item.Category}·{item.Key}] {item.Value} ({item.UpdatedAt[..Math.Min(10, item.UpdatedAt.Length)]})");
            }
            return sb.ToString().TrimEnd();
        }
    }

    public string BuildCompactDigest(int maxChars = 180)
    {
        lock (_lock)
        {
            if (_items.Count == 0) return "";
            List<FactItem> list = _items.Where(x => x.Pinned).ToList();
            if (list.Count == 0) list = _items.Take(5).ToList();
            string joined = string.Join("；", list
                .OrderBy(x => x.Category, StringComparer.Ordinal)
                .ThenBy(x => x.Id)
                .Select(x => $"{x.Key}:{x.Value}"));
            return joined.Length > maxChars ? joined[..maxChars] + "…" : joined;
        }
    }

    public string BuildDigest(bool pinnedOnly = true, bool fallbackAll = true)
    {
        lock (_lock)
        {
            if (_items.Count == 0)
                return "事实卡库为空。";
            List<FactItem> list = pinnedOnly ? _items.Where(x => x.Pinned).ToList() : _items.ToList();
            if (list.Count == 0 && fallbackAll)
                list = _items.ToList();

            list = list
                .OrderBy(x => x.Category, StringComparer.Ordinal)
                .ThenBy(x => x.Id)
                .ToList();

            StringBuilder sb = new();
            sb.AppendLine($"=== 核心事实速览（{list.Count}/{_items.Count} 条）===");
            foreach (FactItem item in list)
                sb.AppendLine($"- [{item.Category}] {item.Key}: {item.Value}");
            return sb.ToString().TrimEnd();
        }
    }

    public string ListCategories()
    {
        lock (_lock)
        {
            if (_items.Count == 0)
                return "事实卡库为空。";
            var groups = _items
                .GroupBy(x => x.Category, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key}={g.Count()}");
            return $"事实卡共 {_items.Count} 条（置顶 {_items.Count(x => x.Pinned)} 条）：" + string.Join(" | ", groups);
        }
    }

    private FactItem? FindLocked(int? id, string? key)
    {
        if (id.HasValue && id.Value > 0)
        {
            FactItem? byId = _items.FirstOrDefault(x => x.Id == id.Value);
            if (byId != null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(key))
        {
            string k = key.Trim();
            FactItem? exact = _items.FirstOrDefault(x => string.Equals(x.Key, k, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            return _items.FirstOrDefault(x => x.Key.Contains(k, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            List<FactItem>? loaded = JsonSerializer.Deserialize<List<FactItem>>(json, JsonOptions);
            if (loaded != null)
            {
                _items = loaded;
                _nextId = _items.Count == 0 ? 1 : _items.Max(x => x.Id) + 1;
            }
        }
        catch
        {
            _items = [];
            _nextId = 1;
        }
    }

    private void SaveLocked()
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = _filePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(_items, JsonOptions);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
