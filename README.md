# Elvi T3 Suites

一套面向 **T3 Code (Windows)** 的模块化伴生 MCP 套件与消息桥接工程。  
全部基于 T3 Code 官方公开能力（HTTP/stdio MCP Server、`T3Bridge` 事件投递与 `AGENTS.md` 工作区规则）构建，**无需魔改 T3 Code 本体**，可独立运行于多角色/单角色场景。

> **用 AI / Agent 自动安装？**  
> 直接把仓库链接发给你的 Coding Agent，让它按 [docs/AI_INSTALL.md](docs/AI_INSTALL.md) 的步骤逐项预检、向你确认必填参数并完成构建与验收。

> **开源致谢与边界说明**  
> 部分交互机制、记忆压缩思路与防提示注入理念受到 Alife 生态启发，本项目为面向 T3 Code 的独立 C#/.NET 重写实现，运行时**不依赖** Alife 客户端。仓库不包含任何私人记忆、聊天记录、人脸数据、抓拍图像、API 密钥、预编译二进制或受版权限制的第三方模型（Live2D / VITS / YuNet / SFace / bge-m3 / 表情包）。

---

## 套件一览（9 个独立套件 + Common）

| 套件 | 默认端口 | 传输方式 | 功能概述 |
| --- | --- | --- | --- |
| `QQSuite` | `18767` | HTTP MCP | OneBot v11 全功能 QQ 聊天/增强、分层文本记忆、`EmoteLruStore`、防注入与媒体限流 |
| `T3Bridge` | `18776` | HTTP MCP / API | 将 QQ 与事件队列直推至指定 T3 会话（支持忙时 `steer` 软暂停插话、连发合并、多路由） |
| `EventSuite` | `18772` | HTTP MCP | 周期巡检、定时任务、专注节律、睡眠/勿扰模式与连环提醒调度 |
| `WeatherSuite` | `18771` | HTTP MCP | 天气实况/预报/预警（wttr / 和风天气 / NMC），支持预警分级降噪 |
| `BlackBoxSuite` | `18773` | HTTP MCP | 桌面活动时间线、键鼠节拍、音频端点切换、剪贴板/截图闪存、可选摄像头在座检测（**默认关闭**） |
| `SpeechSuite` | `18774` | HTTP MCP | 基于 Sherpa-ONNX 的本地离线 VITS 语音合成与耳机防外放护栏 |
| `PetSuite` | `18775` | HTTP MCP | WPF + WebView2 透明 Live2D 桌面宠物（模型需用户自备） |
| `VisionSuite` | - | stdio MCP | 桌面/窗口截图、OCR 与窗口查询 |
| `CamSuite` | - | stdio MCP | 按需单帧摄像头抓拍与设备枚举（默认不常驻占用摄像头） |

---

## 环境要求

- **操作系统**：Windows 10 / 11
- **SDK**：.NET 10 SDK（若使用 `dotnet build` / `init.ps1` 构建发布）
- **宿主**：T3 Code（Beta / Desktop）
- **可选依赖**：
  - `QQSuite`：任意兼容 OneBot v11 WebSocket 的后端（如 LLBot / NapCat 等）
  - 语义记忆检索（可选）：Python 3.10+、`onnxruntime`、`tokenizers` 与用户自备 `bge-m3-int8.onnx` + `tokenizer.json`（见 `Scripts/embed-server.py`）
  - `SpeechSuite`（可选）：用户自备 VITS ONNX 模型放入 `Runtime/VITS/`
  - `PetSuite`（可选）：用户自备 Cubism Live2D 模型放入 `Runtime/Live2D/`
  - `BlackBoxSuite` 人脸在座检测（可选）：用户自备 `face_detection_yunet_2023mar.onnx` 等模型放入 `Runtime/YuNet/` 与 `Runtime/SFace/`

---

## 快速开始

```powershell
# 1. 克隆仓库
git clone https://github.com/AmanOvOqp/elvi-t3-suites.git
cd elvi-t3-suites

# 2. 运行初始化向导（创建目录、生成配置模板、构建发布核心套件）
pwsh -File .\init.ps1
# Windows PowerShell 5.1 也可直接运行：
# powershell -ExecutionPolicy Bypass -File .\init.ps1
```

初始化完成后：
1. 编辑 `Storage\Global\` 与 `Storage\Character\Default\` 下的配置文件，填入你自己的：
   - QQ 机器人 `BotId`、主人 `OwnerId` 与 OneBot WebSocket 地址
   - `T3Bridge.json` 中你的 T3 可执行文件路径与目标项目路径
   - 如需 `BlackBoxSuite` / `CamSuite`，确认隐私授权后按需开启
2. 将生成的 `templates\t3-mcp.example.json` 内容按你的实际路径合并到 T3 Code 的 MCP 配置中。
3. 复制 `templates\AGENTS.md.example` 到你的 T3 工作区作为 `AGENTS.md`，按需修改角色设定。
4. 启动单例守护看守（随 T3 生命周期自动探活/重启/收尾）：
   ```powershell
   powershell -WindowStyle Hidden -ExecutionPolicy Bypass -File .\Scripts\elvi-supervisor.ps1
   ```

---

## 目录分层规范

所有套件共用 `Elvi.Common.ElviLayout`，通过环境变量 `ELVI_HOME`（默认取仓库根目录）自动隔离四层目录：

- `Suites/`：源码（入库）
- `Live/`：编译发布产物（不入库）
- `Runtime/`：第三方模型、Live2D、VITS、表情包等运行资源（不入库）
- `Storage/`：角色配置、记忆档案、备份与日志（不入库）
- `Temp/`：抓拍图与临时文件（不入库）

---

## 构建与自检

```powershell
dotnet build .\Elvi.Suites.sln -c Release

# 各套件均支持无副作用 --self-test：
.\Live\QQSuite\Elvi.QQSuite.exe --self-test
.\Live\T3Bridge\Elvi.T3Bridge.exe --self-test
.\Live\EventSuite\Elvi.EventSuite.exe --self-test
.\Live\WeatherSuite\Elvi.WeatherSuite.exe --self-test
.\Live\BlackBoxSuite\Elvi.BlackBoxSuite.exe --self-test
```

---

## 隐私与安全声明

- **默认安全**：`BlackBoxSuite` 摄像头在座检测默认关闭（`EnableCameraSense = false`）；`QQSuite` 自动回复默认关闭；`EventSuite` 周期主动唤醒默认关闭；敏感 Token 默认自动脱敏。
- **高权限提示**：`BlackBoxSuite`、`VisionSuite`、`CamSuite` 具备屏幕/窗口/剪贴板/摄像头读取能力，请仅在你完全信任的本机环境中显式启用，勿将 `Storage/`、`Temp/` 或任何真实 `config.json` 上传至公开仓库。
- **License**：MIT License（见 [LICENSE](LICENSE)）。上游开源模型与组件遵循各自许可证。
- **参与贡献**：见 [CONTRIBUTING.md](CONTRIBUTING.md)；单套件增量构建与发布可使用 `Scripts/deploy-suite.ps1 -Name <Suite>`（支持通过 `-TargetLiveDir` 发布到独立的运行目录，实现单源开发）。
