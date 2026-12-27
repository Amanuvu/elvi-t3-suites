# Elvi.EventSuite

独立于 Alife 客户端的主动事件与跨套件触达中枢服务（精简整合 `Alife.Function.SystemEvent`、`Alife.Plugin.SystemEventBoost` 与 `Alife.Function.TimedTask` 的核心必需能力，适配 T3 Code 无头多会话环境）。

## 保留与裁剪说明
- **保留必需核心**：
  - 循环与一次性定时任务 + `Awake` 定点报时。
  - Track B 第二主轨并行调度（自建库 / 绑定主模式、5 种计时策略、`trackb_state.json` 持久化、`Silent / Bubble / QQ / Poke` 四通道派发）。
  - 连环催办轰炸 `Bombard`（`bombard_state.json` 持久化，达升级轮数自动 QQ 私聊 + 桌宠双轨直推）。
  - 45+10 黄金专注学习节律与专注阶梯退避（含放风豁免与手动分心重置）。
  - 睡眠压制与定时/互动唤醒。
  - Windows `GetLastInputInfo` 轻量在场与键鼠空闲监测（离席防空转 / 可选进出通知）。
  - 跨套件主动触达中枢：接收 `Elvi.WeatherSuite` (`18771`) 转发的 P0/P2/晨报事件，聚合 `/api/ecosystem-health`（`18769` + `18771` + `18772`），并支持 QQ 直推、可选桌宠 `bridge.json` 与可选外部 Webhook。
- **裁剪非必要冗余**：
  - 剔除已废弃的 `Game / Dnd / Cute / Peak` 四模式、Alife Razor 设置页面、WPF 悬浮挂件及会被 T3 Code 原生替代的 `<EnterWorkMode>/<plan>`。

## 运行模式
- `Elvi.EventSuite.exe --self-test`：运行 5 项离线单元测试。
- `Elvi.EventSuite.exe --status`：输出当前配置与状态快照。
- `Elvi.EventSuite.exe --http`：启动本机单例 HTTP + MCP 守护进程（默认 `127.0.0.1:18772`）。
- `Elvi.EventSuite.exe --stdio`：作为 T3 Code MCP `stdio` 服务，自动拉起/复用 `--http` 单例守护。
