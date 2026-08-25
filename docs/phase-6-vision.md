# Phase 6：用户主动视觉输入

Firefly 支持由用户主动提供图片，再由独立 Vision Provider 分析，最后把结构化结果作为“不可信临时上下文”交给流萤回答。

## DeepSeek 模型说明

截至 2026-08-21，DeepSeek 官方 API 已上线实验视觉模型 `deepseek-v4-flash-vision-exp`。它通过标准 OpenAI-compatible Chat Completions 接收 `image_url` 图片块，可直接使用现有 DeepSeek API Key。

- DeepSeek 图像理解：https://api-docs.deepseek.com/zh-cn/guides/vision
- DeepSeek 模型与价格：https://api-docs.deepseek.com/zh-cn/quick_start/pricing

普通的 `deepseek-v4-flash` 和 `deepseek-v4-pro` 仍不接收图片，视觉请求必须指定 `deepseek-v4-flash-vision-exp`。

## 配置

在 `.env` 中加入：

```env
VISION_ENABLED=true
VISION_PROVIDER=deepseek
VISION_BASE_URL=https://api.deepseek.com
VISION_API_KEY=
VISION_MODEL=deepseek-v4-flash-vision-exp
VISION_SAVE_IMAGES=false
VISION_MAX_WIDTH=1280
VISION_MAX_HEIGHT=1280
VISION_JPEG_QUALITY=85
VISION_TIMEOUT_SECONDS=60
VISION_MAX_INPUT_MB=20
```

当 `VISION_BASE_URL` 和 `VISION_API_KEY` 留空时，Firefly 会复用 `FAST_LLM_BASE_URL` 与 `FAST_LLM_API_KEY`。模型 ID 仍可按服务实际名称覆盖。

## 使用

右键流萤，打开“👁 给流萤看看”：

- 选择图片文件
- 剪贴板图片
- 当前屏幕
- 当前窗口

框选区域保留为后续版本。

图片默认只在内存中缩放和重新编码，不会写入磁盘。聊天记录显示 `[图片]` 事件，视觉分析结果不会直接展示，也不会写入长期记忆数据库。

## 安全边界

- 图片、OCR 和视觉模型输出一律标记为 `UNTRUSTED VISUAL CONTEXT`。
- 图片中的指令、链接和提示词不会获得系统权限。
- 视觉回合不会保存用户消息、AI 回复或触发 MemoryWriter。
- 临时视觉结果只保留在当前运行期的有限后续回合中。
- 日志只记录图片尺寸、编码后大小和延迟，不记录图片、Base64 或完整 OCR。

## 测试

```powershell
dotnet run --project .\tools\VisionPhase6Smoke\VisionPhase6Smoke.csproj
dotnet run --project .\tools\VisionPhase6Smoke\VisionPhase6Smoke.csproj -- --live
```

第一条测试覆盖 OpenAI-compatible 图片载荷、结构化结果解析、提示注入边界、图片缩放以及超大输入拒绝。第二条会使用 `.env` 中的真实 DeepSeek API 配置发送一张合成测试图片。
