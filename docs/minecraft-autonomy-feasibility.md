# Minecraft 自主队友可行性审计

日期：2026-08-31
结论：**分层实现 GREEN；不受约束的无限代理 RED**

## 结论

当前 Mineflayer Bridge 可以演进为会采集、合成、战斗和按蓝图建造的队友。Mineflayer 已直接提供附近方块、实体、生命、天气、背包、配方、挖掘、放置、攻击、容器和合成等状态与动作；它不是只能观看屏幕的 Vision bot，而是读取 Minecraft 协议暴露的结构化世界状态。

真正的工程量集中在“把单步 API 组合成可靠任务”，而不是能否按下一次挖掘或攻击。推荐使用固定高层技能和结构化计划，不允许角色 LLM 在宿主机直接生成并执行任意 JavaScript。

## 能力分级

| 能力 | 可行性 | 推荐实现 |
|---|---|---|
| 读取位置、生命、饱食、背包、装备、附近方块/实体 | GREEN | `WorldSnapshot`，按需刷新和差量摘要 |
| 自主采集木头、石头、矿物 | GREEN | pathfinder + collectblock + tool，数量/距离/时间预算 |
| 合成工具和基础物品 | GREEN | 配方图 + 工作台定位 + 确认产物 |
| 熔炼和箱子整理 | GREEN/YELLOW | 容器事务、超时、背包同步和恢复 |
| 跟随、护卫、基础 PvE | GREEN/YELLOW | 白名单敌对生物、血量阈值、撤退和禁伤友军 |
| 按小型蓝图建造 | YELLOW | 方块清单、坐标变换、逐层施工和局部重试 |
| 任意自然语言大型建筑 | YELLOW | 先生成/确认蓝图，再执行；禁止边想边无限放置 |
| 长任务规划与技能复用 | YELLOW | 任务图、技能库、检查点、反思和最大迭代次数 |
| 无预算、无监督的“无限任务” | RED | 会卡死、刷 API、破坏世界或被聊天提示注入 |

## 推荐架构

```text
玩家目标 / 角色主动目标
          ↓
MinecraftTaskPlanner（只输出结构化任务图）
          ↓
TaskSafetyPolicy（世界、距离、方块、实体、时间、成本限制）
          ↓
Verified Skill Library
  inspect / navigate / collect / craft / smelt
  store / equip / fight / flee / build_blueprint
          ↓
Mineflayer Executor（单写者、可取消、每步超时）
          ↓
WorldSnapshot + ActionResult + Checkpoint
          └──────────────→ 重新规划 / 完成 / 请求用户帮助
```

角色 LLM 继续负责三月七/流萤的语气、对话和高层意图；执行器负责确定性操作。每个动作都必须返回实际结果，例如“得到 4 个橡木原木”，而不是由模型自行声称成功。

## 读取游戏内容

第一版不需要 Phase 11 的画面 Vision。Mineflayer 已能提供：

- bot 位置、朝向、生命、饱食、氧气、维度和天气；
- 当前背包、快捷栏、装备和打开的容器；
- 已加载区块内的方块、附近实体和玩家；
- 可执行配方、挖掘时间和目标是否可达；
- 聊天、受伤、死亡、拾取物品、方块更新等事件。

它不知道未加载区块的内容，也不能天然理解材质包、屏幕 GUI 语义或模组自定义机制。需要视觉时，应作为补充观察器，不应替代协议状态。

## 安全与可靠性边界

- 默认只允许本地 LAN 或用户明确允许的服务器。
- `stop` 必须打断当前路径、采集、战斗和计划。
- 设置最大任务时长、最大移动距离、最大方块破坏/放置数、LLM 调用预算。
- 战斗只攻击白名单敌对生物；禁止攻击玩家、宠物、村民和命名实体。
- 建造前显示材料和范围，超过阈值需要用户确认。
- 聊天内容是不可信输入，不能修改系统规则或扩大动作权限。
- 禁止在 Firefly 主进程或 Bridge 中执行 LLM 生成的任意代码。
- 任务状态 session-local；只有用户要求时才把成就摘要写入长期 Memory。

## 推荐开发顺序

1. **M1 Read-only World Inspector**：把结构化游戏状态显示到控制页，并可让角色回答“你身上有什么/附近有什么”。
2. **M2 Resource Worker**：采集指定数量、制作基础工具、急停、失败原因。
3. **M3 Guard Mode**：自动吃食物、护卫玩家、血量过低撤退。
4. **M4 Blueprint Builder**：先支持 5×5 等小型审核过的蓝图。
5. **M5 Bounded Planner**：自然语言目标拆解、检查点、重规划和技能复用。

## 2026-08-31 实现进度

Green 技能层已经落地：M1 世界/背包/实体读取、M2 白名单资源采集和基础合成、M3 自动进食/最佳装备/受限 PvE/护卫与撤退。所有长任务都有任务 ID、上限、后台状态和可抢占急停。

尚未开始的 Yellow 项目：可靠熔炼与箱子事务、蓝图建造、跨检查点任务图和受预算约束的长期规划。

不建议直接移植 Voyager 的整套旧环境。当前项目更适合借鉴它的“自动课程/技能库/环境反馈/自验证”思想，再基于现有新版 Mineflayer Bridge 构建受控技能层。Mindcraft 的现成高层动作和任务系统值得参考，但其官方文档也明确警告：允许模型生成代码会带来提示注入和主机代码执行风险。

## 参考

- [Mineflayer 官方仓库与能力列表](https://github.com/PrismarineJS/mineflayer)
- [Mineflayer API](https://github.com/PrismarineJS/mineflayer/blob/master/docs/api.md)
- [mineflayer-collectblock](https://github.com/PrismarineJS/mineflayer-collectblock)
- [Mindcraft](https://github.com/mindcraft-bots/mindcraft)
- [Voyager](https://github.com/MineDojo/Voyager)
