# Firefly Companion 仓库降重审计（只读，不删除）

> 审计日期：2026-08-31
> 工作区：`<repository-root>`
> 结论：已完成只读盘点；本轮没有删除、移动、清空或重写任何文件。

## 1. 总览

当前工作区：

| 指标 | 数值 |
|---|---:|
| 文件总数（不含 `.git`） | 51,687 |
| 工作区磁盘占用（不含 `.git`） | 约 5.96 GB |
| Git 当前跟踪文件 | 319 个 |
| Git 当前跟踪文件实际大小 | 约 2.37 MB |
| `.git` 目录 | 约 25.58 MB |

因此，“仓库很重”主要有两种不同含义：

1. **本机工作区很重**：模型、Python 环境、Node 依赖和构建产物约占绝大多数；
2. **Git 克隆本身较重**：当前源码很小，但历史仍保留少量旧角色贴图/音频对象，使 `.git` 大于当前源码。

这两类问题必须分开处理。普通删除工作区文件不会缩小已推送的 Git 历史。

## 2. 顶层体积分布

| 路径 | 文件数 | 大小 | 判断 |
|---|---:|---:|---|
| `.runtime/` | 41,753 | 约 4.22 GB | 大部分是当前 TTS/Whisper 运行环境，必须保留；内有两个临时 build-check 目录 |
| `tools/` | 8,090 | 约 855.19 MB | 主要是 Mineflayer `node_modules` 和 Smoke 构建输出；源码仅约 0.50 MB |
| `Firefly/` | 1,116 | 约 627 MB | 主要是多配置 `bin/` 和一个嵌套临时 build-check；产品源码很小 |
| `March-7th-GPT-SoVITs/` | 4 | 约 229.45 MB | 三月七当前 TTS 正在引用，不能清理 |
| `Live2DCSharpSDK/` | 452 | 约 23.81 MB | 含源码及构建输出；产品依赖 WinUI/D3D11/Framework |
| `March-7th-Live2D/` | 16 | 约 13.52 MB | 三月七当前 Live2D 正在引用，不能清理 |
| `model/` | 25 | 约 10.15 MB | 流萤当前 Live2D，不能清理 |
| `logs/` | 15 | 约 4.22 MB | 可轮换，但近期诊断仍有价值 |
| `web/` | 118 | 约 1.37 MB | 旧 Web Live2D 路线，当前 WinUI 产品未引用；需用户确认后才能移除 |
| `data/` | 6 个主/辅助 DB 文件及备份 | 约 0.59 MB | 用户 Memory/Relationship/Event 数据，默认保留 |

## 3. 高可信清理候选

这些内容都是生成物、依赖安装结果或明确的临时验证输出。技术上可恢复，但仍建议在真正清理前停止相关程序并让用户确认范围。

### 3.1 .NET `bin/` 与 `obj/`

全工作区可再生成的 `bin/`、`obj/` 合计约 **831.60 MB**。

主要占用：

| 路径 | 大小 |
|---|---:|
| `Firefly/bin/` | 约 507.39 MB |
| `Firefly/obj/` | 约 18.27 MB |
| `tools/GameCommentaryPhase11Smoke/bin/` | 约 55.42 MB |
| `tools/VisionPhase6Smoke/bin/` | 约 55.41 MB |
| `tools/GameCaptureProbe/bin/` | 约 43.14 MB |
| `tools/RelationshipLab/bin/` | 约 33.18 MB |
| `tools/RelationshipLabSmoke/bin/` | 约 33.06 MB |
| `tools/EventPhase8Smoke/bin/` | 约 32.95 MB |
| `tools/GameRouteAPocSmoke/bin/` | 约 27.72 MB |

`Firefly/bin/` 同时保留了 Debug、Release、x64 Debug 和 x64 Release 多套输出。它们不是源码；下一次 `dotnet build` 或启动器构建会重新生成。

操作注意：当前桌宠从 `Firefly/bin/x64/Release/.../FireflyCompanion.exe` 运行。真正清理前必须先正常关闭桌宠，否则文件可能被占用。清理后首次启动需要重新构建。

### 3.2 两个遗留 build-check 发布目录

以下目录没有任何源码或脚本引用，内容都是完整发布 DLL 的复制品：

| 路径 | 大小 |
|---|---:|
| `.runtime/minecraft-build-check/` | 约 119.07 MB |
| `Firefly/.runtime/minecraft-hidden-build-check/` | 约 119.04 MB |

二者包含相同的 `Microsoft.Windows.SDK.NET.dll`、WinUI、Silk.NET 和 Firefly 发布文件，显然来自之前验证 Minecraft 普通/隐藏模式时指定的临时输出目录。

这是本次审计中置信度最高的“已经完成用途的临时文件”，合计可释放约 **238.11 MB**。

### 3.3 Mineflayer `node_modules`

`tools/MinecraftAgentBridge/node_modules/`：约 **568.14 MB**，7,526 个文件。

它由已提交/保留的 `package.json` 与 `package-lock.json` 通过 `npm ci` 恢复。启动脚本也会在依赖缺失时自动安装。

它属于高可信可再生成依赖，但删除后：

- 下一次启动 Minecraft Bridge 必须联网重新安装；
- 首次启动明显变慢；
- 离线状态下 Minecraft 队友暂时不可用。

所以它适合“磁盘空间优先”清理，不一定适合频繁使用 Minecraft 的当前开发环境。

### 3.4 日志轮换

`logs/` 当前约 **4.22 MB**，主要是：

- `companion-latency.jsonl`：约 3.31 MB；
- `avatar-behavior.jsonl`：约 0.77 MB；
- `game-companion.jsonl`、`memory-intelligence.jsonl` 等诊断记录；
- 多个 0 字节 launcher / bridge 日志。

这些日志可再生成，不影响主功能；但它们是排查 TTS 延迟、Avatar 时序、Phase 11 评论和 Memory 召回的重要证据。建议采用“归档或保留最近一次 session”而不是无条件全清。

0 字节日志属于最高可信、但释放空间几乎为零。

### 3.5 空目录

- `artifacts/` 当前为空；
- `data/audio/` 当前为空。

删除空目录不能有效降重，而且未来脚本可能会再次创建，因此没有清理收益。

## 4. 需要用户确认的候选

### 4.1 当前 Profile 未引用的旧角色数据库

当前流萤和三月七都使用 `data/firefly-memory.sqlite3`。以下本地数据库没有当前代码/Profile 引用：

| 路径 | 大小 | 内容盘点 |
|---|---:|---|
| `data/characters/AIGF.sqlite3` | 72 KB | messages / semantic / episodic / events 均为 0；有 1 条 relationship_state |
| `data/characters/march7.sqlite3` | 80 KB | messages / semantic / episodic / events 均为 0；有 1 条 relationship_state |

它们很像早期“每角色独立 DB”实验残留。由于 Relationship 数值仍可能是用户手工测试结果，不应自动删除。若用户确认不需要旧的独立关系快照，可以先归档再清理。

### 4.2 重复 Memory 备份

以下两个备份 SHA-256 完全相同，每个 77,824 字节：

- `data/backups/firefly-memory-pre-memory-v3-20260823-103759.sqlite3`
- `data/backups/firefly-memory-pre-memory-v3-20260823-104019.sqlite3`

技术上保留一个即可；但只节省约 76 KB，收益极小。第三个 `104043` 备份不同，不能视为重复。

### 4.3 `web/` 旧 Web 路线

`web/` 是 Vue/Vite + Cubism Web Framework 原型，当前 `Firefly/Firefly.csproj` 不引用它；正式桌宠使用 WinUI + `Live2DCSharpSDK.WinUI`。

可疑理由：

- 当前产品构建不读取 `web/`；
- 当前主 UI 已完全位于 `Firefly/`；
- Web 路线看起来是早期原型。

不能直接删除的理由：

- `web/Framework` 是 Git submodule；
- `.gitmodules` 和 `NOTICE.md` 明确记录它；
- 可能仍被保留为上游示例或未来 Web 演示；
- 当前只有约 1.37 MB，清理收益很小。

如用户决定项目永久只保留 WinUI，需要一次协调变更：删除 `web/`、移除 submodule 配置、更新 `NOTICE.md` 和相关文档，并重新验证许可证说明。

### 4.4 `Demo/` 与 WPF 示例

`Demo/App1`、`Demo/WpfApp1` 仍列在 `Firefly.slnx`。正式产品只引用 WinUI、D3D11 和 Framework，不引用 WPF 产品 UI。

这些更像 SDK 示例而非生产代码，但源码体积很小，且对验证 renderer 有参考价值。除非用户明确要维护“最小产品仓库”，否则不建议为了几 KB 冒删除样例的维护风险。

如果决定移除 WPF 路线，还需要同步评估：

- `Demo/WpfApp1/`
- `Live2DCSharpSDK/Live2DCSharpSDK.WPF/`
- `Firefly.slnx` 中的项目条目。

### 4.5 Legacy 续聊包和阶段文档

`docs/handoffs/march7-multi-character-continuation-pack.md` 已过时，但明确标记为 Legacy 后仍有历史价值。所有 Phase 报告、Feasibility、PoC 和 Release 文档都属于设计依据和回归记录，不应按“旧版本”直接删除。

它们合计体积很小，清理对磁盘几乎没有帮助。

### 4.6 中英文启动器重复

`启动Firefly Companion.bat` 与 `Start Firefly Companion.bat` 内容和 SHA-256 相同。

这不是无意义重复：中文文件服务本机用户，英文文件被 `scripts/build_release.ps1` 复制到公开 Release。即使删除一个也只能节省约 274 字节，并会破坏一侧入口，因此应保留。

## 5. 必须保留或不能按临时文件处理

### 5.1 当前正在使用的本机运行环境

| 路径 | 大小 | 用途 |
|---|---:|---|
| `.runtime/GPT-SoVITS/` | 约 2,001.80 MB | GPT-SoVITS 源码、预训练模型、流萤权重 |
| `.runtime/gpt-venv/` | 约 1,247.04 MB | GPT-SoVITS 与 Whisper 正在使用的 Python 环境 |
| `.runtime/conda-env/` | 约 486.88 MB | FFmpeg/CMake/CUDA DLL 路径；启动脚本仍引用 |
| `.runtime/whisper-models/` | 约 463.69 MB | faster-whisper small 模型 |

审计时 `9880`、`9881` 和 Whisper 服务都从这些目录运行。它们虽然都被 Git 忽略，但不是临时垃圾。删除会直接破坏语音合成或语音输入，并触发大规模重装/重下载。

### 5.2 当前角色资源

- `model/`：流萤模型；
- `March-7th-Live2D/`：三月七模型；
- `March-7th-GPT-SoVITs/`：三月七 V1 权重和参考音频；
- `.runtime/characters/march7/`：三月七 model3 适配、emotion map、TTS YAML。

三月七适配层通过相对路径直接引用根目录资源，没有重复复制 229 MB 权重或 13.52 MB Live2D。根目录资源不能因“已经有 `.runtime/characters`”而删除。

### 5.3 用户状态与凭据

- `.env`：真实 API Key；
- `config/user-settings.json`：角色、窗口、事件、游戏、YouTube、Minecraft 设置；
- `config/tool_permissions.json`：工具授权；
- `data/firefly-memory.sqlite3` 及 WAL/SHM：331 条 messages、5 条 semantic memories、Relationship 和 Event；
- `data/backups/`：Memory schema 迁移前备份。

这些内容不进入 Git，但它们是用户状态，不是缓存。

### 5.4 测试源码

`tools/*Smoke/` 的 `bin/obj` 可删除，但 `.csproj`、`Program.cs` 和测试夹具不能删除。当前 Phase 1–11、多角色、Relationship Lab、Minecraft 接入都依赖这些 Smoke 做低成本回归。

## 6. Git 历史残留

当前 Git 工作树跟踪文件约 2.37 MB，但 `.git` 约 25.58 MB。可达历史对象中仍包含：

| 历史路径 | 大小 |
|---|---:|
| `model/textures/FileReferences_Textures_0_0.png` | 约 4.96 MB |
| `model/sounds/FileReferences_Motions_表情组_1_Sound_0.mp3` | 约 4.64 MB |
| `model/FileReferences_Moc_0.moc3` | 约 0.35 MB |

这些文件当前已不被 Git 跟踪，但仍存在于可达提交历史中。若目标只是释放本机工作区空间，没必要动历史；若目标是让公开克隆更小或彻底移除第三方角色资产，则需要单独做 Git history rewrite。

历史重写风险很高：

- 会改变所有相关 commit SHA；
- 需要 force push；
- 其他 clone/fork 需要重新同步；
- 标签和 Release 引用需要检查；
- 必须先备份并确认远端协作状态。

因此它不属于普通文件清理，本轮未执行，也不应和删除 `bin/obj` 放在同一次操作里。

## 7. 建议的后续清理批次

### 批次 A：最高可信、低决策风险

预计释放约 **1.0 GB**（不含 `node_modules`）：

1. 关闭桌宠、Relationship Lab 和正在使用输出目录的探针；
2. 清理所有项目 `bin/`、`obj/`；
3. 清理两个 `minecraft-*-build-check` 临时目录；
4. 保留源码、模型、数据库和运行环境；
5. 重新构建 Firefly x64 Release 和必要 Smoke，确认启动。

### 批次 B：可恢复依赖

额外约 **568 MB**：

- 删除 Mineflayer `node_modules`；
- 需要 Minecraft 时由 `npm ci` 或启动脚本恢复。

是否执行取决于用户更看重磁盘空间还是离线立即可用。

### 批次 C：用户数据与旧实验确认

- 确认是否归档两个未引用的角色数据库；
- 去掉一个完全重复的 Memory 备份；
- 轮换历史日志。

体积收益很小，重点是减少混淆而非降重。

### 批次 D：源码路线收缩

- 决定是否永久删除 `web/`、Demo 和 WPF 示例；
- 同步修改 solution、submodule 和许可说明；
- 完整构建与文档检查。

不建议在没有产品方向确认时执行。

### 批次 E：Git 历史治理

仅当用户明确要求缩小远端仓库或彻底移除旧资产时单独规划。必须先做远端/标签/备份审计，再考虑 `git filter-repo` 等历史重写工具。

## 8. 清理执行记录（2026-09-01）

用户确认只执行“最高可信、低决策风险”范围后，已通过各 .NET 项目的标准 `Clean` 目标清理 `Firefly`、Live2D SDK 和 `tools` 下测试/工具项目的编译输出。

- 执行前批次 A 候选：30 个目录，约 1,098.22 MB；
- 已释放：约 849.62 MB；
- 仍保留：约 248.60 MB；
- 其中两个临时发布目录共约 238.11 MB，因为当前执行环境拒绝递归删除而未移除：
  - `.runtime/minecraft-build-check/`；
  - `Firefly/.runtime/minecraft-hidden-build-check/`；
- 其余约 10.49 MB 主要是 `obj/` 中由 NuGet/MSBuild 保留的恢复和构建元数据；没有为了清空目录而绕过安全策略。

本次没有清理任何批次 B–E 内容，也没有清空日志、停止 TTS/Whisper、改动数据库、移动模型与权重、删除 `node_modules`，或执行 `git clean`、reset、prune、gc、history rewrite。`.env` 及其中凭据没有被修改或写入报告。
