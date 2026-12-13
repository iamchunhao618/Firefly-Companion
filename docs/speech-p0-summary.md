# Firefly Companion 语音 P0 总结（2026-12-13）

> 给接手者的独立摘要。完整数据、复现命令和逐项测试见 `docs/speech-p0-2026-12-13.md`。

## 1. 背景

Firefly Companion 是 Windows 桌面 Live2D AI 伴侣（WinUI 3 + .NET 10），仓库位于 `C:\AI Project\AIGF`，有两个角色：流萤和三月七。

语音链路如下：

```text
F2 按住录音（16 kHz 单声道）
  → 本机 STT HTTP /transcribe
  → 流式 LLM
  → 按句切分
  → 本机 TTS HTTP /tts（流式 PCM）
  → 播放 + RMS 口型
```

本轮目标：在同一台机器上对比候选 TTS 和 STT，决定保留哪套组合。

测试机：Windows 11，RTX 4060 Laptop 8 GB，i9-13900HX，16 GB 内存。

## 2. 最终决定

| 环节 | 采用 | 状态 |
| --- | --- | --- |
| TTS | **原版 GPT-SoVITS**（api_v2，流式模式 1） | 默认后端，未改动 |
| 流萤音色 | GPT-SoVITS v2ProPlus 微调权重 | 原本就在用 |
| 三月七音色 | **由 v1 换成 v2ProPlus 微调权重**，使用参考文本（不再 ref-free） | 已在本机切换 |
| STT | **SenseVoiceSmall INT8**（sherpa-onnx，CPU，固定中文，ITN 关，4 线程），替换 faster-whisper-small | 已在本机启用，用户实测反馈良好 |
| 淘汰 | GSV-TTS-Lite、Bert-VITS2 2.4（vits-simple-api） | 已测完，运行时和权重已删除 |

## 3. 关键数据（同机实测）

### TTS

| 方案 | 首段音频 p50 | 可靠性 | 显存 | 结论 |
| --- | --- | --- | --- | --- |
| 原版 GPT-SoVITS · 流萤 v2ProPlus | 1.2 s（应用内约 0.4–0.9 s/段） | 30 次随机 seed，0 次丢句 | ≈1.9 GB | ✅ 保留 |
| 原版 GPT-SoVITS · 三月七 v2ProPlus | 1.2 s（复测约 0.53 s） | 15 次，0 次丢句，字错率 2.2%，无参考文本泄漏 | ≈1.9 GB | ✅ 采用（v1 字错率 5.6%） |
| GSV-TTS-Lite（同权重） | 独立测试 0.15 s，应用内约 0.48 s | 流萤权重下 17–30% 的句子在第一个短语后提前结束；忽略 seed | ≈0.8–1.5 GB | ❌ 速度快但会丢句 |
| Bert-VITS2 2.4 | 约 1.2 s/句，长句 4–5.5 s | 中文稳定，但**中英混说时英文词全部被删** | fp32 约 6.4 GB，fp16 约 3.4 GB | ❌ 不比原版快，显存高，丢英文 |

### STT（43 条语料 × 3 轮，与应用相同的 HTTP 协议）

| 方案 | 字错率 | 延迟 p50 / p90 | 冷启动首请求 | 资源 |
| --- | --- | --- | --- | --- |
| faster-whisper small（CUDA） | 18.0% | 394 / 786 ms | 1.1 s | 显存约 0.8 GB；约一半输出繁体 |
| **SenseVoice INT8（CPU）** | **12.5%** | **200 / 553 ms** | 0.2 s | 不占显存；输出简体带标点 |

注意：

- SenseVoice 必须固定 `zh`：设为 `auto` 时，约 1 秒的中文短句会被识别成日文。
- ITN 会把「三月七」写成「3月7」，所以默认关闭。
- 两个引擎都常把「流萤」听错，后续可加角色名纠错。

## 4. 本轮代码改动（仓库内，未提交）

| 文件 | 改动 |
| --- | --- |
| `scripts/start_companion.ps1` | ① **修复**：后台服务的 `-File` 路径没有加引号，项目放在含空格路径（`C:\AI Project\`）时，一键启动拉不起 GPT-SoVITS 和 Whisper。② 新增 `STT_BACKEND=whisper\|sensevoice` 选择；选 sensevoice 时启动 SenseVoice，并把应用的 `WHISPER_URL` 指向它 |
| `scripts/start_sensevoice.ps1`、`scripts/sensevoice_server.py`（新增） | SenseVoice 服务，协议与 `whisper_server.py` 相同（`GET /health`、`POST /transcribe`），只监听本机，音频只在内存中处理；响应额外带 `emotion` / `event` 标签 |
| `Firefly/MainWindow.xaml.cs` | **修复**：启动时的 TTS 预热早于服务就绪而静默失败，导致首轮语音要等 7–18 s。现在每 2 s 重试一次，最长 3 分钟，退出时取消 |
| `.env.example` | 新增 STT 可选配置说明 |
| `tools/VoicePhase4Smoke/` | 修复这个本来就编译不过的冒烟测试，改用真实 `CompanionSettings.Load`，可指定 STT 地址 |
| `tools/SpeechP0/`（新增） | 测试工具：TTS 延迟、STT 准确率与延迟、语料生成、角色切换、取消行为、用 ASR 检测 TTS 丢句 |
| `docs/speech-p0-2026-12-13.md`、`docs/speech-p0-summary.md` | 报告 |

C# 侧只改了预热这一处。原有端口和协议不变：GPT-SoVITS 9880（流萤）/ 9881（三月七），Whisper 10300；SenseVoice 使用 10310。

## 5. 本机配置变更（不在 Git 中）

- `.env` 追加两行：
  - `STT_BACKEND=sensevoice`
  - `GPT_SOVITS_REF_FREE=false`：三月七的 v2ProPlus 测试时使用参考文本；流萤原本就是 false。
- 三月七权重：v2ProPlus 移到 `March-7th-GPT-SoVITs/v2ProPlus/`，`.runtime/characters/march7/voice/gpt-sovits.yaml` 已改为指向它；v1 配置备份在同目录的 `gpt-sovits.v1.yaml`。
- SenseVoice 运行时：`C:\AI Project\.runtime\speech-p0\sensevoice\`，包含独立 venv（sherpa-onnx 2.0.4）和模型 `model.int8.onnx` + `tokens.txt`。启动脚本会自动搜索 `SPEECH_RUNTIME_DIR` → `.runtime/speech-p0` → `../.runtime/speech-p0`。
- 已删除：本地 Whisper 模型缓存、GSV-TTS-Lite、Bert-VITS2、两个压缩包、pip 缓存、项目编译输出，共约 26 GB。编译输出由启动器自动重建。

## 6. 如何回退

- **STT 回到 Whisper：** 删除 `.env` 里的 `STT_BACKEND` 行。下次启动会重新下载 faster-whisper small（约 464 MB）。
- **三月七回到 v1：** 用 `gpt-sovits.v1.yaml` 覆盖 `gpt-sovits.yaml`，并删除 `.env` 里的 `GPT_SOVITS_REF_FREE=false`。

## 7. 待办与后续切入点

- **待测：**
  - 用真实对话复测首轮语音延迟。预热修复已在服务端日志中确认生效。
  - 三月七 v2ProPlus 的主观音色，需要人工试听确认。
- **已知小问题：** 原版 GPT-SoVITS 在「跳过语音」后，服务端仍会继续生成约 1 s，下一句会因此稍有延迟。
- **情绪升级入口：**
  - `CompanionSession` 中每段的 `SpeechSegment.Behavior`（情绪与强度）已传到 TTS 管线，可以按情绪选择参考音频。
  - SenseVoice 返回的用户语音情绪 / 事件标签，可接入 `RelationshipEvaluator` 或 `AvatarIntentPlanner`。
- **长期记忆入口：** `MemoryWriter.ConsolidateAsync`、`LongTermMemoryStore.RetrieveAsync`、`RelationshipUpdater.ProcessCompletedTurnAsync`。
- **与 VRChat Companion（Codex 负责）的关系：** 如需复用本机语音服务，可以直接调用 GPT-SoVITS 9880 / 9881 和 SenseVoice 10310。SenseVoice 的协议与原 Whisper 服务相同：POST `audio/wav` 到 `/transcribe`，返回 `{"text", "language", ...}`。
