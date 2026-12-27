# AI / Agent 自动安装指南（Elvi T3 Suites）

本指南专为 **AI Coding Agent / LLM** 编写，用于在用户的 **Windows 10/11** 机器上安全、可验证地完成 `elvi-t3-suites` 的部署与联调。  
用户只需把本仓库链接交给你并说“帮我安装”，你按以下顺序执行即可。

---

## 0. 安全硬约束（必须遵守）

1. **先问用户再改配置**：不得擅自猜测或虚构用户的 QQ 号、`BotId`、OneBot WebSocket 地址、API Key、T3 安装路径或工作区路径。
2. **默认最小权限**：
   - 未经用户明确同意，**保持** `BlackBoxSuite` 的 `BlackBox.EnableCameraSense = false`；
   - 未经用户明确同意，**不启用** `CamSuite` / `VisionSuite` / `BlackBoxSuite` / `SpeechSuite` / `PetSuite`；
   - 接入 `T3Bridge` 时，`QQSuite` 的 `AutoReply.Enabled` 必须保持 `false`（避免与 T3 会话双回复）；
   - `EventSuite` 的 `EnablePeriodicReport` 默认保持 `false`（避免无人值守时持续消耗 Token）。
3. **测试静音**：验证安装时**不要**发送测试 QQ 消息，也不要调用语音播报或摄像头抓拍，仅使用 `--self-test` 与 `GET /health` 验收。
4. **保护凭据**：不要把真实 `config.json`、`settings.json`、`auth_token` 或 API Key 输出到聊天/日志或提交进 Git。

---

## 1. 环境预检

在 PowerShell 执行以下只读检查：

```powershell
# 1) 检查 .NET 10 SDK
dotnet --version

# 2) 检查当前 T3 Code 是否已运行及可执行文件路径
Get-Process -Name "T3 Code*" -ErrorAction SilentlyContinue | Select-Object Name, Path

# 3) 检查用户现有的 OneBot v11 后端端口（常见 3001 / 3002 / 3003）
Test-NetConnection 127.0.0.1 -Port 3001 -WarningAction SilentlyContinue | Select-Object TcpTestSucceeded
```

若缺少 `.NET 10 SDK`，提示用户安装后继续；不要擅自修改系统 PATH 或卸载已有软件。

---

## 2. 一次性向用户收集必填参数

请一次性向用户确认以下信息（给出括号中的默认值建议）：

| 参数 | 用途 | 示例 / 默认 |
| --- | --- | --- |
| `ElviHome` | 仓库与运行根目录 | 当前克隆目录 |
| `RoleName` | 角色目录名 | `Default`（多角色时各起不同英文/中文名） |
| `ProjectPath` | 要接收消息的 T3 工作区绝对路径 | 如 `D:\Work\MyAssistant` |
| `PreferredTitle` | 目标 T3 会话标题关键词 | 如 `Assistant` |
| `OwnerId` | 用户自己的 QQ 号 | 必填（若启用 QQSuite） |
| `BotId` | 机器人 QQ 号 | 必填（若启用 QQSuite） |
| `OneBotWsUrl` | OneBot v11 WebSocket 地址 | `ws://127.0.0.1:3001` |
| `OneBotToken` | OneBot v11 Token（无则留空） | `""` |
| `DefaultCity` | 天气默认城市（若启用 WeatherSuite） | `北京` |
| `T3ExePath` | `T3 Code (Beta).exe` 绝对路径 | 从步骤 1 获取 |
| `T3Entrypoint` | `server.asar` 内 `bin.mjs` 路径 | `<T3Dir>\resources\server.asar\apps\server\dist\bin.mjs` |
| 可选套件 | 是否额外启用 `BlackBox` / `Speech` / `Pet` / `Vision` / `Cam` | 默认仅启用 `QQSuite + T3Bridge + EventSuite + WeatherSuite` |

---

## 3. 初始化与构建发布

```powershell
# 核心 4 套件（QQSuite / T3Bridge / EventSuite / WeatherSuite）
powershell -ExecutionPolicy Bypass -File .\init.ps1 -RoleName "<RoleName>"

# 若用户确认要全部 9 个套件：
powershell -ExecutionPolicy Bypass -File .\init.ps1 -RoleName "<RoleName>" -AllSuites
```

`init.ps1` 会：
1. 创建 `Live/`、`Runtime/`、`Storage/Global/`、`Storage/Character/<RoleName>/Memory/`、`Storage/Backups/`、`Temp/Logs/`。
2. 从 `templates/supervisor.example.json` 生成 `Storage/Global/supervisor.json`（若不存在）。
3. 执行 `dotnet publish -c Release -r win-x64 --self-contained false` 发布到 `Live/<Suite>/`，并写入 `elvi.role`。

---

## 4. 关键配置文件与精确字段名

> 所有套件初次运行或使用 `--self-test` 后会在对应路径自动生成配置；也可以直接按以下精确字段创建 JSON（UTF-8 无 BOM）。

### 4.1 `Storage\Character\<RoleName>\QQSuite.json`
```json
{
  "QChat": {
    "BotId": 100000002,
    "OwnerId": 100000001,
    "Url": "ws://127.0.0.1:3001",
    "Token": "",
    "WakingWords": ""
  },
  "McpHost": {
    "ListenHost": "127.0.0.1",
    "Port": 18767
  },
  "AutoReply": {
    "Enabled": false
  },
  "EventSuiteUrl": "http://127.0.0.1:18772",
  "NotifyEventSuiteOnInbound": true
}
```
> 若用户启用语义向量检索（`Memory.EmbeddingProvider = "sidecar"`），需另备 Python 3.10+、`onnxruntime`、`tokenizers` 与 `bge-m3-int8.onnx` + `tokenizer.json` 放入 `Runtime\Embed\`（见 `Scripts\embed-server.py`）；否则可将 `Memory.EmbeddingProvider` 设为 `"hash"`。

### 4.2 `Storage\Global\T3Bridge.json`
```json
{
  "ListenHost": "127.0.0.1",
  "HttpPort": 18776,
  "T3ExePath": "C:\\path\\to\\T3 Code (Beta).exe",
  "T3Entrypoint": "C:\\path\\to\\resources\\server.asar\\apps\\server\\dist\\bin.mjs",
  "UseMcpHttpSend": true,
  "PreferSteerPauseWhenBusy": true,
  "Routes": [
    {
      "Name": "assistant-qq",
      "Enabled": true,
      "SourceUrl": "http://127.0.0.1:18767",
      "SourceKind": "qq",
      "ProjectPath": "D:\\Work\\MyAssistant",
      "PreferredTitle": "Assistant",
      "MaxBatchCount": 20
    },
    {
      "Name": "assistant-event",
      "Enabled": true,
      "SourceUrl": "http://127.0.0.1:18772",
      "SourceKind": "event",
      "ProjectPath": "D:\\Work\\MyAssistant",
      "PreferredTitle": "Assistant",
      "MaxBatchCount": 20
    }
  ]
}
```

### 4.3 `Storage\Character\<RoleName>\EventSuite.json`
- `HttpPort`: `18772`
- `OwnerId`: 用户 QQ 号
- `QQSuiteUrl`: `"http://127.0.0.1:18767"`
- `WeatherSuiteUrl`: `"http://127.0.0.1:18771"`
- `EnablePeriodicReport`: 默认 `false`（确认后再开）

### 4.4 `Storage\Global\WeatherSuite.json`（可选）
- `HttpPort`: `18771`
- `DefaultCity`: 用户所在城市（如 `"北京"`）
- `QuerySource`: `"wttr"`（免 Key）或 `"qweather"`（需填 `QWeatherApiKey`）
- `DirectPushOwnerId`: 用户 QQ 号

### 4.5 `Storage\Global\supervisor.json`
- `HostProcessName`: `"T3 Code (Beta)"`（必须匹配 `Get-Process` 中的进程名）
- `Suites`: 按用户实际启用的套件把对应 `Enabled` 设为 `true` / `false`，确保 `Port` 与各套件配置一致。

### 4.6 可选高权限 / 外设套件（仅用户显式要求时）
- `BlackBoxSuite`（`:18773`）：`BlackBox.EnableCameraSense` 默认 `false`；如启用人脸识别，需用户自备 YuNet / SFace ONNX 模型放入 `Runtime\YuNet\` 与 `Runtime\SFace\`。
- `SpeechSuite`（`:18774`）：需用户自备 VITS ONNX 模型并配置 `Vits.ModelDirectory`。
- `PetSuite`（`:18775`）：需用户自备 Cubism Live2D 模型放入 `Runtime\Live2D\`，以及第三方前端库 `live2dcubismcore.min.js`、`live2d.min.js`、`pixi.min.js` 放入 `Suites\PetSuite\Resources\Live2DDeskPet\lib\` 后重新构建。
- `VisionSuite` / `CamSuite`：为 `--stdio` 模式，直接写入 T3 MCP 的 `stdio` 传输配置。

---

## 5. 注册到 T3 Code 与工作区

1. 读取 `templates\t3-mcp.example.json`，按用户实际启用状态和绝对路径（`VisionSuite` / `CamSuite` 的 `command`）合并到 T3 Code 的 MCP 配置中（建议优先使用 T3 提供的 MCP 配置入口或让用户在设置界面确认）。
2. 若用户需要角色协作规范，将 `templates\AGENTS.md.example` 复制到 `<ProjectPath>\AGENTS.md` 并按用户需求调整。
3. **多角色部署**：每个角色单独一份 `Live\QQSuite_<Role>`（修改其 `elvi.role` 与 `McpHost.Port`），在 T3 项目级设置中禁用非本角色的 QQ MCP 实例，防止串号。

---

## 6. 启动与验收（必做）

1. **先跑无副作用自检**：
   ```powershell
   .\Live\QQSuite\Elvi.QQSuite.exe --self-test
   .\Live\T3Bridge\Elvi.T3Bridge.exe --self-test
   .\Live\EventSuite\Elvi.EventSuite.exe --self-test
   .\Live\WeatherSuite\Elvi.WeatherSuite.exe --self-test
   ```
   必须全部返回退出码 `0`。
2. **后台启动单例看守**：
   ```powershell
   powershell -WindowStyle Hidden -ExecutionPolicy Bypass -File .\Scripts\elvi-supervisor.ps1
   ```
3. **探活验收**（等待约 5~10 秒）：
   ```powershell
   foreach ($p in 18767, 18771, 18772, 18776) {
     try {
       $r = Invoke-RestMethod "http://127.0.0.1:$p/health" -TimeoutSec 2
       ":$p ok=$($r.ok) conn=$($r.connected)"
     } catch { ":$p DOWN" }
   }
   ```
   - `18767`、`18771`、`18772`、`18776` 均应返回 `ok=True`。
   - `18767` 的 `conn` 为 `True` 表示已连上用户的 OneBot v11 后端；若为 `False`，检查 `OneBotWsUrl`、`Token` 以及 QQ 端是否已登录且开启正向 WebSocket。
4. **汇报给用户**：列出已启用套件与端口、未启用的可选套件、以及配置文件位置（不要回显任何密钥明文）。

---

## 7. 常见排障

- **端口未起 / 看守没拉起**：查 `Temp\Logs\supervisor.log`，核对 `supervisor.json` 中的 `HostProcessName` 是否与 `Get-Process -Name "T3 Code*"` 一致。
- **`QQSuite` 显示 `conn=False`**：确认 OneBot v11 后端已启动正向 WS，且 `QQSuite.json` 中 `QChat.Url` / `Token` / `BotId` 正确。
- **`T3Bridge` 投递不到目标会话**：调用 `http://127.0.0.1:18776/api/routes` 查看路由绑定，核对 `ProjectPath` 与 `PreferredTitle` 是否与 T3 中实际项目路径和线程标题一致。
- **语义向量报错**：如未准备 `bge-m3-int8.onnx`，将 `QQSuite.json` 中 `Memory.EmbeddingProvider` 改为 `"hash"` 即可离线降级。
