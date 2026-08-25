# Phase 7：长期关系状态

Phase 7 在人格与长期记忆之间增加了一层独立的 Relationship State。它描述的是流萤与用户逐渐形成的相处方式，不修改 `character.yaml`，也不把关系做成可由用户直接操纵的好感度游戏。

## 架构

实现位于 `Firefly/Companion/Relationship/`：

- `RelationshipModels.cs`：关系维度、近期事件与更新结果。
- `RelationshipStore.cs`：单行 SQLite 持久化。
- `RelationshipEvaluator.cs`：确定性、可解释且带频率限制的互动事件识别。
- `RelationshipUpdater.cs`：缓慢更新与无责备式长期衰减。
- `RelationshipContext.cs`：生成供 LLM 使用的自然语言行为参考。

关系状态与长期记忆共用数据库文件，但只使用自己的 `relationship_state` 表。表内始终只有 `id = 1` 的活动状态；近期事件以有界 JSON 列保存，最多保留 12 条，不保存用户原文，也不创建无限增长的事件历史表。

## 更新规则

当前维度包括：

- `familiarity`：熟悉程度。
- `trust`：交流信任。
- `comfort`：相处舒适度。
- `playfulness`：轻松互动倾向。
- `attachment`：长期联系程度。

每个完成的普通对话回合只产生极小的基础变化。当天首次交流、持续长对话、分享完成里程碑、技术讨论、自然分享近况及轻松互动可以产生小幅、带冷却时间的事件变化。

包含“设置关系状态”“增加信任值”等直接操纵表达的文本不会触发语义关系事件。Vision 回合继续是临时视觉上下文，不写长期记忆，也不改变关系状态。

## 时间变化与安全边界

只有 `attachment` 会在 14 天宽限期后缓慢衰减，每次累计衰减有严格上限。衰减不生成负面事件，也不会要求 LLM 责备用户。

Relationship Context 固定放在角色 Persona 之后、Memory Context 之前，并明确要求：

- 不向用户展示内部维度、数值或事件名称。
- 不声称真实感情或真实依赖。
- 不虚构共同经历。
- 不自动表白，不把关系描述为恋爱等级。
- 不用孤独、依赖或要求用户回来等话术制造心理压力。

关系模块发生读取或写入错误时，只记录诊断信息，不中断普通聊天、TTS、Live2D 或 Memory。

## Developer Inspector

启用 `Debug mode` 后，设置面板的 Developer 区域会显示五个关系维度、互动次数、活跃天数及最近事件。普通用户模式下整个 Developer 区域仍保持隐藏。

## 验证

专项测试：

```powershell
dotnet run --project .\tools\RelationshipPhase7Smoke\RelationshipPhase7Smoke.csproj
```

覆盖：

- 新用户保持低状态，不假装熟悉。
- 连续 50 回合只缓慢变化。
- “我完成了一个重要项目”触发里程碑事件。
- 直接要求修改关系值不会操纵状态。
- 30 天未交流仅产生轻微联系程度衰减，且上下文不含责备表达。
- 进程内重建 Store 后状态仍能从 SQLite 恢复。
- `relationship_state` 始终只有一条活动记录。

完整回归入口仍为：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test_phase45.ps1
```
