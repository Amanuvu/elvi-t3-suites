using System.Text;
using System.Text.Json;
using Elvi.Common;
using Elvi.QQSuite.Config;

namespace Elvi.QQSuite.Core;

public sealed class MemoryEntryMeta
{
    public int Level { get; set; }
    public string Name { get; set; } = "";
    public string Synopsis { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// 移植自 Alife.Function.Memory：按 L1/L2/... 分层存放 {Level}-{Name}.txt，维护简述索引并支持从 Alife 记忆库同步。
/// </summary>
public sealed class MemoryService
{
    private readonly MemoryConfig _config;
    private readonly string _rootDir;
    private readonly string _indexFilePath;
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string RootDir => _rootDir;

    public MemoryService(MemoryConfig config, string baseDir)
    {
        _config = config;
        _rootDir = ResolveRootDir(config.StorageDir, baseDir);
        _indexFilePath = Path.Combine(_rootDir, "index.json");
    }

    private static string ResolveRootDir(string configured, string baseDir)
    {
        if (Path.IsPathRooted(configured))
            return configured;

        string? elviHome = ElviLayout.FindElviHome();
        if (elviHome != null)
        {
            string role = ElviLayout.FindRole(baseDir);
            return Path.Combine(ElviLayout.ResolveCharacterDir(elviHome, baseDir, role), "Memory");
        }

        // 若运行在 bin\Release\net10.0 等子目录，优先定位到工作区根目录下的目标目录
        string? dir = baseDir;
        for (int i = 0; i < 4 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "Elvi.QQSuite.csproj")))
                return Path.GetFullPath(Path.Combine(dir, configured));
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.GetFullPath(Path.Combine(baseDir, configured));
    }

    public static (bool Ok, int Level, string Name, string Error) ParseIndex(string index)
    {
        if (string.IsNullOrWhiteSpace(index))
            return (false, 0, "", "存档索引不能为空，格式应为 level-name（如 1-命名纪念）");

        int split = index.IndexOf('-');
        if (split <= 0 || !int.TryParse(index[..split], out int level) || level < 1)
            return (false, 0, "", "无法解析存档索引中的等级信息，格式应为 正整数-名称");

        string name = SanitizeFileName(index[(split + 1)..].Trim());
        if (string.IsNullOrEmpty(name))
            return (false, 0, "", "存档索引中的名称不能为空");

        return (true, level, name, "");
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    private string GetEntryPath(int level, string name) =>
        Path.Combine(_rootDir, $"L{level}", $"{level}-{SanitizeFileName(name)}.txt");

    private Dictionary<string, MemoryEntryMeta> LoadIndexUnsafe()
    {
        if (!File.Exists(_indexFilePath))
            return new Dictionary<string, MemoryEntryMeta>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string json = File.ReadAllText(_indexFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<Dictionary<string, MemoryEntryMeta>>(json, JsonOptions)
                ?? new Dictionary<string, MemoryEntryMeta>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, MemoryEntryMeta>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveIndexUnsafe(Dictionary<string, MemoryEntryMeta> map)
    {
        Directory.CreateDirectory(_rootDir);
        File.WriteAllText(_indexFilePath, JsonSerializer.Serialize(map, JsonOptions), Encoding.UTF8);
    }

    public string Memorize(int level, string name, string synopsis, string content)
    {
        if (!_config.Enabled) return "持久记忆模块已禁用";
        if (level < 1) return "记忆等级 level 必须 >= 1";
        string safeName = SanitizeFileName((name ?? "").Trim());
        if (string.IsNullOrEmpty(safeName)) return "记忆名称 name 不能为空";
        if (string.IsNullOrWhiteSpace(content)) return "记忆内容 content 不能为空";

        string key = $"{level}-{safeName}";
        string filePath = GetEntryPath(level, safeName);

        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, content, Encoding.UTF8);

            Dictionary<string, MemoryEntryMeta> map = LoadIndexUnsafe();
            map[key] = new MemoryEntryMeta
            {
                Level = level,
                Name = safeName,
                Synopsis = (synopsis ?? "").Trim(),
                UpdatedAt = DateTime.Now
            };
            SaveIndexUnsafe(map);
        }

        return $"已写入[记忆存档({key})]";
    }

    public string Recall(string index)
    {
        if (!_config.Enabled) return "持久记忆模块已禁用";
        var parsed = ParseIndex(index);
        if (!parsed.Ok) return parsed.Error;

        string key = $"{parsed.Level}-{parsed.Name}";
        string filePath = GetEntryPath(parsed.Level, parsed.Name);
        if (!File.Exists(filePath))
            return $"未找到[记忆存档({key})]";

        string content = File.ReadAllText(filePath, Encoding.UTF8);
        return $"[记忆存档({key})]\n{content}";
    }

    public string Forget(string index)
    {
        if (!_config.Enabled) return "持久记忆模块已禁用";
        var parsed = ParseIndex(index);
        if (!parsed.Ok) return parsed.Error;

        string key = $"{parsed.Level}-{parsed.Name}";
        string filePath = GetEntryPath(parsed.Level, parsed.Name);
        bool existed = File.Exists(filePath);

        lock (_lock)
        {
            if (existed)
                File.Delete(filePath);
            Dictionary<string, MemoryEntryMeta> map = LoadIndexUnsafe();
            if (map.Remove(key))
                SaveIndexUnsafe(map);
        }

        return existed ? $"已删除[记忆存档({key})]" : $"未找到[记忆存档({key})]";
    }

    public string ListMemories(int? levelFilter = null, int maxCount = 50)
    {
        if (!_config.Enabled) return "持久记忆模块已禁用";
        maxCount = Math.Clamp(maxCount, 1, 200);

        List<(int Level, string Key, string Synopsis, DateTime UpdatedAt)> entries = CollectAllEntries(levelFilter);
        if (entries.Count == 0)
            return $"当前记忆库为空（目录: {_rootDir}）";

        StringBuilder sb = new();
        sb.AppendLine($"记忆库共 {entries.Count} 条（目录: {_rootDir}）：");
        foreach (var item in entries.Take(maxCount))
        {
            string syn = string.IsNullOrWhiteSpace(item.Synopsis) ? "(无简述)" : item.Synopsis;
            sb.AppendLine($"- [记忆存档({item.Key})] {syn}");
        }
        if (entries.Count > maxCount)
            sb.AppendLine($"...（还有 {entries.Count - maxCount} 条未列出）");
        return sb.ToString().TrimEnd();
    }

    public string Search(string query, int maxCount = 20)
    {
        if (!_config.Enabled) return "持久记忆模块已禁用";
        if (string.IsNullOrWhiteSpace(query)) return "搜索关键词 query 不能为空";
        maxCount = Math.Clamp(maxCount, 1, 100);

        List<(int Level, string Key, string Synopsis, DateTime UpdatedAt)> entries = CollectAllEntries(null);
        List<string> hits = [];
        foreach (var item in entries)
        {
            var parsed = ParseIndex(item.Key);
            if (!parsed.Ok) continue;
            string path = GetEntryPath(parsed.Level, parsed.Name);
            string body = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";

            if (item.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Synopsis.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                body.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                string preview = body.Replace("\r", " ").Replace("\n", " ").Trim();
                if (preview.Length > 100) preview = preview[..100] + "...";
                hits.Add($"- [记忆存档({item.Key})] {item.Synopsis}\n  摘要: {preview}");
                if (hits.Count >= maxCount)
                    break;
            }
        }

        return hits.Count == 0
            ? $"未检索到包含 \"{query}\" 的记忆存档"
            : $"检索到 {hits.Count} 条记忆：\n{string.Join("\n", hits)}";
    }

    public string SyncFromAlife(bool overwrite = false)
    {
        string srcRoot = _config.AlifeMemoryFallbackDir;
        if (string.IsNullOrWhiteSpace(srcRoot) || !Directory.Exists(srcRoot))
            return $"未找到 Alife 记忆目录: {srcRoot}";

        int copied = 0;
        int skipped = 0;

        lock (_lock)
        {
            Dictionary<string, MemoryEntryMeta> map = LoadIndexUnsafe();
            foreach (string levelDir in Directory.GetDirectories(srcRoot, "L*"))
            {
                string dirName = Path.GetFileName(levelDir);
                if (!int.TryParse(dirName.AsSpan(1), out int level) || level < 1)
                    continue;

                foreach (string srcFile in Directory.GetFiles(levelDir, "*.txt"))
                {
                    string fileName = Path.GetFileName(srcFile);
                    string stem = Path.GetFileNameWithoutExtension(srcFile);
                    var parsed = ParseIndex(stem);
                    string key = parsed.Ok ? $"{parsed.Level}-{parsed.Name}" : $"{level}-{SanitizeFileName(stem)}";
                    string dstFile = GetEntryPath(parsed.Ok ? parsed.Level : level, parsed.Ok ? parsed.Name : stem);

                    if (File.Exists(dstFile) && !overwrite)
                    {
                        skipped++;
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                    File.Copy(srcFile, dstFile, overwrite: true);
                    copied++;

                    if (!map.ContainsKey(key))
                    {
                        string text = File.ReadAllText(dstFile, Encoding.UTF8).Replace("\r", " ").Replace("\n", " ").Trim();
                        string autoSyn = text.Length > 60 ? text[..60] + "..." : text;
                        map[key] = new MemoryEntryMeta
                        {
                            Level = parsed.Ok ? parsed.Level : level,
                            Name = parsed.Ok ? parsed.Name : SanitizeFileName(stem),
                            Synopsis = autoSyn,
                            UpdatedAt = File.GetLastWriteTime(dstFile)
                        };
                    }
                }
            }
            SaveIndexUnsafe(map);
        }

        return $"已从 {srcRoot} 同步完成：新增/更新 {copied} 条，跳过已存在 {skipped} 条（目标目录: {_rootDir}）";
    }

    private List<(int Level, string Key, string Synopsis, DateTime UpdatedAt)> CollectAllEntries(int? levelFilter)
    {
        Dictionary<string, MemoryEntryMeta> map;
        lock (_lock)
            map = LoadIndexUnsafe();

        List<(int Level, string Key, string Synopsis, DateTime UpdatedAt)> result = [];
        if (!Directory.Exists(_rootDir))
            return result;

        foreach (string levelDir in Directory.GetDirectories(_rootDir, "L*"))
        {
            string dirName = Path.GetFileName(levelDir);
            if (!int.TryParse(dirName.AsSpan(1), out int level) || level < 1)
                continue;
            if (levelFilter.HasValue && level != levelFilter.Value)
                continue;

            foreach (string file in Directory.GetFiles(levelDir, "*.txt"))
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                var parsed = ParseIndex(stem);
                string key = parsed.Ok ? $"{parsed.Level}-{parsed.Name}" : $"{level}-{stem}";
                string synopsis = "";
                DateTime updated = File.GetLastWriteTime(file);

                if (map.TryGetValue(key, out MemoryEntryMeta? meta))
                {
                    synopsis = meta.Synopsis;
                    updated = meta.UpdatedAt;
                }
                else
                {
                    string raw = File.ReadAllText(file, Encoding.UTF8).Replace("\r", " ").Replace("\n", " ").Trim();
                    synopsis = raw.Length > 60 ? raw[..60] + "..." : raw;
                }

                result.Add((level, key, synopsis, updated));
            }
        }

        return result
            .OrderByDescending(x => x.Level)
            .ThenByDescending(x => x.UpdatedAt)
            .ToList();
    }
}
