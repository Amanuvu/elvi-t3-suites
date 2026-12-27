using Elvi.EventSuite.Config;
using Elvi.EventSuite.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elvi.EventSuite.Tests;

public static class SelfTestRunner
{
    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new InvalidOperationException("ASSERTION FAILED: " + message);
    }

    public static int RunAll()
    {
        List<(string Name, Func<Task> Test)> tests =
        [
            ("TimingEngine 5 strategies, clock, sequence & window adjustment", TestTimingEngine),
            ("ScheduledTasks recurring deduplication, one-time cleanup & Awake", TestScheduledTasksAndAwake),
            ("StudyMode 45+10 focus ladder, break exemption & UserPresence", TestStudyModeAndPresence),
            ("Track B, Bombard escalation & Sleep suppression/wake", TestTrackBAndBombardAndSleep),
            ("Dispatcher source filtering & Config isolation", TestDispatcherFilterAndConfig),
            ("Dnd mode silence, skip counting & resume summary", TestDndMode),
            ("TodoStore add, list, done, remove & persistence", TestTodoStore),
            ("AutonomyStore gates, backoff, reverie share & auto accounting", TestAutonomyStore)
        ];

        int passed = 0;
        foreach (var (name, test) in tests)
        {
            test().GetAwaiter().GetResult();
            Console.WriteLine($"[PASS] {name}");
            passed++;
        }
        Console.WriteLine($"All {passed}/{tests.Count} event self-tests passed.");
        return 0;
    }

    private static Task TestTimingEngine()
    {
        DateTime baseNow = new(2026, 12, 16, 10, 0, 0);

        // Fixed
        TimingSpec fixedSpec = new() { Mode = TimingMode.Fixed, IntervalSeconds = 120, RandomOffsetSeconds = 0 };
        var (secF, _) = TimingEngine.ComputeNext(fixedSpec, 5, baseNow, 0);
        Assert(secF == 120, $"Fixed expected 120 got {secF}");

        // Linear with cap
        TimingSpec linSpec = new() { Mode = TimingMode.Linear, IntervalSeconds = 30, StepSeconds = 50, MaxIntervalSeconds = 150, RandomOffsetSeconds = 0 };
        Assert(TimingEngine.ComputeNext(linSpec, 0, baseNow, 0).RawSeconds == 30, "Linear lv0 mismatch");
        Assert(TimingEngine.ComputeNext(linSpec, 2, baseNow, 0).RawSeconds == 130, "Linear lv2 mismatch");
        Assert(TimingEngine.ComputeNext(linSpec, 5, baseNow, 0).RawSeconds == 150, "Linear cap mismatch");

        // Exponential with cap
        TimingSpec expSpec = new() { Mode = TimingMode.Exponential, IntervalSeconds = 60, IntervalMultiplier = 3, MaxRetryCount = 3, MaxIntervalSeconds = 1000, RandomOffsetSeconds = 0 };
        Assert(TimingEngine.ComputeNext(expSpec, 2, baseNow, 0).RawSeconds == 540, "Exp lv2 expected 540");
        Assert(TimingEngine.ComputeNext(expSpec, 4, baseNow, 0).RawSeconds == 1000, "Exp cap expected 1000");

        // Sequence
        TimingSpec seqSpec = new() { Mode = TimingMode.Sequence, SequenceSeconds = "1m, 5m, 10s", SequenceLoop = true, RandomOffsetSeconds = 0 };
        Assert(TimingEngine.ComputeNext(seqSpec, 0, baseNow, 0).RawSeconds == 60, "Seq[0] expected 60");
        Assert(TimingEngine.ComputeNext(seqSpec, 1, baseNow, 0).RawSeconds == 300, "Seq[1] expected 300");
        Assert(TimingEngine.ComputeNext(seqSpec, 3, baseNow, 0).RawSeconds == 60, "Seq loop wrap mismatch");

        // DailyClock + ActiveWindow
        TimingSpec clkSpec = new() { Mode = TimingMode.DailyClock, ClockTimes = ":00,:30", ActiveTimeWindow = "12:00-14:00" };
        var (_, nextClk) = TimingEngine.ComputeNext(clkSpec, 0, baseNow, 0);
        Assert(nextClk == new DateTime(2026, 12, 16, 12, 0, 0), $"DailyClock window expected 12:00 got {nextClk}");

        // Wakeup parsing
        DateTime? w1 = TimingEngine.ParseWakeupTime("1h30m", baseNow);
        Assert(w1 == new DateTime(2026, 12, 16, 11, 30, 0), "ParseWakeup 1h30m failed");
        DateTime? w2 = TimingEngine.ParseWakeupTime("07:30", baseNow);
        Assert(w2 == new DateTime(2026, 12, 17, 7, 30, 0), "ParseWakeup 07:30 next-day wrap failed");

        return Task.CompletedTask;
    }

    private static async Task TestScheduledTasksAndAwake()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviEventTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            EventSuiteConfig cfg = new() { QQSuiteUrl = "", PetSuiteUrl = "" };

            await using EventSuiteEngine engine = new(cfg, cfgPath, tempDir, NullLogger.Instance, () => 0);
            engine.ManageScheduled("add_recurring", "午饭提醒", "去吃饭", 11, 28, null, null, "Poke", null);

            DateTime at1128 = DateTime.Today.AddHours(11).AddMinutes(28);
            await engine.TickOnceAsync(at1128);
            List<EventInboxItem> ev1 = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(ev1.Count == 1 && ev1[0].Source == "scheduled" && ev1[0].Title == "午饭提醒", $"Recurring should trigger once at 11:28, got {ev1.Count}");

            // 1分钟后不应重复触发
            await engine.TickOnceAsync(at1128.AddMinutes(1));
            Assert(engine.Dispatcher.InboxCount == 0, "Recurring must not trigger twice on same day");

            // 添加一次性任务并测试 6 分钟后触发 + 自动清理
            engine.ManageScheduled("add_once", "喝水", "喝一口", null, null, null, 5, "Poke", null);
            await engine.TickOnceAsync(DateTime.Now.AddMinutes(6));
            List<EventInboxItem> ev2 = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(ev2.Count == 1 && ev2[0].Kind == "scheduled_once", $"One-time task should fire, got {ev2.Count}");
            Assert(ev2[0].Content.Contains("[定时任务:喝水]") && ev2[0].Content.Contains("一次性任务已触发并自动清理"),
                $"Poke should retain system tags, got: {ev2[0].Content}");
            Assert(cfg.ScheduledTasks.Count == 1, "One-time task should be removed after firing");

            // 直推用户侧文案去系统标记断言
            Assert(EventDispatcher.ResolveUserContent(ev2[0].Content, "喝一口") == "喝一口", "Direct user text should be clean");
            Assert(EventDispatcher.ResolveUserContent("[定时任务:洗澡] ", "") == "[定时任务:洗澡] ", "Null/empty userContent falls back to content");

            // Both 模式验证入站保留系统标记
            engine.ManageScheduled("add_once", "晚间洗澡提醒", "18点30啦，去洗澡吧", null, null, null, 2, "Both", null);
            await engine.TickOnceAsync(DateTime.Now.AddMinutes(3));
            List<EventInboxItem> ev3 = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(ev3.Count == 1 && ev3[0].Content.Contains("[定时任务:晚间洗澡提醒]") && ev3[0].Content.Contains("一次性任务已触发并自动清理"),
                $"Both inbox item should retain AI tags, got: {ev3.FirstOrDefault()?.Content}");

            // atTime 解析：纯 HH:mm 已过顺延明日；完整日期已过直接拒绝
            DateTime nowLocal = new(2026, 12, 24, 18, 27, 0);
            Assert(EventSuiteEngine.TryParseOneTimeTarget("08:00", nowLocal, out DateTime t1, out _) && t1 == new DateTime(2026, 12, 25, 8, 0, 0), "HH:mm past should roll to tomorrow");
            Assert(EventSuiteEngine.TryParseOneTimeTarget("20:00", nowLocal, out DateTime t2, out _) && t2 == new DateTime(2026, 12, 24, 20, 0, 0), "HH:mm future should stay today");
            Assert(!EventSuiteEngine.TryParseOneTimeTarget("2026-12-24 08:00", nowLocal, out _, out string? pastErr) && (pastErr?.Contains("已过期") ?? false), "Past full datetime must be rejected");
            Assert(EventSuiteEngine.TryParseOneTimeTarget("2026-12-25 08:00", nowLocal, out DateTime t3, out _) && t3 == new DateTime(2026, 12, 25, 8, 0, 0), "Future full datetime should parse");

            // 关机错过补偿：<=6h 补发并带标记，>6h 安静丢弃
            cfg.ScheduledTasks.Add(new ScheduledTaskItem
            {
                Name = "早起补提醒",
                Message = "起床啦",
                Type = ScheduledTaskType.OneTime,
                TriggerTimeUtc = DateTime.UtcNow.AddHours(-2),
                Enabled = true,
                FireOnBootIfMissed = true,
                DispatchMode = "Poke"
            });
            cfg.ScheduledTasks.Add(new ScheduledTaskItem
            {
                Name = "太久过期",
                Message = "旧事不提",
                Type = ScheduledTaskType.OneTime,
                TriggerTimeUtc = DateTime.UtcNow.AddHours(-8),
                Enabled = true,
                FireOnBootIfMissed = true,
                DispatchMode = "Poke"
            });
            await engine.TickOnceAsync(DateTime.Now);
            List<EventInboxItem> ev4 = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(ev4.Count == 1 && ev4[0].Title == "早起补提醒" && ev4[0].Content.Contains("[补提醒·原定"),
                $"Expected only 2h-overdue task to fire with tag, got {ev4.Count}: {ev4.FirstOrDefault()?.Content}");
            Assert(cfg.ScheduledTasks.All(t => t.Name != "早起补提醒" && t.Name != "太久过期"), "Both overdue tasks should be removed");

            // 默认 EmitStartPrompt=false 静默
            Assert(!new EventSuiteConfig().EmitStartPrompt, "EmitStartPrompt should default to false");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestStudyModeAndPresence()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviEventTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            double mockIdle = 0;
            EventSuiteConfig cfg = new()
            {
                QQSuiteUrl = "",
                EnablePresenceEvents = true,
                AwayThresholdSeconds = 60,
                PresenceNotifyMinAwaySeconds = 300,
            };

            await using EventSuiteEngine engine = new(cfg, cfgPath, tempDir, NullLogger.Instance, () => mockIdle);
            engine.ManageStudy("enter", 30, 50, 230, 45, 10, null);
            await engine.TickOnceAsync(DateTime.Now.AddSeconds(35));
            List<EventInboxItem> s1 = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(s1.Count == 1 && s1[0].Source == "study", "Expected study focus tick");

            // Break 期间豁免 reset_focus
            engine.ManageStudy("break", null, null, null, null, 10, null);
            string resBreakReset = engine.ManageStudy("reset_focus", null, null, null, null, null, "测试");
            Assert(resBreakReset.Contains("豁免"), "Break must exempt reset_focus");

            // 短暂离席（120s < 播报下限 300s）不播报，避免来回切换刷屏
            mockIdle = 120;
            await engine.TickOnceAsync(DateTime.Now.AddSeconds(40));
            List<EventInboxItem> shortAway = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(!shortAway.Any(e => e.Kind == "user_away"), "Short absence must stay silent");

            // 真正离席（400s >= 300s）才播报一次
            mockIdle = 400;
            await engine.TickOnceAsync(DateTime.Now.AddSeconds(41));
            List<EventInboxItem> awayEv = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(awayEv.Any(e => e.Kind == "user_away"), "Expected user_away event");

            mockIdle = 0.2;
            await engine.TickOnceAsync(DateTime.Now.AddSeconds(41));
            List<EventInboxItem> backEv = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(backEv.Any(e => e.Kind == "user_back"), "Expected user_back event");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestTrackBAndBombardAndSleep()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviEventTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            EventSuiteConfig cfg = new() { QQSuiteUrl = "", PetSuiteUrl = "" };

            await using EventSuiteEngine engine = new(cfg, cfgPath, tempDir, NullLogger.Instance, () => 0);

            // Track B maxTimes = 2
            engine.ManageTrackB("start", "喝水", null, "喝水:{task}", "Poke", "Fixed", 10, null, null, null, null, null, 2, true, null, null, null);
            DateTime t0 = DateTime.Now;
            await engine.TickOnceAsync(t0.AddSeconds(15));
            await engine.TickOnceAsync(t0.AddSeconds(30));
            Assert(!cfg.TrackBEnabled && engine.TrackBTriggeredCount == 2, "Track B should auto-stop at maxTimes=2");
            engine.Dispatcher.PollEvents(10, consume: true);

            // Bombard 3 rounds with escalate=2 (QQ url empty so direct QQ is safe no-op)
            engine.ManageBombard("start", "看书", "赶紧看", 5, 3, 2, null, null);
            DateTime t1 = DateTime.Now;
            await engine.TickOnceAsync(t1.AddSeconds(6));
            await engine.TickOnceAsync(t1.AddSeconds(12));
            await engine.TickOnceAsync(t1.AddSeconds(18));
            List<EventInboxItem> bEvents = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(bEvents.Count == 3 && bEvents[0].Kind == "bombard_tick" && bEvents[1].Kind == "bombard_escalated",
                $"Bombard expected tick+escalated, got {string.Join(",", bEvents.Select(e => e.Kind))}");

            // Sleep suppresses until wakeup
            engine.ManageSleep("sleep", null, 30, null);
            engine.ManageScheduled("add_once", "睡中", "不该早响", null, null, null, 5, "Poke", null);
            await engine.TickOnceAsync(DateTime.Now.AddMinutes(10));
            Assert(engine.Dispatcher.InboxCount == 0, "Sleep must suppress scheduled tasks");
            await engine.TickOnceAsync(DateTime.Now.AddMinutes(31));
            List<EventInboxItem> wakeEvents = engine.Dispatcher.PollEvents(10, consume: true);
            Assert(wakeEvents.Any(e => e.Kind == "sleep_wake") && wakeEvents.Any(e => e.Kind == "scheduled_once"),
                "Expiry of sleep should wake and process queued task");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestDndMode()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviEventDndTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            EventSuiteConfig cfg = new()
            {
                EnablePeriodicReport = true,
                UpdateInterval = 600,
                UpdateRandomOffset = 0,
                CustomReportModes = [],
                StartPrompt = "",
                DestroyPrompt = "",
                MasterScheduledTask = false,
                MasterTrackBMode = false,
                MasterBombardMode = false,
                MasterStudyMode = false,
                MasterSleepMode = false,
            };
            await using EventSuiteEngine engine = new(cfg, cfgPath, tempDir, NullLogger.Instance, () => 0);

            Assert(engine.Control("scene_mode", null, null, null, null, null, null, null, null, null, null, null, null, "dnd", true)
                .Contains("勿扰模式已开启"), "dnd should report enabled");
            Assert(engine.IsSilenced, "engine should be silenced under dnd");

            DateTime now = new(2026, 12, 17, 9, 0, 0);
            await engine.TickOnceAsync(now);
            await engine.TickOnceAsync(now.AddSeconds(1));
            Assert(engine.SilencedSkips == 2, $"dnd should skip ticks, got {engine.SilencedSkips}");
            Assert(engine.Dispatcher.InboxCount == 0, "dnd must not dispatch anything");

            string off = engine.Control("scene_mode", null, null, null, null, null, null, null, null, null, null, null, null, "dnd", false);
            Assert(off.Contains("静默期跳过 2 次调度"), $"disable dnd should summarise skips, got: {off}");
            Assert(!engine.IsSilenced, "engine should leave silenced state");

            string unknown = engine.Control("scene_mode", null, null, null, null, null, null, null, null, null, null, null, null, "peak", true);
            Assert(unknown.Contains("只保留勿扰"), $"removed modes should be rejected, got: {unknown}");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task TestDispatcherFilterAndConfig()    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviEventTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            EventSuiteConfig cfg = new();
            await using EventSuiteEngine engine = new(cfg, cfgPath, tempDir, NullLogger.Instance, () => 0);

            engine.Dispatcher.EnqueueInbox("weather", "warning", "P0", "寒潮", "寒潮预警");
            engine.Dispatcher.EnqueueInbox("scheduled", "scheduled_recurring", "P1", "吃饭", "吃饭提醒");

            List<EventInboxItem> wx = engine.Dispatcher.PollEvents(10, consume: true, sourceFilter: "weather");
            Assert(wx.Count == 1 && wx[0].Source == "weather", "Filtered consume failed");
            Assert(engine.Dispatcher.InboxCount == 1, "Non-matching item should stay in inbox");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static Task TestAutonomyStore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviAutonomyTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string path = Path.Combine(tempDir, "autonomy.json");
            AutonomyConfig cfg = new()
            {
                Enabled = true,
                DailySoftMax = 5,
                MinGapMinutes = 45,
                AfterUserReplyCooldownMinutes = 30,
                MaxUnansweredStreak = 3,
                QuietStartHour = 23,
                QuietEndHour = 9,
                ThoughtWindowSeconds = 300
            };
            AutonomyStore store = new(path, cfg);
            DateTimeOffset t0 = new(2026, 12, 24, 14, 0, 0, TimeSpan.FromHours(8));

            string add1 = store.AddThought("followup", "打球回来", "问问出汗没和鼻子还红不红", "time", afterMinutes: 10, nowOverride: t0);
            Assert(add1.Contains("#1") && add1.Contains("打球回来"), "add failed: " + add1);

            // 未到期不可触发
            Assert(!store.TryPickDueThought(t0.AddMinutes(5), false, false, false, false, out _, out _, out string rNotDue) && rNotDue == "no_due_thought", "should wait until due");
            // 睡眠/静默/专注硬拦截；全屏默认放行（RespectFullscreen=true 时拦截）
            Assert(!store.TryPickDueThought(t0.AddMinutes(15), true, false, false, false, out _, out _, out string rSleep) && rSleep == "sleeping", "sleep gate failed");
            Assert(!store.TryPickDueThought(new DateTimeOffset(2026, 12, 24, 23, 30, 0, TimeSpan.FromHours(8)), false, false, false, false, out _, out _, out string rQuiet) && rQuiet == "quiet_hours", "quiet gate failed");
            Assert(!store.TryPickDueThought(t0.AddMinutes(15), false, true, false, false, out _, out _, out string rStudy) && rStudy == "study_focus", "study gate failed");
            cfg.RespectFullscreen = true;
            Assert(!store.TryPickDueThought(t0.AddMinutes(15), false, false, true, false, out _, out _, out string rFs) && rFs == "fullscreen", "fullscreen gate failed when enabled");
            cfg.RespectFullscreen = false;

            // 到期触发（全屏默认不拦）：极简格式无长尾巴
            Assert(store.TryPickDueThought(t0.AddMinutes(15), false, false, true, false, out _, out string line, out _), "should pick due thought even in fullscreen by default");
            Assert(line == "followup｜打球回来：问问出汗没和鼻子还红不红（今0/5·未回0）", "unexpected clean line: " + line);

            // 定时提醒比念头尝试更近时不误记账
            store.RecordScheduledDispatch(t0.AddMinutes(16));
            Assert(!store.RecordOwnerOutbound(t0.AddMinutes(17)), "scheduled dispatch should shield autonomy budget");

            // 念头触发 -> 5m 内主人私聊出站自动记账（连发第二句不双计）
            store.AddThought("care", "喝水", "午后提醒喝温水", "time", afterMinutes: 1, nowOverride: t0.AddMinutes(70));
            Assert(store.TryPickDueThought(t0.AddMinutes(75), false, false, false, false, out _, out _, out _), "2nd thought should fire");
            Assert(store.RecordOwnerOutbound(t0.AddMinutes(76)), "outbound inside 5m window should count");
            Assert(!store.RecordOwnerOutbound(t0.AddMinutes(76).AddSeconds(5)), "2nd rapid outbound must not double-count");

            // 再次触发：mem_reverie 共享门禁（间隔不足 45m 必须被拦）
            Assert(!store.TryAllowExternalReverie(t0.AddMinutes(90), false, false, false, out string revGap) && revGap == "min_gap_sent", "reverie should respect min gap: " + revGap);
            Assert(store.TryAllowExternalReverie(t0.AddMinutes(130), false, false, false, out _), "reverie should pass after gap");
            Assert(store.RecordOwnerOutbound(t0.AddMinutes(131)), "reverie outbound counts toward shared streak");

            // 未回 2 次 -> 退避翻倍（需等 90m）
            Assert(!store.TryAllowExternalReverie(t0.AddMinutes(190), false, false, false, out _), "backoff x2 should block at +59m");
            Assert(store.TryAllowExternalReverie(t0.AddMinutes(230), false, false, false, out _), "backoff x2 should allow at +99m");
            Assert(store.RecordOwnerOutbound(t0.AddMinutes(231)), "3rd unanswered outbound");

            // 未回达 3 次 -> 歇住等主人先开口；主人一开口立刻清零并刷刚聊完冷却
            Assert(!store.TryAllowExternalReverie(t0.AddMinutes(400), false, false, false, out string paused) && paused == "unanswered_backoff_pause", "streak 3 must pause");
            store.RecordOwnerActive(t0.AddMinutes(410));
            Assert(!store.TryAllowExternalReverie(t0.AddMinutes(420), false, false, false, out string recent) && recent == "recent_owner_chat", "30m cooldown after user chat");
            Assert(store.TryAllowExternalReverie(t0.AddMinutes(450), false, false, false, out _), "should recover after owner reply + cooldown");

            // 持久化重载校验
            AutonomyStore reloaded = new(path, cfg);
            Assert(reloaded.GetStatusText(t0.AddMinutes(451)).Contains("今 3/5"), "persistence failed");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static Task TestTodoStore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviTodoTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string path = Path.Combine(tempDir, "todo.json");
            TodoStore store = new(path);
            string added = store.Handle("add", title: "补存网课", note: "测试", due: "周五");
            Assert(added.Contains("#1") && added.Contains("补存网课"), $"add failed: {added}");
            string ls1 = store.Handle("list");
            Assert(ls1.Contains("[ ] #1 补存网课"), $"list failed: {ls1}");

            TodoStore reloaded = new(path);
            string done = reloaded.Handle("done", title: "网课");
            Assert(done.Contains("已完成待办 #1"), $"done failed: {done}");
            string lsPending = reloaded.Handle("list");
            Assert(lsPending.Contains("没有未完成待办"), $"pending list failed: {lsPending}");
            string lsAll = reloaded.Handle("list", includeDone: true);
            Assert(lsAll.Contains("[x] #1"), $"includeDone list failed: {lsAll}");
            string cleared = reloaded.Handle("clear_done");
            Assert(cleared.Contains("已清理 1 条"), $"clear_done failed: {cleared}");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
        return Task.CompletedTask;
    }
}
