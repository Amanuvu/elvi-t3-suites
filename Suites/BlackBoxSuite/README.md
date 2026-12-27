# Elvi.BlackBoxSuite

独立于 Alife 客户端的全息感知黑盒 MCP 服务（移植自 `Alife.BlackBoxSuite v5.52`，完整保留六维静默采集、剪贴板/截图视觉闪存库、每日专注画像、YuNet 在座检测及自定义触发规则引擎，脱离 Alife 宿主运行并与 `EventSuite`/`CamSuite` 联动）。

## 移植与配置口径
- **独立数据目录**：默认按 `ELVI_HOME/Storage` 隔离保存 `clipboard_store.json`、`daily_focus_profiles.json`、`activity_log.json`、`Screenshots/` 与 `triggers/`。
- **隐私与摄像头默认关闭**：`EnableCameraSense` 默认 `false`（按需可通过 `black_box_configure enableCamera=true` 显式开启；开启后通过 `/api/camera-frame` 供 `Elvi.CamSuite` 零冲突复用帧），敏感 Token 默认自动脱敏。
- **替换 `elvi-bridge` 命名**：提供完整 13 个 `black_box_*` MCP 工具，直接替换依赖 Alife 激活状态的旧桥工具。

## 运行模式
- `Elvi.BlackBoxSuite.exe --self-test`：运行 5 项离线自检。
- `Elvi.BlackBoxSuite.exe --snapshot`：无钩子只读查看最近专注趋势与规则摘要。
- `Elvi.BlackBoxSuite.exe --http`：启动本机单例 HTTP + MCP 守护（默认 `127.0.0.1:18773`）。
- `Elvi.BlackBoxSuite.exe --stdio`：T3 Code MCP `stdio` 模式，自动后台预热 `--http` 单例守护。
