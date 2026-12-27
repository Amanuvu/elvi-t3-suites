using Elvi.WeatherSuite.Config;
using Elvi.WeatherSuite.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elvi.WeatherSuite.Tests;

public static class SelfTestRunner
{
    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new InvalidOperationException("ASSERTION FAILED: " + message);
    }

    public static int RunAll()
    {
        List<(string Name, Action Test)> tests =
        [
            ("CacheHub singleflight deduplication & failure retry", TestCacheHub),
            ("WeatherRule validation, summary & template rendering", TestWeatherRules),
            ("WeatherRuleEngine evaluation (now/tomorrow/intraday/day_over_day/weather_code)", TestRuleEngine),
            ("WeatherTexts formatting & QCodeToWwo mapping", TestTextsAndCodes),
            ("WeatherMonitor quiet hours, inbox queue & config masking", TestMonitorAndConfig)
        ];

        int passed = 0;
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"[PASS] {name}");
            passed++;
        }
        Console.WriteLine($"All {passed}/{tests.Count} weather self-tests passed.");
        return 0;
    }

    private static void TestCacheHub()
    {
        CacheHub.ClearForTest();
        int calls = 0;
        Task<string>[] concurrent = Enumerable.Range(0, 5)
            .Select(_ => CacheHub.GetOrLoadAsync("wx:test:3", TimeSpan.FromMinutes(3), async () =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(30);
                return "ok";
            }, CancellationToken.None))
            .ToArray();
        Task.WaitAll(concurrent);
        Assert(calls == 1, $"Expected singleflight calls=1, got {calls}");
        Assert(CacheHub.MonthRequests() == 1, "MonthRequests mismatch");

        bool threw = false;
        try
        {
            CacheHub.GetOrLoadAsync<string>("wx:fail", TimeSpan.FromMinutes(3),
                () => Task.FromException<string>(new InvalidOperationException("boom")), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch { threw = true; }
        Assert(threw, "Failed loader must propagate exception");

        string recovered = CacheHub.GetOrLoadAsync("wx:fail", TimeSpan.FromMinutes(3),
            () => Task.FromResult("recovered"), CancellationToken.None).GetAwaiter().GetResult();
        Assert(recovered == "recovered", "Failed cache entry should be evicted for retry");
    }

    private static void TestWeatherRules()
    {
        WeatherRule valid = new()
        {
            Name = "高温告警",
            Window = "now",
            Metric = "temp",
            Op = ">=",
            Threshold = 35,
            Level = "push"
        };
        Assert(valid.Validate() == null, "Valid rule rejected");

        WeatherRule invalidChanged = new() { Name = "坏规则", Window = "now", Metric = "temp", Op = "changed", Threshold = 5 };
        Assert(invalidChanged.Validate() != null, "now + changed must be rejected");

        string rendered = valid.Render("北京", 36.2, null, "12-15 14:00");
        Assert(rendered.Contains("36.2") && rendered.Contains("35"), $"Unexpected render: {rendered}");

        List<WeatherRule> defaults = DefaultRules.Create();
        Assert(defaults.Count == 6 && defaults.All(r => r.Validate() == null), "Default rules invalid");
    }

    private static void TestRuleEngine()
    {
        WeatherRuleEngine engine = new();
        WeatherData data = new()
        {
            City = "北京",
            FetchedAt = DateTime.Now,
            Now = new CurrentObs { Temp = 12, Code = 296, Text = "小雨", Humidity = 80, WindKph = 35, Uv = 3 },
            Air = new AirInfo { Aqi = 165, Category = "中度污染" },
            Days =
            [
                new DayForecast
                {
                    Date = DateTime.Today, MaxC = 14, MinC = 6, DayCode = 296,
                    Hourly = [new HourPoint { Time = 14, Ts = DateTime.Today.AddHours(14), RainProb = 80, ThunderProb = 60, Code = 389 }]
                },
                new DayForecast { Date = DateTime.Today.AddDays(1), MaxC = 4, MinC = -2, DayCode = 113 }
            ]
        };
        DaySnap baseline = new() { Date = DateTime.Today.ToString("yyyy-MM-dd"), TempNow = 20, TempMax = 14, TempMin = 6, Code = 113 };
        DaySnap yesterday = new() { Date = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"), TempNow = 22, TempMax = 24, TempMin = 10, Code = 113 };

        List<WeatherRule> rules = DefaultRules.Create();
        rules.Add(new WeatherRule { Name = "AQI污染", Window = "now", Metric = "aqi", Op = ">", Threshold = 150, Level = "push" });

        HashSet<string> noData = [];
        List<RuleHit> hits = engine.Evaluate(rules, "北京", data, baseline, yesterday, noData);
        Assert(noData.Count == 0, $"Unexpected noDataMetrics: {string.Join(",", noData)}");
        Assert(hits.Any(h => h.Rule.Name == "强降温/升温"), "Expected tomorrow temp drop hit");
        Assert(hits.Any(h => h.Rule.Name == "降雨/雷暴临近"), "Expected hourly rain prob hit");
        Assert(hits.Any(h => h.Rule.Name == "今日较昨日突变"), "Expected day_over_day drop hit");
        Assert(hits.Any(h => h.Rule.Name == "当日累计变化"), "Expected intraday temp change hit");
        Assert(hits.Any(h => h.Rule.Name == "现象突变（当日）"), "Expected intraday weather_code hit");
        Assert(hits.Any(h => h.Rule.Name == "AQI污染"), "Expected AQI hit");
    }

    private static void TestTextsAndCodes()
    {
        Assert(QWeatherClient.QCodeToWwo("100") == 113, "QCode 100 -> 113 failed");
        Assert(QWeatherClient.QCodeToWwo("305") == 296, "QCode 305 -> 296 failed");
        Assert(WeatherTexts.CodeCnOf(113) == "晴", "CodeCnOf(113) failed");
        Assert(WeatherTexts.MoonCnOf("full-moon") == "满月", "MoonCnOf failed");

        // 海事低优预警分级降噪验收用例
        NmcAlarm realMarine = new()
        {
            AlertId = "m1",
            Title = "天津海洋中心气象台更新海上大风蓝色预警",
            IssueTime = "2026-12-25 17:40",
            Detail = "天津海洋中心气象台于2026年12月25日17时42分继续发布海上大风蓝色预警信号：预计今天夜间到明天白天，天津港海域、南港海域、天津港锚地海域、渤海中部海域仍将有西北风6-7级阵风8级。"
        };
        var (mScope, mLow) = WeatherTexts.ClassifyAlarm(realMarine);
        Assert(mScope == "marine" && mLow && realMarine.Scope == "marine" && realMarine.LowPriority,
            $"Real marine warning misclassified: scope={mScope} low={mLow}");

        NmcAlarm localWind = new()
        {
            AlertId = "l1",
            Title = "天津市气象台发布陆地大风蓝色预警",
            IssueTime = "2026-12-26 10:00",
            Detail = "预计今天下午我市大部分地区有西北风5-6级。"
        };
        var (lwScope, lwLow) = WeatherTexts.ClassifyAlarm(localWind);
        Assert(lwScope == "local" && !lwLow, $"Local wind warning misclassified: scope={lwScope} low={lwLow}");

        NmcAlarm localCold = new()
        {
            AlertId = "l2",
            Title = "天津市气象台发布寒潮蓝色预警",
            IssueTime = "2026-12-26 10:00",
            Detail = "DemoDistrict区等全市地区最低气温将下降8℃以上。"
        };
        var (lcScope, lcLow) = WeatherTexts.ClassifyAlarm(localCold);
        Assert(lcScope == "local" && !lcLow, $"Local cold wave misclassified: scope={lcScope} low={lcLow}");

        NmcAlarm mixed = new()
        {
            AlertId = "mix1",
            Title = "天津气象台发布大风预警",
            Detail = "天津港海域及全市城区均有大风。"
        };
        var (mxScope, mxLow) = WeatherTexts.ClassifyAlarm(mixed);
        Assert(mxScope == "local" && !mxLow, "Mixed marine+campus warning must stay local/high priority");

        string warnText = WeatherTexts.FormatWarnings("北京", [realMarine]);
        Assert(warnText.Contains("[海事低优，非校内陆地预警]") && warnText.Contains("天津海洋中心气象台"),
            $"FormatWarnings missing marine annotation: {warnText}");

        WeatherData wd = new()
        {
            City = "北京",
            Now = new CurrentObs { Temp = -1.1, Feels = -7.5, Humidity = 17, WindDir = "W", WindKph = 21, Text = "晴" },
            Days = [new DayForecast { Date = DateTime.Today, MaxC = 2, MinC = -6, DayCode = 113 }]
        };
        string ctxLine = WeatherTexts.FormatContextLine(wd, wd, null, localWarningCount: 0, [], marineWarningCount: 1);
        Assert(ctxLine.Contains("生效陆地预警 0 条（另含海事低优 1 条）"),
            $"Unexpected contextLine for marine-only warning: {ctxLine}");
    }

    private static void TestMonitorAndConfig()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElviWeatherTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "config.json");
            string statePath = Path.Combine(tempDir, "state.json");

            WeatherConfig cfg = new()
            {
                DefaultCity = "北京",
                QuerySource = "wttr",
                WarningSource = "nmc",
                QWeatherApiKey = "abcd1234efgh5678",
                QuietHours = "23:00-07:00",
                ForwardToEventHub = false,
                DirectPushQQMode = "off",
                WebhookUrl = ""
            };
            cfg.Normalize();
            cfg.SeedAndValidateRules();
            cfg.Save(cfgPath);

            Assert(WeatherConfig.MaskKey(cfg.QWeatherApiKey) == "abcd****5678", "Key masking mismatch");

            WeatherSuiteEngine engine = new(cfg, cfgPath, statePath, NullLogger.Instance);
            try
            {
                Assert(engine.Monitor.InQuietHoursAt(new TimeSpan(23, 30, 0)), "23:30 must be in 23:00-07:00");
                Assert(engine.Monitor.InQuietHoursAt(new TimeSpan(2, 0, 0)), "02:00 must be in 23:00-07:00");
                Assert(!engine.Monitor.InQuietHoursAt(new TimeSpan(12, 0, 0)), "12:00 must be outside quiet hours");

                // 非静默期立即推送进收件箱
                cfg.QuietHours = "";
                engine.Monitor.Dispatch("warning", ["[P0·测试预警] 测试内容"]);
                Assert(engine.Monitor.InboxCount == 1, "Expected 1 event in inbox");
                List<WeatherEventItem> events = engine.Monitor.PollEvents(10, consume: true);
                Assert(events.Count == 1 && events[0].Kind == "warning", "PollEvents consume failed");
                Assert(engine.Monitor.InboxCount == 0, "Inbox should be empty after consume");
            }
            finally
            {
                engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
