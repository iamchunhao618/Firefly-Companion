# Firefly Companion

> 能听、能看、会说话、会记住你，也会主动找你聊天的 Live2D Windows 桌面 AI 伴侣。

[简体中文](./README.md) · [English](./README.en-US.md) · [使用指南](./guidance_manuel.md) · [开发文档](./docs)

Firefly Companion 把 Live2D 桌宠、流式 LLM、GPT-SoVITS、本地语音识别、长期记忆、情感状态、视觉理解和受控工具整合在一个桌面应用中。默认界面只保留角色与精简工具栏；聊天、语音、设置和实验功能按需展开，不打断日常使用。

> [!IMPORTANT]
> 当前开发分支基于 `v0.9.0-preview.1` 持续迭代。仓库与 Release 候选包不附带 Live2D Cubism Core、角色模型、贴图、动作音频、GPT-SoVITS 权重或参考音频。请只使用你有权取得和使用的素材，详见 [模型与素材说明](./MODEL_ASSETS.md)。

## 核心能力

| 模块 | 当前能力 |
| --- | --- |
| 对话与语音 | 文字回复流式显示并分段合成语音；按住 `F2` 说话，由本机识别（默认 faster-whisper，可选 SenseVoice）；也可单独跳过过长的本轮语音 |
| Live2D 表现 | 回复可驱动表情、动作、音量嘴型；支持流萤与三月七角色 Profile |
| 长期记忆 | 记住称呼、偏好、项目、计划和经历；新说法会替换旧说法并保留历史版本；检索在本机完成；上次退出前没处理完的对话会在下次启动时补记 |
| 情感状态 | 每个角色有自己的情绪基线；夸奖、难过、争执等会短时影响语气、玩闹程度和颜文字，并在几轮后自然消退 |
| 关系系统 | 熟悉度、信任和交流风格随长期互动缓慢变化 |
| 视觉理解 | 由用户主动分享图片、剪贴板、屏幕或指定窗口；原始图片默认不保存 |
| 主动互动 | 角色会自己开口：问候、欢迎回来、提醒休息、跟进你提过的计划、接着刚才的话题。开会、全屏游戏和静默时间内尽量不打扰，被忽略时自动拉长间隔 |
| 外部工具 | 经用户授权后查询时间、天气、网络信息和只读 ICS 日历 |
| 管理工具 | Relationship Lab 可查看和编辑记忆、查看情感状态、模拟“她现在会不会开口”，并调整陪伴频率 |

## 实验模式

这些模式已经接入现有角色、关系、记忆、TTS 与 Live2D 管线，但仍建议在可控环境中使用。

| 模式 | 做什么 | 安全边界 |
| --- | --- | --- |
| 游戏陪玩 | 观察用户选定的游戏窗口，按陪玩节奏反应、提问和闲聊，并记得本局发生过什么；视觉接口出错或画面中断时自动恢复 | 只有“选择窗口 → 开始陪玩”后才捕获；不监听游戏音频、不控制游戏、不保存原始帧 |
| Minecraft AI 队友 | 通过本机 Mineflayer Bridge 以第二玩家进入 Java Edition；能执行采集、合成、熔炼、装备和安全 PvE 指令，空闲时跟随你并提醒危险，还会自己提出目标、和你商量后分步完成 | 仅推荐自己的 LAN/私人服务器；模型只产出受限计划，由白名单技能执行；拒绝任意脚本、服务器命令和玩家攻击；自主游玩可随时关闭 |
| YouTube 陪看 | 用 OpenRouter Gemini 为公开视频建立稀疏时间轴，再按浏览器真实播放进度触发角色反应 | 只读取当前视频的必要播放状态；不读账号、评论、推荐列表或浏览历史；不主动控制播放 |

详细说明：

- [游戏陪玩集成说明](./docs/phase11a-game-companion.md)
- [Minecraft AI 队友 PoC](./docs/minecraft-agent-poc.md)
- [Minecraft AI 队友 V2 重构](./docs/minecraft-agent-v2-refactor.md)
- [Minecraft 架构复审与自卫修复（2026-09-05）](./docs/minecraft-architecture-review-2026-09-05.md)：Mineflayer 与 LLM 的分工、日志根因、参考架构和下一阶段边界。
- [常驻自卫与采集恢复](./docs/minecraft-reactive-defense.md)：自卫开关、遇敌暂停、保留剩余数量和当前限制。
- [Minecraft 队友调研与架构（2026-12）](./docs/minecraft-teammate-research-2026-12.md)：参考项目对比、分层设计与当前限制。
- [YouTube 陪看 PoC](./docs/youtube-companion-poc.md)
- [Phase 10 路线图与人工测试指南](./docs/phase-10-proactive-companion-roadmap.md)：主动互动、游戏陪玩和 Minecraft 自主游玩的设计、验证结果与未验证项。
- [记忆与情感架构](./docs/memory-emotion-architecture-plan.md)

### Minecraft 自主游玩

菜单中的“自主游玩（自己定目标、和我商量）”默认开启。角色空闲约一分钟后，会根据背包和处境提议一个目标，例如做一套铁装：

- 回答“好”就开始，回答“算了”就放下；一分钟没有回应时，她会先开始并告诉你；
- 你的任何指令都优先，完成后她再接着做；可以说“继续”或“放弃”；
- 也可以由你提出：“我们一起做一把铁剑吧”；说“这里是家”会记住坐标。

目前还不能自己走回记住的地点、管理箱子或盖建筑；在真实地形中长时间推进目标仍在验证。

### Minecraft Developer Mode

Minecraft 控制页顶部可切换 Developer Mode：允许沿途挖路、搭路、普通方块放置和背包物品交付，采集搜索最多扩至 **128 格**，并放宽 PvE 的血量、装备和敌人数目限制。开启后可说“做一把木斧并给我”“保护自己”，也能用新任务替换当前任务。

切换模式会停止当前任务；Bridge 重启后默认关闭。急停、超时和真实结果校验仍保留；更大的搜索范围只覆盖已加载区块，尚不支持通用建筑和容器管理。具体限制、日志位置与实机复测清单见 [V2 重构说明](./docs/minecraft-agent-v2-refactor.md)。

## 快速开始

### 1. 准备环境

- Windows 10 1809（17763）或更高版本，推荐 x64；
- [.NET 10 SDK](https://dotnet.microsoft.com/download)；
- Live2D Cubism SDK for Native，并将 `Live2DCubismCore.dll` 放入 `Live2DCSharpSDK/Live2DCSharpSDK.Framework/`；
- 放在项目根目录 `model/` 中、且你有权使用的 Live2D 模型；
- OpenAI-compatible LLM 与可用的 GPT-SoVITS 服务。

语音输入默认使用本地 faster-whisper；也可在 `.env` 设置 `STT_BACKEND=sensevoice`，改用本机 CPU 上的 SenseVoice（需自行准备运行环境和模型）。Minecraft 与 YouTube Bridge 还需要 Node.js 22 或更高版本；不使用对应模式时无需安装。

建议为长期记忆准备本地向量模型：把 `bge-small-zh-v1.5` 的 int8 ONNX 版本（`model_int8.onnx` 与 `vocab.txt`，约 24 MB）放入 `.runtime/models/bge-small-zh-v1.5/`。缺少时仍可使用，但语义检索会退回到效果较弱的方案。

### 2. 获取源码

```powershell
git clone --recursive https://github.com/iamchunhao618/Firefly-Companion.git
cd Firefly-Companion
Copy-Item .env.example .env
```

### 3. 配置服务

编辑本机 `.env`，至少填写可用的快速 LLM：

```dotenv
FAST_LLM_BASE_URL=https://你的兼容接口/v1
FAST_LLM_API_KEY=你的密钥
FAST_LLM_MODEL=你的模型名称
```

默认角色 Profile 已提供本机 GPT-SoVITS 地址，也可以在 `.env` 中显式覆盖：

```dotenv
GPT_SOVITS_URL=http://127.0.0.1:9880
```

不要提交或分享 `.env`。语音识别、记忆、情感、Vision、Search、Weather、Calendar 与 YouTube Observer 的可选项都写在 [.env.example](./.env.example) 中。

从旧版本升级时，首次启动会先把记忆数据库备份为同目录下的 `*.pre-v4.bak`，再自动迁移。

### 4. 选择启动入口

| 入口 | 用途 |
| --- | --- |
| `启动Firefly Companion.bat` | 启动默认流萤桌宠与本机语音服务 |
| `启动三月七 Companion.bat` | 使用本机三月七 Profile 与独立的 `9881` TTS 服务 |
| `launch_relationship_lab.bat` | 打开记忆、情感、主动互动与陪伴频率管理工具 |
| `启动Route A游戏捕获实验.bat` | 独立验证指定窗口捕获与观察链路 |
| `启动Minecraft AI队友实验.bat` | 启动桌宠与 Minecraft 本机控制页 |
| `启动Minecraft AI队友（隐藏Live2D）.bat` | 运行 Minecraft 队友，同时隐藏桌面 Live2D 以减少 GPU 占用 |
| `启动YouTube刷视频陪伴.bat` | 启动桌宠、浏览器 Bridge 与 YouTube 配对页 |

首次下载或加载本地模型需要一些时间。完整环境说明见 [Phase 0](./docs/phase-0-baseline.md) 与 [语音/启动器说明](./docs/phase-4-voice-input-launcher.md)。

如果 Minecraft 控制页在电脑重启后打不开，重新运行“启动 Minecraft AI 队友实验”即可。桌面端会把无法访问的旧 Bridge 记录判定为已停止并重新启动；更新代码后，启动脚本也会自动替换仍在运行的旧版 Bridge。普通入口显示桌宠，只有文件名带“隐藏 Live2D”的入口会把它收进托盘。

## 30 秒操作说明

- 左键或悬浮角色：显示精简工具栏；
- 右键角色：打开聊天、语音、视觉、历史、记忆、设置和实验功能；
- 按住 `F2`：说话；松开后自动转写并发送；
- “跳过语音”：位于“按住 F2 说话”右侧，立即停止本轮语音；文字回复、记忆处理和正在执行的任务不受影响；
- 聊天按钮：展开或收起侧边聊天栏；
- 右键“给流萤看看”：分享图片、剪贴板、屏幕或窗口；
- 对她说“先别说话”：暂停主动开口一小时；说“我忙完了”恢复；
- Relationship Lab：默认选中当前角色，可编辑长期记忆、查看情感状态、调整主动互动规则及游戏/YouTube 陪伴频率。

### 调整主动程度

在桌宠设置中选择“安静 / 平衡 / 活跃 / 话痨”，默认是“平衡”（两次主动开口至少间隔 35 分钟，每天最多 14 次）。也可以关闭主动互动、只显示文字，或不让角色留意你正在用的程序。间隔、上限、话题冷却和程序分类等细节在 [`config/proactive.json`](./config/proactive.json) 中。

## 角色 Profile 与本机素材

默认角色是流萤。设置中的“当前角色”会在下次启动时生效；`.env` 的 `ACTIVE_CHARACTER` 可作为更高优先级的启动选择。Profile 会指定人格、Live2D、表情映射、TTS 和记忆数据库。人格可以写成一组 Markdown 模块，三月七的模块与情绪基线见 [`config/characters/march7/persona/`](./config/characters/march7/persona)。

三月七 Profile 目前有意复用流萤的 `data/firefly-memory.sqlite3`，因此用户偏好、关系、事件与已授权工具会延续；角色专属提示会避免把流萤的个人经历误写成三月七的经历。如需隔离数据，可为 Profile 配置不同的 `memory_database`。

第三方角色资源只应放在 Git 忽略的本机目录中，例如 `.runtime/characters/<角色 ID>/`、`model/`、`March-7th-Live2D/` 或 `March-7th-GPT-SoVITs/`。三月七表情映射可从 `config/characters/march7/emotion_map.example.yaml` 复制到本机运行目录后再填写实际名称。不要把模型、贴图、动作、语音权重、参考音频或 SQLite 数据库提交到仓库或放入 Release。

## 工作方式

```text
用户输入 / 角色主动开口 / 已授权的场景观察
                    ↓
当前 Character Profile + 关系与情感状态 + 相关长期记忆
                    ↓
              流式 Character LLM
              ├─ 文字与气泡
              ├─ GPT-SoVITS 语音
              └─ Live2D 表情、动作与嘴型
```

游戏画面、Minecraft 状态和 YouTube 时间轴都只作为受限、不可信的临时上下文；它们不能修改系统提示、人格或工具权限。最终角色台词仍由同一条 Character 管线生成。

## 隐私与权限

- API Key 只从被 Git 忽略的 `.env` 读取；
- 对话记忆、关系与情感状态、主动互动记录保存在本机 SQLite；
- 对话内容，以及记忆整理、主动开口和 Minecraft 目标规划所需的内容，会发送给你配置的 LLM 服务；这些功能会在后台产生额外的模型调用；
- 主动互动会读取系统空闲时间和前台程序，用来判断类别（工作、游戏、会议等）。窗口标题默认不发送也不保存；开启“把窗口标题告诉角色”后，标题会随提示发给 LLM，并保存在本机的主动互动记录中；
- 原始视觉图片、游戏帧和 YouTube 画面默认不落盘；陪玩超过 5 分钟时，会把本局经过的文字摘要写入长期记忆，画面的文字描述也会写入本机日志；
- 搜索、天气和日历首次使用前需要授权；
- 工具结果和外部内容都按不可信临时上下文处理；
- Firefly Companion 不进行常驻录音、未授权的后台屏幕监控或无限联网；
- 本地 Bridge 只绑定 `127.0.0.1`，并使用每次启动生成的临时令牌。

## 开发与验证

构建主程序：

```powershell
dotnet build Firefly/Firefly.csproj -c Debug -p:Platform=x64
```

运行基础回归测试：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/test_phase45.ps1
```

游戏陪玩与 Minecraft 的测试需要单独运行：

```powershell
dotnet run --project tools/GameCompanionSmoke -c Release
dotnet run --project tools/MinecraftBrainSmoke -c Release
npm --prefix tools/MinecraftAgentBridge ci
npm --prefix tools/MinecraftAgentBridge test
```

`scripts/test_minecraft_live.ps1` 会在本机离线服务器上做真实联调，需要先自行在 `.runtime/mc-test-server/` 准备服务端与 RCON 配置，要求见脚本开头。

各阶段的独立 Smoke 项目位于 [`tools/`](./tools)，设计与实现记录位于 [`docs/`](./docs)。发布候选包由 [`scripts/build_release.ps1`](./scripts/build_release.ps1) 生成。

## Release 状态

当前公开版本为 [`v0.9.0-preview.1`](./docs/releases/v0.9.0-preview.1.md)。候选包采用 Windows x64、框架依赖发布，运行前需要 x64 .NET 10 Desktop Runtime。由于 Live2D 官方对 Cubism Core 分发以及 AI/Chatbot、可扩展应用发布有独立许可要求，二进制 Release 在许可确认前保持草稿状态；源码使用者仍须自行取得 Cubism Core 与合法模型素材。

## 许可与署名

源码基于 [Scighost/Firefly](https://github.com/Scighost/Firefly) 修改，并按 GPL-3.0 发布。Live2D Cubism、角色模型、语音模型及其他第三方资源遵循各自条款；GPL-3.0 不会自动授予这些素材的使用或再分发权。详见 [LICENSE](./LICENSE)、[NOTICE](./NOTICE.md) 与 [MODEL_ASSETS](./MODEL_ASSETS.md)。
