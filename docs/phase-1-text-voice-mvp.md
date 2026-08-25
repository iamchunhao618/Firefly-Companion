# Phase 1：文字对话与流萤语音 MVP

Phase 1 只打通第一条可用链路：Firefly 显示流萤、用户输入文字、OpenAI 兼容的快速 LLM 流式回答、GPT-SoVITS 流萤音色、WAV 播放、音量驱动嘴型，以及当前进程内的最近对话历史。

## 已实现

- 聊天输入、消息列表、处理状态与发送期间防重复提交。
- `ILLMProvider` 抽象和 OpenAI-compatible `/chat/completions` SSE 客户端；可接 DeepSeek 或其他兼容服务。
- 独立的 `config/character.yaml` 角色配置，以 system message 注入并限制用户消息覆盖角色身份。
- 最近 30 条 user/assistant 消息的进程内工作记忆，可通过 `WORKING_MEMORY_MESSAGES` 调整。
- LLM token 按句切分；句子一形成便排入 GPT-SoVITS 队列，不必等完整回答结束才开始 TTS。
- GPT-SoVITS mode 1 流式响应落成完整 WAV，自动修正流式 WAV 的 RIFF/data 长度后播放。
- 复用 Firefly 现有 `MediaPlayer` 和每帧 RMS 计算，将音量映射到 `ParamMouthOpenY`；模型未声明标准 LipSync group 时也可回退。
- 每轮 LLM、TTS、播放关键节点写入忽略版本控制的 `logs/companion-latency.jsonl`。
- 生成音频位于忽略目录 `artifacts/audio/`，播放结束后自动删除。

## 本地配置

从仓库根目录复制配置模板：

```powershell
Copy-Item .env.example .env
```

至少填写快速 LLM 的地址和模型。真实服务还需填写 API key；不要提交 `.env`：

```dotenv
FAST_LLM_BASE_URL=https://api.deepseek.com
FAST_LLM_API_KEY=your-key
FAST_LLM_MODEL=your-fast-model-id
```

默认的 GPT-SoVITS 配置已经指向 Phase 0 下载的流萤参考音频和本地 `9880` 端口。若运行目录或参考音频不同，可在 `.env` 中覆盖 `GPT_SOVITS_REF_AUDIO`、`GPT_SOVITS_PROMPT_TEXT` 等字段。

## 启动

先在仓库根目录启动真实 GPT-SoVITS 服务：

```powershell
.\scripts\start_gpt_sovits.ps1
```

首次载入权重需要等待一段时间。服务就绪后构建并运行 x64 Firefly：

```powershell
dotnet build .\Firefly\Firefly.csproj -c Release -p:Platform=x64
.\Firefly\bin\x64\Release\net10.0-windows10.0.26100.0\FireflyCompanion.exe
```

若 LLM 配置缺失，聊天发送按钮会禁用并在界面提示需要填写的字段。Enter 和“发送”按钮都可提交消息。

## 端到端验收（2026-08-17）

验收使用本地 OpenAI-compatible SSE mock 验证协议与上下文传递，TTS 则使用真实流萤 v2ProPlus 权重和 RTX 4060 Laptop GPU。外部 DeepSeek 网络调用未执行，因为仓库和测试环境不保存用户 API key。

连续两轮测试中，第二次回答明确返回“当前会话里的第 2 次提问”，证明最近历史确实随下一次请求传入。两轮都完成真实语音播放，界面进入“流萤正在说话…”，并目视确认模型嘴型随 RMS 音量张合。最终会话共有 2 轮、6 个 TTS 句段，错误数为 0。

| 指标 | 第 1 轮 | 第 2 轮 |
| --- | ---: | ---: |
| LLM TTFT（本地 mock） | 53.0 ms | 4.6 ms |
| 从发送到首段播放 | 1317.8 ms | 1204.4 ms |

6 个真实 TTS 句段的 TTFA 中位数为 `764.8 ms`，总生成时间中位数为 `1691.4 ms`。这些数字用于验证 Phase 1 链路，不代表真实 DeepSeek 网络延迟；Phase 2 会在加入麦克风、faster-whisper 和真正的边收边播后重新做完整延迟基准。

构建结果为 0 errors。剩余 warning 均来自上游已有的 nullability、obsolete API、XAML binding 和 WinRT AOT 项。

## Phase 1 边界

- 最近历史只存在于当前 Firefly 进程，重启后清空；SQLite 长期记忆属于 Phase 3。
- 当前是“句子级并行生成 + 完整句 WAV 播放”，不是边接收 PCM 边播放；真正 streaming audio 属于 Phase 2。
- Phase 1 不包含麦克风、VAD、faster-whisper、情绪路由或 Live2D expression 控制。
- LLM provider 已按 OpenAI-compatible API 抽象；若目标供应商的 SSE 字段不兼容，需要新增对应 provider，而不是把供应商逻辑写进窗口层。

## Exit checks

- [x] Firefly 启动并正常显示流萤。
- [x] 文字输入得到流式回答。
- [x] 最近对话历史在第二轮生效。
- [x] 真实 GPT-SoVITS 流萤音色生成并播放。
- [x] RMS 音量驱动 Live2D 嘴型。
- [x] 临时 WAV 播放后删除。
- [x] Release x64 构建 0 errors。
- [x] API key、模型权重、DLL、日志和生成音频均未进入 Git。
