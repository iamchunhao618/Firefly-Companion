# Firefly Companion preview package

This is a dependency-safe preview candidate, not a complete one-click distribution.

To respect third-party licensing, this archive intentionally excludes:

- `Live2DCubismCore.dll`;
- Live2D character models, textures, motions, and audio;
- GPT-SoVITS weights and reference audio;
- Whisper model files;
- API keys, memory databases, calendars, logs, and personal settings.

## Before launching

1. Install the x64 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
2. Download Cubism SDK for Native from the official Live2D website after reviewing its terms. Place `Live2DCubismCore.dll` beside `FireflyCompanion.exe`.
3. Put a legally obtained compatible Live2D model under `model/`. The default model name is `FileReferences_Moc_0`.
4. Copy `.env.example` to `.env` and enter your OpenAI-compatible LLM configuration.
5. Configure a reachable GPT-SoVITS service. For local voice and speech recognition, prepare the expected `.runtime/GPT-SoVITS`, `.runtime/gpt-venv`, and Whisper dependencies described in the repository documentation.
6. Double-click `Start Firefly Companion.bat`.

The application will not render a character without the Core DLL and model files. Voice replies require a working GPT-SoVITS endpoint.

Repository: https://github.com/iamchunhao618/Firefly-Companion

License and asset boundaries: `LICENSE`, `NOTICE.md`, and `MODEL_ASSETS.md`.
