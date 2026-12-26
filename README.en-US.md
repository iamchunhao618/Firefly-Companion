# Firefly Companion

> A Live2D desktop AI companion that can listen, see, speak, remember, and start conversations on its own.

[简体中文](./README.md) · [English](./README.en-US.md) · [User guide](./guidance_manuel.md) · [Developer docs](./docs)

Firefly Companion combines a Live2D desktop pet with streaming LLM responses, GPT-SoVITS, local speech recognition, long-term memory, emotional state, vision, proactive interaction, and permission-controlled real-world tools. The character stays in focus while chat and controls remain tucked away until needed.

> [!IMPORTANT]
> `v0.9.0-preview.1` does not redistribute Live2D Cubism Core, character models, textures, motion audio, GPT-SoVITS weights, or reference audio. Only use assets you are licensed to obtain and use. See [Model and asset notice](./MODEL_ASSETS.md).

## Features

| Capability | How it works |
| --- | --- |
| Text and streaming voice | Replies stream into GPT-SoVITS and Live2D lip sync |
| Push to talk | Hold `F2`, speak, then release to transcribe locally (faster-whisper by default, SenseVoice optional) |
| Long-term memory | Names, preferences, projects, plans, and experiences. New facts replace old ones and keep their history. Retrieval runs locally, and anything left unprocessed at exit is caught up on the next start |
| Emotional state | Each character has a baseline mood. Praise, sadness, or conflict briefly affects tone, playfulness, and emoticons, then fades over a few turns |
| Relationship state | Familiarity and conversational style evolve slowly over time |
| Avatar behavior | Replies drive bounded expressions, motions, and RMS lip sync |
| Vision | Share an image, clipboard image, screen, or active window explicitly |
| Proactive interaction | The character speaks up to greet you, welcome you back, suggest a break, follow up on plans, or continue a topic. It tries not to interrupt meetings, full-screen games, or quiet hours, and backs off when ignored |
| External tools | Permission-gated time, weather, search, and read-only ICS calendar |

## Experimental modes

| Mode | What it does | Boundaries |
| --- | --- | --- |
| Game companion | Watches a window you select, reacts, asks questions, chats, and remembers what happened in the session. Recovers from vision API errors and interrupted capture | Captures only after you select a window and start. No game audio, no game control, no raw frames saved |
| Minecraft teammate | Joins Java Edition as a second player through a local Mineflayer bridge. Gathers, crafts, smelts, equips, and fights hostile mobs, follows you when idle, and proposes its own goals and discusses them with you | Intended for your own LAN or private server. The model only produces bounded plans run by allowlisted skills. No arbitrary code, server commands, or attacks on players |
| YouTube companion | Builds a sparse timeline of a public video and reacts to the actual playback position | Reads only the playback state it needs. No account data, comments, recommendations, or history |

Autonomous play is on by default in the Minecraft menu and can be turned off there. Your commands always take priority over the teammate's own goals. It cannot yet walk back to remembered places, manage chests, or build structures, and long autonomous sessions in real terrain are still being validated.

See the [Phase 10 roadmap and manual test guide](./docs/phase-10-proactive-companion-roadmap.md) and the [Minecraft architecture notes](./docs/minecraft-teammate-research-2026-12.md) (both in Chinese).

## Quick start from source

Requirements:

- Windows 10 1809 (build 17763) or newer, x64 recommended;
- [.NET 10 SDK](https://dotnet.microsoft.com/download);
- Live2D Cubism SDK for Native, with `Live2DCubismCore.dll` placed in `Live2DCSharpSDK/Live2DCSharpSDK.Framework/`;
- a legally obtained Live2D model in the repository's `model/` directory;
- an OpenAI-compatible LLM endpoint and a working GPT-SoVITS service;
- Node.js 22 or newer, only for the Minecraft and YouTube modes;
- recommended: the int8 ONNX build of `bge-small-zh-v1.5` (`model_int8.onnx` and `vocab.txt`, about 24 MB) in `.runtime/models/bge-small-zh-v1.5/`. Without it, memory search falls back to a weaker method.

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

When upgrading, the first start backs up the memory database to `*.pre-v4.bak` in the same folder and then migrates it.

## Everyday controls

- Hover the character to reveal the compact toolbar.
- Right-click for chat, voice, vision, history, memory, and settings.
- Hold `F2` to speak; release to send.
- Choose how talkative the character is in settings, from quiet to very talkative. Finer rules are in [`config/proactive.json`](./config/proactive.json).
- Say “先别说话” to pause proactive messages for an hour, and “我忙完了” to resume.
- Use `launch_relationship_lab.bat` to edit memories, inspect emotional state, simulate whether the character would speak now, and adjust commentary frequency.

## Privacy boundaries

- Credentials stay in the ignored `.env` file. Memory, relationship and emotional state, and proactive history are stored in local SQLite.
- Conversation text, and the content needed for memory processing, proactive messages, and Minecraft goal planning, is sent to the LLM service you configure. These features make additional model calls in the background.
- Proactive interaction reads system idle time and the foreground program to tell work, games, and meetings apart. Window titles are not sent or stored by default. If you enable sharing them with the character, they go to the LLM and are kept in the local proactive history.
- Images and game frames are not retained by default. After a game session of more than five minutes, a text summary is added to long-term memory, and text descriptions of what was seen are written to a local log.
- Search, weather, and calendar tools require explicit permission, and their output is treated as untrusted, turn-scoped context.
- The app does not continuously record audio, capture the screen without your action, or perform unrestricted background networking.

## Character profiles and local assets

Firefly is the default character. The **Current character** setting is applied on the next launch; `ACTIVE_CHARACTER` in `.env` takes precedence when an explicit startup selection is needed. A profile points the persona, Live2D model, emotion map, TTS reference details, and long-term-memory database to local paths. Whether characters share relationship, event, or long-term-memory state is determined by each profile's `memory_database` setting; the checked-in March 7th profile intentionally shares the established Firefly data. A persona can be written as a set of Markdown modules; see [`config/characters/march7/persona/`](./config/characters/march7/persona).

Third-party character assets belong only in the Git-ignored `.runtime/characters/<character-id>/` directory. The March 7th profile reserves `.runtime/characters/march7/avatar/` and `.runtime/characters/march7/voice/`; obtain any resources directly from their author under terms that permit your local use, then fill in the actual `model3.json` basename. Copy `config/characters/march7/emotion_map.example.yaml` to `.runtime/characters/march7/avatar/emotion_map.yaml` and map its real expression and motion names there. Never commit models, textures, motions, voice weights, reference audio, or local SQLite databases, and never package them in a release.

## Release status

A Windows x64 preview candidate is prepared without restricted assets and requires the x64 .NET 10 Desktop Runtime. Because Live2D has separate publication requirements for Cubism Core and AI/chatbot or expandable applications, binary releases remain drafts until the applicable publication terms are confirmed. Source builds require users to obtain Cubism Core and licensed model assets themselves.

## Build and test

```powershell
dotnet build Firefly/Firefly.csproj -c Debug -p:Platform=x64
powershell -ExecutionPolicy Bypass -File scripts/test_phase45.ps1

# game companion and Minecraft
dotnet run --project tools/GameCompanionSmoke -c Release
dotnet run --project tools/MinecraftBrainSmoke -c Release
npm --prefix tools/MinecraftAgentBridge ci
npm --prefix tools/MinecraftAgentBridge test
```

Architecture notes are under [`docs/`](./docs). Use [`scripts/build_release.ps1`](./scripts/build_release.ps1) to create the audited release candidate.

## License and attribution

This project is based on [Scighost/Firefly](https://github.com/Scighost/Firefly) and is distributed under GPL-3.0. Live2D Cubism, character models, voice models, and other third-party assets remain under their respective terms. See [LICENSE](./LICENSE), [NOTICE](./NOTICE.md), and [MODEL_ASSETS](./MODEL_ASSETS.md).
