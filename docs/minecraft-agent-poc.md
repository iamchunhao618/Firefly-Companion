# Minecraft AI 队友 — Mineflayer 连接 PoC

日期：2026-08-30
状态：**GREEN SKILLS READY / WORLD STATE + COLLECTION + CRAFTING + SAFE PVE**

Minecraft 对话会额外加载 `config/minecraft/character.yaml` 作为游玩模式叠加配置。它让角色明确知道自己正在通过游戏实体和玩家共同游玩，但不会替换当前选择的流萤或三月七人格。TTS 可以在 LLM 流式输出时提前合成，但播放门会一直关闭；完整文字写入 Minecraft 聊天框后才允许播放。Minecraft 回合还会合并少于约 24 字的短片段，以减少一句回复触发多次独立语音推理造成的停顿。

## 当前范围

本 PoC 用 [Mineflayer](https://github.com/PrismarineJS/mineflayer) 创建一个真正进入 Minecraft Java Edition 的第二玩家，并用 [mineflayer-pathfinder](https://github.com/PrismarineJS/mineflayer-pathfinder) 完成受限跟随。

当前开放：

- 连接 / 断开；
- 查看位置、生命、饱食、维度、背包和附近玩家；
- 在游戏聊天中发送普通消息；
- 看向所选玩家；
- 跟随所选玩家；
- 立即停止；
- 将游戏内定向聊天送入现有 Character、Relationship、Memory、GPT-SoVITS 与 Live2D 管线；
- 把同一条角色回复写回 Minecraft 聊天；
- 为离线角色安装 CustomSkinLoader 本地 PNG 皮肤。
- 读取位置、生命、饱食、时间、天气、手持物品、背包、附近资源与实体；
- 默认在 32 格、最多扩大到 64 格，并以 32 个目标为数量上限采集白名单木材、基础方块与矿石；
- 使用已有材料合成白名单基础工具、火把、箱子、熔炉与盾牌；
- 自动穿戴最佳护甲、选择最佳近战武器；
- 安全食物白名单自动进食；
- 攻击最近的白名单敌对生物；
- 护卫所选玩家，低生命撤退；
- 所有长任务可被“立即停止”抢占。

当前明确不开放：

- 任意拆除容器、功能方块、玩家建筑，或使用管理员命令；
- 任意 JavaScript、Shell、文件或外部网络工具；
- 任意蓝图建造、熔炼/仓储事务或无限任务规划；
- 自动连接或扫描 Minecraft 窗口/服务器。

这些能力已经完成独立可行性审计，并不代表 Mineflayer 做不到。后续的受控自主技能路线见 [minecraft-autonomy-feasibility.md](minecraft-autonomy-feasibility.md)。

Bridge 故障仍与普通桌宠对话隔离；Minecraft 角色回复则主动复用现有 Firefly/March 7 Companion，避免出现第二套人格与记忆。

## 第一次实测

1. 启动 **Minecraft Java Edition** 并进入一个单人世界。
2. 按 `Esc`，选择“对局域网开放”，再点击“创造一个局域网世界”。
3. 游戏聊天框会显示一个端口，例如 `本地游戏已在端口 55916 上开启`。记下这个数字。
4. 双击根目录的 `启动Minecraft AI队友实验.bat`。
5. 控制页面中填写：
   - 服务器地址：`127.0.0.1`
   - 端口：刚才游戏显示的端口
   - 角色名：`March7_AI` 或 `Firefly_AI`
   - 登录方式：`本地局域网`
   - 游戏版本：先留空，让 Mineflayer 自动识别
6. 点击“进入世界”。
7. AI 角色出现后，在“附近玩家”中选择你的游戏名，依次测试“看向玩家”“跟随所选玩家”“立即停止”和聊天。
8. 保持流萤或三月七桌宠运行，在游戏聊天中发送 `@March7_AI 你好`。也可以使用 `三月七 你好`、`流萤 你好`，或者直接对 bot 发 whisper。
9. 明确发送“跟着我”“看向我”“停下”时，安全控制器会执行对应白名单动作，然后角色模型根据真实执行结果自然回复。
10. 测试结束后点击“断开”，再点击页面底部“关闭实验服务”。

### 游戏内 Green 技能命令

点名角色后可以使用：

- `三月七 附近有什么？`
- `三月七 背包里有什么？`
- `三月七 挖 4 个木头`
- `三月七 采集 6 个铁矿`
- `三月七 合成一个石镐`
- `三月七 整理装备`
- `三月七 自动进食`
- `三月七 攻击怪物`
- `三月七 保护我`
- `三月七 停下`

采集、合成和单次 PvE 会在后台启动，角色只能说“开始做了”，不能提前声称完成。最终结果显示在控制页实时记录中。“停下”绕过普通动作队列，直接取消寻路、采集和战斗。

新的采集、合成、整理装备、PvE 或护卫指令会自动结束此前的“跟随”状态，不再要求先额外发送一次“停下”。“木头”和常见矿石会匹配安全白名单中的同类变体，例如任意树种原木以及普通/深板岩铁矿；明确说“橡木”时仍只采集橡木。

游戏内消息不要求背诵固定句式。常见中英文表达先由本地规则识别，其他自然表达再由快速 LLM 转换成受限 JSON 意图。例如 `fetch me 5 birch logs` 会成为 `collect / birch_log / 5`。LLM 只能选择既有 Green 技能和资源白名单；最终动作仍由 C# 与 Bridge 两次验证，不能生成任意脚本、服务器命令或针对玩家的攻击。

采集器会优先直接挖掘角色当前伸手可及且确实属于目标类型的方块，每成功一块便重新扫描；只有目标超过触及距离才调用寻路。这样可以避免角色明明站在树干旁，却因为批量目标被树叶包围而整体报 `No path to the goal`。

桌宠右键菜单的“Minecraft AI 队友”可以打开控制页，也可以暂停“响应游戏内定向聊天”。普通公共聊天不会触发角色；必须点名或 whisper，避免多人世界里不停插话。

若只想运行 Minecraft 队友、不显示桌面 Live2D，可以使用任一入口：

- 桌宠右键 → “Minecraft AI 队友” → “启动并隐藏桌宠”；
- 根目录 `启动Minecraft AI队友（隐藏Live2D）.bat`。

后台模式仍保留 Character、Relationship、Memory、游戏聊天和 TTS。Live2D 渲染会暂停以减少 GPU 占用；点击系统托盘图标即可重新显示桌宠。

## 离线皮肤

Vanilla 离线服务器不会接受 Mineflayer 客户端自行声明的任意 skin texture。当前采用 [CustomSkinLoader](https://github.com/xfl03/MCCustomSkinLoader) 的客户端 LocalSkin：

1. 给你的 Minecraft 客户端安装与当前加载器兼容的 CustomSkinLoader 官方版本。
2. 在控制页“离线角色皮肤”选择 64×64 PNG。
3. 当前角色名必须和皮肤文件目标一致，例如 `March7_AI`。
4. 点击“为当前角色安装皮肤”。Bridge 会验证 PNG signature、chunk CRC、尺寸和 128 KB 上限，再复制到标准 `.minecraft/CustomSkinLoader/LocalSkin/skins/March7_AI.png`。
5. 断开并重新进入世界刷新。

LocalSkin 只影响装有该模组和文件的客户端。多人 LAN 中，其他真人玩家也想看到同一皮肤时，需要在各自客户端安装同样的模组与同名 PNG。控制页提供两个未重新打包的来源候选：

- 三月七：[Skindex / yuzenmc / Slim](https://www.minecraftskins.com/skin/21653486/march-7th-honkai--star-rail/)
- 流萤：[作者公开免费分享的 LittleSkin 页面](https://littleskin.cn/skinlib/show/584524)

若 Minecraft 使用非标准游戏目录，可在启动 Bridge 前设置 `MINECRAFT_CLIENT_DIRECTORY`；默认目录是 `%APPDATA%\.minecraft`。

## Microsoft 登录

如果目标服务器开启正版验证，本地模式会被拒绝。此时可以选择“Microsoft 正版账号”：

- 控制页会显示 Microsoft 设备登录网址与一次性代码；
- 登录令牌缓存在 `.runtime/minecraft-agent-bridge/profiles`，不会写入 Git；
- 如果你本人和 AI 同时在线，AI 通常需要另一个拥有 Java Edition 的账号；
- 首轮建议仍使用本地 LAN 世界，不要在公共服务器测试。

## 控制服务安全边界

- HTTP 服务只绑定 `127.0.0.1:31877`，不会监听局域网网卡；
- 每次启动生成随机 API token，控制页面之外的请求没有 token 会返回 `403`；
- token 和本机地址写入 `.runtime/minecraft-agent-bridge/control.json`，供当前桌宠进程读取；文件不会进入 Git，Bridge 停止时删除；
- 聊天最大 200 字符，并拒绝任何以 `/` 开头的服务器命令；
- 动作只接受连接层和 Green 技能层显式列出的结构化白名单；
- Pathfinder 设置 `canDig=false`，关闭 1×1 垫高、跑酷和脚手方块，并限制 64 格寻路搜索；
- 采集只允许资源白名单、1–32 个和 4–64 格；普通寻路不允许挖掘，只会显式破坏当前选中的白名单目标；
- PvE 目标必须是固定敌对生物白名单；永不主动选择玩家、村民、宠物、盔甲架或其他中立实体；
- 主动战斗生命阈值为 6，单次战斗 30 秒超时；护卫低生命时停止攻击并向被保护玩家撤退；
- 自动进食只使用无负面效果的安全食物白名单；
- 所有控制动作按单写者队列顺序执行；
- 断开和关闭服务都会清除路径目标与按键状态。
- Minecraft 服务器消息被标记为不可信上下文；只有定向玩家聊天作为正常用户互动进入现有 Memory/Relationship，普通环境事件和其他玩家闲聊不写长期记忆。

### 已知依赖审计结果

`npm audit --omit=dev` 当前报告 10 个 moderate 级问题（0 high / 0 critical）。`mineflayer-collectblock` 已因共享寻路配置和静默跳过目标的问题退出运行依赖，采集改用 Mineflayer 原生定点挖掘；剩余审计项仍集中在 Mineflayer 的认证依赖链：`minecraft-protocol → prismarine-auth/@azure/msal-node/yggdrasil → uuid`。项目代码没有直接调用公告中的相关 API，目前也没有不破坏兼容性的自动修复，因此仍建议只在可信的私人或局域网服务器中使用。

npm 建议的 `--force` 修复会把 Mineflayer 错误降级到不兼容的 `1.4.0`，因此本 PoC 没有强制改写上游依赖。首轮应只连接你自己的本地 LAN 世界；在上游发布兼容更新或 Microsoft 登录路径经过专门验证前，不建议把本服务用于不受信任的公共服务器。

## 文件结构

```text
tools/MinecraftAgentBridge/
  package.json
  package-lock.json
  src/
    server.js
    validation.js
    agent-controller.js
    green-skills.js
    task-protocol.js
    task-orchestrator.js
    skill-registry.js
    world-state.js
    skills/
    skin-manager.js
  public/
    index.html
  test/
    controller.test.js
    skin-manager.test.js

Firefly/Companion/Minecraft/
  MinecraftAgentClient.cs
  MinecraftCommandPlanner.cs

tools/MinecraftAgentIntegrationSmoke/

scripts/start_minecraft_agent_bridge.ps1
scripts/start_minecraft_companion.ps1
启动Minecraft AI队友实验.bat
启动Minecraft AI队友（隐藏Live2D）.bat
```

## 自动验证

自动测试覆盖：

- 地址、端口、角色名和认证方式校验；
- 服务器命令拒绝；
- 未授权动作拒绝；
- 安全移动参数；
- 跟随、看向、停止与断开；
- Microsoft 设备码只作为临时 UI 状态显示；
- 皮肤 PNG 格式、CRC、尺寸、路径与模组检测；
- HTTP 健康检查、页面加载和无 token API `403`；
- C# 桌宠对本地 control 文件的发现、定向聊天过滤、回复回写与跟随动作。
- V2 多步骤计划校验、顺序执行、取消以及结构化终态事件回传。
- 常用工具的材料依赖展开、相邻工作台/熔炉放置、铁锭熔炼和背包后置条件验证。

进入世界与基础控制已经由用户在真实 LAN 世界中验证。角色 LLM/TTS 回写与皮肤显示仍需要在更新后的桌宠和装有 CustomSkinLoader 的客户端中完成手工验证。

## 当前接入架构

```text
Minecraft structured state
        ↓
Minecraft Companion Coordinator
        ↓
现有 Character.yaml + Relationship + LLM
        ├─ 角色台词 → GPT-SoVITS / Live2D
        └─ GoalPlan → 白名单任务编排器 → 类型化技能 → Mineflayer Bridge
```

最终角色语言只由现有 Firefly/March 7 pipeline 生成。Bridge 不持有 LLM API Key，也不生成角色台词；它只提供结构化状态和白名单动作。

任务编排与事件协议的当前状态参见 [Minecraft AI 队友 V2 重构](minecraft-agent-v2-refactor.md)。
