# Elvi.CamSuite

从 Alife 的 `Itrica.Plugin.CamCapture`（v1.0.1）与 `Alife.BlackBoxSuite`（`BlackBoxCameraMonitor` 暗帧保护思路）独立剥离移植的 `.NET 10` 摄像头观察 MCP 服务。

## 保留与适配的关键细节

1. **设备枚举与选择 (`CameraDeviceSelection`)**：完整保留 WinRT `DeviceInformation` 视频设备枚举及 `DeviceId` 精确匹配 + 安全回落，扩展支持 0 基序号与设备名模糊匹配。
2. **冷启动预热与防黑帧重拍 (`WindowsCameraCapture`)**：保留 `500ms` 预热机制，并结合黑盒亮度检测逻辑对抓拍 JPEG 采样计算平均灰度亮度（`MeanLuma`）；低于阈值时自动延时补拍重试并择亮保留，若仍极暗则明确告警防误判。
3. **跨进程黑盒零冲突兜底 (`TryCaptureFromBridgeAsync`)**：Alife 未激活时不依赖宿主且仅在抓拍瞬间打开硬件随拍随关；当 Alife 内黑盒摄像头监测正在占用物理设备（或开启 `PreferBlackBoxBridge`）时，自动通过 `Elvi.McpBridge` (`http://127.0.0.1:18766/mcp`) 零冲突复用黑盒帧。
4. **多模态适配替代旧副视觉模型 (`CameraObservationService`)**：T3 Code 主智能体原生可直读图片，无需硬依赖 `VisionRouter` 副模型，但完整保留 `DefaultPrompt`、`ReplyLength`、`camera_capture_*.jpg` 归档命名、旧照自动滚动清理 (`MaxRetainedCaptures`) 及按需 2x 本地 Windows OCR 能力。

## 运行方式

- 单元测试：`Elvi.CamSuite.exe --self-test`
- 枚举设备：`Elvi.CamSuite.exe --devices`
- 命令行抓拍：`Elvi.CamSuite.exe --capture [观察提示词]`
- MCP Stdio 服务：`Elvi.CamSuite.exe --stdio`
- MCP HTTP 服务：`Elvi.CamSuite.exe --http`（默认 `http://127.0.0.1:18770/mcp`）
