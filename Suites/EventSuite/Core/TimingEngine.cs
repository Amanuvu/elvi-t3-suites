using System.Globalization;
using System.Text.RegularExpressions;
using Elvi.EventSuite.Config;

namespace Elvi.EventSuite.Core;

public static class TimingEngine
{
    public static int[] ParseSequence(string? seqText, int minFloor = 5)
    {
        if (string.IsNullOrWhiteSpace(seqText))
            return [Math.Max(minFloor, 30)];

        List<int> list = [];
        foreach (string raw in seqText.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string s = raw.Trim().ToLowerInvariant();
            int val = 0;
            if (s.EndsWith('h') && double.TryParse(s[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out double hv))
                val = (int)Math.Round(hv * 3600);
            else if (s.EndsWith('m') && double.TryParse(s[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out double mv))
                val = (int)Math.Round(mv * 60);
            else if (s.EndsWith('s') && double.TryParse(s[..^1], NumberStyles.Any, CultureInfo.InvariantCulture, out double sv))
                val = (int)Math.Round(sv);
            else if (int.TryParse(s, out int iv))
                val = iv;

            if (val > 0)
                list.Add(Math.Max(minFloor, Math.Clamp(val, minFloor, 86400)));
        }
        return list.Count > 0 ? [.. list] : [Math.Max(minFloor, 30)];
    }

    public static List<(int StartMin, int EndMin)> ParseTimeWindows(string? windowText)
    {
        List<(int, int)> result = [];
        if (string.IsNullOrWhiteSpace(windowText))
            return result;

        foreach (string seg in windowText.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match m = Regex.Match(seg.Trim(), @"^(\d{1,2}):(\d{2})\s*[-~至到]\s*(\d{1,2}):(\d{2})$");
            if (!m.Success) continue;
            int sh = int.Parse(m.Groups[1].Value), sm = int.Parse(m.Groups[2].Value);
            int eh = int.Parse(m.Groups[3].Value), em = int.Parse(m.Groups[4].Value);
            if (sh < 0 || sh > 23 || sm < 0 || sm > 59 || eh < 0 || eh > 24 || em < 0 || em > 59)
                continue;
            int startMin = sh * 60 + sm;
            int endMin = eh == 24 ? 1440 : eh * 60 + em;
            if (startMin == endMin) continue;
            result.Add((startMin, endMin));
        }
        return result;
    }

    public static bool IsDayAllowed(int activeDayBits, DayOfWeek day) =>
        activeDayBits == 0 || (activeDayBits & (1 << (int)day)) != 0;

    public static string FormatDayBits(int bits)
    {
        if (bits == 0) return "每天";
        string[] names = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
        return string.Join("、", Enumerable.Range(0, 7).Where(i => (bits & (1 << i)) != 0).Select(i => names[i]));
    }

    public static int ParseDaysOfWeek(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int bits = 0;
        foreach (string tok in text.Split([',', '，', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            string t = tok.Trim().ToLowerInvariant();
            int? idx = t switch
            {
                "7" or "0" or "日" or "周日" or "天" or "sun" => 0,
                "1" or "一" or "周一" or "mon" => 1,
                "2" or "二" or "周二" or "tue" => 2,
                "3" or "三" or "周三" or "wed" => 3,
                "4" or "四" or "周四" or "thu" => 4,
                "5" or "五" or "周五" or "fri" => 5,
                "6" or "六" or "周六" or "sat" => 6,
                _ => null
            };
            if (idx != null) bits |= 1 << idx.Value;
        }
        return bits;
    }

    public static bool IsInTimeWindow(DateTime dt, string? windowText, int activeDayBits)
    {
        if (!IsDayAllowed(activeDayBits, dt.DayOfWeek))
            return false;
        var windows = ParseTimeWindows(windowText);
        if (windows.Count == 0)
            return true;
        int curMin = dt.Hour * 60 + dt.Minute;
        foreach (var (s, e) in windows)
        {
            if (s < e)
            {
                if (curMin >= s && curMin < e) return true;
            }
            else
            {
                if (curMin >= s || curMin < e) return true;
            }
        }
        return false;
    }

    public static DateTime AdjustToWindow(DateTime candidate, string? windowText, int activeDayBits)
    {
        if (activeDayBits == 0 && string.IsNullOrWhiteSpace(windowText))
            return candidate;

        var windows = ParseTimeWindows(windowText);
        if (IsInTimeWindow(candidate, windowText, activeDayBits))
            return candidate;

        for (int dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            DateTime date = candidate.Date.AddDays(dayOffset);
            if (!IsDayAllowed(activeDayBits, date.DayOfWeek))
                continue;

            if (windows.Count == 0)
            {
                if (date > candidate) return date;
            }
            else
            {
                List<DateTime> candidates = [];
                foreach (var (s, _) in windows)
                {
                    DateTime t = date.AddMinutes(s);
                    if (t > candidate) candidates.Add(t);
                }
                if (candidates.Count > 0)
                    return candidates.Min();
            }
        }
        return candidate;
    }

    public static DateTime? ComputeNextClockTime(DateTime after, string? clockTimesText, string? windowText, int activeDayBits)
    {
        if (string.IsNullOrWhiteSpace(clockTimesText))
            return null;

        List<(bool hourly, int hour, int minute)> specs = [];
        foreach (string raw in clockTimesText.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string s = raw.Trim();
            Match mHourly = Regex.Match(s, @"^:(\d{1,2})$");
            if (mHourly.Success)
            {
                int min = int.Parse(mHourly.Groups[1].Value);
                if (min is >= 0 and <= 59) specs.Add((true, 0, min));
                continue;
            }
            Match mDaily = Regex.Match(s, @"^(\d{1,2}):(\d{2})$");
            if (mDaily.Success)
            {
                int h = int.Parse(mDaily.Groups[1].Value), m = int.Parse(mDaily.Groups[2].Value);
                if (h is >= 0 and <= 23 && m is >= 0 and <= 59) specs.Add((false, h, m));
            }
        }
        if (specs.Count == 0) return null;

        DateTime best = DateTime.MaxValue;
        DateTime baseSearch = after.AddSeconds(1);
        for (int dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            DateTime dayDate = baseSearch.Date.AddDays(dayOffset);
            if (!IsDayAllowed(activeDayBits, dayDate.DayOfWeek))
                continue;

            foreach (var (hourly, h, m) in specs)
            {
                if (hourly)
                {
                    int startHour = dayOffset == 0 ? baseSearch.Hour : 0;
                    for (int hh = startHour; hh <= 23; hh++)
                    {
                        DateTime cand = dayDate.AddHours(hh).AddMinutes(m);
                        if (cand > baseSearch && IsInTimeWindow(cand, windowText, activeDayBits) && cand < best)
                            best = cand;
                    }
                }
                else
                {
                    DateTime cand = dayDate.AddHours(h).AddMinutes(m);
                    if (cand > baseSearch && IsInTimeWindow(cand, windowText, activeDayBits) && cand < best)
                        best = cand;
                }
            }
            if (best != DateTime.MaxValue) return best;
        }
        return best == DateTime.MaxValue ? null : best;
    }

    public static (int RawSeconds, DateTime NextTime) ComputeNext(TimingSpec spec, int layer, DateTime? nowOverride = null, int? shakeOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        int floor = Math.Max(5, spec.MinIntervalFloor);
        int baseSec = Math.Max(floor, spec.IntervalSeconds);
        int offset = Math.Max(0, spec.RandomOffsetSeconds);
        int shake = shakeOverride ?? (offset > 0 ? Random.Shared.Next(-offset, offset + 1) : 0);
        int cap = spec.MaxIntervalSeconds > 0 ? Math.Max(floor, spec.MaxIntervalSeconds) : 0;
        int safeLayer = Math.Max(0, layer);

        if (spec.Mode == TimingMode.DailyClock)
        {
            DateTime? nextClock = ComputeNextClockTime(now, spec.ClockTimes, spec.ActiveTimeWindow, spec.ActiveDayBits);
            if (nextClock != null)
            {
                int sec = Math.Max(1, (int)Math.Ceiling((nextClock.Value - now).TotalSeconds));
                return (sec, nextClock.Value);
            }
        }

        int rawSec;
        switch (spec.Mode)
        {
            case TimingMode.Fixed:
                rawSec = Math.Max(floor, baseSec + shake);
                break;

            case TimingMode.Linear:
            {
                int step = Math.Max(0, spec.StepSeconds);
                int val = baseSec + safeLayer * step + shake;
                if (cap > 0) val = Math.Min(val, cap);
                rawSec = Math.Max(floor, val);
                break;
            }

            case TimingMode.Sequence:
            {
                int[] seq = ParseSequence(spec.SequenceSeconds, floor);
                int idx = spec.SequenceLoop ? safeLayer % seq.Length : Math.Min(safeLayer, seq.Length - 1);
                int val = seq[idx] + shake;
                if (cap > 0) val = Math.Min(val, cap);
                rawSec = Math.Max(floor, val);
                break;
            }

            case TimingMode.Exponential:
            default:
            {
                int mult = Math.Max(1, spec.IntervalMultiplier);
                int maxRetry = Math.Clamp(spec.MaxRetryCount, 0, 20);
                double pow = Math.Pow(mult, Math.Min(safeLayer, maxRetry));
                double valD = (baseSec + shake) * pow;
                if (valD > 86400) valD = 86400;
                int val = (int)Math.Round(valD);
                if (cap > 0) val = Math.Min(val, cap);
                rawSec = Math.Max(floor, val);
                break;
            }
        }

        DateTime nextTime = AdjustToWindow(now.AddSeconds(rawSec), spec.ActiveTimeWindow, spec.ActiveDayBits);
        int finalSec = Math.Max(1, (int)Math.Ceiling((nextTime - now).TotalSeconds));
        return (finalSec, nextTime);
    }

    public static string FormatSummary(TimingSpec spec)
    {
        int floor = Math.Max(5, spec.MinIntervalFloor);
        int baseSec = Math.Max(floor, spec.IntervalSeconds);
        int offset = Math.Max(0, spec.RandomOffsetSeconds);
        string offsetStr = offset > 0 ? $"±{offset}" : "";
        string capStr = spec.MaxIntervalSeconds > 0 ? $" 封顶{spec.MaxIntervalSeconds}s" : "";
        string winStr = string.IsNullOrWhiteSpace(spec.ActiveTimeWindow) ? "" : $" [{spec.ActiveTimeWindow.Trim()}]";

        string core = spec.Mode switch
        {
            TimingMode.Fixed => $"固定 {baseSec}s{offsetStr}",
            TimingMode.Linear => $"线性 {baseSec}s{offsetStr} +{Math.Max(0, spec.StepSeconds)}s/轮{capStr}",
            TimingMode.Sequence => $"序列 [{spec.SequenceSeconds}]{(spec.SequenceLoop ? "循环" : "驻末")}{offsetStr}{capStr}",
            TimingMode.DailyClock => $"定点 [{spec.ClockTimes}]",
            _ => $"指数 {baseSec}s{offsetStr} ×{Math.Max(1, spec.IntervalMultiplier)}^{Math.Clamp(spec.MaxRetryCount, 0, 20)}{capStr}",
        };
        return core + winStr;
    }

    public static TimingMode ParseTimingMode(string? text, TimingMode fallback = TimingMode.Fixed)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        return text.Trim().ToLowerInvariant() switch
        {
            "exp" or "exponential" or "指数" or "指数退避" => TimingMode.Exponential,
            "fixed" or "固定" or "恒定" => TimingMode.Fixed,
            "linear" or "线性" or "线性递增" or "阶梯" => TimingMode.Linear,
            "seq" or "sequence" or "序列" or "自定义序列" => TimingMode.Sequence,
            "clock" or "dailyclock" or "定点" or "时刻表" => TimingMode.DailyClock,
            _ => fallback
        };
    }

    public static DateTime? ParseWakeupTime(string? text, DateTime? nowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        DateTime now = nowOverride ?? DateTime.Now;
        text = text.Trim();

        Match match = Regex.Match(text, @"^(?:(\d+)\s*h)?\s*(?:(\d+)\s*m)?$", RegexOptions.IgnoreCase);
        if (match.Success && (match.Groups[1].Success || match.Groups[2].Success))
        {
            int hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0;
            int minutes = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
            if (hours + minutes > 0)
                return now.AddHours(hours).AddMinutes(minutes);
        }
        if (int.TryParse(text, out int bareMinutes) && bareMinutes > 0)
            return now.AddMinutes(bareMinutes);

        if (DateTime.TryParseExact(text, ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime timeOnly))
        {
            DateTime today = now.Date.Add(timeOnly.TimeOfDay);
            return today > now ? today : today.AddDays(1);
        }
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime parsed)
            || DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out parsed))
            return parsed;

        return null;
    }
}
