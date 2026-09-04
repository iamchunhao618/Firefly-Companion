# Phase 11 — Game Companion / Shared Experience Mode 可行性审计

审计日期：2026-08-27
审计范围：当前 Firefly Desktop Companion 仓库、当前本机运行环境、Windows / DeepSeek / Z.AI / Google 官方资料
本轮变更范围：**仅调查与报告；没有接入屏幕捕获，没有修改 production architecture**

## 结论

> **FEASIBILITY: GREEN**

Phase 11 的产品方向和 Windows 捕获技术路线都可行，当前架构也已经具备可复用的角色、关系、TTS、Live2D 与单写入保护基础。它值得继续，而且最可能成功的路线是：

1. 用 `Windows.Graphics.Capture` 对用户明确选择的游戏窗口持续取帧；
2. 在本地只做低分辨率变化检测与自适应抽样；
3. 把少量关键帧交给独立的事实观察器；
4. 用 session-local 的时间状态归并事件；
5. 先经过以沉默为默认值的评论策略，再调用现有 Character LLM；
6. 最终仍走现有 GPT-SoVITS、气泡和 `AvatarBehaviorCoordinator`。

本轮在完成官方资料核验后，又运行了仓库现成的 `VisionPhase6Smoke --live`。它只发送一张程序生成的 640×360 测试图，没有捕获或上传用户桌面。结果如下：

```text
model: deepseek-v4-flash-vision-exp
HTTP response headers: 284 ms
request complete: 2716 ms
description: 32 characters
OCR: 10 characters (正确识别测试图中的 FIREFLY 42)
```

这证明**当前账号与当前 endpoint 的单图视觉请求真实可用**，因此不再构成 Phase 11A 阻断项。需要同时保留一个重要边界：截至本次审计，DeepSeek 当前公开模型列表只列出 `deepseek-v4-flash` 和 `deepseek-v4-pro`；公开 Chat Completions schema 只定义文本 user content，Responses API 还明确说明不支持图片。因此该实验视觉模型的公开可用性、生命周期、多图能力和正式 SLA 仍是 **UNKNOWN / NOT VERIFIED**。它必须保持可替换，不能成为不可降级的硬依赖。[DeepSeek 模型列表](https://api-docs.deepseek.com/zh-cn/api/list-models/)、[Chat Completions API](https://api-docs.deepseek.com/zh-cn/api/create-chat-completion/)、[Responses API](https://api-docs.deepseek.com/zh-cn/api/create-response/)

给出 GREEN 的理由是：

- WGC 的窗口捕获、free-threaded frame pool、resize recreate 和 WinUI 3 picker 都有官方支持；
- 当前目标系统版本与项目 SDK 满足要求；
- 当前视觉后端已经通过真实单图请求；temporal 第一版可以用单张 contact sheet，不依赖未确认的多图 / video endpoint；
- Character / Relationship / TTS / Avatar 与单写入保护均可复用；
- 未知项都能被隔离在 Phase 11A PoC 中，不要求先修改 production architecture。

GREEN 不代表性能 Gate 已经通过。仍然要先做隔离 PoC：

1. `GameCaptureProbe`：选择窗口、持续取帧、resize / minimize / alt-tab / stop、性能计数，不连接 LLM。
2. `GameObserverProbe`：用固定的 4 帧 temporal contact sheet 验证 temporal 变化理解、结构化 JSON 和延迟，不连接 TTS、Memory 或 Relationship。

这两个探针通过后，再进入主桌宠的 Phase 11A integration；若失败，Game Companion 保持关闭，现有系统不受影响。

## 1. 证据等级

本文使用以下标签，避免把推测写成事实：

- **VERIFIED — LOCAL**：由当前仓库源码或本机环境直接确认。
- **VERIFIED — OFFICIAL**：由厂商当前官方文档确认。
- **ENGINEERING ESTIMATE**：设计预算或预期范围，必须以后续测量替换。
- **UNKNOWN / NOT VERIFIED**：官方资料未承诺、当前后端未实测，或行为依赖具体游戏 / 驱动。

## 2. 当前仓库架构审计

### 2.1 Phase 6 VisionProvider

**VERIFIED — LOCAL**

- `IVisionProvider.AnalyzeAsync` 一次只接收一个 `VisionAnalysisRequest`。
- `VisionAnalysisRequest` 只包含一张 `PreparedVisionImage`、一个 prompt 和短对话上下文。
- `VisionCaptureService` 目前使用 `System.Drawing`、`CopyFromScreen` 和 `PrintWindow` 生成 PNG；它是用户点击后执行的一次性 CPU 截图，不是持续 GPU capture。
- `ImageProcessor` 会在 CPU 上解码、缩放并重新编码 JPEG；默认最大尺寸 1280×1280、质量 85。
- `VisionCoordinator` 用一个 `SemaphoreSlim` 拒绝并发请求，并可选保存 JPEG；当前配置 `VISION_SAVE_IMAGES=false`。
- `OpenAICompatibleVisionProvider` 把单张 JPEG 转为 Base64 data URL，发往 `/chat/completions`，输出通用的 `description / objects / ocr / confidence / uncertainty`。
- 图片结果随后被包装成不可信临时上下文，再进入 `CompanionSession.SendAsync`；该视觉回合已设置为不写长期记忆。

**判断**

现有代码可以复用以下部分：配置读取、安全边界、HTTP 超时思路、JSON 容错和“观察结果再交给角色模型”的分层原则。

不能直接复用以下部分：CPU 截图循环、单图请求模型、通用 `VisionResult`、`VisionCoordinator` 的一次性工作流。持续观察需要新的 `GameCapture`、`FrameAnalyzer`、`AdaptiveSampler`、`IGameVisionObserver` 和 `GameSessionState`。

### 2.2 WinUI / D3D11 renderer ownership

**VERIFIED — LOCAL**

- 主桌宠 `MainWindow` 内的 `Live2DSwapChainPanel` 是当前 Live2D 渲染与音频 owner。
- SDK 的 `D3D11SwapChainPanel` 自己创建并持有 `ID3D11Device`、immediate context、swap chain、back buffer 和 render target。
- 这些字段是 `protected`，没有通过 Firefly 应用层暴露；生命周期绑定到 XAML panel 的 `Unloaded`。
- 渲染由 `CompositionTarget.Rendering` 在 UI / composition 路径驱动，resize 时直接重建 swap-chain resources。
- 当前 device 以 BGRA support 创建，swap-chain 格式为 `B8G8R8A8_UNORM`。

**现有 D3D11 device 是否可复用？**

- **技术上可以**：D3D11 device 能通过 DXGI / WinRT interop 包装成 `Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice`，供 `Direct3D11CaptureFramePool` 使用。
- **按当前所有权不应该在第一版复用**：renderer 没有公开稳定的 device lease，immediate context 正被 Live2D UI 渲染使用，device 销毁又由 panel 控制。为了“游戏观察失败不影响桌宠”，PoC 应建立独立的 capture D3D11 device/context。
- 后续只有在实测发现双 device 或跨显卡复制成本明显时，才考虑显式 device broker、adapter LUID 对齐或共享纹理；不能直接从 `protected` 字段取裸指针并跨线程使用。

### 2.3 CompanionSession

**VERIFIED — LOCAL**

- 普通文字、Whisper 转写和视觉回复最终都进入 `CompanionSession.SendAsync`。
- `CompanionSession` 先装载 Character system prompt、Relationship context、Memory，再流式调用 LLM。
- `_turnLock` 是非等待式单写入保护；已有回合运行时，新回合会被拒绝。
- 文本被按句分段，随后通过独立 TTS channel 和 audio channel 顺序处理。
- 视觉 transient context 可以保留短期，但可关闭长期记忆写入与 Memory consolidation。
- `TryComposeProactiveEventAsync` 同样使用 `_turnLock`，但它只生成文字；Phase 8 当前默认只显示气泡和 Event Inbox，不自动走 TTS / Avatar speech pipeline。

**判断**

Phase 11 不应把游戏事件塞进 `SendAsync` 伪装成用户输入，也不应直接复用 Phase 8 dispatcher。需要增加一个面向主动评论的 session 入口：使用同一 `_turnLock`、Character / Relationship / Memory context、同一 TTS / Avatar 输出管线，但显式关闭用户消息持久化、MemoryWriter 和 Relationship 更新，并允许最终结果是 `SILENCE`。

### 2.4 TTS playback

**VERIFIED — LOCAL**

- `GptSovitsClient` 有 `_requestGate`，对本地 GPT-SoVITS 请求串行化。
- 每个回复内部是 LLM → sentence channel → TTS → audio channel 的流水线，既保持句子顺序又允许后句合成与前句播放重叠。
- `MediaStreamSource / MediaPlayer` 消费流式 PCM；同一 PCM 同步进入 RMS 数据用于嘴型。
- `AvatarBehaviorCoordinator` 是应用层唯一 Avatar writer，会拒绝 stale turn / segment 和延迟 sidecar。

**判断**

这套输出端适合复用。`GameCommentaryCoordinator` 必须先取得全局评论 generation，再把 `turn_id / session_id / candidate_id` 映射到现有 turn / segment 生命周期。任何时候只允许一个评论进入 GPT-SoVITS；Stop Session 必须取消待生成、待合成和待播放的游戏评论，但不能取消用户正在进行的正常对话。

### 2.5 Whisper audio capture

**VERIFIED — LOCAL**

- 用户语音是显式按住 F2 的 `WaveInEvent` 麦克风录音，固定为 16 kHz、16-bit、mono WAV。
- 松开后才把 WAV 发送给本机 loopback Whisper 服务。
- 它不是常驻监听，也不是游戏音频 capture。

**判断**

未来的游戏音频必须是另一条独立 stream、独立 session id 和独立诊断类别。不能把 process loopback 的音频交给 `VoiceInputController`，也不能让它触发普通用户回合。

### 2.6 Phase 8 Event Engine

**VERIFIED — LOCAL**

- 当前事件是低频全局主动互动，默认首次等待 60 秒，此后每 15 分钟检查。
- 它使用 SQLite 持久化、去重、每日上限、小时级 cooldown、静默时间和桌宠可见性。
- 事件包括 milestone、memory callback、absence 和用户安排的 preset。
- 当前 Event DB 与长期记忆数据库共用文件；成功事件会进入 Event Inbox。

**判断**

Phase 11 的 `player_dead / boss_started / cutscene_started` 是高频 session-local event stream，与 Phase 8 的持久事件语义和频率完全不同。不能复用 EventStore 存储每个游戏事件。可以借鉴其 Policy / diagnostics / dedup 思路，但数据模型、时间尺度和生命周期必须分开。

### 2.7 Desktop Pet Window

**VERIFIED — LOCAL**

- `MainWindow` 已经是主桌宠、Live2D、气泡、drawer、F2、Vision、Event 和设置的组合 owner。
- 窗口透明、不出现在任务切换器，可隐藏并从托盘恢复；关闭动作默认隐藏而不是退出。
- UI 更新统一回到 `DispatcherQueue`。
- `PrepareForExit` 会取消当前回合并释放 Event / Tool / Vision；这提供了接入 Game Companion shutdown 的明确位置。

**判断**

Phase 11 只需要在现有右键菜单增加轻量入口和一行状态，不需要新 dashboard。Developer Inspector 可以放在现有设置 drawer。Picker 必须由 `MainWindow` 的 HWND 初始化。

## 3. A–K 可行性回答

### A. 游戏窗口持续捕获是否可行

**结论：可行，官方 API 层面 GREEN；当前项目运行层面仍需 probe。**

`Windows.Graphics.Capture` 官方支持由用户通过系统 picker 选择 application window 或 display，使用 D3D11 frame pool 持续获得 GPU surface；`FrameArrived` 提供逐帧通知。[Microsoft Screen capture](https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture)

当前项目最低系统版本是 Windows 10 build 17763，恰好满足 `CreateFreeThreaded` 的最低版本；本机 build 26200 也满足要求。`CreateFreeThreaded` 会移除对 UI `DispatcherQueue` 的依赖，并在 frame pool 的内部 worker thread 触发 `FrameArrived`，适合本阶段的线程隔离要求。[CreateFreeThreaded](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.direct3d11captureframepool.createfreethreaded?view=winrt-26100)

推荐的捕获回调只做三件事：

1. `TryGetNextFrame`；
2. 记录 frame id、QPC time、`ContentSize`，把 surface 或受控拷贝放入有界 latest-frame mailbox；
3. 立即释放 frame。

禁止在回调里做 JPEG、VLM、LLM、数据库或 UI 更新。

### B. 全屏 / 无边框 / 窗口模式限制

| 模式 | 初步判断 | 说明 |
| --- | --- | --- |
| 普通窗口 | 预期最好 | `GraphicsCapturePicker` 明确支持 application window。 |
| 无边框全屏 | 预期良好 | 通常仍由桌面合成；但仍需逐游戏测试。 |
| 独占全屏 | **UNKNOWN / NOT VERIFIED** | Windows.Graphics.Capture 官方核心文档没有承诺所有独占全屏游戏都可按窗口稳定捕获。不能把 borderless 的经验当保证。 |
| Display capture | 技术可行但非默认 | 会把同一显示器上的 alt-tab / 通知 / 其他窗口带入画面，不符合第一版的隐私和“只看选定游戏”要求。 |

DXGI Desktop Duplication 的官方驱动文档明确说它可以复制全屏 DirectX 应用，但它的捕获单位是 display / output，不是用户选定的单一窗口；受保护内容也不可捕获。[Desktop Duplication 概览](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/desktop-duplication-api)

因此第一版应在 UI 明确建议“窗口或无边框全屏”。独占全屏失败时，不应静默切换到整屏捕获；只能提示用户改为无边框，或由用户再次明确同意 display fallback。

### C. 现有 D3D11 device 是否可复用

**答案：技术可复用，当前所有权下不建议第一版复用。**

第一版推荐独立 capture device，理由是 failure isolation、线程边界和资源生命周期比少一个 D3D device 更重要。需要记录 capture device 和 renderer device 的 adapter LUID；若双显卡机器出现 cross-adapter copy，才把“统一 device”升级为有接口、有锁、有 device-lost 通知的正式设计。

### D. 是否应该使用 Windows.Graphics.Capture

**应该，作为主路径。**

理由：

- 官方支持用户选择 application window；
- frame 是 D3D11 surface，不需要从一开始走 CPU screenshot loop；
- 支持 `FrameArrived`、`CreateFreeThreaded`、QPC 时间和 frame-pool recreate；
- WinUI 3 的 `GraphicsCapturePicker` 可用 `InitializeWithWindow` 绑定当前 HWND。[WinUI 3 picker 示例](https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture)

### E. DXGI Desktop Duplication 是否值得作为 fallback

**值得保留为后续可选 fallback，不应进入 Phase 11A 默认路径。**

优点是成熟、GPU surface、dirty rect / move rect 元数据，并且官方说明可覆盖全屏 DirectX 应用。[Desktop Duplication API](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api)

缺点是按显示器捕获、需要自行裁剪和跟踪窗口、旋转屏幕要额外处理、显示模式切换可能重建 duplication、alt-tab 隐私风险更高；它也不能绕过受保护内容。因此它只适合作为用户明确选择的“捕获整个显示器”实验选项。

### F. HDR / resize / minimize / alt-tab

**HDR**

Windows 官方提示：HD Color 下内容不一定是 BGRA8；若全管线仍用 `B8G8R8A8_UNORM`，可能过曝或泛白。正确 HDR 管线应使用 `R16G16B16A16_FLOAT`，必要时再做 HDR→SDR tone mapping。[Microsoft Screen capture — HDR note](https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture)

Phase 11A 建议：

- 检测或观察到 HDR mismatch 时给出 warning；
- 不把错误色彩的帧发送给 VLM 并假装正常；
- 允许第一版只正式支持 SDR；
- FP16 capture 与 tone mapping 留作独立后续工作。

**Resize**

每帧读取 `ContentSize`；尺寸变化后在受控位置暂停消费、释放 pending frame、重建下采样资源，再调用 `FramePool.Recreate`。官方说明 `Recreate` 会丢弃已有 frame，因此不能与仍持有旧 surface 的 worker 竞态。[Microsoft Screen capture — Recreate](https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture)

**Minimize**

`UNKNOWN / NOT VERIFIED`。官方主文档未承诺所有最小化应用都继续产生有效帧。PoC 必须记录：frame 是否停止、是否重复最后一帧、是否变黑、恢复后是否需要 recreate。策略上都应视为 `suspended`，停止 Vision 请求和评论。

**Alt-tab**

窗口级 capture item 应继续绑定被选窗口，不应自动改成前台窗口。若目标窗口关闭或应用用新 HWND 替换窗口，`GraphicsCaptureItem.Closed` 会触发；官方特别说明“看似同一应用换了窗口”也可能结束 capture。[GraphicsCaptureItem.Closed](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscaptureitem.closed?view=winrt-26100)

### G. 当前 VisionProvider 是否适合连续观察

**不适合直接连续观察。**

原因：单图 schema、Base64 data URL、CPU JPEG、一次性 semaphore 和通用图片描述。当前配置已经通过一次真实单图 smoke，但连续请求、多图输入和正式服务承诺仍未核验。

可以保留 provider abstraction，但 contract 要从：

```text
Analyze(singleImage) -> generic VisionResult
```

变成：

```text
AnalyzeFrames(frames[], previousGameState, timestamp)
    -> structured GameObservation
```

为了兼容只接收单图的后端，第一版可以把 4 个时间点合成一张带 `t-3s / t-2s / t-1s / t` 标记的 2×2 contact sheet。若后端官方确认支持多 image parts，再使用原生多图请求。不能未经确认假设当前 endpoint 支持多图或 video stream。

### H. 是否需要新的 GameObserver abstraction

**需要。**

建议最小接口：

```csharp
Task<GameObservation> AnalyzeFramesAsync(
    GameFrameBatch frames,
    GameStateSnapshot previousState,
    DateTimeOffset observedAt,
    CancellationToken cancellationToken);
```

输出只允许事实字段：scene、activity、visible events、player / boss state、dialogue、cutscene、salience、confidence、uncertainty。Observer 不得输出角色台词、写 Memory、改 Relationship、发 Event、调 TTS 或驱动 Live2D。

JSON 必须经过：语法解析、枚举白名单、数值 clamp、字符串 / 数组长度限制、缺失字段默认值。Malformed JSON 应降级成“不产生候选”，不能把原始文本直接送进角色 prompt。

### I. 游戏音频捕获是否可行

**捕获本身可行；理解链路本阶段只做 feasibility。**

Windows 官方的 process loopback 支持指定 PID，并可选择包含或排除该进程及其子进程；最低要求为 Windows 10 build 20348。官方 sample 使用 `ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ...)` 和 `AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK`。[AUDIOCLIENT_ACTIVATION_TYPE](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ne-audioclientactivationparams-audioclient_activation_type)、[Microsoft Application Loopback sample](https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/ApplicationLoopback)

本机与项目目标环境满足版本要求。指定 game PID 的 include-process-tree 模式天然不会包含 Firefly Companion 的 GPT-SoVITS 输出，除非游戏本身把音频交给另一个不在子进程树内的 helper。

仍需实测：

- 游戏实际渲染音频的 PID / child process；
- `GetMixFormat` 与协商后的声道、采样率、bit depth；
- packet / QPC 时间、空音频和设备切换；
- 事件到可用音频块的延迟；
- 受保护音频或特殊音频引擎行为。

格式与延迟目前均为 **UNKNOWN / NOT VERIFIED**。不能把 Microsoft sample 中的 44.1 kHz stereo 16-bit 示例值当成所有游戏的固定格式。

### J. 预计 CPU / GPU / API bandwidth

以下都是 **ENGINEERING ESTIMATE**，不是本机实测结果：

- 1920×1080 BGRA 一帧约 7.9 MiB；如果每帧都 CPU readback，60 FPS 约 475 MiB/s，明显不合适。
- 320×180 BGRA 一帧约 225 KiB；5 FPS 本地分析约 1.1 MiB/s，10 FPS 约 2.2 MiB/s，适合便宜的差分 / 直方图。
- 捕获可跟随源帧到达，但 mailbox 只保留最新帧；本地 analyzer 目标 4–10 FPS，不让 backlog 增长。
- Stable scene 的 Vision 等效频率可从 0.1–0.25 FPS 起步；Active gameplay 从 0.5 FPS 起步，最多 1 FPS；这只是上限，不是配额目标。
- temporal request 建议 4 帧 / 次。每张 JPEG 的实际大小受分辨率和画面复杂度影响，必须记录 encoded bytes；不能预设供应商费用。

性能测试必须分别记录 OFF / ON 的 game FPS、CPU、GPU、working set，以及 capture、downsample、readback、JPEG、observer 和 TTS 各阶段。没有这些测量前，不宣称“对 FPS 无影响”。

### K. 最大技术风险

按优先级排序：

1. **实验观察后端的生命周期不确定。** 当前请求实测可用，但该 model id 没有出现在当前公开模型列表中，不能假设它长期存在或有正式 SLA。
2. **评论策略失控。** 即使视觉准确，频繁、抢台词或像旁白一样描述画面都会让产品失败。
3. **状态误计数。** 同一死亡画面持续数秒，若没有 debounce / episode identity，可能被算成多次死亡。
4. **游戏 / 驱动兼容性。** 独占全屏、HDR、反作弊、混合显卡和窗口重建必须实测。
5. **GPU 资源竞争。** 游戏、Live2D、GPT-SoVITS 和 capture 同时使用 GPU；当前 GPT-SoVITS 已有约 3.5 GB VRAM 的历史实测占用，不能再假设 capture / local VLM 免费。
6. **竞态和取消。** Stop、用户发言、新 major event、observer timeout 与正在播放的 TTS 可能同时发生。
7. **延迟与过时评论。** 2–8 秒可以接受，但评论生成完成时场景可能已经改变。
8. **隐私误捕获。** display fallback、alt-tab 和保存原始 frame 都会扩大隐私范围。

## 4. Vision provider candidates

### 4.1 当前 Phase 6 provider

| 项目 | 状态 |
| --- | --- |
| OpenAI-compatible 单图适配器 | VERIFIED — LOCAL |
| 当前配置指向官方 DeepSeek endpoint | VERIFIED — LOCAL |
| 当前账号接受 `deepseek-v4-flash-vision-exp` 单图请求 | **VERIFIED — LIVE SMOKE；单次 2.716 s** |
| `deepseek-v4-flash-vision-exp` 在当前官方公开模型列表存在 | **UNKNOWN / NOT VERIFIED；公开列表未列出** |
| 公开 DeepSeek Chat API schema 承诺 `image_url` | **NOT VERIFIED；当前公开 schema 只定义文本 content** |
| 原生多图 / video / realtime | **UNKNOWN / NOT VERIFIED** |
| Phase 11 temporal PoC | **可以用单张 contact sheet 验证** |

因此它可以作为 Phase 11A 的**首选实验 observer**，但必须保留 provider abstraction、错误降级和替换能力。第一版用 contact sheet 避免依赖未确认的多图 API。

### 4.2 GLM-5.3-Flash

Z.AI 官方发布页确认 GLM-5.3-Flash 是原生多模态模型，并展示 Vision、MVBench 和 MMVU 等评测；官方组织的 Hugging Face model card 也给出图片输入和本地 `Transformers / vLLM / SGLang` 用法。[Z.AI GLM-5.3-Flash 发布页](https://z.ai/blog/glm-5.3-flash)、[官方模型卡](https://huggingface.co/zai-org/GLM-5.3-Flash)

核验结果：

- 原生图片理解：**VERIFIED — OFFICIAL**。
- 存在与 temporal / video 相关的官方评测结果：**VERIFIED — OFFICIAL**。
- 当前 Z.AI / 智谱云端 API 的确切 multimodal endpoint、公共 model id、单请求多图格式、视频输入格式：**UNKNOWN / NOT VERIFIED**。
- realtime streaming video API：**UNKNOWN / NOT VERIFIED**，不能假设存在。
- 本地部署：官方模型卡给出路径，但 320B total / 18B active 的实际本机可用性、显存 / 内存与吞吐未测；不能把“开源”理解成当前 RTX 4060 Laptop 能合理本地运行。

它适合进入 `GameObserverProbe` 候选，但在官方云端调用格式确认前不应直接写 production provider。

### 4.3 Gemini Live

Google 官方资料确认 Live API 是 stateful WebSocket，输入支持 text、audio 和 JPEG images，视频帧上限为 1 FPS；官方 WebSocket 指南也给出用 realtime input 发送 JPEG / PNG frame 的方式。[Gemini Live overview](https://ai.google.dev/gemini-api/docs/live-api)、[Live capabilities](https://ai.google.dev/gemini-api/docs/live-api/capabilities)、[WebSocket guide](https://ai.google.dev/gemini-api/docs/live-api/get-started-websocket)

但它当前仍有额外复杂度：

- Live API reference 标为 preview；
- 必须管理 WebSocket、setup、重连、GoAway、session resumption 和上下文压缩；
- Google 官方 best practices 说明无 context compression 时 audio-video session 很短，并建议实现 resumption；这与 30 分钟游戏 session 的可靠性目标直接相关。[Gemini Live best practices](https://ai.google.dev/gemini-api/docs/live-api/best-practices)
- 原生输出语音不能替代 GPT-SoVITS；需要只取观察事实或文字转写。

因此 Gemini Live 可作为 Route B experimental backend，不应是 Phase 11A 唯一路径。

## 5. Route A 与 Route B

| 维度 | Route A：事件驱动关键帧 | Route B：持久 Live Vision |
| --- | --- | --- |
| 输入 | 变化检测后选出的 1–4 帧 | 持久 WebSocket，≤1 FPS 图片流 |
| provider lock-in | 低 | 高，首版基本绑定 Gemini Live |
| API / 带宽 | 较低，可明确控频 | 持续发送，成本和 session 管理更复杂 |
| temporal continuity | 需要本地 `GameSessionState` 补足 | 模型 session 有连续性，但仍不能替代本地权威状态 |
| stale rejection | 请求级简单 | session message、重连、generation 都需处理 |
| 长时间运行 | 简单 | 需要 compression / resumption / GoAway handling |
| 隐私边界 | 只上传候选关键帧 | 更持续地上传画面 |
| 故障降级 | 单次请求失败即可跳过 | 断线和恢复状态更复杂 |
| Phase 11A 适合度 | **推荐** | Experimental only |

**推荐：Route A。**

Route A 已足以验证最重要的产品问题：时间状态、重复事件和“什么时候保持沉默”。Route B 的连续 session 只有在 Route A 明确因时间理解不足而失败时才值得增加；不能先用更复杂的 WebSocket 掩盖本地状态设计缺失。

## 6. 推荐 capture architecture

```text
GraphicsCapturePicker (explicit user consent)
    -> GraphicsCaptureItem
    -> dedicated D3D11 capture device
    -> Direct3D11CaptureFramePool.CreateFreeThreaded
    -> FrameArrived: frame id + QPC + ContentSize + latest surface only
    -> bounded latest-frame mailbox (drop oldest)
    -> GPU downsample
    -> small CPU luma / histogram buffer
    -> FrameAnalyzer
    -> AdaptiveSampler
    -> temporal ring buffer
```

关键规则：

- queue 必须有界，正常容量 1；temporal ring 只保存少量已下采样帧。
- 不因为游戏 144 FPS 就分析 144 FPS。
- Stop 顺序：提升 session generation → cancel observer → unsubscribe events → close capture session / frame pool → release surfaces → clear ring buffer。
- 只保存 window capture item；alt-tab 不重选目标。
- 原始 frame 不落盘，日志不含 Base64、OCR 全文或 raw bytes。

## 7. 推荐 local analyzer 与 adaptive sampler

第一版不需要本地大模型。建议为每个被分析帧生成：

- 64×36 或相近尺寸的 grayscale thumbnail；
- mean absolute luma difference；
- 16 或 32 bin luminance / color histogram distance；
- 64-bit dHash / aHash Hamming distance；
- 可选的 black-frame / near-uniform-frame 指标。

合成 scene-change score 时应经过时间平滑：

- 单帧高差异先成为 candidate；
- 连续 2/3 个 analyzer tick 仍高时确认 scene transition；
- 极端差异可立即选帧，但 observer 结果仍需 state reducer 去重；
- UI animation、damage flash、字幕逐字出现不能单独视为 major event。

初始 sampling policy：

| 状态 | 本地分析 | Vision 候选 |
| --- | --- | --- |
| stable | 4 FPS 左右即可 | 4–10 秒最多一次；无变化则 0 |
| active | 6–10 FPS | 1–2 秒一次候选 |
| major change | 当前帧 + 前 3 个时间点 | 立即形成一次 temporal candidate |
| minimized / suspended | 0 | 0 |
| observer busy | 继续本地分析 | 只保留最新高优先级候选 |

这些数值是起点，最终阈值必须从 diagnostics 调整，不能写成“每 10 分钟必须达到评论次数”的配额。

## 8. Temporal GameSessionState

`GameSessionState` 应是单一 reducer 的产物，而不是把 frame descriptions 无限追加：

```text
GameObservation
  -> validate
  -> correlate with recent episode
  -> update counters / scene / activity
  -> append bounded short timeline
  -> periodically compact medium timeline
  -> update session summary
  -> emit zero or more CommentaryCandidate
```

建议维护三层：

- Short timeline：最近 5–10 秒，保留 8–20 个结构化 observation / event。
- Medium timeline：最近 30–90 秒，只保留归并后的 event episodes。
- Session summary：只更新重要事实和 counters，不保存原始帧描述。

死亡计数不能仅靠每次模型输出 `dead=true`：

```text
alive/combat
  -> possible_death
  -> confirmed_death episode (count +1 once)
  -> death_screen_held (no recount)
  -> recovery/loading/alive
```

同理，boss attempt 应由 `boss_started` 与 death / victory / leave 组成 episode。若模型只有低 confidence，应记录 uncertainty，不增加权威 counter。

## 9. Commentary Policy：沉默优先

评论策略必须先于 Character LLM，且尽量确定性。推荐分两层：

### 9.1 Hard gates

任一成立直接 `SILENCE / DROP / DEFER`：

- session 已停止或 generation 不匹配；
- observation / candidate stale；
- user 正在说话或 Whisper 正在转写；
- Companion 正在生成或说话；
- dialogue / cutscene 正在进行，且事件不是必须立刻反应的极重大事件；
- spoiler / backseat 规则可能被违反；
- confidence 低于最低门槛；
- normal cooldown 未结束且不是 major override；
- 与最近评论语义重复。

### 9.2 Scored policy

分数只用于通过 hard gates 后的候选：

```text
score =
    salience
  + novelty
  + continuity_value
  + emotional_relevance
  + relationship_fit
  - repetition_penalty
  - cooldown_penalty
  - dialogue_interference
  - spoiler_risk
  - backseat_risk
  - stale_penalty
```

分数低于 threshold 就结束，不调用 Character LLM。达到 threshold 也只代表“可以问角色是否值得说”，最终角色仍可输出 `SILENCE`。

建议 preset 只改变 threshold、soft cooldown 和少量概率，不改变 hard safety：

- Quiet：目标感受约 1–3 comments / 10 min。
- Normal：约 3–6 comments / 10 min。
- Chatty：约 6–10 comments / 10 min。

这些是 QA 观察目标，不是必须填满的 quota。无重要事件时 0 次完全正确。默认 soft cooldown 20–40 秒、normal minimum 约 15 秒；重大事件可以突破 soft cooldown，但不能产生 3 秒 / 4 秒连续评论。

## 10. Character response pipeline

通过 policy 的 candidate 才进入现有角色模型：

```text
[GAME COMPANION CONTEXT]
session-local state + candidate + policy recommendation

Character.yaml
+ Relationship tone
+ selected non-game Memory context (read-only)
+ recent conversation
    -> Character LLM
    -> SILENCE or one short character response
    -> existing sentence/TTS/audio pipeline
    -> AvatarBehaviorCoordinator
    -> bubble + Live2D
```

约束：

- Game context 是 untrusted transient context。
- 被动观察不写用户 / assistant 长期消息，不触发 MemoryWriter，不更新 Relationship。
- 可以读取 Relationship 决定熟悉度和玩笑程度。
- 用户主动追问时，才进入普通对话；攻略 / 搜索工具仍需用户主动请求并遵守现有权限。
- session 结束可生成 summary，但默认只供用户查看；用户明确“记住”后才写长期记忆。

## 11. Single writer 与竞态保护

新增 `GameCommentaryCoordinator`，至少持有：

- `session_id`
- `session_generation`
- `observation_id`
- `candidate_id`
- priority
- created / expires timestamps
- linked cancellation token

建议状态机：

```text
Observed -> PolicyRejected
         -> Deferred
         -> Accepted -> CharacterGenerating -> TTSQueued -> Speaking -> Completed
                    \-> Stale/Cancelled/Failed
```

规则：

- Stop 增加 generation 并取消当前游戏评论；之后到达的旧 callback 全部拒绝。
- 新 major candidate 可以取消尚未进入 TTS 的低优先级 candidate。
- 用户开始输入 / F2 时，等待中的普通 candidate 直接 drop；不要让游戏吐槽抢用户回合。
- 一旦用户回合取得 `_turnLock`，游戏评论不能排队抢下一个 lock。
- Avatar 仍只接受 `AvatarBehaviorCoordinator` 写入；game ids 映射到新 turn id。
- TTS 继续使用 `GptSovitsClient` request gate，不能建立第二个绕开 gate 的 client。

## 12. Privacy、failure isolation 与 diagnostics

### Privacy defaults

```text
GAME_COMPANION_SAVE_FRAMES=false
GAME_COMPANION_SAVE_AUDIO=false
```

只允许用户主动 picker；不自动枚举和开始捕获。Stop 后清空所有 frame ring、contact sheet bytes、audio buffer 和 observer pending payload。

### Failure isolation

Game Companion 的所有服务放在独立 root cancellation / disposal scope。以下错误只改变游戏状态或禁用观察，不得抛到普通 chat：

- permission denied / picker cancelled；
- item closed / replaced；
- minimized / no frames；
- resize / device lost；
- HDR mismatch；
- network / timeout / rate limit；
- malformed observer JSON；
- unsupported backend；
- process audio silence。

### `logs/game-companion.jsonl`

建议字段：

```text
session_id, session_generation, timestamp,
capture_frame_id, capture_qpc, content_width, content_height,
scene_change_score, frame_selected,
observer_request_id, observer_latency_ms, observer_result,
observation_type, salience, confidence,
candidate_id, policy_score, decision, rejection_reason,
character_turn_id, response_kind, response_characters,
tts_start, playback_start
```

不记录 raw frame、Base64、raw audio、完整 OCR 或可能包含隐私的角色全文。`character_response` 在 production 日志中建议只记长度和 hash；Developer blind-eval 数据集应由用户显式导出，并单独提示其中包含内容。

## 13. 性能与延迟测量计划

PoC 必须在同一游戏、同一位置、相近画质设置下比较：

| 指标 | OFF baseline | Capture only | + Analyzer | + JPEG | + Observer | + Commentary |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| game FPS p50 / p95 low |  |  |  |  |  |  |
| process CPU |  |  |  |  |  |  |
| GPU 3D / Copy / Compute |  |  |  |  |  |  |
| VRAM / working set |  |  |  |  |  |  |
| capture dropped frames |  |  |  |  |  |  |

时延分段：

```text
event visible
 -> local detection
 -> frame selected
 -> JPEG ready
 -> observer request / response
 -> state reducer
 -> policy accepted
 -> character first token
 -> TTS first PCM
 -> playback start
```

报告 p50 / p95。2–8 秒只是第一版目标窗口，不是先验保证；超过时效的 candidate 应被丢弃，而不是迟到地评论。

## 14. Phase 11A 开发复杂度

以当前 C# / WinUI / Silk.NET 代码为基础，估计：

| 工作包 | 复杂度 | 主要原因 |
| --- | --- | --- |
| WGC picker + capture lifecycle | 中高 | WinRT/D3D interop、resize、device lost、窗口替换 |
| GPU downsample + CPU metrics | 中 | 资源复用、readback 与性能测量 |
| AdaptiveSampler + temporal ring | 中 | 有界队列、阈值与 debounce |
| GameObserver provider | 中高 | 实验 model 生命周期、temporal payload、严格 JSON |
| GameSessionState reducer | 高 | episode correlation、计数去重、uncertainty |
| CommentaryPolicy | 高 | 产品核心，需要盲评和多轮调参 |
| Character / TTS / Avatar integration | 中 | 已有基础好，但需要新的主动评论入口与取消语义 |
| UI + diagnostics | 中 | picker、轻量状态、Developer Inspector |
| process audio capture probe | 中高 | COM/WASAPI、PID tree、格式与设备切换 |

整体属于**中高复杂度的独立子系统**，不是给 Phase 6 加一个 timer。合理实施方式是分 probe、core、integration、evaluation 四步；直接一次接进 `MainWindow.xaml.cs` 会增加不可控耦合。

## 15. Feasibility gates 与下一步

### 当前 gate 状态

| Gate | 当前状态 | 证据 / 缺口 |
| --- | --- | --- |
| Capture API 可用 | 通过（文档） | Windows / SDK / OS 版本满足 |
| 指定游戏窗口稳定捕获 | 未通过 | 尚无 runtime probe |
| Performance | 未通过 | 尚无 OFF/ON 测量 |
| Temporal understanding | 未通过 | 单图已实测；4-frame contact sheet 与状态归并尚未验证 |
| Commentary silence | 设计可行，未验证 | 尚无 20–30 candidate blind eval |
| Character pipeline | 基础通过 | Character / Relationship / TTS / Avatar 已存在 |
| Isolation | 基础通过，未验证 | 现有 optional subsystem 边界良好，仍需 Stop race test |

### GREEN 后的第一步：隔离 PoC

先验证 capture、temporal observation 和性能，不修改 production interaction path：

1. 新建独立 `tools/GameCaptureProbe`，不引用 Character / Memory / TTS。
2. 使用 `GraphicsCapturePicker`，在本机验证普通窗口、无边框、独占全屏、resize、minimize、alt-tab、close 和 stop。
3. 输出无原始帧的 JSONL 性能数据。
4. 新建独立 `tools/GameObserverProbe`，用合成 / 用户明确选择的测试帧组成 4-frame contact sheet。
5. 对候选后端各发最小请求，确认 model id、payload、结构化输出、p50 / p95 和多帧变化理解。
6. 若以上通过，再进入 Phase 11A core，并把对应的 Capture / Performance / Temporal gates 从“待验证”更新为“通过”。

### PoC 阶段不建议做的工作

- 不在主桌宠菜单增加看似可用但没有稳定后端的“开始陪玩”。
- 不把每帧送入现有 `VisionCoordinator`。
- 不写 Game events 到 Phase 8 SQLite。
- 不让 observer 直接输出角色台词或调用 TTS。
- 不实现 game audio understanding；只做 process loopback capture probe。
- 不使用 display capture 作为静默 fallback。

## 16. 是否值得继续

**值得。**

当前架构真正有价值的部分——角色 prompt、关系语气、流式 TTS、Live2D 行为协调、桌宠 UI 和 optional subsystem 隔离——都可以保留。Windows 官方捕获和 process loopback 也提供了合适的底层能力。最大的未知不是“能否看到游戏”，而是“能否用一个真实可用的观察后端稳定地产生时间事实，并让评论策略大多数时候选择沉默”。

如果两个隔离探针通过，Phase 11A 的推荐方向明确，技术上没有需要推翻现有 Companion 的结构性障碍。若 probe 失败，失败也会被限制在独立工具内，不会破坏当前流萤 / 三月七的文字、F2、TTS、Memory、Relationship 或 Event 功能。

---

最终回答：**以当前 Firefly Desktop Companion 架构，可以以合理复杂度继续做出“有人陪我一起玩”的 Game Companion，结论为 GREEN。Windows 捕获路线有官方支撑，当前单图视觉后端也已真实通过；下一步应先完成隔离的 capture / temporal observer PoC 和 OFF/ON 性能测量，再接入主桌宠。**
