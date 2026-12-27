# Contributing to Elvi T3 Suites

感谢参与共建！为了让多人协作和生产环境同步保持清爽、安全、可维护，请遵守以下规范。

---

## 1. 目录与单源开发原则

- 本仓库是纯源码仓，**严禁提交** `Live/`、`Runtime/`、`Storage/`、`Temp/`、`bin/`、`obj/`、真实 `config.json`、抓拍图片、模型文件（`.onnx` 等）或任何密钥/凭据。
- 所有路径与角色配置统一通过 `Elvi.Common.ElviLayout`（基于 `ELVI_HOME` 与 `ELVI_ROLE` 环境变量）解析，**不要在 `.cs` 代码中硬编码绝对路径、真实 QQ 号、设备信息或私人提示词**。
- 个人环境只需保留一份 `Storage/` 与 `Runtime/`，用 `Scripts/deploy-suite.ps1` 将构建产物直接发布到自己的 `Live/` 目录。

---

## 2. 新增一个套件的“四件套”要求

新增独立 MCP 套件时，请确保同时满足：

1. **登记进看守**：在 `templates/supervisor.example.json`（及对应默认端口表）中登记，端口不与现有 `18767~18778` 冲突。
2. **宿主退出自动收尾**：`--stdio` 模式必须调用 `Elvi.Common.ProcessWatchdog.ExitWhenParentExits()`，避免变成孤儿进程。
3. **带 `--self-test` 且无副作用**：不发真实消息、不播音、不拍照、不写生产目录，退出码为 `0`。
4. **支持优雅停机**：可被看守或 `Scripts/deploy-suite.ps1` 干净停止并重新拉起。

---

## 3. 提交前自检（必做）

```powershell
# 1. Release 全量编译（目标：0 Warning / 0 Error）
dotnet build .\Elvi.Suites.sln -c Release

# 2. 跑修改过的套件自检
dotnet run --project Suites/<SuiteName>/Elvi.<SuiteName>.csproj -c Release --no-build -- --self-test
```

同时确认：
- `git status` 中没有多余临时文件或个人配置；
- 默认安全开关保持关闭（如 `BlackBox.EnableCameraSense = false`、`QQSuite.AutoReply.Enabled = false`、`EventSuite.EnablePeriodicReport = false`）。

---

## 4. Commit 与 PR 规范

- Commit message 推荐使用常规前缀：`feat:`、`fix:`、`docs:`、`refactor:`、`chore:`、`test:`。
- 每个 PR 尽量聚焦单一改动，并附上验证方式（编译结果 + `--self-test` 输出摘要）。
- 若涉及高权限能力（屏幕/窗口/剪贴板/摄像头/音频/外部网络请求），请在 PR 描述中明确说明用途、权限边界及默认开关状态。
