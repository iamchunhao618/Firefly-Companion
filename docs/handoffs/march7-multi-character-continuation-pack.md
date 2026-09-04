# 续聊包：三月七本地原型与多角色 Character Profile 系统

> **LEGACY / 已被替代：** 本文件记录的是 2026-08-25 尚未完成三月七接入时的计划。当前实现、架构和下一步请以 `docs/handoffs/aug31-current-project-continuation-pack.md` 为准；不要按本文件重新实现已经完成的功能。

> 更新时间：2026-08-25
> 工作区：`<repository-root>`
> GitHub：`https://github.com/iamchunhao618/Firefly-Companion`
> 当前产品名：Firefly Companion
> 当前版本：`v0.9.0-preview.1`

## 给新聊天的直接指令

请先完整阅读本文件，再检查当前工作区与 Git 状态，然后继续执行任务。不要仅根据文件名猜测架构，也不要重新实现已经完成的 Phase 1–9。

本轮目标分为两部分：

1. 使用用户指定的第一组三月七 Live2D 模型进行**仅限本机的技术测试**；
2. 在不破坏现有功能的前提下，把当前流萤专用配置逐步整理为可维护的多角色 Character Profile 系统。

用户当前没有打算公开发布三月七资源。任何第三方 Live2D、角色语音、GPT-SoVITS 权重和参考音频都不得提交到 Git、上传到 GitHub 或进入 Release。若发现本地资源缺失，应告诉用户去原作者页面自行取得，不要寻找镜像或替用户重新分发。

优先完成可验证的本地原型。不要一开始就实现运行中无缝热切换，也不要为了多角色重写 `CompanionSession`、Memory、Relationship、Event、Vision、Tools、Whisper 或 Live2D renderer。

---

## 1. 项目当前进度

Firefly Companion 已完成 Phase 1–9：

- WinUI 3 + Live2D Cubism 桌面宠物窗口；
- 流式 OpenAI-compatible LLM 对话；
- GPT-SoVITS 流式 TTS；
- RMS 音量嘴型同步与句间自然停顿；
- F2 按住说话与本机 faster-whisper；
- 长期记忆、语义召回、来源、置信度、版本链和修复工具；
- Relationship State；
- AI 表情与动作控制、`AvatarBehaviorCoordinator` 竞态防护；
- Vision 图片、剪贴板、屏幕和窗口输入；
- 低频主动 Event Engine；
- 时间、天气、GLM 搜索和只读 ICS Calendar Tool；
- 独立 Relationship / Memory / Event Lab；
- Desktop Pet UI、Chat Drawer、Speech Bubble、设置和右键菜单；
- 一键启动脚本与不包含受限资产的 Release 打包脚本。

最近一次完整验证结果：

- `dotnet build` 成功；
- `scripts/test_phase45.ps1` 的 Phase 1–9 联合回归通过；
- GitHub 仓库已公开，但 Release 仍是草稿；
- 公开仓库不包含 Cubism Core、角色模型、语音权重、参考音频、API Key 或用户数据库。

开始新工作前运行：

```powershell
git status --short
git log -1 --oneline
```

不要覆盖用户可能在新聊天开始前放入的本地模型文件。

---

## 2. 当前架构与关键入口

### 2.1 UI 与生命周期

- `Firefly/MainWindow.xaml`
  - 桌宠、Chat Drawer、上下文菜单、设置、Speech Bubble。
- `Firefly/MainWindow.xaml.cs`
  - 当前主要 composition root；
  - `InitializeCompanion()` 加载 Settings、LLM、TTS、Memory、Relationship、Avatar、Vision、Tools 和 Event；
  - 含多处硬编码的“流萤”显示文字；
  - `InitializeEventEngine()` 让 Event Store 使用同一个长期记忆 SQLite；
  - 目前也在这里加载主 Live2D 模型。
- `Firefly/Live2dWindow.xaml.cs`
  - 附加 Live2D 窗口；
  - 同样硬编码主模型目录和名称。
- `Firefly/UserSettings.cs`
  - 保存桌宠缩放、透明度、位置、F2、气泡、主动事件等用户 UI 设置；
  - 适合新增 `ActiveCharacterId`，但不要把角色人格写进这里。

### 2.2 Companion 核心

- `Firefly/Companion/CompanionSettings.cs`
  - 从环境变量和 `.env` 读取配置；
  - 当前已经能配置：`CHARACTER_CONFIG`、`EMOTION_MAP_CONFIG`、`LONG_TERM_MEMORY_DB`、TTS 参考音频等；
  - 适合在这里接入解析后的 Character Profile，但不要让所有调用方自行拼路径。
- `Firefly/Companion/CompanionSession.cs`
  - 对话总编排；
  - 启动时加载 Character System Prompt；
  - 每轮按 Character → Relationship → Memory → 临时 Vision/Tool Context 组织上下文；
  - 管理流式 LLM、分句、TTS、音频、长期记忆写入与 Avatar 行为；
  - 当前系统提示与主动事件提示中仍有少量“流萤”硬编码；
  - 不应为了多角色重写其核心流水线，只应向它注入解析好的角色身份与路径。

### 2.3 Avatar

- `Firefly/Companion/Avatar/EmotionMap.cs`
  - 读取轻量 `emotion_map.yaml`；
  - 语义情绪集合固定，但每个模型的 `expression_id`、`motion_ref` 可以不同。
- `Firefly/Companion/Avatar/AvatarController.cs`
- `Firefly/Companion/Avatar/AvatarBehaviorCoordinator.cs`
- `Firefly/Companion/Avatar/Live2dAvatarDriver.cs`
  - 这些是已经验证过的稳定管线，不要修改其时序模型。
- `config/emotion_map.yaml`
  - 只适配现有流萤模型；三月七必须建立独立映射。

### 2.4 Live2D renderer

- `Live2DCSharpSDK/`
  - Cubism renderer 与 WinUI bridge；保持不动。
- 当前硬编码：
  - `Firefly/Live2dWindow.xaml.cs` 使用 `model/FileReferences_Moc_0.model3.json`；
  - `Firefly/MainWindow.xaml.cs` 也使用相同目录和模型名；
  - `Firefly/Firefly.csproj` 将根目录 `model/**` 复制到输出。

多角色系统需要配置 `model_directory` 和 `model_name`，并把这两个值交给现有 `LoadModel(folder, name)`。不要改 `LoadModel` 或 Cubism 生命周期。

### 2.5 TTS

- `Firefly/Companion/GptSovitsClient.cs`
  - 通过 GPT-SoVITS HTTP API 合成并流式播放；
  - 已支持从 Settings 获取参考音频、参考文本和语言。
- `config/gpt_sovits_v2proplus.yaml`
  - `custom` 当前指向流萤 V2ProPlus 权重。
- `scripts/start_gpt_sovits.ps1`
  - 当前强制检查流萤权重文件名；
  - 多角色时应由 Profile 或角色专属 YAML 提供所需权重路径，不能继续硬编码。
- `scripts/start_companion.ps1`
  - 一键启动 GPT-SoVITS、Whisper 和 WinUI 应用。

### 2.6 数据

当前 `LONG_TERM_MEMORY_DB` 指向一个 SQLite，以下数据共用该文件：

- 长期记忆；
- Relationship State；
- Event Engine。

第一版多角色不要立即修改这些表的核心 schema。最安全的做法是每个角色使用独立数据库：

```text
data/characters/firefly.sqlite3
data/characters/march7.sqlite3
```

这样可以防止三月七继承流萤的关系状态、主动事件和角色相关记忆。未来如需“跨角色共享用户事实”，再设计 Global User Memory，不要在本阶段混做。

以下内容可以保持全局共享：

- `config/user-settings.json` 中通用桌宠 UI 设置；
- `config/tool_permissions.json` 工具授权；
- LLM、Vision、Whisper 和外部工具服务配置。

---

## 3. 已确认的三月七资源

### 3.1 用户指定的第一组 Live2D

来源：

- Bilibili：`https://www.bilibili.com/video/BV1Pu41187JT/`
- 发布者：造神 Project；合作方：天才设计学家 / Design Genius Studio。
- 原发布页提供百度网盘领取方式。

原作者页面写明：

- 禁止直播盈利；
- 禁止二次配布；
- 禁止在非 Bilibili 平台使用；
- 使用需符合《崩坏：星穹铁道》官方二创规则。

用户当前仅要求先做本机技术测试，并明确没有打算把它放入公开 Release。新聊天应严格做到：

- 不提交模型文件；
- 不复制到可发布的 `artifacts/release`；
- 不上传截图、演示视频或模型派生资源到 GitHub；
- 不把“本地可以运行”描述为“已经取得公开使用许可”；
- 超出本机测试前，建议用户向模型作者取得桌面 AI Companion 使用许可。

推荐让用户自行把模型解压到被 Git 忽略的目录，例如：

```text
.runtime/characters/march7/avatar/
```

如果用户已经放在根目录 `model/`，先只读检查，不要移动或删除；根目录 `model/*` 当前也被 Git 忽略。

第一步应清点：

- `*.model3.json`；
- `*.moc3`；
- textures；
- expressions；
- motions；
- physics / pose；
- 模型参数名称；
- Cubism 版本；
- 是否有 VTube Studio 专用配置但缺少标准 Cubism 引用。

不要假设模型名为 `FileReferences_Moc_0`。从实际 `model3.json` 推导 `model_name`。

### 3.2 GPT-SoVITS V1 候选

Hugging Face：

- 仓库：`https://huggingface.co/baicai1145/GPT-SoVITS-STAR`
- 文件：`三月七.zip`
- 大小：221,991,384 字节；
- SHA-256：`88a4208aa3359119ae40463edabdb6f9936b2180887f20b8e63924df832d43df`。

已实际检查 ZIP 内容：

```text
三月七-e10.ckpt                 155,087,677 bytes
三月七_e15_s4875.pth            84,932,551 bytes
参考音频/说话-名字是我自己取的……wav  564,394 bytes
训练日志.log                     14,649 bytes
```

训练日志显示：

- 训练时间：2024-03-09；
- SoVITS 底模：`s2G488k.pth` / `s2D488k.pth`；
- 属于 GPT-SoVITS V1 系列；
- 当前项目的 YAML 仍保留 `v1` 配置，因此技术上可接入。

授权注意：模型页标记 MIT，但仓库同时存在“严禁商用”声明，训练数据又来自游戏角色语音。按更严格边界处理：仅限本机研究，不进入仓库或 Release。

核验下载目前位于：

```text
%TEMP%\FireflyCompanion-March7-ResourceProbe\march7-gpt-sovits.zip
```

如果该文件仍存在，可以复用以避免重复下载；删除前必须确认绝对路径位于上述 Temp 子目录。

### 3.3 GPT-SoVITS V3 / LoRA 候选

- Bilibili：`https://www.bilibili.com/video/BV1smwQeSEpU/`
- 2025-02-17 发布 v3；
- 2025-03-07 更新使用更多素材的 LoRA；
- 作者称约 6 GB 显存即可运行。

这套权重可能比旧 V1 更适合最终三月七 Profile，但不是当前第一优先级。先完成 Live2D 加载，再单独比较：

- 音色相似度；
- 情感自然度；
- 长句稳定性；
- 句尾完整性；
- 首包延迟；
- 流式 API 兼容；
- V3 LoRA 是否要求额外 `peft` 依赖。

页面没有给出足够清晰的再分发授权，因此同样只做本地测试。

---

## 4. 推荐的多角色设计

### 4.1 第一版目标：冷切换

第一版“正式多角色”定义为：

- 设置或配置中选择角色；
- 应用启动时加载对应人格、Live2D、表情映射、TTS 与数据库；
- 修改角色后重启应用生效；
- 流萤行为保持完全兼容；
- 不要求一次运行中无缝卸载并重建全部服务。

冷切换足以形成可靠的 Character Profile 系统，工作量明显低于热切换。

### 4.2 推荐目录

公开、可提交的配置：

```text
config/
  characters/
    firefly/
      profile.yaml
      character.yaml
      emotion_map.yaml
    march7/
      profile.yaml
      character.yaml
      emotion_map.example.yaml
```

本地、不可提交的资源：

```text
.runtime/
  characters/
    firefly/
      avatar/
      voice/
    march7/
      avatar/
      voice/
```

不要在公开 `profile.yaml` 中写用户电脑绝对路径。路径应相对项目根目录解析，并允许 `.env` 覆盖。

### 4.3 建议模型

新增轻量数据模型，例如：

```csharp
internal sealed record CharacterProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string CharacterConfigPath { get; init; }
    public required string AvatarDirectory { get; init; }
    public required string AvatarModelName { get; init; }
    public required string EmotionMapPath { get; init; }
    public required string MemoryDatabasePath { get; init; }
    public required string GptSovitsConfigPath { get; init; }
    public required string GptSovitsRefAudio { get; init; }
    public required string GptSovitsPromptText { get; init; }
    public required string GptSovitsPromptLang { get; init; }
}
```

可以增加 `CharacterProfileLoader` / `CharacterProfileRegistry`，但保持范围小：

```text
Firefly/Companion/Characters/
  CharacterProfile.cs
  CharacterProfileLoader.cs
  CharacterProfileRegistry.cs
```

配置优先级建议：

```text
环境变量显式覆盖
        ↓
Active Character Profile
        ↓
现有默认值
```

这样老用户现有 `.env` 仍然可以启动，不能强制迁移。

### 4.4 角色选择保存

建议：

- `.env` 支持 `ACTIVE_CHARACTER=firefly`；
- `UserSettings` 增加 `ActiveCharacterId`；
- 环境变量优先于 UI 设置；
- 缺失或非法 ID 自动回退 `firefly`；
- UI 第一版可以只在 Settings 中提供下拉框，并提示“重启后生效”。

不要把窗口缩放、透明度等 UI 设置放进 Character Profile。也不要把角色人格放进 `user-settings.json`。

### 4.5 动态 UI 文案

逐步替换硬编码：

- `流萤` → `profile.DisplayName`；
- `和流萤对话` → `和 {DisplayName} 对话`；
- `给流萤看看` → `给 {DisplayName} 看看`；
- `流萤正在说话` → `{DisplayName} 正在说话`；
- 主动事件 Prompt 使用 profile identity，不再在 `EventComposer` 写死名字。

不要把 C# namespace `Firefly.*`、程序集名 `FireflyCompanion` 或产品品牌一起重命名。产品仍叫 Firefly Companion；变化的是当前加载的角色。

### 4.6 数据隔离

第一版每角色独立 SQLite，避免 schema 迁移：

```text
firefly  -> data/characters/firefly.sqlite3
march7   -> data/characters/march7.sqlite3
```

Relationship、Event 和 Memory 会自然随 `LongTermMemoryDatabasePath` 一起隔离。

Relationship Lab 后续需要：

- 允许选择角色数据库；或
- 接受 `--character march7` / `--database <path>`；
- 明确显示当前正在编辑哪个角色。

在此之前，不要让 Lab 默认打开错误角色的数据库。

### 4.7 后续热切换

只有冷切换稳定后再考虑运行中热切换。热切换至少需要严格按顺序处理：

1. 阻止新对话；
2. 取消正在生成的 LLM/TTS；
3. 停止音频播放和嘴型；
4. 暂停 Event Engine；
5. Dispose 当前 `CompanionSession`、Memory/Relationship Store 和 Avatar Coordinator；
6. 安全卸载当前 Live2D；
7. 切换 GPT-SoVITS 权重或服务；
8. 加载新 Live2D 与 Emotion Map；
9. 创建新 Session、Tools、Vision、Event；
10. 更新 UI 并恢复输入。

任何旧角色异步回调都必须通过 generation/session ID 隔离，不能作用到新角色。这里与 Phase 4.5 的 stale-work 防护原则相同。

---

## 5. 推荐实施顺序

### Stage A：三月七 Live2D 本地加载探针

1. 找到用户放入的模型目录；
2. 只读解析 `model3.json`；
3. 输出模型名、贴图、expression、motion 和参数清单；
4. 暂时让主窗口从配置路径加载它；
5. 验证透明背景、缩放、拖动、嘴型参数和 10 分钟稳定性；
6. 不接 LLM/TTS 也可以先完成渲染验收。

如果模型无法加载：

- 先判断缺文件、Cubism 版本还是路径问题；
- 不要修改 renderer 来迁就一个不完整模型；
- 不要覆写用户原模型文件。

### Stage B：Character Profile 最小骨架

1. 增加 Profile model / loader；
2. 把流萤现有配置迁入默认 Profile，但保留旧路径 fallback；
3. Live2D 加载改为 profile 路径；
4. Emotion Map 改为 profile 路径；
5. UI 名称来自 profile；
6. 为三月七增加本地 profile；
7. 冷切换回归。

### Stage C：TTS Profile

1. 移除 `start_gpt_sovits.ps1` 的流萤文件名硬编码；
2. 为每个角色提供独立 GPT-SoVITS YAML；
3. 三月七先测试 V1，再测试 v3/LoRA；
4. 参考音频、文本和语言进入 profile；
5. 保持 HTTP 协议与 `GptSovitsClient` 行为兼容。

### Stage D：数据与工具

1. 切换到每角色 SQLite；
2. Lab 显示并选择角色；
3. Event、Relationship 和 Memory 隔离回归；
4. Vision、Search、Weather、Calendar 和 Whisper 保持全局服务，不复制实现。

### Stage E：可选热切换

只有用户确认需要“应用不重启直接换人”时再做。

---

## 6. 三月七人格要求

新建三月七 `character.yaml` 时，应像现有流萤配置一样包含完整角色事实，而不仅是“活泼可爱”：

- 星穹列车成员；
- 被发现时封存在六相冰中，过去和真实姓名不明；
- 以被列车发现的日期“三月七”作为名字；
- 喜欢摄影，重视记录与当下经历；
- 表面活泼直接、富有行动力，也会吐槽和闹小脾气；
- 对遗失过去既好奇也不安，但不能让失忆成为每句话的主题；
- 与丹恒、姬子、瓦尔特、帕姆和开拓者的原作关系不能自动投射给当前用户；
- 保持独立人格，不通过系统强制发展恋爱关系；
- 不虚构与用户共同经历；
- 不声称真实意识或真实依赖。

需要检查当前版本剧情资料，避免使用过时设定；涉及最新剧情时先查官方或可靠一手来源。

---

## 7. 验收标准

### 流萤回归

- 默认仍加载流萤；
- 原 `.env` 不修改也能启动；
- Text、TTS、Lip Sync、F2、Memory、Relationship、Event、Vision、Tools 全部通过；
- 原有用户数据库不丢失、不迁移错位。

### 三月七本地原型

- 只通过本地 Profile 找到模型；
- 模型、贴图、physics、expression、motion 正常；
- 透明桌宠缩放 35%、50%、100% 正常；
- 嘴型参数可以驱动；
- 三月七人格进入 System Prompt；
- UI 正确显示“三月七”；
- 使用独立 SQLite；
- TTS 使用三月七权重和匹配参考音频；
- 连续对话 20 轮不串入流萤人格或关系状态。

### 安全与发布边界

运行以下检查，确认没有第三方资源进入 Git：

```powershell
git status --short
git ls-files model .runtime
git diff --check
powershell -ExecutionPolicy Bypass -File scripts/test_phase45.ps1
```

任何以下文件都不能提交：

```text
*.moc3
角色 textures
角色 motions / expressions（除非明确获授权）
*.ckpt
*.pth
参考音频
游戏语音数据集
用户 SQLite
.env
```

---

## 8. 工作量判断

- 仅三月七 Live2D 本地显示探针：约 2–4 小时；
- 三月七完整本地原型：约 0.5–1.5 个开发日，取决于模型参数和 TTS 版本；
- 可维护的启动时多角色冷切换：约 1–3 个开发日；
- 运行中热切换、完整 Lab 支持和压力回归：再增加约 1–2 个开发日。

之前的 3–5 天估算对应“可维护的完整系统”，不是简单更换一个角色文件所需时间。

---

## 9. 本阶段禁止事项

- 不向公开 GitHub 提交三月七 Live2D 或语音权重；
- 不把第三方资源加入 Release；
- 不修改 Cubism renderer 核心；
- 不破坏 `AvatarBehaviorCoordinator`；
- 不重写 `CompanionSession` 管线；
- 不让三月七复用流萤 Relationship / Event 状态；
- 不把多角色 UI 设置混入 `character.yaml`；
- 不因为测试方便而把绝对用户路径写入公开配置；
- 不在没有用户明确要求时实现运行中热切换；
- 不把该项目描述为 HoYoverse、miHoYo 或配音演员官方授权产品。

---

## 10. 新聊天应从这里开始

1. 汇报 `git status`，确认没有覆盖现有工作；
2. 查找用户是否已经放入三月七模型；
3. 如果存在，解析并报告模型清单与兼容性；
4. 先做 Stage A Live2D 本地加载探针；
5. 探针成功后，再按 Stage B 实现 Character Profile 冷切换；
6. 每完成一阶段都运行与风险相匹配的测试；
7. 任何第三方模型和权重保持 Git ignored；
8. 最终向用户报告修改文件、角色数据隔离方式、测试结果和仍需授权的边界。
