[中文](./README.md) | [English](./README.en-US.md)

# Firefly

Firefly 是一个用于在 Windows 桌面展示流萤 Live2D 模型的应用。相比于通用的 Live2D 模型查看器，Firefly 的安装包大小、内存占用、CPU/GPU 负载都维持在很低的水平，在保证观感和交互体验的同时，尽量减少对日常使用与游戏性能的影响。

本公开源码不包含 Live2D 模型、贴图、动作音频或宣传图。模型原始来源链接仅作署名参考：[bilibili@是依七哒](https://space.bilibili.com/457683484)；请仅使用你有权取得和使用的资产。详见 [模型与素材说明](./MODEL_ASSETS.md)。


## 下载安装

在 [Releases](https://github.com/Scighost/Firefly/releases) 页面下载安装包，Firefly 需要 Windows 10 1809 (版本 17763) 或更高版本才能运行。


## 开发指南

1. 下载 [Live2D Cubism SDK for Native](https://www.live2d.com/sdk/about/)
2. 将 SDK 中的 `Live2DCubismCore.dll` 放到 `Live2DCSharpSDK/Live2DCSharpSDK.Framework/` 文件夹中

AI Companion 的本地环境与阶段验收记录见：

- [普通用户使用指南](./guidance_manuel.md)
- [Phase 0 baseline](./docs/phase-0-baseline.md)
- [Phase 1：文字对话与流萤语音 MVP](./docs/phase-1-text-voice-mvp.md)
- [Phase 4：按住说话、Whisper 与一键启动](./docs/phase-4-voice-input-launcher.md)
- [Phase 6：用户主动视觉输入](./docs/phase-6-vision.md)
- [Phase 7：长期关系状态](./docs/phase-7-relationship.md)
- [Relationship & Memory Lab：独立关系状态与长期记忆管理界面](./docs/relationship-lab.md)
- [Phase 8：低频主动事件系统](./docs/phase-8-event-engine.md)
- [Phase 9：受控的现实世界工具层](./docs/phase-9-external-tools.md)
- [Memory Reliability v3：长期记忆审计与修复](./docs/memory-reliability-v3.md)


## 非商用声明

本项目仅面向个人学习、技术研究使用，严禁以任何形式用于商业用途或从中获取经济利益。
