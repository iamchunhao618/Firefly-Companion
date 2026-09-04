# Phase 11A — Game Companion 集成说明

日期：2026-08-27
状态：**INTEGRATED PROTOTYPE / READY FOR CHARACTER PIPELINE TEST**

## 当前结论

Route A 已从独立探针进入主桌宠的可选功能，但仍保留隔离边界：只有用户主动选择窗口并点击“开始陪玩”后才捕获；停止后立即取消捕获、Vision 请求和待处理评论。功能失败不会禁用普通文字聊天、F2、TTS 或 Live2D。

本阶段接通了：

```text
Windows.Graphics.Capture
        ↓
local change detection / adaptive sampler
        ↓
temporal contact sheet
        ↓
structured GameObservation
        ↓
session-local GameSessionState
        ↓
GameCommentaryPolicy
        ├─ SILENCE（常见结果）
        └─ accepted candidate
                 ↓
existing Character LLM
  + Character.yaml
  + Memory retrieval
  + Relationship context
                 ↓
existing GPT-SoVITS
                 ↓
AvatarBehaviorCoordinator
                 ↓
speech bubble + Live2D
```

## 如何使用

启动流萤或三月七后，右键桌宠：

```text
🎮 陪我玩游戏
   ├─ 选择游戏窗口
   ├─ 开始陪玩
   ├─ 暂停观察
   ├─ 停止陪玩
   ├─ 评论频率：安静 / 正常 / 话多
   ├─ 禁止剧透
   └─ 不主动给攻略
```

推荐第一次保持：

- 评论频率：正常
- 禁止剧透：开启
- 不主动给攻略：开启

选择窗口不会立即捕获；必须再点击“开始陪玩”。切换评论或隐私选项需要在下一次开始前完成，session 运行时这些选项会锁定，避免中途产生策略状态不一致。

## “沉默优先”策略

以下情况直接不说话，也不会调用 Character LLM 或 TTS：

- menu / loading / unknown
- 普通低显著度探索
- Vision confidence 低于 0.55
- 对话或过场正在播放
- 用户正在按 F2 说话
- 角色正在聊天、生成语音或播放语音
- 硬冷却尚未结束
- 与最近已说事件高度重复
- policy score 低于当前模式阈值

初始模式：

| 模式 | 阈值 | 硬冷却 | 软冷却 | 10 分钟安全上限 |
|---|---:|---:|---:|---:|
| 安静 | 0.78 | 75 秒 | 150 秒 | 3 |
| 正常 | 0.64 | 20 秒 | 45 秒 | 6 |
| 话多 | 0.52 | 15 秒 | 25 秒 | 10 |

安全上限不是“必须说够”的目标。没有重要事件时，10 分钟 0 条完全合法。显著度至少 0.95 的极端事件允许突破十分钟上限，显著度至少 0.92 的重大事件允许突破普通硬冷却。

Relationship Lab 的“游戏陪玩频率”页可以启用自定义参数，覆盖上表。内置“约每 30 秒”预设使用：目标间隔 30 秒、普通评论最短间隔 20 秒、10 分钟上限 20 条、最低策略分数 0.42。达到目标间隔后，重复探索的 novelty / repetition 规则会适度放宽，并要求 Character LLM 生成朋友陪玩式短反应而不是画面旁白。对白、过场、菜单、加载、低置信度和双方忙碌仍是不可绕过的静默条件。

## Relationship Lab 实验开关

Relationship Lab 的“游戏陪玩频率”区域提供两个默认关闭的实验选项：

- **每次有效观察都必须尝试回复**：在观察置信度足够、不是剧情对白、用户和角色都没有正在说话时，绕过普通场景过滤、分数门槛、冷却、重复惩罚与十分钟预算。它用于压力测试从 Vision 到 Character/TTS 的整条链路，不适合作为默认陪玩体验。
- **完全关闭 stale 观察丢弃**：允许已经被更新关键帧超过的 Vision 结果继续进入状态和评论决策。它可以验证“长延迟 Vision 是否导致结果全部被丢弃”，代价是角色可能针对数十秒前的画面说话。

两个选项都只在重新启动桌宠并开始新的陪玩 session 后生效。即使开启“每次有效观察都必须尝试回复”，低置信度结果、剧情/对白、用户正在说话或角色正在忙仍会保持静默，避免打断对话和产生不可信台词。

## Observer 调用降频

根据第一轮 chiaki-ng 实测，旧探针在 138.6 秒中产生 9 次请求，p50 8.5 秒、p95 10.1 秒；调用频率仍偏高。本阶段调整为：

- stable：第一次建立场景后，最短 60 秒一次 Vision；
- active：最短 12 秒一次 Vision；
- major：可立即发起；若已有请求则只保留最新重大候选；
- major keyframe：1.5 秒 debounce，避免转场闪烁在几百毫秒内生成多组关键帧；
- 新重大事件出现时，旧观察结果按 frame id 判定 stale 并拒绝。

这减少 API 调用，也避免 8–10 秒前的旧画面在新事件之后触发台词。

实际 Minecraft 测试发现，云端 Observer 延迟达到 17–45 秒时，持续移动会不断产生局部 `major_scene_change`，导致每个已经在分析重大帧的结果都被更新的重大帧判旧，形成永久饥饿。当前规则因此区分请求来源：普通/稳定观察仍会让位给更新的重大帧；已经由重大帧发起的观察允许完成一次，再处理合并后的最新重大帧。这样保留 stale 防护，同时避免活跃游戏永远没有有效 Observation。

共享观看场景也属于 Phase 11 的可用范围。Observer 支持 `video / media / browsing`；自定义高频模式下，如果模型仍返回高置信度 `unknown` 但带有有效画面摘要，也会进入 Policy 评分，而不是无条件静默。剧情对白和过场抑制不变。

启用自定义频率时，stable 观察间隔会缩短到 `min(60 秒, 目标评论间隔)`；active 观察仍不高于默认 12 秒，且不会快于 6 秒。目标 30 秒时，稳定场景因此约每 30 秒产生一次观察候选，而不是被原来的 60 秒上限卡住。

## 对话、记忆与关系边界

- 被动 GameObservation、关键帧和游戏事件不写 Long-term Memory。
- 自动游戏评论使用 `PersistToLongTermMemory=false`，不会增加关系 interaction，也不会自动提高 affection / trust。
- Character LLM 仍读取当前 Relationship context，所以亲密度、熟悉度和玩笑感会影响最终口吻。
- 一旦你主动发问，当前 session 的场景、近期事件和死亡次数会作为临时不可信上下文提供给正常对话。
- 你主动问“这个 Boss 怎么打”时允许正常回答和使用工具；“不主动给攻略”只禁止角色未经询问主动指导。
- 正常用户对话仍按原规则参与记忆与关系更新。

## 隐私

- 原始帧与 contact sheet 不落盘。
- 只有选中的 `GraphicsCaptureItem` 被观察。
- 日志位于 `logs/game-companion.jsonl`，只记录 session id、frame id、分数、延迟、决策原因和最终角色文本等元数据。
- 日志不包含 raw frame bytes 或 raw audio。

## Developer Inspector

打开“设置 → 调试模式”后可看到：

- selected window
- capture / analysis FPS
- captured / analyzed / selected frames
- Vision calls
- current scene / death count
- salience / policy score
- accepted / rejected reason
- next commentary allowed time

## 已通过的自动验证

```powershell
dotnet run --project tools\GameRouteAPocSmoke\GameRouteAPocSmoke.csproj -c Debug
dotnet run --project tools\GameCommentaryPhase11Smoke\GameCommentaryPhase11Smoke.csproj -c Debug
dotnet build Firefly\Firefly.csproj -c Release -p:Platform=x64
```

已验证：变化检测、temporal buffer、contact sheet、结构化 JSON、死亡 episode 去重、major debounce、菜单/探索沉默、剧情压制、用户/角色忙碌压制、三档模式差异、重大事件突破冷却、十分钟安全上限、spoiler/backseat prompt boundary，以及 accepted candidate 不会把 `SILENCE` 字样送进 TTS。

## 下一轮人工测试

1. 菜单停留 2 分钟：初次建立场景后，不应每 8 秒继续请求 Vision，也不应说话。
2. 普通探索 5 分钟：允许理解场景，但大部分候选应显示 `below_commentary_threshold`。
3. 进入 Boss：若观察显著度足够，角色应通过现有 TTS 与 Live2D 简短反应。
4. 剧情对话：Inspector 应显示 `dialogue_or_cutscene`，角色保持沉默。
5. 角色说话时按 F2 / 用户说话时出现事件：新候选应丢弃而不是抢话。
6. 连续死亡：失败界面持续停留只计一次；恢复后再次死亡才加一。
7. 停止陪玩：捕获、Vision、待评论与 TTS 应停止，普通聊天和 F2 继续正常。

当前仍未实现 Game Audio、自动攻略、游戏控制、游戏插件和永久游戏记忆。
