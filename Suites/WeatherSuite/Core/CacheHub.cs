using System.Collections.Concurrent;

namespace Elvi.WeatherSuite.Core;

public static class CacheHub
{
    public static readonly TimeSpan QueryTtl = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan WarningTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan AqiTtl = TimeSpan.FromHours(2);
    public static readonly TimeSpan IndicesTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan HistoryTtl = TimeSpan.FromHours(12);
    public static readonly TimeSpan AstroTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan MinutelyTtl = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan GeoTtl = TimeSpan.FromDays(365);

    private sealed class Entry
    {
        public DateTime At;
        public Task<object?> Task = null!;
    }

    private static readonly ConcurrentDictionary<string, Entry> Map = new();
    private static readonly ConcurrentDictionary<string, int> Counts = new();

    public static async Task<T> GetOrLoadAsync<T>(string key, TimeSpan ttl, Func<Task<T>> loader, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Map.TryGetValue(key, out Entry? hit) && DateTime.Now - hit.At < ttl)
                return (T)(await hit.Task.ConfigureAwait(false))!;

            if (hit != null)
                ((ICollection<KeyValuePair<string, Entry>>)Map).Remove(KeyValuePair.Create(key, hit));

            TaskCompletionSource<object?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Entry fresh = new() { At = DateTime.Now, Task = tcs.Task };
            if (!Map.TryAdd(key, fresh))
                continue;

            _ = RunCounted(key, loader, tcs, fresh);
            try
            {
                return (T)(await tcs.Task.ConfigureAwait(false))!;
            }
            catch
            {
                if (Map.TryGetValue(key, out Entry? cur) && ReferenceEquals(cur, fresh))
                    Map.TryRemove(key, out _);
                throw;
            }
        }
    }

    public static void InvalidateCityPrefix(string prefix)
    {
        foreach (string k in Map.Keys.Where(k => k.Contains($":{prefix}", StringComparison.OrdinalIgnoreCase)).ToList())
            Map.TryRemove(k, out _);
    }

    public static void ClearForTest()
    {
        Map.Clear();
        Counts.Clear();
    }

    private static async Task RunCounted<T>(string key, Func<Task<T>> loader, TaskCompletionSource<object?> tcs, Entry fresh)
    {
        try
        {
            Count(key);
            object? value = await loader().ConfigureAwait(false);
            fresh.At = DateTime.Now;
            tcs.SetResult(value);
        }
        catch (Exception ex)
        {
            tcs.SetException(ex);
        }
    }

    private static void Count(string key)
    {
        int sep = key.IndexOf(':');
        string domain = sep > 0 ? key[..sep] : key;
        Counts.AddOrUpdate($"{DateTime.Now:yyyyMM}:{domain}", 1, (_, n) => n + 1);
        PruneIfNeeded();
    }

    private static int _adds;

    private static void PruneIfNeeded()
    {
        if (Interlocked.Increment(ref _adds) % 64 != 0 || Map.Count < 128)
            return;
        List<string> stale = Map
            .Where(kv => !kv.Key.StartsWith("geo:", StringComparison.Ordinal) &&
                         DateTime.Now - kv.Value.At > TimeSpan.FromHours(25))
            .Select(kv => kv.Key)
            .ToList();
        foreach (string k in stale)
            Map.TryRemove(k, out _);
    }

    public static int MonthRequests()
    {
        string month = DateTime.Now.ToString("yyyyMM");
        return Counts.Where(kv => kv.Key.StartsWith(month + ":", StringComparison.Ordinal)).Sum(kv => kv.Value);
    }

    public static Dictionary<string, int> MonthByDomain()
    {
        string month = DateTime.Now.ToString("yyyyMM");
        return Counts
            .Where(kv => kv.Key.StartsWith(month + ":", StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key[(month.Length + 1)..], kv => kv.Value);
    }
}
