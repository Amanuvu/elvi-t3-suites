# Elvi.SpeechSuite

独立于 Alife 客户端的本地 VITS ONNX 离线语音合成与播报 MCP 服务（移植自 `Alife.Function.Speech` + `Alife.Function.Speech.VITS`）。

## 核心能力
- **VITS ONNX 本地离线合成**：基于 `org.k2fsa.sherpa.onnx`（1.13.5），自动读取配置的 `Vits.ModelDirectory` 或 `Runtime/VITS/` 下用户自备模型，内置 SHA256 磁盘缓存（`Storage/cache`）与模型自动下载回落。
- **静音裁剪与流水线队列**：集成 `SpeechSilenceTrimmer` + `StreamingResampler` + `NAudio` `WaveOutEvent`，支持边合成边排队播报、即时打断（`speech_stop`）、音量调节及 WAV 导出（`speech_synthesize`）。
- **自定义说话人配置**：可在配置文件中指定 `ModelDirectory`、`SpeakerId`、`LengthScale`、`NoiseScale` 与 `NoiseScaleW`。
- **可选外放防误放护栏**：开启 `respectHeadphoneGuard` 时可联动 `Elvi.BlackBoxSuite`（`18773`）检测默认音频输出端点，避免扬声器外放打扰环境。

## MCP 工具列表（`--stdio` / `http://127.0.0.1:18774/mcp`）
- `speech_speak`：文本转 VITS 语音并排队播报（支持 `wait`、`speakerId`、`lengthScale`、`playAudio`、`outputWavPath`、`respectHeadphoneGuard`）
- `speech_synthesize`：仅合成并导出 WAV 音频文件路径
- `speech_stop`：立即停止当前播报并清空队列
- `speech_status`：查看模型加载状态、当前音色参数与声卡设备信息
- `speech_configure`：持久化调整说话人 ID、语速、音量、静音裁剪与外放护栏默认值
- `speech_list_speakers`：检索 800+ 说话人 ID 与角色名

## 运行方式
- 自检：`Elvi.SpeechSuite.exe --self-test`
- 常驻守护：`Elvi.SpeechSuite.exe --http`（`127.0.0.1:18774`）
- MCP Stdio 代理：`Elvi.SpeechSuite.exe --stdio`
