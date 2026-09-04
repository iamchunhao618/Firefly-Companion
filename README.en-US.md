# Firefly Companion

> A Live2D desktop AI companion that can listen, see, speak, and remember.

[简体中文](./README.md) · [English](./README.en-US.md) · [User guide](./guidance_manuel.md) · [Developer docs](./docs)

Firefly Companion combines a Live2D desktop pet with streaming LLM responses, GPT-SoVITS, Whisper, long-term memory, relationship state, vision, proactive events, and permission-controlled real-world tools. The character stays in focus while chat and controls remain tucked away until needed.

> [!IMPORTANT]
> `v0.9.0-preview.1` does not redistribute Live2D Cubism Core, character models, textures, motion audio, GPT-SoVITS weights, or reference audio. Only use assets you are licensed to obtain and use. See [Model and asset notice](./MODEL_ASSETS.md).

## Features

| Capability | How it works |
| --- | --- |
| Text and streaming voice | Replies stream into GPT-SoVITS and Live2D lip sync |
| Push to talk | Hold `F2`, speak, then release to transcribe with local Whisper |
| Long-term memory | Durable preferences, projects, interests, sources, and version history |
| Relationship state | Familiarity and conversational style evolve slowly over time |
| Avatar behavior | Replies drive bounded expressions, motions, and RMS lip sync |
| Vision | Share an image, clipboard image, screen, or active window explicitly |
| Proactive events | Low-frequency events constrained by quiet hours and rate limits |
| External tools | Permission-gated time, weather, search, and read-only ICS calendar |

## Quick start from source

Requirements:

- Windows 10 1809 (build 17763) or newer, x64 recommended;
- [.NET 10 SDK](https://dotnet.microsoft.com/download);
- Live2D Cubism SDK for Native, with `Live2DCubismCore.dll` placed in `Live2DCSharpSDK/Live2DCSharpSDK.Framework/`;
- a legally obtained Live2D model in the repository's `model/` directory;
- an OpenAI-compatible LLM endpoint and a working GPT-SoVITS service.

```powershell
git clone --recursive https://github.com/iamchunhao618/Firefly-Companion.git
cd Firefly-Companion
Copy-Item .env.example .env
```

Set at least these values in `.env`:

```dotenv
FAST_LLM_BASE_URL=https://your-compatible-endpoint/v1
FAST_LLM_API_KEY=your-key
FAST_LLM_MODEL=your-model
GPT_SOVITS_URL=http://127.0.0.1:9880
```

Then double-click `启动Firefly Companion.bat`. The launcher checks local speech services and starts the desktop app. Do not commit or share `.env`.

## Everyday controls

- Hover the character to reveal the compact toolbar.
- Right-click for chat, voice, vision, history, memory, and settings.
- Hold `F2` to speak; release to send.
- Use `launch_relationship_lab.bat` for the separate Relationship, Memory, and Event Lab. It selects the active character profile by default and can save long-term memories, relationship values, and the companion's proactive-event policy.

## Privacy boundaries

Credentials stay in the ignored `.env` file. Memory, relationship state, and events are stored in local SQLite. Images are not retained by default. Search, weather, and calendar tools require explicit permission, and their output is treated as untrusted, turn-scoped context. The app does not continuously record audio, monitor the screen, or perform unrestricted background networking.

## Character profiles and local assets

Firefly is the default character. The **Current character** setting is applied on the next launch; `ACTIVE_CHARACTER` in `.env` takes precedence when an explicit startup selection is needed. A profile points the persona, Live2D model, emotion map, TTS reference details, and long-term-memory database to local paths. Whether characters share relationship, event, or long-term-memory state is determined by each profile's `memory_database` setting; the checked-in March 7th profile intentionally shares the established Firefly data.

Third-party character assets belong only in the Git-ignored `.runtime/characters/<character-id>/` directory. The March 7th profile reserves `.runtime/characters/march7/avatar/` and `.runtime/characters/march7/voice/`; obtain any resources directly from their author under terms that permit your local use, then fill in the actual `model3.json` basename. Copy `config/characters/march7/emotion_map.example.yaml` to `.runtime/characters/march7/avatar/emotion_map.yaml` and map its real expression and motion names there. Never commit models, textures, motions, voice weights, reference audio, or local SQLite databases, and never package them in a release.

## Release status

A Windows x64 preview candidate is prepared without restricted assets and requires the x64 .NET 10 Desktop Runtime. Because Live2D has separate publication requirements for Cubism Core and AI/chatbot or expandable applications, binary releases remain drafts until the applicable publication terms are confirmed. Source builds require users to obtain Cubism Core and licensed model assets themselves.

## Build and test

```powershell
dotnet build Firefly/Firefly.csproj -c Debug -p:Platform=x64
powershell -ExecutionPolicy Bypass -File scripts/test_phase45.ps1
```

Architecture notes are under [`docs/`](./docs). Use [`scripts/build_release.ps1`](./scripts/build_release.ps1) to create the audited release candidate.

## License and attribution

This project is based on [Scighost/Firefly](https://github.com/Scighost/Firefly) and is distributed under GPL-3.0. Live2D Cubism, character models, voice models, and other third-party assets remain under their respective terms. See [LICENSE](./LICENSE), [NOTICE](./NOTICE.md), and [MODEL_ASSETS](./MODEL_ASSETS.md).
