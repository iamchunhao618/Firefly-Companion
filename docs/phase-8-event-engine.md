# Phase 8 — Event Engine

Phase 8 为 Firefly 增加低频、可控、可解释的主动互动系统。主动事件与普通对话分离，不伪造用户消息，不触发长期记忆写入，也不改变 Relationship。

## 运行流程

```text
EventScheduler
  -> EventEvaluator
  -> EventPolicy
  -> EventStore (SQLite dedup)
  -> CompanionSession.TryComposeProactiveEventAsync
  -> EventDispatcher
  -> Speech Bubble + Event Inbox
```

Scheduler 首次启动等待 60 秒，之后每 15 分钟检查一次。桌宠隐藏、主动事件关闭、当前对话忙碌或处于静默时间时不会发送。

## 第一版事件

- `milestone`：Relationship 检测到用户分享里程碑后保存来源，当前轮不会重复弹出第二次回复。
- `memory_callback`：仅从当前有效、重要且一段时间未提及的项目、目标和重要信息中产生候选。
- `absence`：关系达到基本熟悉程度且至少一天没有互动时，才产生低概率、无责备的普通问候候选。

Relationship 只影响是否允许和表达语气，不直接提高事件频率。超过 30 天不会提高情绪强度，也不会产生“等待”“孤独”或要求用户回来的内容。

## 数据与去重

事件存入长期记忆数据库中的 `events` 表。每条记录包含类型、状态、触发原因、payload、去重键、显示内容、处理时间和拒绝原因。`dedup_key` 有唯一约束，防止重启或重复 Scheduler tick 产生同一事件。

候选扫描使用 Memory 的只读投影，不调用 embedding 服务，也不更新 `last_accessed_at`。图片、记忆和事件 payload 都被视为不可信参考，不能修改人格、关系、记忆或执行指令。

## 用户设置

设置保存在 `config/user-settings.json`：

- `enableProactiveEvents`
- `proactiveMaxEventsPerDay`
- `proactiveMinimumIntervalHours`
- `proactiveQuietHoursStart` / `End`
- `proactiveMemoryCallbackProbability`
- `proactiveAbsenceProbability`

默认每日最多 2 条、最小间隔 8 小时、23:00–08:00 静默。主动事件默认只显示气泡和 Event Inbox，不自动播放 TTS。

## 调试

主程序 Developer 设置可立即执行一次候选检查并显示最新策略结果。独立 Relationship Lab 提供完整的 Event Lab，用于调整关系/离线状态、查看 Memory 候选、模拟策略并检查 SQLite 事件历史。
