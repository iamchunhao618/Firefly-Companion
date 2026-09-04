# Phase 11 Route A — 隔离 PoC 使用与验证记录

日期：2026-08-27
状态：**CORE PASS / INTERACTIVE CAPTURE READY FOR MANUAL TEST**

> 后续状态：独立探针已经通过 chiaki-ng 实测，并已进入主桌宠 Phase 11A 集成。参见 `docs/phase11a-game-companion.md`。

## 1. 本轮做了什么

新增了两个不接入主桌宠的实验项目：

- `tools/GameCaptureProbe`：WinUI 3 交互式窗口捕获探针。
- `tools/GameRouteAPocSmoke`：不捕获桌面、无需真实游戏的自动化核心测试。

主程序的 `CompanionSession`、Character、Memory、Relationship、Event、TTS 与 Live2D 均未接入，也未被本 PoC 修改。这样即使实验失败，也不会影响流萤或三月七的正常使用。

## 2. 已实现的数据流

```text
用户主动选择窗口
        ↓
Windows.Graphics.Capture
        ↓
容量为 1 的 latest-frame mailbox
        ↓
后台 SoftwareBitmap 读回（PoC）
        ↓
64×36 luma / histogram / difference 分析
        ↓
AdaptiveSampler
        ↓
最近 4 个 320×180 关键帧（仅内存）
        ↓
可选：1280×720 temporal contact sheet
        ↓
现有 Vision endpoint
        ↓
结构化 GameObservation
        ↓
session-local GameSessionState
```

`FrameArrived` 回调不做 JPEG、Vision、LLM 或 UI 工作，只取得帧并原子替换“最新帧”。旧帧会立即释放。后台分析频率当前限制在约 5 FPS，避免把游戏帧率等同于 CPU 分析或 API 请求频率。

## 3. 当前采样策略

- baseline：第一帧进入时间缓冲。
- stable：场景稳定时最多约每 8 秒选一帧，相当于 0.125 FPS。
- active：变化分数达到 `0.10` 后，最短约 2 秒选一帧。
- major：变化分数达到 `0.28` 时立即选帧。
- Vision：至少有 2 个关键帧才可请求；请求最短间隔 4 秒；同时只允许一个请求。

这些阈值是 PoC 初值，不是 production 常量。实际游戏验证后必须基于日志校准。

## 4. 隐私与隔离

- 只有用户通过系统 picker 明确选择的窗口会被捕获。
- 默认不开启云端观察。
- 原始帧与 contact sheet 均不落盘。
- 日志只写元数据到 `logs/game-capture-probe.jsonl`。
- 暂停时新帧直接丢弃，并取消正在进行的观察请求。
- 停止时取消观察、停止 capture session、释放 frame pool、取消后台 worker 并清空内存关键帧。
- GameObservation 不写长期 Memory、Relationship 或 Phase 8 Event DB。
- Observer 只输出事实，不能输出角色台词、攻略或剧透。

## 5. 启动方式

双击仓库根目录的：

```text
启动Route A游戏捕获实验.bat
```

或者在仓库根目录运行：

```powershell
dotnet run --project tools\GameCaptureProbe\GameCaptureProbe.csproj -c Debug -p:Platform=x64
```

启动后：

1. 点击“选择游戏窗口并开始”。
2. 在 Windows picker 中只选择准备测试的游戏或普通窗口。
3. 先保持“云端 temporal 观察”关闭，观察捕获、分析 FPS 与变化分数。
4. 确认本地捕获稳定后，再手动打开云端观察。
5. 点击“停止并释放”结束。不要只依赖关闭目标游戏来结束实验。

## 6. 已通过的自动测试

命令：

```powershell
dotnet run --project tools\GameRouteAPocSmoke\GameRouteAPocSmoke.csproj -c Debug
```

已验证：

- 静态帧变化分数接近 0。
- 静态帧在稳定间隔前不会被选中。
- 整屏替换会被识别为 major scene change 并立即选中。
- 稳定场景在 8 秒后产生低频 heartbeat。
- 1920/640 等来源可降为不超过 320×180 的内存关键帧。
- temporal buffer 只保留最新 4 帧。
- contact sheet 是有效的 1280×720 JPEG。
- 标准 Observer JSON 能解析；malformed JSON 会 fail closed，不把任意文本当事实。
- 同一个持续死亡画面只计数一次；恢复后再次死亡才增加计数。
- Observer payload 只有一张 contact sheet，不依赖未验证的多图 API。

真实 endpoint 也用程序生成的 4 帧 contact sheet 通过一次调用：

```text
model: deepseek-v4-flash-vision-exp
scene: unknown
salience: 0.10
confidence: 0.70
response headers: 379 ms
request complete: 4500 ms
```

`unknown` 是正确结果，因为测试图只是人工色块，不是游戏画面。这次测试没有捕获或上传桌面内容。

## 7. 尚未宣称通过的 Gate

以下必须由交互式真实窗口实验测量，当前不能根据编译或合成测试冒充通过：

- WGC 对具体游戏窗口的长期稳定性。
- 独占全屏、HDR、最小化和 fullscreen transition 的行为。
- 30 分钟 frame pool 稳定性与内存走势。
- Game Companion ON/OFF 的游戏 FPS、CPU、GPU 与内存差异。
- 真实游戏 contact sheet 的 temporal 理解准确率。
- Vision API 在真实游戏画面下的 p50 / p95。

## 8. 第一轮手动实验建议

### A. 普通窗口（先排除游戏变量）

- 选择浏览器或记事本。
- 静止 30 秒：分析 FPS 应约 5，关键帧只低频增加。
- 快速切换页面：变化分数应上升，major 或 active 关键帧应增加。
- 调整窗口大小：捕获尺寸应更新，日志出现 `frame_pool_recreated`。
- Alt-Tab：探针仍只能得到所选窗口，不应切换为其他窗口。
- 关闭目标窗口：捕获应自动停止。

### B. 游戏窗口

- 优先窗口或无边框模式。
- 菜单停留 2 分钟：关键帧与 Vision 请求应很少。
- 探索进入战斗：应出现高变化候选。
- 开启云端观察后查看 `scene_type / scene_summary / salience / confidence`。
- 死亡后停留失败画面：`death_count` 只应增加 1。
- 恢复游戏并再次死亡：`death_count` 应增加到 2。

## 9. 当前技术债与下一步

PoC 目前用 `SoftwareBitmap.CreateCopyFromSurfaceAsync` 把完整 GPU surface 读回 CPU，然后再降采样。它适合先验证正确性，但不是最终性能方案。如果真实游戏测试显示 CPU/GPU 开销明显，下一步应将 320×180 downsample 放到 GPU，只读回小纹理。

只有交互测试证明 capture、resize、stop 与性能 Gate 可接受后，才进入 production integration。下一阶段仍需实现 CommentaryPolicy、`SILENCE` 决策和现有 Character/TTS/Avatar 管线接入；当前 PoC 故意不让 Observer 直接说话。
