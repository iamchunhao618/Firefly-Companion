using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Firefly.Companion;

internal sealed record CompanionSettings
{
    public required string FastLlmBaseUrl { get; init; }
    public required string FastLlmApiKey { get; init; }
    public required string FastLlmModel { get; init; }
    public required string AdvancedLlmBaseUrl { get; init; }
    public required string AdvancedLlmApiKey { get; init; }
    public required string AdvancedLlmModel { get; init; }
    public required string GptSovitsUrl { get; init; }
    public required string GptSovitsRefAudio { get; init; }
    public required string GptSovitsPromptText { get; init; }
    public required string GptSovitsPromptLang { get; init; }
    public required string CharacterConfigPath { get; init; }
    public required string AudioOutputDirectory { get; init; }
    public required string LongTermMemoryDatabasePath { get; init; }
    public required string MemoryEmbeddingBaseUrl { get; init; }
    public required string MemoryEmbeddingApiKey { get; init; }
    public required string MemoryEmbeddingModel { get; init; }
    public required string EmotionMapPath { get; init; }
    public required string WhisperUrl { get; init; }
    public required string WhisperLanguage { get; init; }
    public int HistoryMessageLimit { get; init; }
    public int MemoryWriteIntervalTurns { get; init; }
    public int MemoryRetrievalLimit { get; init; }
    public int MemoryEmbeddingTimeoutSeconds { get; init; }
    public bool AvatarLlmPlannerEnabled { get; init; }
    public bool VoiceInputEnabled { get; init; }
    public int WhisperMinimumRecordingMilliseconds { get; init; }
    public int WhisperTimeoutSeconds { get; init; }
    public int TtsStreamingMode { get; init; }
    public double Temperature { get; init; }

    public bool IsLlmConfigured =>
        !string.IsNullOrWhiteSpace(FastLlmBaseUrl) &&
        !string.IsNullOrWhiteSpace(FastLlmModel);

    public bool IsMemoryEmbeddingConfigured =>
        !string.IsNullOrWhiteSpace(MemoryEmbeddingBaseUrl) &&
        !string.IsNullOrWhiteSpace(MemoryEmbeddingModel);

    public bool IsAdvancedLlmConfigured =>
        !string.IsNullOrWhiteSpace(AdvancedLlmBaseUrl) &&
        !string.IsNullOrWhiteSpace(AdvancedLlmModel);

    public static CompanionSettings Load()
    {
        string? envPath = FindEnvFile();
        string root = envPath is null
            ? Environment.CurrentDirectory
            : Path.GetDirectoryName(envPath)!;
        Dictionary<string, string> fileValues = envPath is null
            ? []
            : ReadEnvFile(envPath);

        string Get(string key, string fallback = "")
        {
            string? environmentValue = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(environmentValue))
                return environmentValue.Trim();
            return fileValues.TryGetValue(key, out string? fileValue)
                ? fileValue
                : fallback;
        }

        string Resolve(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value))
                return value;
            return Path.GetFullPath(Path.Combine(root, value));
        }

        return new CompanionSettings
        {
            FastLlmBaseUrl = Get("FAST_LLM_BASE_URL"),
            FastLlmApiKey = Get("FAST_LLM_API_KEY"),
            FastLlmModel = Get("FAST_LLM_MODEL"),
            AdvancedLlmBaseUrl = Get("ADVANCED_LLM_BASE_URL"),
            AdvancedLlmApiKey = Get("ADVANCED_LLM_API_KEY"),
            AdvancedLlmModel = Get("ADVANCED_LLM_MODEL"),
            GptSovitsUrl = Get("GPT_SOVITS_URL", "http://127.0.0.1:9880"),
            GptSovitsRefAudio = Resolve(Get(
                "GPT_SOVITS_REF_AUDIO",
                ".runtime/GPT-SoVITS/samples/sample_1.wav")),
            GptSovitsPromptText = Get(
                "GPT_SOVITS_PROMPT_TEXT",
                "谢谢你，我们快去体验一下附近的游乐设施吧，目标就暂定为——用光所有代币！"),
            GptSovitsPromptLang = Get("GPT_SOVITS_PROMPT_LANG", "zh"),
            CharacterConfigPath = Resolve(Get("CHARACTER_CONFIG", "config/character.yaml")),
            AudioOutputDirectory = Resolve(Get("TTS_OUTPUT_DIR", "artifacts/audio")),
            LongTermMemoryDatabasePath = Resolve(Get("LONG_TERM_MEMORY_DB", "data/firefly-memory.sqlite3")),
            MemoryEmbeddingBaseUrl = Get("MEMORY_EMBEDDING_BASE_URL"),
            MemoryEmbeddingApiKey = Get("MEMORY_EMBEDDING_API_KEY", Get("FAST_LLM_API_KEY")),
            MemoryEmbeddingModel = Get("MEMORY_EMBEDDING_MODEL"),
            EmotionMapPath = Resolve(Get("EMOTION_MAP_CONFIG", "config/emotion_map.yaml")),
            WhisperUrl = Get("WHISPER_URL", "http://127.0.0.1:10300"),
            WhisperLanguage = Get("WHISPER_LANGUAGE", "zh"),
            HistoryMessageLimit = ParseInt(Get("WORKING_MEMORY_MESSAGES"), 30, 2, 100),
            MemoryWriteIntervalTurns = ParseInt(Get("MEMORY_WRITE_INTERVAL_TURNS"), 3, 1, 20),
            MemoryRetrievalLimit = ParseInt(Get("MEMORY_RETRIEVAL_LIMIT"), 6, 1, 12),
            MemoryEmbeddingTimeoutSeconds = ParseInt(Get("MEMORY_EMBEDDING_TIMEOUT_SECONDS"), 5, 2, 60),
            AvatarLlmPlannerEnabled = ParseBool(Get("AVATAR_LLM_PLANNER_ENABLED", "true"), true),
            VoiceInputEnabled = ParseBool(Get("VOICE_INPUT_ENABLED", "true"), true),
            WhisperMinimumRecordingMilliseconds = ParseInt(Get("WHISPER_MIN_RECORDING_MS"), 350, 150, 5_000),
            WhisperTimeoutSeconds = ParseInt(Get("WHISPER_TIMEOUT_SECONDS"), 90, 10, 300),
            TtsStreamingMode = ParseInt(Get("GPT_SOVITS_STREAMING_MODE"), 1, 0, 3),
            Temperature = ParseDouble(Get("FAST_LLM_TEMPERATURE"), 0.8, 0, 2)
        };
    }

    private static string? FindEnvFile()
    {
        string? explicitPath = Environment.GetEnvironmentVariable("COMPANION_ENV_FILE");
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        string currentPath = Path.Combine(Environment.CurrentDirectory, ".env");
        if (File.Exists(currentPath))
            return currentPath;

        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && directory is not null; i++, directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, ".env");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static Dictionary<string, string> ReadEnvFile(string path)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (string sourceLine in File.ReadLines(path))
        {
            string line = sourceLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            int separator = line.IndexOf('=');
            if (separator <= 0)
                continue;
            string key = line[..separator].Trim();
            string value = line[(separator + 1)..].Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') ||
                 (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }
            values[key] = value;
        }
        return values;
    }

    private static int ParseInt(string value, int fallback, int minimum, int maximum) =>
        int.TryParse(value, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;

    private static double ParseDouble(string value, double fallback, double minimum, double maximum) =>
        double.TryParse(value, CultureInfo.InvariantCulture, out double parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;

    private static bool ParseBool(string value, bool fallback) =>
        bool.TryParse(value, out bool parsed) ? parsed : fallback;
}
