# YouTube 刷视频陪伴 PoC

## 当前结论

**状态：GREEN（实验版）**

OpenRouter 官方接口支持在 `POST /api/v1/chat/completions` 中使用 `video_url`。对于 Google Gemini 的 AI Studio 路由，公开的 YouTube 链接可以作为视频输入；OpenRouter 会将视频请求限制到支持该模态的 endpoint。因此本模式不需要 Gemini Pro 订阅，也不要求直连 Google API，但需要一个有余额和视频模型访问权限的 OpenRouter API Key。

这个 PoC 不依赖屏幕截图来猜视频内容。它把公开视频 URL 交给 OpenRouter Gemini 生成稀疏时间轴，再用浏览器实际播放时间触发已经看过的事件。

## 配置

在项目根目录 `.env` 加入：

```dotenv
OPENROUTER_API_KEY=你的_OpenRouter_Key
YOUTUBE_OBSERVER_BASE_URL=https://openrouter.ai/api/v1
YOUTUBE_OBSERVER_MODEL=google/gemini-3.7-flash
YOUTUBE_OBSERVER_TIMEOUT_SECONDS=240
```

也可以用 `YOUTUBE_OBSERVER_API_KEY` 单独设置视频观察 Key；它的优先级高于 `OPENROUTER_API_KEY`。这个 Key 与普通角色对话、Phase 6 截图 Vision 的配置互不覆盖。

模型必须同时支持 `video` 输入、OpenRouter 的 YouTube URL 路由，以及足够长的上下文和输出。如 OpenRouter 后续更换了可用模型，只修改 `YOUTUBE_OBSERVER_MODEL`，不用改代码。

## 第一次使用

1. 双击根目录的 `启动YouTube刷视频陪伴.bat`。
2. 打开的配对页会显示扩展目录和六位配对码。
3. Edge 打开 `edge://extensions`，Chrome 打开 `chrome://extensions`。
4. 开启开发人员模式，选择“加载解压缩的扩展”，选中配对页显示的目录。
5. 点击浏览器工具栏里的 **Firefly YouTube Companion**，输入六位配对码。
6. 在普通 `youtube.com` 页面播放一个公开视频。
7. 从桌宠右键菜单进入“陪我刷 YouTube”，点击“开始陪看”。

扩展只读取当前公开视频 ID、标题、频道、播放位置、总时长和播放/暂停/拖动状态，不读取账号、评论、推荐列表或浏览历史。

## 长视频如何对准“刚刚看到的内容”

```text
公开视频 URL
    ↓
OpenRouter Gemini 视频观察
    ↓
稀疏事件时间轴（反应时间点、事实、显著度、主题标签）
    ↓
浏览器扩展每秒同步真实播放位置
    ↓
只选择播放头刚刚跨过、且用户已经看过的事件
    ↓
频率 / 冷却 / 忙碌状态 / 语义去重
    ↓
现有 Character + Relationship + TTS + Live2D
```

它不会每隔几秒重新分析整段视频，也不会把 Gemini 写成角色。Gemini 只输出结构化观察事实；最终 reaction 仍由当前流萤或三月七的角色链路生成。

兼容性说明：实测 `google/gemini-3.7-flash` 在 OpenRouter 的 YouTube URL 路由上可能对严格 `response_format=json_schema` 返回空对象 `{}`。当前实现改为明确提示模型输出 JSON，再在本地进行强类型解析、数值边界限制和字段校验；这不会把未校验的模型输出直接送入角色或执行器。

防止重复的机制有三层：

- 同一个时间轴事件在一个视频 session 中最多评估一次；
- 相同主题标签默认六分钟内不重复评论，极高显著度事件除外；
- 继续复用 Game Commentary 的冷却、十分钟预算和 Relationship Lab 自定义频率。

频率入口在 Relationship Lab 的“YouTube 陪看频率”页。它默认跟随游戏陪玩规则，也可以取消跟随后独立设置安静 / 正常 / 话多、自定义目标间隔与 Experimental。Experimental 会让每个有效时间轴事件都尝试生成 reaction，并绕过主题重复与普通频率筛选，但不会凭空补出视频分析时间轴中不存在的事件。

拖动进度条时，跨过的旧事件会标为已过期，不会在跳转后一次性补说。切换视频会取消上一段视频未完成的分析和评论。

## 当前限制

- 只支持公开且 Gemini/OpenRouter 能访问的 YouTube 视频；会员、私人、地区限制或年龄限制内容可能失败。
- 首次打开一段长视频时需要先生成时间轴，在状态显示“时间轴就绪”前不会评论。
- OpenRouter 官方建议长视频考虑切段；当前 PoC 先验证整条 URL 路线。极长视频的延迟、成本和时间戳精度仍需实测。
- 当前只支持普通 YouTube 网页与 Shorts，不主动控制播放。
- 本地测试覆盖了配对、状态上报、输入校验、暂停心跳和项目编译；由于仓库 `.env` 尚未配置 OpenRouter Key，真实视频 API 调用需要配置 Key 后验证。

## 诊断

本地元数据日志位于 `logs/youtube-companion.jsonl`。日志记录视频 ID、事件 ID、时间点、策略分数、拒绝原因和延迟，不保存视频画面、音频或浏览历史。

本地 Bridge 只监听 `127.0.0.1:31879`，扩展使用一次启动生成的随机令牌配对。点击配对页的“停止本地连接”会立即删除运行时控制文件并停止 Bridge。

## 官方依据

- OpenRouter Video Inputs: <https://openrouter.ai/docs/guides/overview/multimodal/videos>
- OpenRouter Structured Outputs: <https://openrouter.ai/docs/guides/features/structured-outputs>
- OpenRouter Provider Routing: <https://openrouter.ai/docs/guides/routing/provider-selection>
