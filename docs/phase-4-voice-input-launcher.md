# Phase 4：按住说话、Whisper 与一键启动

Phase 4 为现有的文字对话、长期记忆、流式 GPT-SoVITS、Live2D 表情和 RMS 嘴型同步增加了明确触发的语音输入。它不实现常驻监听、自动打断、全双工或回声消除；流萤说话期间也不会开始新录音。

## 使用方式

在主窗口中：

```text
按住 F2 或“按住 F2 说话”按钮
        ↓
16 kHz 单声道录音
        ↓ 松开
本机 faster-whisper 转写
        ↓
复用既有 CompanionSession.SendAsync
        ↓
长期记忆 → LLM 流式回复 → GPT-SoVITS → 表情 / 嘴型
```

F2 是应用内快捷键，因此需要让 Firefly 主窗口保持焦点；按钮提供了等价的鼠标/触控入口。小于 `WHISPER_MIN_RECORDING_MS`（默认 350 ms）的录音会被丢弃，不会发送到模型。

“按住 F2 说话”右侧的“跳过语音”可立即停止当前回复仍在生成、排队或播放的 GPT-SoVITS 音频。它使用独立于对话回合的取消链路，因此只跳过本轮语音，不会截断流式文字、取消记忆更新、停止 Minecraft 任务，也不会关闭下一轮语音。

## 本地 Whisper 服务

`scripts/whisper_server.py` 使用已存在的 Python 运行时和 `faster-whisper`，只监听 `127.0.0.1:10300`。桌面端只向该 loopback 地址发送 WAV，不会把原始录音交给 LLM Provider。为适配 PyAV，服务会在单次转写期间创建临时 WAV，并在请求结束后删除。

默认配置为：

```dotenv
VOICE_INPUT_ENABLED=true
WHISPER_URL=http://127.0.0.1:10300
WHISPER_MODEL=small
WHISPER_LANGUAGE=zh
WHISPER_DEVICE=auto
WHISPER_VAD_FILTER=true
```

`WHISPER_DEVICE=auto` 先尝试 CUDA `float16`；CUDA 或 cuDNN 载入失败时自动回退 CPU `int8`，不让语音输入破坏已工作的 GPT-SoVITS。首次运行会通过当前 Hugging Face 登录下载 `Systran/faster-whisper-small` 到忽略版本控制的 `.runtime/whisper-models`。启动脚本使用标准 HTTPS 下载以避免此 Windows 环境中 Xet 传输卡住的问题。

## 一键启动

双击仓库根目录的 [启动Firefly Companion.bat](<../启动Firefly Companion.bat>)。它会：

1. 读取被忽略的 `.env`；
2. 检查并在需要时后台启动 GPT-SoVITS；
3. 检查并在需要时后台启动 Whisper；模型首次加载时会识别为“加载中”，再次双击不会重复启动；
4. 对云端 LLM 直接使用 `FAST_LLM_BASE_URL`。如使用本地 LLM，可在 `.env` 填写可信的仓库内 PowerShell 脚本路径 `LLM_START_SCRIPT`；
5. 在 Firefly Companion 未运行时增量构建并启动它。若程序已运行，启动器不会覆盖它正在使用的文件。

GPT-SoVITS 和 Whisper 的后台启动日志分别在 `logs/launcher-gpt-sovits.out.log` 与 `logs/launcher-whisper.out.log`（均被 Git 忽略）。首次下载或首次权重加载期间可以先看到桌面程序，Whisper 就绪后再开始按住说话。

## 延迟记录

语音回合与后续聊天使用同一个 `turn_id`，写入 `logs/companion-latency.jsonl`：

```text
VOICE record_start
VOICE record_end
STT request_start
STT final
LLM first_token
TTS first_audio
AUDIO playback_start
```

因此可以直接计算录音结束到转写完成、LLM TTFT、TTS TTFA，以及“松开按键到首个声音”的总时间。

## 验证

已验证：

- Firefly Phase 4 源码构建通过（0 errors；测试使用独立输出目录以避免覆盖当时正在运行的 Firefly）；
- Python 服务语法与 Windows PowerShell 启动脚本语法通过；
- 已检测到 `faster-whisper 1.2.1` / `ctranslate2 4.8.1` 和当前 Hugging Face 登录；
- `small` 模型已下载并在 CUDA `float16` 就绪；
- `/health` 返回 ready，现有中文 WAV 的真实 `/transcribe` 请求成功返回中文转写 JSON；
- Phase 2 长期记忆与 Phase 3 avatar 独立 smoke 构建仍通过。

仍有工程原有的 XAML、WinRT AOT 与上游 Live2D nullability 警告；没有在本阶段掩盖或改写它们。
