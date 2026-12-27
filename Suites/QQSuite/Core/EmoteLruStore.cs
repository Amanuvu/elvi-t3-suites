using System.Text.Json;

namespace Elvi.QQSuite.Core;

public sealed class EmoteLruEntry
{
    public string RelativePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Category { get; set; } = "";
    public DateTimeOffset LastUsedAt { get; set; }
    public string LastUsedDate { get; set; } = "";
    public int UseCount { get; set; }
}

public sealed class EmoteLruState
{
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<EmoteLruEntry> Entries { get; set; } = [];
}

/// <summary>
/// 表情包 LRU 防重发与轮换持久化存储（每角色隔离保存于各自 Character 目录，绝不写入 Emotes 目录）。
/// </summary>
public sealed class EmoteLruStore
{
    public const int DefaultMaxEntries = 100;
    public const int DefaultAvoidRecentCount = 15;
    private static readonly string[] SupportedExts = [".png", ".jpg", ".jpeg", ".gif"];
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _storePath;
    private readonly object _lock = new();
    private EmoteLruState _state;

    public string StorePath => _storePath;

    public EmoteLruStore(string characterDir)
    {
        _storePath = Path.Combine(characterDir, "emote_lru.json");
        _state = LoadUnsafe();
    }

    private EmoteLruState LoadUnsafe()
    {
        try
        {
            if (File.Exists(_storePath))
            {
                string json = File.ReadAllText(_storePath);
                EmoteLruState? loaded = JsonSerializer.Deserialize<EmoteLruState>(json, JsonOpts);
                if (loaded != null)
                {
                    loaded.Entries ??= [];
                    return loaded;
                }
            }
        }
        catch { }
        return new EmoteLruState();
    }

    private void SaveUnsafe()
    {
        string? dir = Path.GetDirectoryName(_storePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        _state.UpdatedAt = DateTimeOffset.Now;
        string tmp = _storePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOpts));
            File.Move(tmp, _storePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static bool IsValidEmoteFile(string emoteBase, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(emoteBase) || string.IsNullOrWhiteSpace(fullPath))
            return false;
        try
        {
            string baseFull = Path.GetFullPath(emoteBase).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fileFull = Path.GetFullPath(fullPath);
            if (!fileFull.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            string rel = Path.GetRelativePath(baseFull, fileFull).Replace('\\', '/');
            if (rel.StartsWith("temp/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/temp/", StringComparison.OrdinalIgnoreCase))
                return false;

            string fileName = Path.GetFileName(fileFull);
            if (fileName.StartsWith("preview_", StringComparison.OrdinalIgnoreCase))
                return false;

            string ext = Path.GetExtension(fileFull);
            return SupportedExts.Contains(ext, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static List<string> ListAvailableEmotes(string emoteBase, string? subDir = null)
    {
        if (string.IsNullOrWhiteSpace(emoteBase) || !Directory.Exists(emoteBase))
            return [];

        string root = string.IsNullOrWhiteSpace(subDir) ? emoteBase : subDir;
        if (!Directory.Exists(root))
            return [];

        SearchOption option = string.IsNullOrWhiteSpace(subDir) ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        try
        {
            return Directory.EnumerateFiles(root, "*.*", option)
                .Where(p => IsValidEmoteFile(emoteBase, p))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static string NormalizeRelativePath(string emoteBase, string filePath)
        => Path.GetRelativePath(Path.GetFullPath(emoteBase), Path.GetFullPath(filePath)).Replace('\\', '/');

    public void RecordSent(string emoteBase, string filePath, DateTimeOffset? nowOverride = null, int maxEntries = DefaultMaxEntries)
    {
        if (!IsValidEmoteFile(emoteBase, filePath))
            return;

        string rel = NormalizeRelativePath(emoteBase, filePath);
        string fileName = Path.GetFileName(rel);
        int slash = rel.IndexOf('/');
        string category = slash > 0 ? rel[..slash] : "(root)";
        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        string today = now.ToString("yyyy-MM-dd");

        lock (_lock)
        {
            EmoteLruEntry? existing = _state.Entries.FirstOrDefault(
                e => e.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.FileName = fileName;
                existing.Category = category;
                existing.LastUsedAt = now;
                existing.LastUsedDate = today;
                existing.UseCount++;
                _state.Entries.Remove(existing);
                _state.Entries.Insert(0, existing);
            }
            else
            {
                _state.Entries.Insert(0, new EmoteLruEntry
                {
                    RelativePath = rel,
                    FileName = fileName,
                    Category = category,
                    LastUsedAt = now,
                    LastUsedDate = today,
                    UseCount = 1
                });
            }

            if (_state.Entries.Count > maxEntries)
                _state.Entries.RemoveRange(maxEntries, _state.Entries.Count - maxEntries);

            try { SaveUnsafe(); } catch { }
        }
    }

    public string PickWithLru(
        string emoteBase,
        IReadOnlyList<string> candidates,
        int avoidRecentCount = DefaultAvoidRecentCount,
        DateTimeOffset? nowOverride = null,
        Random? rng = null)
    {
        if (candidates.Count == 0)
            throw new ArgumentException("candidates cannot be empty", nameof(candidates));
        if (candidates.Count == 1)
            return candidates[0];

        string today = (nowOverride ?? DateTimeOffset.Now).ToString("yyyy-MM-dd");
        Random random = rng ?? Random.Shared;

        List<(string Path, string Rel, EmoteLruEntry? Entry)> items;
        HashSet<string> recentSet;

        lock (_lock)
        {
            Dictionary<string, EmoteLruEntry> map = _state.Entries
                .GroupBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            recentSet = _state.Entries
                .OrderByDescending(e => e.LastUsedAt)
                .Take(Math.Max(0, avoidRecentCount))
                .Select(e => e.RelativePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            items = candidates
                .Select(c =>
                {
                    string rel = NormalizeRelativePath(emoteBase, c);
                    map.TryGetValue(rel, out EmoteLruEntry? entry);
                    return (c, rel, entry);
                })
                .ToList();
        }

        // 1. 优先今日未用
        List<(string Path, string Rel, EmoteLruEntry? Entry)> unusedToday = items
            .Where(x => x.Entry == null || !string.Equals(x.Entry.LastUsedDate, today, StringComparison.Ordinal))
            .ToList();

        if (unusedToday.Count > 0)
        {
            // 若池子够大，尽量同时避开最近 N 张（含跨天刚发过的）
            List<(string Path, string Rel, EmoteLruEntry? Entry)> freshAvoid = unusedToday
                .Where(x => !recentSet.Contains(x.Rel))
                .ToList();
            if (freshAvoid.Count > 0)
            {
                // 从未用过 > 最久未用随机挑
                return freshAvoid[random.Next(freshAvoid.Count)].Path;
            }
            return unusedToday[random.Next(unusedToday.Count)].Path;
        }

        // 2. 今日已全部用完：按最久未用升序，避开最近 N 张（至少保留 1 张）
        List<(string Path, string Rel, EmoteLruEntry? Entry)> orderedOldest = items
            .OrderBy(x => x.Entry?.LastUsedAt ?? DateTimeOffset.MinValue)
            .ToList();

        int avoidEffective = Math.Min(Math.Max(0, avoidRecentCount), Math.Max(0, orderedOldest.Count - 1));
        int poolCount = Math.Max(1, orderedOldest.Count - avoidEffective);
        return orderedOldest[random.Next(poolCount)].Path;
    }

    public object BuildRecentSnapshot(string emoteBase, int limit = 30, DateTimeOffset? nowOverride = null)
    {
        limit = Math.Clamp(limit, 1, 200);
        string today = (nowOverride ?? DateTimeOffset.Now).ToString("yyyy-MM-dd");
        List<string> allFiles = ListAvailableEmotes(emoteBase);
        HashSet<string> poolRels = allFiles
            .Select(f => NormalizeRelativePath(emoteBase, f))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            List<EmoteLruEntry> recent = _state.Entries
                .OrderByDescending(e => e.LastUsedAt)
                .Take(limit)
                .Select(e => new EmoteLruEntry
                {
                    RelativePath = e.RelativePath,
                    FileName = e.FileName,
                    Category = e.Category,
                    LastUsedAt = e.LastUsedAt,
                    LastUsedDate = e.LastUsedDate,
                    UseCount = e.UseCount
                })
                .ToList();

            List<EmoteLruEntry> todayUsed = _state.Entries
                .Where(e => string.Equals(e.LastUsedDate, today, StringComparison.Ordinal))
                .OrderByDescending(e => e.LastUsedAt)
                .Select(e => new EmoteLruEntry
                {
                    RelativePath = e.RelativePath,
                    FileName = e.FileName,
                    Category = e.Category,
                    LastUsedAt = e.LastUsedAt,
                    LastUsedDate = e.LastUsedDate,
                    UseCount = e.UseCount
                })
                .ToList();

            int todayUsedInPool = todayUsed.Count(e => poolRels.Contains(e.RelativePath));
            int todayUnusedCount = Math.Max(0, poolRels.Count - todayUsedInPool);

            return new
            {
                ok = true,
                emotesRoot = emoteBase,
                storePath = _storePath,
                todayDate = today,
                poolTotal = poolRels.Count,
                todayUsedCount = todayUsed.Count,
                todayUnusedCount,
                todayUsed,
                recent
            };
        }
    }
}
