# Elvi.QQSuite

从 Alife 的 `Alife.Function.QChat`（除语音外）与 `Alife.QQEnhance` 完整剥离移植的独立 `.NET 10` QQ 工具与 OneBot v11 MCP 服务。

## 目录结构

- `OneBot/`：线程安全 OneBot v11 WebSocket 客户端、CQ 码解析、事件与 API 模型
- `Core/MessageStore.cs`：实时消息入库、群/私聊历史回拉追新、已撤回存档、免 ID 目标定位与快照
- `Core/CardServices.cs`：网易云 / QQ音乐(vkey) / 酷狗 / 酷我 / 咪咕 / B站视频 / 通用网页 OG 分享卡与 ARK/公共签名及 SSRF 防护
- `Core/QChatBufferManager.cs`：群聊预缓存、唤醒词、概率插话、防抖定时推送、互动提示与收件箱队列
- `Core/EmojiCatalog.cs`：QQ 常用与全量 329 项系统表情对照渲染
- `Core/QQSuiteEngine.cs`：QChat 与 QQEnhance 全功能整合引擎（含三层防自戳回环保护与私聊输入中状态）
- `Mcp/`：同时支持 Streamable HTTP (`/mcp`) 与 `--stdio` 单例代理模式
- `Bot/AutoReplyWorker.cs`：可选独立自主 LLM 陪聊调度器（默认 `AutoReply.Enabled = false`，脱离 Alife 单跑时可在 `config.json` 中开启）
- `Emotes/`：从 Alife 迁移的本地表情库

## 运行方式

- 自测：`dotnet run -c Release -- --self-test`
- 启动后台常驻守护（监听 `http://127.0.0.1:18767/mcp` 与 `/health`）：双击 `run_qq_suite.vbs` 或运行 `start_qq_suite.bat`
- MCP Stdio 代理模式（T3 Code 已配置，首次调用会自动拉起单例守护进程）：`Elvi.QQSuite.exe --stdio`
