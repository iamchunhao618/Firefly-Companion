# Minecraft 角色入场 / AI 操作可行性调查

日期：2026-08-30
状态：**FEASIBILITY REVIEW / ISOLATED MINEFLAYER POC ADDED**

> 后续状态：Java LAN 的隔离 Mineflayer 连接原型已经实现。使用方式与安全边界参见 `docs/minecraft-agent-poc.md`。

## 结论

| 目标 | 结论 | 推荐实现 |
|---|---|---|
| 让流萤或三月七作为第二个玩家加入 Java 版局域网/私人服务器 | **GREEN** | Mineflayer 独立 bot + 本地受限桥接服务 |
| 让 AI 接管用户正在操作的 Java 版角色 | **YELLOW** | Fabric/Forge/NeoForge 模组 + Baritone API |
| 基岩版角色入场 | **YELLOW** | `bedrock-protocol` 可连接，但缺少 Mineflayer 同等级的成熟高层行为层，需要单独验证 |
| 只看屏幕并模拟键鼠操控 | **RED（不推荐作为主路线）** | 仅可做实验；状态不可见、焦点敏感、动作可靠性低 |

以当前 Firefly Desktop Companion 架构，做出一个能进 Minecraft、跟随用户、聊天并执行有限安全任务的角色是可行的。第一版应面向 **Minecraft Java Edition 的本地世界开放到局域网，或用户自己的私人服务器**。

用户之前看到的项目很可能是以下两者之一：

- [Mindcraft](https://github.com/mindcraft-bots/mindcraft)：LLM + Mineflayer，机器人会以真实玩家实体进入 Java 版 Minecraft。
- [Voyager](https://github.com/MineDojo/Voyager)：研究型 Minecraft LLM agent，具有自动课程、技能库和迭代生成代码等机制。

## 为什么推荐 Mineflayer 路线

[Mineflayer](https://github.com/PrismarineJS/mineflayer) 是 JavaScript 的 Minecraft Java Edition 高层 bot API。它能直接获得并操作：

- 玩家、实体、方块与世界状态；
- 移动、寻路、攻击、挖掘、放置；
- 血量、天气、背包、装备、合成与容器；
- 聊天和动作结果。

这意味着控制 Minecraft 时不必依赖 Phase 11 Vision 去猜“屏幕上发生了什么”。Vision 仍可保留为共同观看体验；但游戏操作应优先使用协议提供的结构化事实，可靠性、延迟与成本都会更好。

[Mindcraft](https://github.com/mindcraft-bots/mindcraft) 已经证明“LLM 通过 Mineflayer 进入游戏”这条路线成立。它当前明确面向 Java Edition，并说明在线服务器需要官方 Microsoft/Minecraft 账号；如果用户本人也要同时进入，通常还需要另一个账号给 bot 使用。

## 不建议直接把 Mindcraft 整套塞进主程序

Mindcraft 很适合参考，但不适合原样接管现有角色系统：

1. 它有自己的 prompt、profile、模型与 agent 循环，会与现有 `Character.yaml + Memory + Relationship + CompanionSession` 重复。
2. 官方 README 明确警告其可选的“让 LLM 写并执行代码”能力即使有沙箱仍可能被 prompt injection 攻击，并建议不要在公共服务器开启。
3. 当前项目已经有单写者、stale rejection、TTS 与 Live2D 生命周期；直接并入另一套 agent loop 容易重新引入并发和人格分裂问题。

因此推荐借鉴 Mindcraft 的能力边界，底层直接使用 Mineflayer，并由现有 Companion 管理人格与对话。

## 推荐架构

```text
Minecraft Java / private server
              │
              ▼
     Mineflayer bot process
              │
       structured state/events
              │
              ▼
 MinecraftAgentBridge (localhost only)
              │
       allowlisted actions only
              │
              ▼
 Existing CompanionSession
 + Character.yaml
 + Memory / Relationship
 + Existing Character LLM
              │
       ┌──────┴────────┐
       ▼               ▼
 game action       character speech
                       │
                  GPT-SoVITS
                       │
                 Live2D / bubble
```

Node 侧的桥接进程只监听本机，并提供固定的结构化命令。第一版建议仅允许：

- `connect` / `disconnect` / `stop`
- `get_state`
- `say`
- `follow_player`
- `look_at`
- `goto`
- `collect`（限制数量和距离）
- `equip`

首版不允许：任意 JavaScript、Shell、文件读写、外部网络、无限建造、主动攻击玩家或任意管理员命令。

## 与 Baritone 路线的区别

[Baritone](https://github.com/cabaletta/baritone) 是成熟的 Java 版寻路系统，提供公开 API，适合通过 Fabric/Forge/NeoForge 模组控制一个真正的游戏客户端。它更符合“AI 接管我的角色”，但需要处理具体 Minecraft 版本、模组加载器、客户端生命周期和输入权争用。

因此：

- 想要“她作为队友进来陪我”：选 Mineflayer。
- 想要“我松手后她操作我的号”：选 Baritone 模组桥接。
- 两者都不应依赖纯屏幕键鼠代理作为主控制层。

## Java、基岩版与账号边界

- Mineflayer 与 Mindcraft 的主路线是 **Java Edition**。
- 私人本地测试可先使用“单人世界 → 对局域网开放”，无需先搭完整服务器。
- 正版在线服务器/Realms 的 bot 身份需要 Microsoft/Minecraft 认证；用户与 bot 同时在线通常需要两个账号。
- [bedrock-protocol](https://github.com/PrismarineJS/bedrock-protocol) 支持基岩版协议、认证和加密，但它是较底层的协议库，不等于已经拥有 Mineflayer 的完整高层行为能力。基岩版应该作为独立后续 PoC，不能承诺与 Java 版同等工期。
- 第三方公共服务器可能禁止自动化或有自己的反作弊规则。首版默认仅允许本地/私人服务器；是否可在某个公共服务器使用必须遵守该服务器规则和 [Minecraft EULA](https://www.minecraft.net/en-us/eula)。

## 安全与产品边界

建议至少提供四级权限：

1. **只观察**：读取状态，不行动。
2. **聊天与跟随**：说话、看向用户、跟随、停止。
3. **安全任务**：采集少量资源、移动、装备、简单合成。
4. **自主行动（实验）**：更长任务链；仍不能执行任意代码。

所有等级都必须具备：

- 一键急停与断开；
- 单写者动作队列；
- 每个动作的超时、距离和数量限制；
- 玩家说话/角色说话/游戏动作之间的优先级；
- 清晰的失败回报，不无限重试；
- 默认不攻击其他玩家、不破坏非目标建筑、不使用管理员权限。

## 建议 PoC 顺序

### Minecraft 0 — 连接验证

- Java 本地世界开放到局域网；
- bot 以角色名进入；
- 读取玩家、位置、血量和聊天；
- 支持聊天、跟随、停止；
- 急停后立即断线。

### Minecraft 1 — 安全动作层

- 加入固定 schema 的工具调用；
- 单写者队列与动作超时；
- 测试 `goto`、少量 `collect`、`equip`；
- 不开放任意代码生成。

### Minecraft 2 — 角色系统接入

- 最终语言仍由现有 Character pipeline 生成；
- Relationship 影响语气和主动性，不直接放宽游戏权限；
- 游戏动作结果进入 session-local timeline；
- TTS、Live2D 与桌面气泡继续使用现有系统。

### Minecraft 3 — 长任务与记忆

- 只保存经过总结的重要共同经历；
- 引入可取消的多步骤计划；
- 再评估建造、战斗和多人协作。

## 最大风险

1. Minecraft 版本更新导致协议、物品或行为插件暂时不兼容。
2. 在线认证与第二账号的使用门槛。
3. LLM 误操作、长任务失控，以及服务器聊天中的 prompt injection。
4. 让另一套 agent 自己写代码会把风险从“游戏误操作”扩大到“本机代码执行”。
5. 同时把 Phase 11 Vision、角色对话和游戏行动交给多个并发 writer，可能产生竞态；必须统一经过 coordinator。

## 最终建议

**值得继续。** 推荐下一步做一个完全隔离的 `MinecraftAgentBridge` PoC，只针对 Java 本地局域网世界，实现“进入、聊天、跟随、停止”四件事。通过后再接 Character pipeline；在此之前不修改 production 对话和记忆架构，也不启用任意代码执行。
