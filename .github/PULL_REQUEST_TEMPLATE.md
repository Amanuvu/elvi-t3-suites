## 改动摘要
<!-- 简要说明本次 PR 解决的问题或新增的能力 -->

## 影响范围
- [ ] `QQSuite`
- [ ] `T3Bridge`
- [ ] `EventSuite`
- [ ] `WeatherSuite`
- [ ] `BlackBoxSuite`
- [ ] `SpeechSuite`
- [ ] `PetSuite`
- [ ] `VisionSuite`
- [ ] `CamSuite`
- [ ] `Common` / 脚本 / 文档

## 自检清单
- [ ] `dotnet build Elvi.Suites.sln -c Release` 通过（目标 0 Warning / 0 Error）
- [ ] 相关套件 `--self-test` 通过（无副作用）
- [ ] 无硬编码个人路径、QQ 号、角色私称、密钥或私人数据
- [ ] 若新增套件，已满足四件套（登记 `supervisor`、`ExitWhenParentExits()`、`--self-test`、可优雅停机）
- [ ] 若涉及高权限能力（摄像头/剪贴板/屏幕/外发网络），默认保持关闭并已在说明中标注

## 验证结果
<!-- 粘贴关键构建/自检输出摘要 -->
