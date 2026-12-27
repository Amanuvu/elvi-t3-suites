using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elvi.QQSuite.Config;
using Microsoft.Extensions.Logging;

namespace Elvi.QQSuite.Core;

/// <summary>
/// 自动记忆压缩流水线，参数与行为对齐 Alife.Function.Memory.MemoryService：
/// 阈值触发、批量取样、概率压缩、最大层级、token 预警、可选的思考内容一并压缩。
/// 产出沿用 Alife 的存档格式：L1 原始切片 {level}-{start}-{end}.txt，L2 以上带「压缩级别/时间范围/内容概述」头。
/// </summary>
public sealed class MemoryPipeline
{
    private readonly MemoryConfig _cfg;
    private readonly string _rootDir;
    private readonly ILogger _logger;
    private readonly MemoryIndexStore _index;
    private readonly EmbeddingService _embedder;
    private readonly FactStore _facts;
    private readonly HttpClient _llmHttp;
    private readonly string _pendingQueuePath;
    private readonly object _lock = new();

    private readonly List<(string Role, string Text, DateTime At)> _pending = [];
    private List<PendingCompressItem> _pendingCompressQueue = [];
    private CancellationTokenSource? _reverieCts;
    private DateTime _sliceStart = DateTime.Now;
    private DateTime _lastCompressAt = DateTime.MinValue;
    private int _totalIngested;
    private int _messagesSinceLastCompress;
    private int _compressRunning;
    private bool _tokenWarned;

    public sealed class PendingCompressItem
    {
        public string Id { get; set; } = "";
        public int SourceLevel { get; set; }
        public int TargetLevel { get; set; }
        public List<string> SourceNames { get; set; } = [];
        public string ReplaceTargetName { get; set; } = "";
        public string Reason { get; set; } = "";
        public string CreatedAt { get; set; } = "";
    }

    public MemoryPipeline(MemoryConfig cfg, string memoryRootDir, ILogger logger, HttpMessageHandler? llmHandler = null)
    {
        _cfg = cfg;
        _rootDir = memoryRootDir;
        _logger = logger;
        _pendingQueuePath = Path.Combine(memoryRootDir, "pending_compress.json");
        _embedder = new EmbeddingService(cfg, logger);
        _index = new MemoryIndexStore(memoryRootDir, _embedder);
        _facts = new FactStore(memoryRootDir);
        _llmHttp = llmHandler != null
            ? new HttpClient(llmHandler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
        _llmHttp.Timeout = TimeSpan.FromSeconds(Math.Clamp(cfg.LlmTimeoutSeconds, 10, 180));
        LoadPendingQueue();
        _ = Task.Run(() => _embedder.Warmup());
        StartReverieLoopIfEnabled();
    }

    public MemoryIndexStore Index => _index;
    public EmbeddingService Embedder => _embedder;
    public FactStore Facts => _facts;
    public int PendingCount { get { lock (_lock) return _pending.Count; } }
    public DateTime LastCompressAt { get { lock (_lock) return _lastCompressAt; } }
    public string RootDir => _rootDir;
    public double VectorWeight => _cfg.VectorWeight;

    /// <summary>把一条消息投进当前 L1 切片缓冲。</summary>
    public void Ingest(string role, string text)
    {
        if (!_cfg.PipelineEnabled || string.IsNullOrWhiteSpace(text)) return;

        bool needFlush;
        bool needTickCompress;
        lock (_lock)
        {
            _pending.Add((role, text.Trim(), DateTime.Now));
            _totalIngested++;
            _messagesSinceLastCompress++;
            needFlush = _pending.Count >= Math.Max(1, _cfg.SliceMaxMessages)
                        || (DateTime.Now - _sliceStart).TotalMinutes >= Math.Max(1, _cfg.SliceMaxMinutes);
            needTickCompress = needFlush
                        && _messagesSinceLastCompress >= Math.Max(1, _cfg.CompressionThresholdMessages);
        }

        // 上下文 token 预警，只提醒一次，避免刷屏
        if (!_tokenWarned && _totalIngested * 120 > _cfg.TokenWarningThreshold)
        {
            _tokenWarned = true;
            _logger.LogWarning("[Memory] 上下文 token 估算已超过预警阈值 {T}，建议压缩", _cfg.TokenWarningThreshold);
        }

        if (needFlush) FlushSlice();
        if (needTickCompress && Interlocked.CompareExchange(ref _compressRunning, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { TickCompression(); }
                catch (Exception ex) { _logger.LogWarning(ex, "[Memory] 自动压缩失败"); }
                finally { Interlocked.Exchange(ref _compressRunning, 0); }
            });
        }
    }

    /// <summary>把当前缓冲封成一个 L1 切片文件。</summary>
    public string? FlushSlice()
    {
        List<(string Role, string Text, DateTime At)> batch;
        DateTime start;
        lock (_lock)
        {
            if (_pending.Count == 0) return null;
            batch = [.. _pending];
            _pending.Clear();
            start = _sliceStart;
            _sliceStart = DateTime.Now;
        }

        DateTime end = batch[^1].At;
        string name = MakeName(1, start, end);
        StringBuilder sb = new();
        foreach ((string role, string text, _) in batch)
        {
            sb.Append('【').Append(role).AppendLine("】：");
            sb.AppendLine(text);
            sb.AppendLine();
        }

        string rel = WriteEntryFile(1, name, sb.ToString());
        _index.Upsert(new MemoryIndexStore.IndexEntry
        {
            Name = name,
            Level = 1,
            Summary = BuildSliceSummary(batch),
            Content = rel,
            StartTime = ToMs(start),
            EndTime = ToMs(end),
            Vector = _embedder.Embed(BuildSliceSummary(batch))
        });

        _logger.LogInformation("[Memory] 封存 L1 切片 {Name}（{Count} 条消息）", name, batch.Count);
        return name;
    }

    /// <summary>到阈值就尝试压缩一次，概率命中才真正落 L2（按累计消息计数，避免切片清缓冲导致永不触发）。</summary>
    public string? TickCompression()
    {
        if (!_cfg.PipelineEnabled) return null;

        int accumulated;
        lock (_lock) accumulated = Math.Max(_pending.Count, _messagesSinceLastCompress);
        int threshold = Math.Max(1, _cfg.CompressionThresholdMessages);
        if (accumulated < threshold) return null;

        if (Random.Shared.NextDouble() > Math.Clamp(_cfg.CompressionProbability, 0, 1))
        {
            _logger.LogInformation("[Memory] 已累计 {P} 条达阈值 {T} 但概率未命中，本轮跳过压缩", accumulated, threshold);
            return null;
        }

        return CompressNow();
    }

    /// <summary>强制压缩：封片 + 把热点层级往上归并。</summary>
    public string? CompressNow()
    {
        FlushSlice();

        (bool ok, int level, string name, string error) = CompressLevel(1);
        if (!ok) return string.IsNullOrEmpty(error) ? null : "压缩未执行：" + error;

        for (int lv = level; lv < Math.Max(2, _cfg.MaxCompressionLevel); lv++)
        {
            if (!NeedsCascade(lv)) break;
            (bool cok, _, _, _) = CompressLevel(lv);
            if (!cok) break;
        }

        lock (_lock)
        {
            _lastCompressAt = DateTime.Now;
            _messagesSinceLastCompress = 0;
        }
        return $"已压缩：{name} -> L{level}";
    }

    /// <summary>把 level 层积压的条目合并成一条 level+1 的存档。</summary>
    public (bool Ok, int NewLevel, string Name, string Error) CompressLevel(int level)
    {
        int target = level + 1;
        if (target > Math.Max(2, _cfg.MaxCompressionLevel))
            return (false, level, "", $"已达最大压缩层级 {_cfg.MaxCompressionLevel}");

        List<MemoryIndexStore.IndexEntry> pool = _index.Snapshot()
            .Where(e => e.Level == level)
            .OrderBy(e => e.EndTime)
            .ToList();

        int fanout = Math.Max(2, _cfg.LevelFanout);
        if (pool.Count < fanout)
            return (false, target, "", $"L{level} 只有 {pool.Count} 条，未达合并门槛 {fanout}");

        if (level == 1)
        {
            int batch = Math.Clamp(_cfg.CompressionBatchSize, fanout, 200);
            int take = Math.Min(Math.Max(fanout, pool.Count), batch);
            pool = pool.Skip(Math.Max(0, pool.Count - take)).ToList();
        }

        StringBuilder src = new();
        foreach (MemoryIndexStore.IndexEntry e in pool)
        {
            src.AppendLine($"【{e.Name}】{e.Summary}");
            string? body = ReadEntryBody(e);
            if (!string.IsNullOrWhiteSpace(body)) src.AppendLine(body);
        }

        DateTime start = FromMs(pool[0].StartTime);
        DateTime end = FromMs(pool[^1].EndTime);
        string mode = NormalizeMode(_cfg.CompressionMode);

        // queue 模式：不写粗糙规则摘要，直接登记待 Gemini 精压队列
        if (mode == "queue")
        {
            EnqueuePendingCompress(level, target, pool.Select(p => p.Name).ToList(), "", "queue模式待Gemini精压");
            _logger.LogInformation("[Memory] queue模式：已登记 L{From} -> L{To} 待精压任务（{Count} 条）", level, target, pool.Count);
            return (false, target, "", $"已挂入待精压队列（L{level}->{target}，{pool.Count} 条），请调 mem_pending_compress + mem_commit_summary 用 Gemini 精压");
        }

        (string summary, bool usedLlm) = SummarizeWithFlag(level, pool, src.ToString());

        string name = MakeName(target, start, end);
        string header = $"压缩级别：{target}\n时间范围：{start:yyyy-MM-dd HH:mm:ss} 到 {end:yyyy-MM-dd HH:mm:ss}\n内容概述：\n```\n{summary}\n```\n";
        string rel = WriteEntryFile(target, name, header);

        _index.Upsert(new MemoryIndexStore.IndexEntry
        {
            Name = name,
            Level = target,
            Summary = Flatten(summary),
            Content = rel,
            StartTime = pool[0].StartTime,
            EndTime = pool[^1].EndTime,
            Vector = _embedder.Embed(string.IsNullOrWhiteSpace(summary) ? src.ToString() : summary)
        });

        // hybrid 模式：LLM 未命中（回落规则摘要）或合并到高层 L3+ 时，登记待 Gemini 精修覆盖
        if (mode == "hybrid" && (!usedLlm || target >= 3))
        {
            string reason = !usedLlm ? "后台LLM失败/未配，待Gemini精修" : $"高层L{target}归并，可由Gemini精修";
            EnqueuePendingCompress(level, target, pool.Select(p => p.Name).ToList(), name, reason);
        }

        _logger.LogInformation("[Memory] L{From} 合并 {Count} 条 -> L{To} {Name} (llm={UsedLlm})", level, pool.Count, target, name, usedLlm);
        return (true, target, name, "");
    }

    /// <summary>拉取待 Gemini 精压的队列或自动挑选一层待合并条目。</summary>
    public string GetPendingCompress(int level = 0, int maxItems = 12, int maxCharsPerItem = 1200)
    {
        maxItems = Math.Clamp(maxItems, 1, 50);
        maxCharsPerItem = Math.Clamp(maxCharsPerItem, 120, 4000);

        List<PendingCompressItem> queueSnapshot;
        lock (_lock) queueSnapshot = _pendingCompressQueue.ToList();

        StringBuilder sb = new();
        if (queueSnapshot.Count > 0 && level <= 0)
        {
            PendingCompressItem job = queueSnapshot[0];
            sb.AppendLine($"=== 待 Gemini 精压任务（队列共 {queueSnapshot.Count} 条）===");
            sb.AppendLine($"- 任务ID: {job.Id} | 源层: L{job.SourceLevel} -> 目标层: L{job.TargetLevel}");
            sb.AppendLine($"- 原因: {job.Reason}");
            if (!string.IsNullOrWhiteSpace(job.ReplaceTargetName))
                sb.AppendLine($"- 可覆写目标存档名(replaceTargetName): {job.ReplaceTargetName}");
            sb.AppendLine($"- 源条目(sourceNames): {string.Join(",", job.SourceNames)}");
            sb.AppendLine("- 提交指令: 总结后调用 mem_commit_summary(sourceLevel, sourceNames, summary, targetLevel, replaceTargetName)");
            sb.AppendLine();

            List<MemoryIndexStore.IndexEntry> indexSnap = _index.Snapshot().ToList();
            int shown = 0;
            foreach (string sn in job.SourceNames.Take(maxItems))
            {
                MemoryIndexStore.IndexEntry? e = indexSnap.FirstOrDefault(x => x.Name == sn);
                if (e == null) continue;
                AppendEntryPreview(sb, e, maxCharsPerItem);
                shown++;
            }
            if (shown == 0)
                sb.AppendLine("（源条目在索引中未找到，可直接传 sourceNames 调用 mem_commit_summary 清除）");
            return sb.ToString().TrimEnd();
        }

        int pickLevel = level;
        int fanout = Math.Max(2, _cfg.LevelFanout);
        IReadOnlyList<MemoryIndexStore.IndexEntry> all = _index.Snapshot();
        if (pickLevel <= 0)
        {
            for (int lv = Math.Max(2, _cfg.MaxCompressionLevel) - 1; lv >= 1; lv--)
            {
                if (all.Count(x => x.Level == lv) >= fanout + 1)
                {
                    pickLevel = lv;
                    break;
                }
            }
            if (pickLevel <= 0) pickLevel = 1;
        }

        List<MemoryIndexStore.IndexEntry> pool = all
            .Where(x => x.Level == pickLevel)
            .OrderBy(x => x.EndTime)
            .ToList();

        if (pool.Count == 0)
            return $"L{pickLevel} 没有可用条目（当前待压队列 {queueSnapshot.Count} 条）。";

        List<MemoryIndexStore.IndexEntry> batch = pool.Skip(Math.Max(0, pool.Count - maxItems)).ToList();
        int targetLv = Math.Min(Math.Max(2, _cfg.MaxCompressionLevel), pickLevel + 1);
        sb.AppendLine($"=== 候选待精压批次（L{pickLevel} 共 {pool.Count} 条，取最近 {batch.Count} 条 -> L{targetLv}）===");
        sb.AppendLine($"- sourceLevel: {pickLevel} | targetLevel: {targetLv}");
        sb.AppendLine($"- sourceNames: {string.Join(",", batch.Select(x => x.Name))}");
        sb.AppendLine("- 提交指令: 总结后调用 mem_commit_summary 写回高质量摘要");
        sb.AppendLine();
        foreach (MemoryIndexStore.IndexEntry e in batch)
            AppendEntryPreview(sb, e, maxCharsPerItem);
        return sb.ToString().TrimEnd();
    }

    /// <summary>由 T3/Gemini 提交高质量总结，落盘到目标层级（支持覆写升级已有粗压条目）并更新向量索引与队列。</summary>
    public string CommitSummary(
        int sourceLevel,
        string sourceNamesCsv,
        string summary,
        int targetLevel = 0,
        string replaceTargetName = "",
        string startTimeIso = "",
        string endTimeIso = "")
    {
        if (string.IsNullOrWhiteSpace(summary))
            return "提交失败：summary 不能为空";

        List<string> sourceNames = (sourceNamesCsv ?? "")
            .Split([',', ';', '，', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        IReadOnlyList<MemoryIndexStore.IndexEntry> all = _index.Snapshot();
        List<MemoryIndexStore.IndexEntry> matched = sourceNames.Count > 0
            ? all.Where(e => sourceNames.Contains(e.Name, StringComparer.Ordinal)).ToList()
            : [];

        int resolvedTarget = targetLevel > 0 ? targetLevel : Math.Max(2, sourceLevel + 1);
        string trimmedReplace = (replaceTargetName ?? "").Trim();
        MemoryIndexStore.IndexEntry? existingTarget = !string.IsNullOrEmpty(trimmedReplace)
            ? all.FirstOrDefault(e => e.Name == trimmedReplace)
            : null;

        DateTime start = DateTime.Now;
        DateTime end = DateTime.Now;
        if (DateTimeOffset.TryParse(startTimeIso, out DateTimeOffset dtoStart))
            start = dtoStart.LocalDateTime;
        else if (matched.Count > 0)
            start = FromMs(matched.Min(e => e.StartTime));
        else if (existingTarget != null)
            start = FromMs(existingTarget.StartTime);

        if (DateTimeOffset.TryParse(endTimeIso, out DateTimeOffset dtoEnd))
            end = dtoEnd.LocalDateTime;
        else if (matched.Count > 0)
            end = FromMs(matched.Max(e => e.EndTime));
        else if (existingTarget != null)
            end = FromMs(existingTarget.EndTime);

        if (end < start) (start, end) = (end, start);
        if (existingTarget != null) resolvedTarget = existingTarget.Level;

        string name = existingTarget?.Name ?? (!string.IsNullOrEmpty(trimmedReplace) ? trimmedReplace : MakeName(resolvedTarget, start, end));
        string cleanSummary = summary.Trim();
        string header = $"压缩级别：{resolvedTarget}\n时间范围：{start:yyyy-MM-dd HH:mm:ss} 到 {end:yyyy-MM-dd HH:mm:ss}\n内容概述：\n```\n{cleanSummary}\n```\n";
        string rel = WriteEntryFile(resolvedTarget, name, header);

        _index.Upsert(new MemoryIndexStore.IndexEntry
        {
            Name = name,
            Level = resolvedTarget,
            Summary = Flatten(cleanSummary),
            Content = rel,
            StartTime = ToMs(start),
            EndTime = ToMs(end),
            Vector = _embedder.Embed(cleanSummary)
        });

        int removed;
        lock (_lock)
        {
            removed = _pendingCompressQueue.RemoveAll(q =>
                (!string.IsNullOrEmpty(trimmedReplace) && q.ReplaceTargetName == trimmedReplace) ||
                (sourceNames.Count > 0 && q.SourceNames.Count > 0 && q.SourceNames.All(n => sourceNames.Contains(n, StringComparer.Ordinal))));
            if (removed > 0) SavePendingQueueLocked();
            _lastCompressAt = DateTime.Now;
            _messagesSinceLastCompress = 0;
        }

        string action = existingTarget != null ? "已精修覆写" : "已归档写入";
        _logger.LogInformation("[Memory] Gemini {Action} L{Level} {Name}（清队列 {Removed}）", action, resolvedTarget, name, removed);
        return $"{action}：[{name}]（L{resolvedTarget}，时间 {start:MM-dd HH:mm}~{end:MM-dd HH:mm}，已更新向量索引，移除待压任务 {removed} 条）";
    }

    /// <summary>将 mem_memorize 写入的存档同步算向量并写入 memory_index.json，保证立即可被 mem_recall_vectors 召回。</summary>
    public void IndexMemorizedEntry(int level, string rawName, string synopsis, string content)
    {
        if (level < 1 || string.IsNullOrWhiteSpace(rawName) || string.IsNullOrWhiteSpace(content)) return;
        string safeName = rawName.Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(c, '_');
        if (string.IsNullOrEmpty(safeName)) return;

        string key = $"{level}-{safeName}";
        string rel = Path.Combine($"L{level}", key + ".txt");
        (DateTime start, DateTime end) = ParseRange(key, DateTime.Now);
        string summarySource = !string.IsNullOrWhiteSpace(synopsis) ? synopsis.Trim() : FirstMeaningfulLine(content);
        string summary = Flatten(summarySource);
        if (summary.Length == 0) summary = Trunc(Flatten(content), 200);
        string embedText = string.IsNullOrWhiteSpace(synopsis)
            ? Trim(content, 2000)
            : $"{synopsis.Trim()}\n{Trim(content, 1800)}";

        _index.Upsert(new MemoryIndexStore.IndexEntry
        {
            Name = key,
            Level = level,
            Summary = summary,
            Content = rel,
            StartTime = ToMs(start),
            EndTime = ToMs(end),
            Vector = _embedder.Embed(embedText)
        });
        _logger.LogInformation("[Memory] 已同步向量索引：{Key}（L{Level}）", key, level);
    }

    private volatile bool _reindexRunning;
    private volatile int _reindexDone;
    private volatile int _reindexTotal;

    /// <summary>后台重建索引，立刻返回；进度可从 Status() 查看。force 为真时重算所有向量（换嵌入模型后用）。</summary>
    public string ReindexAsync(bool force = false)
    {
        if (_reindexRunning) return "索引重建已在进行中，稍后用 MemStatus 看进度";
        _reindexRunning = true;
        _reindexDone = 0;
        _reindexTotal = 0;
        _ = Task.Run(() =>
        {
            try { Reindex(progress: true, force); }
            catch (Exception ex) { _logger.LogError(ex, "[Memory] 索引重建失败"); }
            finally { _reindexRunning = false; }
        });
        return force
            ? "已在后台全量重算向量（换嵌入模型后的重建），完成后用 MemStatus 查看"
            : "已在后台开始重建索引，完成后用 MemStatus 查看条目数";
    }

    /// <summary>
    /// 把磁盘上的 L1~L100 存档扫进向量索引。
    /// force 为真时先清空索引，再用当前嵌入模型重算全部向量（维度变化必须走这条路）。
    /// </summary>
    public string Reindex(bool progress = false, bool force = false)
    {
        if (!Directory.Exists(_rootDir)) return "记忆根目录不存在";

        int embedDim = _embedder.Dim;
        bool dimChanged = _index.Dim != embedDim;
        if (force || dimChanged || _index.NeedsRebuild)
            _index.ResetForRebuild(embedDim);

        List<(string Name, int Level, string Summary, string Content, DateTime Start, DateTime End)> pending = [];
        foreach (string dir in Directory.GetDirectories(_rootDir, "L*"))
        {
            string folder = Path.GetFileName(dir);
            if (!int.TryParse(folder[1..], out int level)) continue;
            foreach (string file in Directory.GetFiles(dir, "*.txt"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!force && _index.Snapshot().Any(e => e.Name == name)) continue;
                try
                {
                    string body = File.ReadAllText(file, Encoding.UTF8);
                    (DateTime start, DateTime end) = ParseRange(name, File.GetLastWriteTime(file));
                    string summary = Flatten(FirstMeaningfulLine(body));
                    if (summary.Length == 0) summary = Trunc(Flatten(body), 200);
                    pending.Add((name, level, summary, Path.Combine(folder, Path.GetFileName(file)), start, end));
                }
                catch { }
            }
        }

        _reindexTotal = pending.Count;
        _reindexDone = 0;

        const int batchSize = 16;
        int added = 0, failed = 0;
        for (int i = 0; i < pending.Count; i += batchSize)
        {
            List<(string Name, int Level, string Summary, string Content, DateTime Start, DateTime End)> batch =
                pending.Skip(i).Take(batchSize).ToList();
            List<string> texts = batch.Select(b => b.Summary).ToList();
            List<float[]> vectors;
            try { vectors = _embedder.EmbedBatch(texts); }
            catch { vectors = []; }

            List<MemoryIndexStore.IndexEntry> rows = new(batch.Count);
            for (int j = 0; j < batch.Count; j++)
            {
                var item = batch[j];
                float[] vec = j < vectors.Count ? vectors[j] : _embedder.Embed(item.Summary);
                rows.Add(new MemoryIndexStore.IndexEntry
                {
                    Name = item.Name,
                    Level = item.Level,
                    Summary = item.Summary,
                    Content = item.Content,
                    StartTime = ToMs(item.Start),
                    EndTime = ToMs(item.End),
                    Vector = vec
                });
                added++;
            }
            _index.UpsertMany(rows);
            _reindexDone = Math.Min(i + batchSize, pending.Count);
        }

        _logger.LogInformation("[Memory] 索引重建完成：{Added} 条，失败 {Failed} 条，维度 {Dim}", added, failed, _index.Dim);
        return $"重建索引完成：写入 {added} 条，跳过 {failed} 条，当前共 {_index.Count} 条（维度 {_index.Dim}）";
    }

    /// <summary>
    /// 解析存档名里的时间范围。名字形如 2-20260929110227-20260929131814；
    /// 但手工存档可能叫 10-日程提醒_20261123 这类，解析不出来时退回文件修改时间，
    /// 绝不能留 DateTime.MinValue（DateTimeOffset 会因年份 0 溢出）。
    /// </summary>
    private static (DateTime Start, DateTime End) ParseRange(string name, DateTime fallback)
    {
        string[] parts = name.Split('-');
        DateTime start = DateTime.MinValue, end = DateTime.MinValue;

        if (parts.Length >= 2 && parts[1].Length == 14)
            DateTime.TryParseExact(parts[1], "yyyyMMddHHmmss", null,
                System.Globalization.DateTimeStyles.None, out start);
        if (parts.Length >= 3 && parts[2].Length >= 14)
            DateTime.TryParseExact(parts[2][..14], "yyyyMMddHHmmss", null,
                System.Globalization.DateTimeStyles.None, out end);

        if (start.Year < 1970) start = fallback;
        if (end.Year < 1970) end = start;
        if (end < start) (start, end) = (end, start);
        return (start, end);
    }

    public string Status()
    {
        Dictionary<int, int> byLevel = _index.CountByLevel();
        StringBuilder sb = new();
        sb.AppendLine("=== 记忆压缩流水线 ===");
        sb.AppendLine($"- 根目录: {_rootDir}");
        sb.AppendLine($"- 索引条目: {_index.Count} 条（维度 {_index.Dim}）");
        sb.AppendLine($"- 嵌入服务: {_cfg.EmbeddingProvider} / {_embedder.Status} / 当前维度 {_embedder.Dim}");
        if (_index.Count > 0 && _index.Dim != _embedder.Dim)
            sb.AppendLine("- 警告: 索引维度与嵌入服务不一致，需要跑一次全量重建（MemReindex force=true）");
        sb.AppendLine("- 分层: " + (byLevel.Count == 0 ? "空" :
            string.Join(" ", byLevel.OrderBy(k => k.Key).Select(k => $"L{k.Key}={k.Value}"))));
        int queueCount;
        lock (_lock) queueCount = _pendingCompressQueue.Count;
        string mode = NormalizeMode(_cfg.CompressionMode);
        bool llmReady = !string.IsNullOrWhiteSpace(_cfg.LlmBaseUrl)
                        && !string.IsNullOrWhiteSpace(_cfg.LlmModel)
                        && !string.IsNullOrWhiteSpace(ResolveLlmApiKey());
        sb.AppendLine($"- 压缩模式: {mode} | 后台LLM: {(llmReady ? $"已就绪 ({_cfg.LlmModel}, effort={(_cfg.LlmReasoningEffort is { Length: > 0 } e ? e : "default")})" : "未就绪（回落规则摘要/待压队列）")}");
        sb.AppendLine($"- 待 Gemini 精压队列: {queueCount} 条");
        (int factTotal, int factPinned) = _facts.GetCounts();
        sb.AppendLine($"- 事实卡: 共 {factTotal} 条（置顶 {factPinned} 条）");
        sb.AppendLine($"- 记忆漫想: {(_cfg.ReverieEnabled ? $"已开启 ({_cfg.ReverieMinIntervalMinutes}~{_cfg.ReverieMaxIntervalMinutes}m 随机, 静默 {_cfg.ReverieQuietStartHour}:00~{_cfg.ReverieQuietEndHour}:00, ≥{_cfg.ReverieMinAgeDays}天)" : "未开启")}");
        sb.AppendLine($"- 待压缩缓冲: {PendingCount} 条 / 切片上限 {_cfg.SliceMaxMessages} 条 或 {_cfg.SliceMaxMinutes} 分钟（距上次压缩累计 {_messagesSinceLastCompress} 条）");
        sb.AppendLine($"- 阈值/批量/概率/层级: {_cfg.CompressionThresholdMessages} / {_cfg.CompressionBatchSize} / {_cfg.CompressionProbability} / {_cfg.MaxCompressionLevel}");
        if (_reindexRunning)
            sb.AppendLine($"- 索引重建中: {_reindexDone}/{_reindexTotal}");
        sb.AppendLine($"- 上次压缩: {(_lastCompressAt == DateTime.MinValue ? "从未" : _lastCompressAt.ToString("MM-dd HH:mm:ss"))}");
        return sb.ToString().TrimEnd();
    }

    // ---------- 摘要 ----------

    private (string Summary, bool UsedLlm) SummarizeWithFlag(int level, List<MemoryIndexStore.IndexEntry> pool, string rawSource)
    {
        // 有配置 LLM 且能解析到 Key 就优先用模型压缩；失败自动回落本地规则摘要
        if (!string.IsNullOrWhiteSpace(_cfg.LlmBaseUrl)
            && !string.IsNullOrWhiteSpace(_cfg.LlmModel)
            && !string.IsNullOrWhiteSpace(ResolveLlmApiKey()))
        {
            string? llm = TryLlmSummarize(pool, rawSource).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(llm)) return (llm, true);
        }
        return (HeuristicSummary(level, pool, rawSource), false);
    }

    private string ResolveLlmApiKey()
    {
        string? env = Environment.GetEnvironmentVariable("ELVI_MEMORY_LLM_API_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        if (!string.IsNullOrWhiteSpace(_cfg.LlmApiKey))
            return _cfg.LlmApiKey.Trim();

        if (!string.IsNullOrWhiteSpace(_cfg.LlmApiKeyFile) && File.Exists(_cfg.LlmApiKeyFile))
        {
            try { return ExtractApiKey(File.ReadAllText(_cfg.LlmApiKeyFile, Encoding.UTF8)); }
            catch { return ""; }
        }
        return "";
    }

    public static string ExtractApiKey(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "";

        Match m1 = Regex.Match(content, @"experimental_bearer_token\s*=\s*""([^""]+)""");
        if (m1.Success && !string.IsNullOrWhiteSpace(m1.Groups[1].Value))
            return m1.Groups[1].Value.Trim();

        Match m2 = Regex.Match(content, @"(wbk_[A-Za-z0-9_\-]+)");
        if (m2.Success) return m2.Groups[1].Value.Trim();

        Match m3 = Regex.Match(content, @"(sk-[A-Za-z0-9_\-]{12,})");
        if (m3.Success) return m3.Groups[1].Value.Trim();

        string trimmed = content.Trim();
        return trimmed.Contains('\n') || trimmed.Contains('\r') ? "" : trimmed;
    }

    private static string NormalizeMode(string? mode)
    {
        string m = (mode ?? "auto").Trim().ToLowerInvariant();
        return m is "queue" or "hybrid" ? m : "auto";
    }

    private string HeuristicSummary(int level, List<MemoryIndexStore.IndexEntry> pool, string rawSource)
    {
        DateTime start = FromMs(pool[0].StartTime);
        DateTime end = FromMs(pool[^1].EndTime);
        StringBuilder sb = new();
        sb.AppendLine($"【长期记忆片段·L{level + 1}】时间窗：{start:yyyy-MM-dd HH:mm} 至 {end:yyyy-MM-dd HH:mm}");

        sb.AppendLine("一、要点");
        int shown = 0;
        HashSet<string> seen = [];
        foreach (MemoryIndexStore.IndexEntry e in pool)
        {
            string line = FirstMeaningfulLine(e.Summary);
            if (line.Length == 0 || !seen.Add(line)) continue;
            sb.AppendLine($"- {Trim(line, 110)}");
            if (++shown >= 12) break;
        }
        if (shown == 0) sb.AppendLine("- 本段以短对话为主，无显著结论");

        sb.AppendLine("二、关键词");
        sb.AppendLine("- " + string.Join("、", TopKeywords(rawSource, 10)));

        sb.AppendLine("三、规模");
        sb.AppendLine($"- 合并 {pool.Count} 条 L{level}，原始约 {rawSource.Length} 字；思考内容{( _cfg.ThinkingCompress ? "已" : "未")}纳入压缩");
        return sb.ToString().TrimEnd();
    }

    private async Task<string?> TryLlmSummarize(List<MemoryIndexStore.IndexEntry> pool, string rawSource)
    {
        try
        {
            string range = $"以下是 {FromMs(pool[0].StartTime):yyyy-MM-dd HH:mm} 至 {FromMs(pool[^1].EndTime):yyyy-MM-dd HH:mm} 的记忆内容";
            string prompt = _cfg.CompressionPrompt.Replace("{range}", range);
            string user = prompt + "\n\n" + Trim(rawSource, 24000);

            string apiKey = ResolveLlmApiKey();
            if (string.IsNullOrWhiteSpace(apiKey)) return null;

            string baseUrl = _cfg.LlmBaseUrl.TrimEnd('/');
            string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : $"{baseUrl}/chat/completions";
            using HttpRequestMessage req = new(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");

            Dictionary<string, object?> payload = new()
            {
                ["model"] = _cfg.LlmModel,
                ["temperature"] = 0.3,
                ["messages"] = new object[]
                {
                    new { role = "system", content = "你是记忆压缩器，只输出精简结构化的中文总结，不加寒暄与标签。" },
                    new { role = "user", content = user }
                }
            };
            if (!string.IsNullOrWhiteSpace(_cfg.LlmReasoningEffort))
                payload["reasoning_effort"] = _cfg.LlmReasoningEffort.Trim();

            string body = JsonSerializer.Serialize(payload);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _llmHttp.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("[Memory] LLM 压缩返回 HTTP {Status}", (int)resp.StatusCode);
                return null;
            }
            string json = await resp.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(json);
            string? text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text!.Trim();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Memory] LLM 压缩失败，回落到本地规则摘要");
            return null;
        }
    }

    private void AppendEntryPreview(StringBuilder sb, MemoryIndexStore.IndexEntry e, int maxCharsPerItem)
    {
        sb.AppendLine($"--- [{e.Name}] L{e.Level} ({FromMs(e.StartTime):MM-dd HH:mm}~{FromMs(e.EndTime):MM-dd HH:mm}) ---");
        if (!string.IsNullOrWhiteSpace(e.Summary))
            sb.AppendLine("摘要: " + Trim(e.Summary, 300));
        string? body = ReadEntryBody(e);
        if (!string.IsNullOrWhiteSpace(body))
            sb.AppendLine(Trim(body, maxCharsPerItem));
        sb.AppendLine();
    }

    private void EnqueuePendingCompress(int sourceLevel, int targetLevel, List<string> sourceNames, string replaceTargetName, string reason)
    {
        lock (_lock)
        {
            bool dup = _pendingCompressQueue.Any(q =>
                (!string.IsNullOrEmpty(replaceTargetName) && q.ReplaceTargetName == replaceTargetName) ||
                (q.SourceLevel == sourceLevel && q.SourceNames.SequenceEqual(sourceNames, StringComparer.Ordinal)));
            if (dup) return;

            _pendingCompressQueue.Add(new PendingCompressItem
            {
                Id = $"pc_{DateTime.Now:yyyyMMddHHmmss}_{_pendingCompressQueue.Count + 1}",
                SourceLevel = sourceLevel,
                TargetLevel = targetLevel,
                SourceNames = sourceNames,
                ReplaceTargetName = replaceTargetName,
                Reason = reason,
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            });
            while (_pendingCompressQueue.Count > 50)
                _pendingCompressQueue.RemoveAt(0);
            SavePendingQueueLocked();
        }
    }

    private void LoadPendingQueue()
    {
        try
        {
            if (!File.Exists(_pendingQueuePath)) return;
            string json = File.ReadAllText(_pendingQueuePath, Encoding.UTF8);
            List<PendingCompressItem>? items = JsonSerializer.Deserialize<List<PendingCompressItem>>(json);
            if (items != null) _pendingCompressQueue = items;
        }
        catch { _pendingCompressQueue = []; }
    }

    private void SavePendingQueueLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_pendingQueuePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_pendingCompressQueue, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_pendingQueuePath, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Memory] 保存待精压队列失败");
        }
    }

    // ---------- 文件与工具 ----------

    /// <summary>同一秒内多次封片会撞名，这里用序号后缀保证唯一。</summary>
    private string MakeName(int level, DateTime start, DateTime end)
    {
        string baseName = $"{level}-{start:yyyyMMddHHmmss}-{end:yyyyMMddHHmmss}";
        string name = baseName;
        int n = 2;
        List<string> existing = _index.Snapshot().Select(e => e.Name).ToList();
        while (existing.Contains(name) || File.Exists(Path.Combine(_rootDir, $"L{level}", name + ".txt")))
            name = $"{baseName}-{n++}";
        return name;
    }

    private string WriteEntryFile(int level, string name, string content)
    {
        string dir = Path.Combine(_rootDir, $"L{level}");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, name + ".txt");
        File.WriteAllText(file, content, new UTF8Encoding(false));
        return Path.Combine($"L{level}", name + ".txt");
    }

    private string? ReadEntryBody(MemoryIndexStore.IndexEntry e)
    {
        try
        {
            string file = Path.Combine(_rootDir, e.Content);
            return File.Exists(file) ? Trim(File.ReadAllText(file, Encoding.UTF8), 4000) : null;
        }
        catch { return null; }
    }

    private bool NeedsCascade(int level)
        => _index.Snapshot().Count(e => e.Level == level) >= Math.Max(2, _cfg.LevelFanout) + 1;

    private static string BuildSliceSummary(List<(string Role, string Text, DateTime At)> batch)
    {
        StringBuilder sb = new();
        int shown = 0;
        foreach ((string role, string text, _) in batch)
        {
            string line = FirstMeaningfulLine(text);
            if (line.Length == 0) continue;
            sb.Append($"{role}: {Trim(line, 80)}；");
            if (++shown >= 4) break;
        }
        string s = sb.ToString().TrimEnd('；');
        return s.Length == 0 ? $"（{batch.Count} 条短消息）" : s;
    }

    private static readonly string[] RoleMarkers = ["user】：", "assistant】：", "system】：", "tool】："];

    /// <summary>找一个真正有信息量的句子：跳过角色标记行、存档头行与围栏行。</summary>
    private static string FirstMeaningfulLine(string text)
    {
        string best = "";
        int scanned = 0;
        foreach (string raw in text.Split((char)10))
        {
            string t = raw.Trim().Trim('【', '】', '`', '-', '*', ' ');
            if (t.Length < 8) continue;
            if (t.StartsWith("压缩级别") || t.StartsWith("时间范围") || t.StartsWith("内容概述")) continue;
            if (RoleMarkers.Any(m => t.EndsWith(m, StringComparison.Ordinal))) continue;
            if (t.StartsWith("assistant") || t.StartsWith("user") || t.StartsWith("system")) continue;
            if (t.Length > best.Length) best = t;
            if (++scanned >= 40) break;
        }
        return best;
    }

    private static List<string> TopKeywords(string text, int top)
    {
        Dictionary<string, int> freq = new();
        for (int i = 0; i + 1 < text.Length; i++)
        {
            char a = text[i], b = text[i + 1];
            if (!(a > 0x2E80 && b > 0x2E80)) continue;
            string g = string.Concat(a, b);
            freq[g] = freq.TryGetValue(g, out int c) ? c + 1 : 1;
        }
        return freq.Where(k => k.Value >= 2)
            .OrderByDescending(k => k.Value)
            .Take(Math.Max(1, top))
            .Select(k => k.Key)
            .ToList();
    }

    private static string Flatten(string text)
        => Trim(text.Replace('\n', ' ').Replace("\r", ""), 300);

    private static string Trunc(string s, int max)
        => s.Length <= max ? s : s[..max];

    private static string Trim(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    /// <summary>随机捞取若干条早期旧时光记忆，供自由遐想回味（借鉴 Azuma.MemoryReverie）。</summary>
    public string GetReverie(int minAgeDays = -1, int count = -1, int maxLevel = -1, DateTime? nowOverride = null)
    {
        int age = minAgeDays >= 0 ? minAgeDays : Math.Max(0, _cfg.ReverieMinAgeDays);
        int take = Math.Clamp(count > 0 ? count : _cfg.ReverieSampleCount, 1, 5);
        int lvCap = Math.Clamp(maxLevel > 0 ? maxLevel : _cfg.ReverieMaxLevel, 1, 10);
        DateTime now = nowOverride ?? DateTime.Now;
        long cutoffMs = ToMs(now.AddDays(-age));

        IReadOnlyList<MemoryIndexStore.IndexEntry> all = _index.Snapshot();
        List<MemoryIndexStore.IndexEntry> candidates = all
            .Where(e => e.Level >= 1 && e.Level <= lvCap && e.EndTime <= cutoffMs && !IsNoisyReverieEntry(e))
            .ToList();

        bool relaxedAge = false;
        if (candidates.Count == 0)
        {
            candidates = all
                .Where(e => e.Level >= 1 && e.Level <= lvCap && !IsNoisyReverieEntry(e))
                .ToList();
            relaxedAge = true;
        }

        if (candidates.Count == 0)
            return "暂无适合漫想的情感/日常旧时光片段。";

        // Fisher-Yates 部分随机洗牌，确保每次真随机不重复
        List<MemoryIndexStore.IndexEntry> picked = [];
        int pickN = Math.Min(take, candidates.Count);
        for (int i = 0; i < pickN; i++)
        {
            int j = Random.Shared.Next(i, candidates.Count);
            (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
            picked.Add(candidates[i]);
        }

        StringBuilder sb = new();
        sb.AppendLine($"=== 记忆漫想（随机召回 {picked.Count} 段{(relaxedAge ? "历史" : $" ≥{age} 天前的")}旧时光）===");
        foreach (MemoryIndexStore.IndexEntry e in picked)
        {
            DateTime st = FromMs(e.StartTime);
            DateTime et = FromMs(e.EndTime);
            sb.AppendLine($"- [{e.Name}] L{e.Level} ({st:yyyy-MM-dd HH:mm}~{et:MM-dd HH:mm})");
            string snippet = !string.IsNullOrWhiteSpace(e.Summary) ? Trim(e.Summary, 220) : Trim(ReadEntryBody(e) ?? "", 220);
            if (!string.IsNullOrWhiteSpace(snippet))
                sb.AppendLine("  " + snippet);
        }
        sb.Append("提示：可凭感觉轻聊回味、自由联想当下，不必生硬报出存档名或「记忆漫想」字样。");
        return sb.ToString();
    }

    public static bool IsInQuietHours(int hour, int startHour, int endHour)
    {
        if (startHour == endHour) return false;
        return startHour > endHour
            ? hour >= startHour || hour < endHour
            : hour >= startHour && hour < endHour;
    }

    private bool IsNoisyReverieEntry(MemoryIndexStore.IndexEntry e)
    {
        string s = e.Summary ?? "";
        if (string.IsNullOrWhiteSpace(s) || s.Length < 12) return true;
        if (s.StartsWith("（") && s.EndsWith("短消息）")) return true;
        if (s.Contains("[源(SEBS)]", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<CaptureCamera", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<AnalyseImage", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<searchmemoryarchive", StringComparison.OrdinalIgnoreCase)
            || s.Contains("<analysewindowimage", StringComparison.OrdinalIgnoreCase)
            || s.Contains("注意！看清消息来源", StringComparison.OrdinalIgnoreCase))
            return true;
        if (_cfg.ReverieNoiseKeywords != null)
        {
            foreach (string kw in _cfg.ReverieNoiseKeywords)
            {
                if (!string.IsNullOrWhiteSpace(kw) && s.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private void StartReverieLoopIfEnabled()
    {
        if (!_cfg.ReverieEnabled || string.IsNullOrWhiteSpace(_cfg.EventSuiteUrl))
            return;

        _reverieCts = new CancellationTokenSource();
        CancellationToken ct = _reverieCts.Token;
        _ = Task.Run(async () =>
        {
            int minM = Math.Clamp(_cfg.ReverieMinIntervalMinutes, 10, 1440);
            int maxM = Math.Clamp(_cfg.ReverieMaxIntervalMinutes, minM, 1440);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int waitMin = Random.Shared.Next(minM, maxM + 1);
                    await Task.Delay(TimeSpan.FromMinutes(waitMin), ct);

                    if (IsInQuietHours(DateTime.Now.Hour, _cfg.ReverieQuietStartHour, _cfg.ReverieQuietEndHour))
                        continue;

                    string reverieText = GetReverie();
                    if (reverieText.StartsWith("记忆库里暂时没有") || reverieText.StartsWith("暂无适合漫想"))
                        continue;

                    string emitUrl = $"{_cfg.EventSuiteUrl.TrimEnd('/')}/api/emit";
                    string payload = JsonSerializer.Serialize(new
                    {
                        source = "memory",
                        kind = "reverie",
                        priority = "P3",
                        title = "记忆漫想",
                        content = reverieText,
                        mode = "Poke"
                    });
                    using StringContent content = new(payload, Encoding.UTF8, "application/json");
                    using HttpResponseMessage resp = await _llmHttp.PostAsync(emitUrl, content, ct);
                    _logger.LogInformation("[Memory] 记忆漫想已推送 EventSuite（HTTP {Code}）", (int)resp.StatusCode);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Memory] 记忆漫想周期触发异常");
                }
            }
        }, ct);
    }

    public void StopReverieLoop()
    {
        try { _reverieCts?.Cancel(); } catch { }
        try { _reverieCts?.Dispose(); } catch { }
        _reverieCts = null;
    }

    private static long ToMs(DateTime dt)
    {
        if (dt.Year < 1970) dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Local);
        if (dt.Year > 9998) dt = new DateTime(9998, 12, 31, 0, 0, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt).ToUnixTimeMilliseconds();
    }
    private static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
}
