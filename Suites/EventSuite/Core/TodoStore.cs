using System.Text;
using System.Text.Json;

namespace Elvi.EventSuite.Core;

public sealed class TodoItem
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Note { get; set; } = "";
    public string Due { get; set; } = "";
    public bool Done { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? DoneAt { get; set; }
}

public sealed class TodoStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private List<TodoItem> _items = [];
    private int _nextId = 1;

    public string FilePath => _filePath;

    public TodoStore(string filePath)
    {
        _filePath = filePath;
        LoadLocked();
    }

    public string Handle(
        string action,
        int? id = null,
        string? title = null,
        string? note = null,
        string? due = null,
        bool includeDone = false)
    {
        string act = (action ?? "list").Trim().ToLowerInvariant();
        return act switch
        {
            "list" or "ls" or "get" => FormatList(includeDone),
            "add" or "create" or "new" => Add(title, note, due),
            "done" or "complete" or "finish" => SetDone(id, title, done: true),
            "undone" or "reopen" => SetDone(id, title, done: false),
            "remove" or "delete" or "del" or "rm" => Remove(id, title),
            "clear_done" or "clear" => ClearDone(),
            _ => $"不支持的操作: {action}（可用: list / add / done / undone / remove / clear_done）"
        };
    }

    public (int PendingCount, string[] TopSummaries) GetPendingDigest(int max = 3)
    {
        lock (_lock)
        {
            List<TodoItem> pending = _items.Where(x => !x.Done).ToList();
            string[] top = pending
                .Take(Math.Max(1, max))
                .Select(x => string.IsNullOrWhiteSpace(x.Due) ? x.Title : $"{x.Due} {x.Title}")
                .ToArray();
            return (pending.Count, top);
        }
    }

    public TodoItem AddItem(string title, string? note = null, string? due = null)
    {
        lock (_lock)
        {
            TodoItem item = new()
            {
                Id = _nextId++,
                Title = title.Trim(),
                Note = (note ?? "").Trim(),
                Due = (due ?? "").Trim(),
                Done = false,
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            };
            _items.Add(item);
            SaveLocked();
            return item;
        }
    }

    private string Add(string? title, string? note, string? due)
    {
        string t = (title ?? "").Trim();
        if (string.IsNullOrEmpty(t))
            return "待办标题不能为空";
        TodoItem item = AddItem(t, note, due);
        return $"已新增待办 #{item.Id}: {item.Title}" + FormatSuffix(item);
    }

    private string SetDone(int? id, string? keyword, bool done)
    {
        lock (_lock)
        {
            TodoItem? item = FindLocked(id, keyword);
            if (item == null)
                return "未找到匹配的待办条目（请提供正确 id 或标题关键词）";
            item.Done = done;
            item.DoneAt = done ? DateTime.Now.ToString("yyyy-MM-dd HH:mm") : null;
            SaveLocked();
            return done
                ? $"已完成待办 #{item.Id}: {item.Title}"
                : $"已恢复待办 #{item.Id}: {item.Title}";
        }
    }

    private string Remove(int? id, string? keyword)
    {
        lock (_lock)
        {
            TodoItem? item = FindLocked(id, keyword);
            if (item == null)
                return "未找到匹配的待办条目（请提供正确 id 或标题关键词）";
            _items.Remove(item);
            SaveLocked();
            return $"已删除待办 #{item.Id}: {item.Title}";
        }
    }

    private string ClearDone()
    {
        lock (_lock)
        {
            int removed = _items.RemoveAll(i => i.Done);
            if (removed > 0)
                SaveLocked();
            return removed > 0 ? $"已清理 {removed} 条已完成待办" : "没有可清理的已完成待办";
        }
    }

    private string FormatList(bool includeDone)
    {
        lock (_lock)
        {
            List<TodoItem> visible = includeDone
                ? _items.OrderBy(i => i.Done).ThenBy(i => i.Id).ToList()
                : _items.Where(i => !i.Done).OrderBy(i => i.Id).ToList();
            int pendingCount = _items.Count(i => !i.Done);
            int doneCount = _items.Count - pendingCount;

            if (visible.Count == 0)
                return includeDone ? "待办小本本是空的" : $"没有未完成待办（已完成 {doneCount} 条）";

            StringBuilder sb = new();
            sb.AppendLine($"待办小本本（未完成 {pendingCount} / 已完成 {doneCount}）：");
            foreach (TodoItem item in visible)
            {
                string mark = item.Done ? "[x]" : "[ ]";
                sb.AppendLine($"- {mark} #{item.Id} {item.Title}{FormatSuffix(item)}");
            }
            return sb.ToString().TrimEnd();
        }
    }

    private TodoItem? FindLocked(int? id, string? keyword)
    {
        if (id is > 0)
            return _items.FirstOrDefault(i => i.Id == id.Value);
        string kw = (keyword ?? "").Trim();
        if (string.IsNullOrEmpty(kw))
            return null;
        return _items.FirstOrDefault(i => i.Title.Contains(kw, StringComparison.OrdinalIgnoreCase))
               ?? _items.FirstOrDefault(i => i.Note.Contains(kw, StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatSuffix(TodoItem item)
    {
        List<string> bits = [];
        if (!string.IsNullOrWhiteSpace(item.Due))
            bits.Add($"截止:{item.Due}");
        if (!string.IsNullOrWhiteSpace(item.Note))
            bits.Add($"备注:{item.Note}");
        if (item.Done && !string.IsNullOrWhiteSpace(item.DoneAt))
            bits.Add($"完成:{item.DoneAt}");
        return bits.Count > 0 ? $"（{string.Join(" | ", bits)}）" : "";
    }

    private void LoadLocked()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;
            string json = File.ReadAllText(_filePath);
            List<TodoItem>? loaded = JsonSerializer.Deserialize<List<TodoItem>>(json, JsonOptions);
            if (loaded != null)
            {
                _items = loaded;
                _nextId = _items.Count > 0 ? _items.Max(i => i.Id) + 1 : 1;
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
        string tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_items, JsonOptions), Encoding.UTF8);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
