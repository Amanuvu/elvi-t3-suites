# Elvi.PetSuite

独立于 Alife 客户端的透明置顶 Live2D 桌宠 MCP 服务（移植自 `Alife.Function.DeskPet` 与 `Live2DDeskPet`，HTTP 端口 `18775`）。

## 核心特性
- **WPF + `WebView2CompositionControl` 透明宿主**：通过 `AllowsTransparency=True` + 虚拟 HTTPS 域名映射（`pet-ui.elvi.local` 与 `pet-models.elvi.local`）无 CORS 渲染 Cubism 3 Live2D 模型（模型需用户自备并放入 `Runtime/Live2D/`；前端渲染脚本 `live2dcubismcore.min.js`、`live2d.min.js`、`pixi.min.js` 亦需用户自备放入 `Suites/PetSuite/Resources/Live2DDeskPet/lib/`）。
- **13 个完整交互模块**：气泡字幕（`SubtitleModule`）、表情动作及 3 秒自动恢复（`ExpressionModule`）、口型同步（`MouthModule`，支持字幕噪声 + `SpeechSuite` `18774` 真 PCM 包络双模式）、眼神追踪（`GazeModule`）、拖放与缩放（`DragModule`、`ResizeModule`、`MoveScaleModule`）、区域可控鼠标穿透（`MouseThroughModule` + `WS_EX_TRANSPARENT` 动态切换）、悬停淡出（`HoverFadeModule`）、双击戳戳与连击（`PokeInteractionModule`）、晃动/平移/转圈逗弄（`WindowInteractionModule`）、桌宠聊天框（`InputModule`）与思考指示器（`UsingModule`）。

## MCP 工具列表（`--stdio` / `http://127.0.0.1:18775/mcp`）
- `desk_pet_status`：查看模型、支持表情/动作列表、坐标与状态
- `desk_pet_interact`：设置气泡、切换表情或动作
- `desk_pet_move`：平滑移动桌宠或重置默认角落位置
- `desk_pet_configure`：切换模型（填入 `Runtime/Live2D/` 下的模型目录名）、鼠标穿透、输入框、口型开关、渲染倍率
- `desk_pet_working`：控制思考三点指示器
- `desk_pet_poll_events`：读取桌宠输入框和触摸/晃动交互事件
