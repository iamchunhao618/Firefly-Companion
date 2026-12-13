# 续聊包：Firefly Companion 当前完整状态（多角色 / Phase 11 / Minecraft / YouTube）

> 更新时间：2026-08-31
> 工作区：`<repository-root>`
> 当前公开基线：`v0.9.0-preview.1`
> 当前分支：`main`，HEAD 为 `b6d89ae`
> 前代续聊包：`docs/handoffs/march7-multi-character-continuation-pack.md`（Legacy，仅作历史参考）

## 0. 给新聊天的直接指令

请先完整阅读本文件，然后只读检查当前工作区和进程状态，再继续用户的新任务。

必须注意：HEAD 仍是较早的公开预览基线，真正的最新实现大量存在于当前工作树的已修改和未跟踪文件中。不要使用 `git reset --hard`、`git checkout --`、`git clean`，不要把未跟踪目录当成垃圾，也不要覆盖用户本机模型、数据库或配置。

开始时至少检查：

```powershell
git status --short
git log -1 --oneline
```

安全边界：

- `.env` 含真实凭据，不要输出、复制、提交或写入本文件；
- `model/`、`March-7th-Live2D/`、`March-7th-GPT-SoVITs/` 和 `.runtime/` 是本机运行资产，不得提交或进入 Release；
- `data/` 是用户真实 Memory / Relationship / Event 数据，不得重置或删除；
- 当前清理工作只完成了审计，未授权删除。候选见 `docs/repository-cleanup-audit-2026-08-31.md`。

## 1. 产品与当前阶段

Firefly Companion 是 Windows WinUI 3 + Live2D 的本地桌面 AI 伴侣。基础 Phase 1–9 已经完成，并在其上增加了多角色、Phase 11 游戏陪伴、Minecraft AI 队友和 YouTube 共同观看实验。

当前已有：

- OpenAI-compatible 流式 LLM 对话；
- GPT-SoVITS 流式 TTS、音量嘴型、分句流水线；
- F2 按住说话、本机 faster-whisper；
- 长期语义/情节记忆、来源、版本链、混合召回和修复；
- Relationship State；
- Event Engine 与预设事件；
- Live2D Emotion / Motion 与 `AvatarBehaviorCoordinator` 竞态保护；
- 图片、剪贴板、屏幕与窗口 Vision；
- 时间、天气、GLM 搜索、只读 ICS 日历工具；
- Desktop Pet、Speech Bubble、Chat Drawer、托盘与隐藏 Live2D；
- 流萤 / 三月七 Character Profile 冷切换；
- Route A 游戏窗口持续观察和低频角色评论；
- Mineflayer Minecraft 第二玩家和 Green 技能；
- OpenRouter Gemini YouTube URL 时间轴观察与共同观看评论；
- Relationship / Memory / Event / 游戏频率 / YouTube 频率管理工具。

## 2. 当前总体架构

### 2.1 Composition root 与 UI

- `Firefly/MainWindow.xaml`
  - 桌宠、聊天抽屉、Speech Bubble、右键菜单、游戏/Minecraft/YouTube 入口和设置。
- `Firefly/MainWindow.xaml.cs`
  - 当前主要 composition root；
  - `InitializeCompanion()` 组装 Profile、LLM、TTS、Memory、Relationship、Avatar、Vision、Tools、Event、Minecraft；
  - 负责 Game Companion、YouTube Companion 的 session 生命周期；
  - 负责把自动观察候选送入现有角色回复链路；
  - 负责 Minecraft 定向聊天、自然语言动作规划和文字/TTS 顺序。
- `Firefly/Live2dWindow.xaml.cs`
  - 附加 Live2D 窗口和模型显示生命周期。
- `Firefly/UserSettings.cs`
  - 通用 UI、主动事件、游戏评论、YouTube 评论和 Minecraft 聊天开关；
  - 持久化到被忽略的 `config/user-settings.json`。

### 2.2 对话主流水线

`Firefly/Companion/CompanionSession.cs` 仍是唯一角色对话编排核心：

```text
Character system prompt
    + Relationship context
    + recalled Memory
    + current conversation
    + optional Vision / Tool / Game / Minecraft / YouTube context
            ↓
OpenAI-compatible streaming LLM
            ↓
sentence segmentation
            ↓
GPT-SoVITS streaming synthesis
            ↓
audio playback + RMS lip sync
            ↓
AvatarBehaviorCoordinator + speech bubble
```

不要为 Game、Minecraft 或 YouTube 再造第二套人格、Memory、Relationship 或 TTS。它们只产生受限临时上下文或动作结果，最终台词继续经过 `CompanionSession`。

被动 Game / YouTube 评论不写长期 Memory，也不增加 Relationship；Minecraft 中玩家明确点名角色的聊天按正常用户互动处理。

### 2.3 Character Profile

核心文件：

- `Firefly/Companion/Characters/CharacterProfile.cs`
- `Firefly/Companion/Characters/CharacterProfileRegistry.cs`
- `config/characters/firefly/profile.yaml`
- `config/characters/march7/profile.yaml`
- `config/characters/march7/character.yaml`

当前采用启动时冷切换。启动器传入的 `CharacterId` 优先，之后是用户设置，非法或缺失时回退流萤。

与 Legacy 续聊包不同，当前产品决策是：流萤与三月七明确共享 `data/firefly-memory.sqlite3`，从而共享用户偏好、关系、事件和长期记忆。三月七人格配置包含共享上下文防串角色约束。不要再按照旧包建议擅自切回每角色数据库。

第三方资源仍只在本机：

- 流萤 Live2D：`model/`
- 三月七原始 Live2D：`March-7th-Live2D/`
- 三月七 GPT-SoVITS：`March-7th-GPT-SoVITs/`
- 三月七本地 Profile 适配层：`.runtime/characters/march7/`

三月七的本地 `march7-local.model3.json` 通过相对路径引用根目录原始模型，没有重复复制贴图或 moc。TTS 使用端口 `9881` 和 V1 权重。

### 2.4 配置优先级

`Firefly/Companion/CompanionSettings.cs` 统一读取：

```text
进程环境变量
    ↓
项目根目录 .env
    ↓
当前 Character Profile
    ↓
代码安全默认值
```

不要让新模块自行读取或拼接 API Key。示例变量在 `.env.example`，真实值只在 `.env`。

## 3. 多角色与三月七当前状态

### 已完成

- `启动Firefly Companion.bat` 显式启动 `firefly`；
- `启动三月七 Companion.bat` 显式启动 `march7`；
- UI 名称、视觉菜单、Minecraft 菜单和对话身份来自当前 Profile；
- 三月七使用独立 Live2D、`character.yaml`、emotion map、GPT-SoVITS 配置与端口；
- Whisper、LLM、Memory、Relationship、Event、Tools 与流萤共用；
- 三月七 Live2D 已按用户要求放大并能正常显示；
- 普通模式和隐藏 Live2D Minecraft 模式已经分离，隐藏模式可从托盘恢复；
- TTS 保留原始完整参考音频以维持质量；
- 三月七 Profile 设置 `gpt_sovits_ref_free: true`，避免参考句尾“你想叫我什么”或“小三月”被模型当成待续写文本；
- `March7TtsSmoke` 会检查输出音频格式和典型参考语句泄漏。

### 不要回退的修复

- 不要再次把参考音频裁成“大家也叫我三月、小三月”；用户已验证裁短会降低声音质量，而且不能从根本上解决参考文本续写。
- 不要让 `启动Firefly Companion.bat` 依赖当前选中角色；它现在显式传入 `firefly`，用于避免启动错角色。
- 不要让三月七重新使用流萤的 `character.yaml`；Minecraft 情境通过 `config/minecraft/character.yaml` 叠加，而不是替代角色人格。

## 4. Relationship / Memory / Event Lab

启动：`launch_relationship_lab.bat`

主要文件：

- `tools/RelationshipLab/MainWindow.xaml`
- `tools/RelationshipLab/MainWindow.xaml.cs`
- `tools/RelationshipLab/LabSettingsStore.cs`
- `tools/RelationshipLab/MemoryLabStore.cs`

当前页面：

- Relationship：Familiarity、Trust、Comfort、Playfulness、Attachment、互动统计；
- Memory Lab：查看、搜索、新建、编辑、恢复版本、来源和召回诊断；
- Event Lab：策略模拟、事件预设、候选理由、状态调试；
- 游戏陪玩频率：自定义目标间隔、最短间隔、10 分钟上限、最低分数；
- 游戏 Experimental：每次有效观察尝试回复、关闭 stale 丢弃；
- YouTube 陪看频率：跟随游戏设置或独立安静/正常/话多、自定义参数；
- YouTube Experimental：每个有效时间轴事件尝试回复。

Lab 修改 `config/user-settings.json` 时保留无关字段。当前运行中的 session 不会热切换策略；保存后应停止当前观察并重启桌宠，再开始新 session。

## 5. Phase 11A Route A 游戏陪伴

核心文件：`Firefly/Companion/Game/`

```text
用户选择 GraphicsCaptureItem
        ↓
Windows.Graphics.Capture
        ↓
轻量帧差 / histogram / hash
        ↓
adaptive sampler + temporal contact sheet
        ↓
GameVisionObserver（结构化事实）
        ↓
session-local GameSessionState
        ↓
GameCommentaryPolicy
        ├─ SILENCE
        └─ accepted → 现有 Character / TTS / Live2D
```

已实现：窗口选择、捕获、resize、变化检测、关键帧、结构化观察、死亡重复计数、评论 policy、stale 防护、取消、诊断、隐私边界和主角色链路接入。

当前实际策略：

- stable 默认最短约 60 秒一次 Vision；
- active 默认最短约 12 秒；
- major 可以立即成为候选并合并；
- 自定义目标频率会缩短 stable 观察间隔，但不会突破有效观察、对白、忙碌和置信度等硬条件；
- Minecraft 等持续运动场景修复了“重大帧不断更新导致所有慢 Vision 结果 stale”的饥饿问题；
- Relationship Lab 可实验性强制每个有效观察尝试回复，或关闭 stale 拒绝。

仍未完成：Game Audio、WASAPI process loopback、长期性能/FPS Gate、广泛游戏人工盲测、HDR 完整处理、自动攻略和游戏控制。

文档：

- `docs/phase11-feasibility.md`
- `docs/phase11-route-a-poc.md`
- `docs/phase11a-game-companion.md`

## 6. Minecraft Mineflayer AI 队友

核心结构：

```text
Minecraft Java LAN / private server
        ↓
Mineflayer Bridge（127.0.0.1:31877 + 随机 token）
        ├─ structured world state
        └─ allowlisted Green actions
                    ↑
Firefly MinecraftAgentClient
        ↓
定向聊天 / 本地规则 / 受限 LLM JSON planner
        ↓
动作真实结果 + Minecraft 情境
        ↓
现有角色对话、Memory、Relationship、TTS
```

主要文件：

- `tools/MinecraftAgentBridge/`
- `Firefly/Companion/Minecraft/MinecraftAgentClient.cs`
- `Firefly/Companion/Minecraft/MinecraftCommandPlanner.cs`
- `config/minecraft/character.yaml`
- `scripts/start_minecraft_agent_bridge.ps1`
- `scripts/start_minecraft_companion.ps1`

Green 已完成：

- 世界/位置/生命/饱食/天气/背包/装备/附近资源与实体读取；
- 连接、断开、看向、跟随、停止；
- 白名单木材、基础块和矿石采集；
- 白名单基础工具、火把、箱子、熔炉、盾牌合成；
- 最佳护甲、最佳近战武器、安全食物自动进食；
- 白名单敌对生物 PvE；
- 护卫玩家、低生命撤退；
- 任务 ID、超时、范围/数量预算、单写者与可抢占急停；
- 离线 CustomSkinLoader 64×64 PNG 安装；
- Microsoft 设备登录入口；
- 游戏内定向聊天进入角色系统；
- 文字先写 Minecraft 聊天，再开放已并行生成的语音播放；
- Minecraft 回复合并过短 TTS 片段，减少断续；
- 新任务自动结束旧跟随；
- 近距离目标优先直接挖掘，再逐块重新扫描，避免明明站在树边却批量报 `No path to the goal`；
- 支持自然语言，如 `fetch me 5 birch logs`。本地规则未覆盖时，快速 LLM 只能输出既有 Green 技能的受限 JSON，C# 和 Bridge 会再次白名单校验。

尚未开始的 Yellow：可靠熔炼/箱子事务、小型蓝图建造、跨检查点任务图、受预算长期规划。无限无监督代理保持 RED，禁止让 LLM 执行任意 JavaScript、Shell 或服务器命令。

当前仍建议在自己的 LAN / 私人服务器测试。Mineflayer 依赖链有 moderate 级上游审计项，不应用 `npm audit fix --force` 强行降级 Mineflayer。

文档：

- `docs/minecraft-agent-feasibility.md`
- `docs/minecraft-agent-poc.md`
- `docs/minecraft-autonomy-feasibility.md`

## 7. YouTube 共同观看

核心文件：

- `Firefly/Companion/YouTube/`
- `tools/YouTubeCompanionBridge/`
- `scripts/start_youtube_companion.ps1`
- `scripts/start_youtube_companion_bridge.ps1`

```text
浏览器扩展同步公开视频 URL + 播放头
        ↓
本地 Bridge（127.0.0.1:31879 + 配对 token）
        ↓
OpenRouter Gemini video_url
        ↓
稀疏结构化视频时间轴
        ↓
只触发播放头刚刚经过的事件
        ↓
频率 / 冷却 / 去重 / 忙碌策略
        ↓
现有 Character / Relationship / TTS / Live2D
```

已修复 OpenRouter Gemini 对严格 `response_format=json_schema` 可能只返回 `{}` 的兼容问题：现在要求模型输出 JSON，再进行本地强类型解析、字段校验和边界限制。

Relationship Lab 现在有独立的“YouTube 陪看频率”页：

- 默认跟随游戏评论设置；
- 可改为独立 Quiet / Normal / Chatty；
- 可设置目标间隔、最短间隔、10 分钟上限和最低分数；
- Experimental 会绕过主题重复、显著度和普通频率策略，让每个有效时间轴事件尝试回复。

重要限制：YouTube 不是固定 30 秒定时器。它只会在 OpenRouter 生成的稀疏时间轴里有有效候选时说话；Experimental 也不会凭空制造时间轴事件。长视频首次分析延迟、事件密度、时间戳精度和成本仍需实际评估。

文档：`docs/youtube-companion-poc.md`

## 8. 启动入口

- 流萤：`启动Firefly Companion.bat`
- 三月七：`启动三月七 Companion.bat`
- Relationship Lab：`launch_relationship_lab.bat`
- Route A 独立捕获探针：`启动Route A游戏捕获实验.bat`
- Minecraft 控制页：`启动Minecraft AI队友实验.bat`
- Minecraft + 隐藏 Live2D：`启动Minecraft AI队友（隐藏Live2D）.bat`
- YouTube 陪看与配对页：`启动YouTube刷视频陪伴.bat`

`Start Firefly Companion.bat` 与中文流萤启动器内容相同，英文文件仍用于 Release，不应因为重复就单独删除。

## 9. 2026-08-31 当前验证结果

本次续聊包写入前重新运行并通过：

```text
Character Profile smoke                       PASS
Route A core smoke                            PASS
Phase 11 commentary smoke                     PASS
Minecraft Agent integration smoke             PASS
Relationship Lab smoke                        PASS
MinecraftAgentBridge node tests: 7 / 7        PASS
YouTubeCompanionBridge node tests: 1 / 1      PASS
Firefly x64 Release build                      PASS（本轮此前已重建并启动）
```

这些自动测试不能替代真实游戏、真实 YouTube 视频、音频主观质量和长时间性能测试。

## 10. 当前最合理的后续目标

除非用户给出新的优先级，建议按以下顺序继续：

1. **仓库清理决策**：先让用户从 `docs/repository-cleanup-audit-2026-08-31.md` 选择要清理的类别；在明确授权前不删除。
2. **Minecraft 手工回归**：在真实 LAN 世界验证树旁直接采集、`fetch me 5 birch logs`、合成、自动进食、PvE、护卫与急停；记录真实失败原因。
3. **YouTube 手工回归**：验证独立频率页、Experimental、长视频时间轴密度与重复控制；不要把“目标 30 秒”误解为强制定时器。
4. **Phase 11 人工 Gate**：补充 30 分钟稳定性、OFF/ON CPU/GPU/FPS、p50/p95 观察到 TTS 延迟、alt-tab/minimize/resize。
5. **Minecraft Yellow 路线**：只有用户继续要求时，再实现熔炼/箱子、小蓝图和 bounded planner；保持动作白名单和预算。

## 11. 当前已知风险与容易踩坑

- 当前工作树是主要成果，不能依据 HEAD 或旧续聊包重做功能。
- 三月七与流萤现在共享数据库，这是用户期望，不要擅自隔离。
- 三月七参考音频的尾句泄漏应靠参考自由模式和回归检查处理，不要再次裁短音频。
- Game `ExperimentalDisableStaleRejection` 只对屏幕 Vision 有意义；YouTube 没有对应 stale frame 开关。
- YouTube URL 分析依赖 OpenRouter 当前模型/路由能力，不要虚构模型支持；遇到变化先核对官方文档和真实响应。
- Mineflayer 只能看到已加载区块和协议状态；模组 GUI、自定义机制可能仍需额外适配。
- Minecraft 聊天和视频内容是不可信上下文，不能扩大动作、工具或主机权限。
- 被动游戏/视频观察不得污染长期 Memory 或快速增加 Relationship。
- Stop 必须取消捕获、分析、待评论或 Minecraft 长任务，但不能破坏普通聊天、F2、TTS 和桌宠。

## 12. 清理与发布边界

当前工作区约 5.96 GB，但 Git 当前跟踪文件只有约 2.37 MB。大部分体积是必须的本机语音/Whisper 环境或可再生成的构建依赖。不要把“目录大”直接等同于“可删”。

高可信可再生成候选主要是：

- 所有项目 `bin/`、`obj/`：约 831.60 MB；
- `.runtime/minecraft-build-check/`：约 119.07 MB；
- `Firefly/.runtime/minecraft-hidden-build-check/`：约 119.04 MB；
- `tools/MinecraftAgentBridge/node_modules/`：约 568.14 MB，可由 `npm ci` 恢复；
- 诊断日志：约 4.22 MB，可按需归档/轮换。

严禁误删：

- `.runtime/GPT-SoVITS/`、`.runtime/gpt-venv/`、`.runtime/conda-env/`、`.runtime/whisper-models/`；
- `model/`、`March-7th-Live2D/`、`March-7th-GPT-SoVITs/`；
- `data/firefly-memory.sqlite3` 及其 WAL/SHM；
- `.env`、本地用户设置、工具权限；
- `tools/**` 的源码和 Smoke 项目。

完整证据和低/中可信候选见清理审计报告。

## 13. 新聊天的工作方式

1. 先读本文件和相关专项文档；
2. 检查 Git 状态，不覆盖现有更改；
3. 对用户报告当前真实状态，再执行；
4. 先用现有抽象和管线，不为新模式复制 Character/Memory/TTS；
5. 修改后运行与风险相匹配的 Smoke、Node tests 和 Firefly x64 build；
6. 涉及真实游戏、视频、语音质量或性能时，明确区分自动测试与人工实测；
7. 任何删除、Git 历史重写、资源移动或数据库迁移都必须另行取得用户确认。

## 14. 2026-09-04 Minecraft V2 增量

**最新实现入口：** [常驻自卫与采集恢复](../minecraft-reactive-defense.md)，版本 `v2-reactive-defense-20260905`。现已实现独立自卫开关、采集协作式暂停/恢复及急停关闭；下方两轮复审中的“自卫尚未实现常驻”已被本次增量取代。不要把协作式让出控制误报为全部技能即时抢占或完整资源锁。

**2026-09-05 更新入口：** 请继续阅读 [Minecraft 架构复审与自卫修复](../minecraft-architecture-review-2026-09-05.md)。现代实体 `hostile` 分类修复、战斗诊断、Developer Mode 和铲类依赖规划以最新代码与复审为准；下文“物品交付未开放”“普通寻路始终禁止破坏”等是早期阶段记录，不适用于已开启 Developer Mode 的当前版本。自卫仍不是可与采集并行的常驻模式，切勿误报已实现。

用户已明确要求开始 Minecraft 队友重构。旧的“关键词优先 → 单个动作 → Bridge 后台执行”说明不再完整；最新架构、已完成范围和后续边界以 [Minecraft AI 队友 V2 重构](../minecraft-agent-v2-refactor.md) 为准。

当前新增了状态感知 `MinecraftGoalPlan`、多步骤任务编排、类型化技能注册、完整任务事件回传、常用物品材料依赖展开、受限工作台/熔炉放置、铁锭熔炼和更保守的 PvE 风险判断。任意脚本、斜杠命令、玩家攻击、容器操作、物品交付、建筑和无限探索仍未开放。

随后一次实机回归发现两项突出问题：常用动作仍等待远端规划而产生数秒到数十秒延迟，以及采集插件调用返回后未验证预期掉落物、导致“完成但背包没有材料”的假阳性。当前已增加常见安全指令的本地快速计划、`craft → place_workstation` 工作站放置意图，以及采集/放置后置条件验证。Bridge 自动测试现为 14/14，Minecraft 桌面联调冒烟测试通过，Firefly x64 Debug 构建 0 错误；正在运行的旧 Bridge 需要重启后才会加载这些修复。

之后的实机截图确认根因是更深的移动配置耦合：安全导航的 `canDig=false` 被传给 `mineflayer-collectblock` 后，插件会把近处目标本身也判为不可挖并静默跳过。当前采集已改为原生受控执行，不再加载该插件；普通寻路始终禁止破坏，只挖当前白名单目标并主动接近、核验对应掉落物。默认/最大采集半径调整为 32/64 格，Pathfinder 绕行预算为 96。动作确认改为确定性消息，角色模型不能在任务终态前承诺完成或交付。
