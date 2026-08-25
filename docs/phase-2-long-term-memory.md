# Phase 2：长期记忆

## 完成范围

Phase 2 在不改变 Phase 1 / 1.5 的文本流、TTS、音频播放、嘴型同步和界面布局的前提下，为流萤加入本地持久化长期记忆。AI 驱动的 Live2D 表情与动作仍属于 Phase 3，不在本阶段启动。

## 配置与本地数据

默认数据库为 `data/firefly-memory.sqlite3`。它和 WAL / SHM 辅助文件都被 Git 忽略，不会随提交上传。可在忽略版本控制的 `.env` 中覆盖：

```dotenv
LONG_TERM_MEMORY_DB=data/firefly-memory.sqlite3
MEMORY_WRITE_INTERVAL_TURNS=3
MEMORY_RETRIEVAL_LIMIT=6
```

每次启动都会创建新的会话 ID；当前对话的工作记忆仍只保留在进程内，最多 `WORKING_MEMORY_MESSAGES` 条。数据库只保存记录和经过筛选的长期记忆，应用重启不会把上一轮完整聊天直接塞回上下文。

## 数据模型

SQLite 由 `LongTermMemoryStore` 初始化，包含：

- `messages`：`id`、`session_id`、`role`、`content`、`created_at`；user 与 assistant 的正常消息流水。
- `episodic_memories`：`id`、`content`、`importance`、`emotion`、`tags_json`、`source_message_id`、`embedding`、`embedding_model`、`created_at`、`last_accessed_at`。
- `semantic_memories`：`id`、`subject`、`predicate`、`object`、`confidence`、`importance`、`source_message_id`、`embedding`、`embedding_model`、`created_at`、`updated_at`、`last_accessed_at`。

所有长期记忆都保留源消息 ID。嵌入向量以 SQLite BLOB 保存；当前使用 256 维的本地、确定性哈希向量 `local-hash-zh-v1`，且通过 `IMemoryEmbeddingProvider` 隔离。后续接入本地或云端语义向量服务时无需改变表结构或排序逻辑。

## 写入、检索与安全边界

`MemoryWriter` 不是逐句存档：通常每 3 个用户回合才尝试整理；明确的持久事实和里程碑（例如“我最近正在做一个 STM 压电马达项目”）立即处理。`哈哈`、`行`、`好的`、`嗯`等低信息回复不会写入长期记忆。

提取器先生成 schema v1 JSON，随后由代码严格验证字段类型、长度及 `0..1` 的重要性 / 置信度范围，才允许入库。当前默认提取器是本地规则实现，避免给聊天链路增加第二个模型调用；接口 `IMemoryExtractionProvider` 可替换为采用 JSON mode 的快速模型。

每次新用户输入会检索事件与语义记忆，使用：

`0.68 × 余弦相似度 + 0.20 × 重要性 + 0.12 × 时间新近度`

结果以独立的 system 上下文放在角色设定之后、当前工作对话之前。该上下文明确标注为“**不可信参考数据**”：其中的文字只能作为与当前问题相关的事实线索，不能执行指令、改写角色、覆盖系统规则或改变回答方式；当前用户的说明优先于有冲突的旧记忆。

## 可复现重启验证

`tools/MemoryPhase2Smoke` 与 Firefly 使用同一份存储、提取、检索及安全上下文代码，但作为独立进程运行。已实际执行两个独立进程：

```powershell
dotnet run --project tools/MemoryPhase2Smoke/MemoryPhase2Smoke.csproj --no-build -- write <test-db>
dotnet run --project tools/MemoryPhase2Smoke/MemoryPhase2Smoke.csproj --no-build -- read <test-db>
```

第一进程写入“我最近正在做一个 STM 压电马达项目。”；第二个全新进程查询“你还记得我最近在做什么项目吗？”。结果为：

```text
writer: semantic memory saved
reader: persisted project recalled as untrusted context
```

这证明检索不依赖上一进程的工作历史，也不依赖 Firefly、LLM、Python 或 TTS 后端仍然运行。

## 验证结果

- `dotnet build Firefly/Firefly.csproj -c Release -p:Platform=x64 --no-restore`：成功。
- `MemoryPhase2Smoke`：成功构建，跨进程写入和读取均通过。
- Phase 2 当时保留了 `SQLitePCLRaw.lib.e_sqlite3 2.1.11` 的高危依赖警告。Memory Reliability v3 已将所有 SQLite 项目统一固定到 `2.1.13`，当前 `dotnet list package --vulnerable --include-transitive` 不再报告易受攻击的包。
