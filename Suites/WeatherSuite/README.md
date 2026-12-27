# Elvi.WeatherSuite

从 Alife 的 `chuxin.Weather`（v4.3.0）完整移植的独立 `.NET 10` 天气查询、灾害预警与变化提醒 MCP 服务。

## 保留与适配的关键细节

1. **双传输与单例守护架构 (`--stdio` + `--http`)**：与 `Elvi.QQSuite` 同款架构，多会话通过 `--stdio` 代理共用同一个 `127.0.0.1:18771` 后台守护进程，共享进程内 `CacheHub`（3 分钟 AI 查询去重缓存、月度计数）与单份 `HeartbeatLoop`，绝不重复烧 API 额度，也不竞争写 `state.json`。
2. **全量数据源与降级链完整保留**：
   - 免费零 Key 双源：`wttr.in`（含 40 条 WWO 中文代码表）+ 中央气象台 `nmc.cn`（全国列表 + 详情正文 4 并发抓取 + 截断提醒）；
   - 和风天气全九类免费域：`v1` 主接口（实况/逐日/逐小时/预警/空气质量/GeoAPI）+ `v7` 自动降级回退 + 分钟级降雨 + 生活指数 + 时光机历史 + 天文；单位换算全部保留。
3. **规则引擎与快照系统**：保留 6 条默认规则 + 自定义规则校验（6 窗口、12 指标含 `aqi`、防抖冷却、预警冲突抑制），保留当日基线 / 历次记录 / 昨日快照（含时光机冷启动兜底补齐）。
4. **三级分发与配置无缝衔接**：
   - **P0（预警/临近降雨/强变化）与 P2（每日晨报）**：保留跨零点静默时段（`QuietHours`）暂存与出时段自动补报，投递至事件收件箱（`weather_poll_events` / `/api/wait-event`）；
   - **P1（常驻天气行）**：静默更新 `LastContextLine` 并随 `weather_status` / `/health` 提供零网络直读；
   - **安全脱敏**：首次启动自动检测继承 Alife 角色现有天气配置与今日状态快照，所有返回视图与状态输出均对 `QWeatherApiKey` 自动脱敏；
   - **规则管理**：提供 `weather_manage_rules`（`list`/`upsert`/`delete`/`test`/`reset`）替代原 Blazor 规则界面。

## 运行方式

- 单元测试：`Elvi.WeatherSuite.exe --self-test`
- 命令行实况自检：`Elvi.WeatherSuite.exe --query [城市]`
- MCP Stdio 代理模式：`Elvi.WeatherSuite.exe --stdio`
- 常驻 HTTP 守护模式：`Elvi.WeatherSuite.exe --http`（默认 `http://127.0.0.1:18771`）
