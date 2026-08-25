# Firefly Companion

> 能听、能看、会说话、会记住你的 Live2D 桌面 AI 伴侣。

[简体中文](./README.md) · [English](./README.en-US.md) · [使用指南](./guidance_manuel.md) · [开发文档](./docs)

Firefly Companion 把 Live2D 桌宠、流式 LLM、GPT-SoVITS、Whisper、长期记忆、关系状态、视觉理解和受控外部工具组合在一个 Windows 桌面应用中。默认界面只有角色，需要时再展开聊天、语音、设置和调试工具。

> [!IMPORTANT]
> 当前版本为 `v0.9.0-preview.1`。公开仓库和 Release 候选包不会附带 Live2D Cubism Core、角色模型、贴图、动作音频、GPT-SoVITS 权重或参考音频。请只使用你有权取得和使用的素材，详见 [模型与素材说明](./MODEL_ASSETS.md)。

## 它能做什么

| 能力 | 使用方式 |
| --- | --- |
| 文字对话与流式语音 | 打开聊天栏输入内容；回复会边生成边合成语音 |
| 按住说话 | 按住 `F2` 讲话，松开后由本机 Whisper 转写并发送 |
| 长期记忆 | 记住偏好、项目、兴趣与重要经历；支持来源、版本和人工修正 |
| 关系状态 | 根据长期互动缓慢调整熟悉度、信任与交流风格 |
| Live2D 行为 | 根据回复控制表情、动作和音量驱动嘴型 |
| 视觉理解 | 右键“给流萤看看”，选择图片、剪贴板或截图 |
| 主动事件 | 在频率、静默时间和关系策略约束下进行低频互动 |
| 现实世界工具 | 经用户授权后查询时间、天气、网络信息和只读 ICS 日历 |

## 快速开始

### 1. 准备环境

- Windows 10 1809（17763）或更高版本，推荐 x64；
- [.NET 10 SDK](https://dotnet.microsoft.com/download)；
- 从 Live2D 官方下载 Cubism SDK for Native，并将 `Live2DCubismCore.dll` 放入 `Live2DCSharpSDK/Live2DCSharpSDK.Framework/`；
- 将你有权使用的 Live2D 文件放入项目根目录的 `model/`；
- 准备 OpenAI-compatible LLM 和可用的 GPT-SoVITS 服务。

语音输入需要本地 faster-whisper；视觉和联网搜索可按需开启，不使用时可以在 `.env` 中关闭。

### 2. 获取源码

```powershell
git clone --recursive https://github.com/iamchunhao618/Firefly-Companion.git
cd Firefly-Companion
Copy-Item .env.example .env
```

### 3. 配置最小服务

编辑 `.env`，至少填写：

```dotenv
FAST_LLM_BASE_URL=https://你的兼容接口/v1
FAST_LLM_API_KEY=你的密钥
FAST_LLM_MODEL=你的模型名称

GPT_SOVITS_URL=http://127.0.0.1:9880
```

不要提交或分享 `.env`。Whisper、Vision、Search、Weather 和 Calendar 的完整配置已经写在 [.env.example](./.env.example) 中。

### 4. 启动

双击：

```text
启动Firefly Companion.bat
```

启动器会检查 GPT-SoVITS、Whisper 和桌面程序。首次下载或加载本地模型时需要等待。完整本地环境说明见 [Phase 0](./docs/phase-0-baseline.md) 与 [语音/启动器说明](./docs/phase-4-voice-input-launcher.md)。

## 30 秒操作说明

- 左键或悬浮角色：显示精简工具栏；
- 右键角色：打开聊天、语音、视觉、历史、记忆和设置；
- 按住 `F2`：说话；松开后自动发送；
- 聊天按钮：展开或收起侧边聊天栏；
- 右键“给流萤看看”：分享图片、剪贴板、屏幕或窗口；
- `launch_relationship_lab.bat`：打开独立的 Relationship、Memory 与 Event Lab。

## 数据与权限

- API Key 只从被 Git 忽略的 `.env` 读取；
- 对话记忆、关系状态和事件保存在本机 SQLite；
- 原始视觉图片默认不保存，也不会自动写入长期记忆；
- 搜索、天气和日历首次使用前需要授权；
- 工具结果属于不可信临时上下文，不会修改人格、权限或系统提示；
- Firefly Companion 不进行常驻录音、后台屏幕监控或无限联网。

## Release 状态

当前仅准备不含受限资产的 Windows x64 预览候选包。候选包采用框架依赖发布，运行前还需安装 x64 .NET 10 Desktop Runtime。由于 Live2D 官方对 Core 分发以及 AI/Chatbot、可扩展应用发布有独立许可要求，二进制 Release 在许可确认前保持草稿状态。源码可以正常构建，但使用者必须自行取得 Cubism Core 与合法模型素材。

## 开发与测试

```powershell
dotnet build Firefly/Firefly.csproj -c Debug -p:Platform=x64
powershell -ExecutionPolicy Bypass -File scripts/test_phase45.ps1
```

独立管理工具：

```text
launch_relationship_lab.bat
```

架构和阶段报告位于 [`docs/`](./docs)。发布候选包由 [`scripts/build_release.ps1`](./scripts/build_release.ps1) 生成。

## 许可与署名

源码基于 [Scighost/Firefly](https://github.com/Scighost/Firefly) 修改，并按 GPL-3.0 发布。Live2D Cubism、角色模型、语音模型及其他第三方资源遵循各自条款；GPL-3.0 不会自动授予这些素材的使用或再分发权。详见 [LICENSE](./LICENSE)、[NOTICE](./NOTICE.md) 与 [MODEL_ASSETS](./MODEL_ASSETS.md)。
