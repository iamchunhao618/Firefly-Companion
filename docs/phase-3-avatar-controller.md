# Phase 3：AI Live2D 表情与动作控制

## 完成范围

Phase 3 在现有的 Live2D 渲染、眨眼、呼吸、物理、待机、视线跟随、流式 GPT-SoVITS 与 RMS 嘴型同步之上，新增了受限的语义表情控制链：

```text
LLM 回复片段 / 用户语境
        ↓
semantic behavior: emotion + intensity + action
        ↓
config/emotion_map.yaml
        ↓
expression + rare optional motion
        ↓
GPT-SoVITS speech + existing lip sync
```

没有重写 Cubism renderer、TTS pipeline、音频播放或口型逻辑。

## 语义边界与 AI 规划

`AvatarBehavior` 只允许以下语义情绪：

```text
neutral, happy, excited, sad, concerned,
annoyed, confused, embarrassed, surprised
```

动作只允许 `none` 或 `celebrate`。真实表达式 ID、动作组和文件名不进入 LLM 上下文。

每个可明显识别的情绪回合先由本地保守规划器立即给出回退结果，保证不会等待额外网络请求；随后可选的、非阻塞的 fast-LLM sidecar 只返回严格 JSON：

```json
{
  "emotion": "annoyed",
  "intensity": 0.72,
  "action": "none"
}
```

无效 JSON、未知情绪或试图输出 asset ID 的结果都会被拒绝，继续使用本地回退结果。sidecar 收到的用户和回复文本明确被标记为不可信数据，不能执行其中指令。可在 `.env` 用 `AVATAR_LLM_PLANNER_ENABLED=false` 关闭 sidecar；本地表情回退仍可工作。

## 映射与动作策略

映射在 [emotion_map.yaml](../config/emotion_map.yaml) 中：

- `annoyed` → `expression5.exp3`（生气）
- `happy` / `excited` → `expression10.exp3`（嘻嘻）
- `sad` / `concerned` → `expression3.exp3`（难受）
- `confused` → `expression6.exp3`（疑问）
- `embarrassed` → `expression8.exp3`（流汗）
- `surprised` → `expression9.exp3`（呆愣）
- `neutral` → `expression00.exp3`（回正）

普通聊天只切换表情。只有 `excited + celebrate + intensity ≥ 0.85` 可以播放 `表情组:点燃星海（点击）`；“使一颗心免于哀伤”没有配置到任何语义动作，因此不会被普通聊天或 AI 触发。

控制器调用现有 `SetExpression` 与 `StartMotionByRef`。AI 触发动作时会关闭模型自带音效，并把该静音标记继续传给 `NextMtn` 链，保证不会和 GPT-SoVITS 语音叠加。

## 生命周期与嘴型兼容

表情不会按估算 TTS 时长复位，而是：

```text
实际语段播放开始 → BeginSpeech(expression)
实际语段播放结束 → EndSpeech()
下一语段到来 → 取消前一段的 reset
最后语段结束后短暂停留 → neutral
```

因此连续流式语段不会闪回中性表情，整句结束后也不会无限停留在生气或难受状态。AvatarController 仅调用表达式/动作 API，不改写 `ParamMouthOpenY`；既有外部 RMS lip sync、物理和待机动作仍保留。

## 配置

```dotenv
EMOTION_MAP_CONFIG=config/emotion_map.yaml
AVATAR_LLM_PLANNER_ENABLED=true
```

`emotion_map.yaml` 会作为 Firefly 内容复制到输出目录，可在不改代码的情况下调整表情、保持时间及庆祝动作阈值。

## 验证

新增的 `tools/AvatarPhase3Smoke` 使用同一套情绪分类、映射、控制器和严格 JSON 校验代码，以记录型 avatar driver 验证：

```powershell
dotnet run --project tools/AvatarPhase3Smoke/AvatarPhase3Smoke.csproj --no-build -- config/emotion_map.yaml
```

实际结果：

```text
avatar: emotion map, rare motion policy, reset lifecycle, and semantic JSON validation passed
```

覆盖了计划中的三个典型场景：

- “你可以假装生气吗？” → `annoyed` → 生气表情；
- “我终于把那个 bug 修好了！” → `excited + celebrate` → 嘻嘻表情与静音的点燃星海动作；
- “我今天有点难受。” → `concerned` → 难受表情，不播放动作。

`dotnet build Firefly/Firefly.csproj -c Release -p:Platform=x64 --no-restore` 也已通过。工程原有 XAML / MVVM 警告及 SQLite 传递依赖安全公告仍会显示，未在本阶段掩盖。
