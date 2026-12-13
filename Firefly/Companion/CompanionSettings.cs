using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Firefly.Companion.Characters;

namespace Firefly.Companion;

internal sealed record CompanionSettings
{
    public required string ProjectRoot { get; init; }
    public required CharacterProfile CharacterProfile { get; init; }
    public required bool IsActiveCharacterExplicit { get; init; }
    public required bool UsedCharacterFallback { get; init; }
    public string? CharacterProfileDiagnostic { get; init; }
    public IReadOnlyList<string> ProfileOverrideKeys { get; init; } = [];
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
    public required bool GptSovitsRefFree { get; init; }
    public required string GptSovitsConfigPath { get; init; }
    public required int GptSovitsSeed { get; init; }
    public required string CharacterConfigPath { get; init; }
    public required string AvatarDirectory { get; init; }
    public required string AvatarModelName { get; init; }
    public required string AudioOutputDirectory { get; init; }
    public required string LongTermMemoryDatabasePath { get; init; }
    public required string MemoryEmbeddingBaseUrl { get; init; }
    public required string MemoryEmbeddingApiKey { get; init; }
    public required string MemoryEmbeddingModel { get; init; }
    public required string EmotionMapPath { get; init; }
    public required string WhisperUrl { get; init; }
    public required string WhisperLanguage { get; init; }
    public required string VisionProvider { get; init; }
    public required string VisionBaseUrl { get; init; }
    public required string VisionApiKey { get; init; }
    public required string VisionModel { get; init; }
    public required string YouTubeObserverBaseUrl { get; init; }
    public required string YouTubeObserverApiKey { get; init; }
    public required string YouTubeObserverModel { get; init; }
    public required string ToolPermissionsPath { get; init; }
    public required string SearchProvider { get; init; }
    public required string SearchBaseUrl { get; init; }
    public required string SearchApiKey { get; init; }
    public required string SearchEngine { get; init; }
    public required string CalendarProvider { get; init; }
    public required string CalendarIcsPath { get; init; }
    public required string WeatherProvider { get; init; }
    public required string WeatherDefaultLocation { get; init; }
    public required string WeatherGeocodingBaseUrl { get; init; }
    public required string WeatherForecastBaseUrl { get; init; }
    public int HistoryMessageLimit { get; init; }
    public int MemoryWriteIntervalTurns { get; init; }
    public int MemoryRetrievalLimit { get; init; }
    public int MemoryEmbeddingTimeoutSeconds { get; init; }
    public bool AvatarLlmPlannerEnabled { get; init; }
    public bool VoiceInputEnabled { get; init; }
    public int WhisperMinimumRecordingMilliseconds { get; init; }
    public int WhisperTimeoutSeconds { get; init; }
    public bool VisionEnabled { get; init; }
    public bool VisionSaveImages { get; init; }
    public int VisionMaxWidth { get; init; }
    public int VisionMaxHeight { get; init; }
    public int VisionJpegQuality { get; init; }
    public int VisionTimeoutSeconds { get; init; }
    /// <summary>Vision model for game / video watching (GAME_VISION_MODEL); blank = VISION_MODEL.</summary>
    public string GameVisionModel { get; init; } = string.Empty;
    /// <summary>Per-request timeout while watching games; short so one slow answer does not stall the session.</summary>
    public int GameVisionTimeoutSeconds { get; init; } = 25;
    public int GameVisionMaxTokens { get; init; } = 500;
    public int VisionMaxInputMb { get; init; }
    public int YouTubeObserverTimeoutSeconds { get; init; }
    public bool SearchEnabled { get; init; }
    public int SearchResultCount { get; init; }
    public int SearchTimeoutSeconds { get; init; }
    public bool CalendarEnabled { get; init; }
    public bool WeatherEnabled { get; init; }
    public int WeatherTimeoutSeconds { get; init; }
    public int TtsStreamingMode { get; init; }
    public double Temperature { get; init; }
    /// <summary>Always "v4" (memory graph). Kept for existing callers; the v3 engine was removed.</summary>
    public string MemoryEngine { get; init; } = "v4";
    /// <summary>Folder with the local bge-small-zh ONNX model; blank disables local embeddings.</summary>
    public string MemoryLocalModelDirectory { get; init; } = "";
    /// <summary>Characters of verbatim recent turns before older turns are folded into a summary.</summary>
    public int ContextHistoryCharBudget { get; init; } = 6000;
    public bool AffectEnabled { get; init; } = true;

    public bool IsLlmConfigured =>
        !string.IsNullOrWhiteSpace(FastLlmBaseUrl) &&
        !string.IsNullOrWhiteSpace(FastLlmModel);

    public bool IsMemoryEmbeddingConfigured =>
        !string.IsNullOrWhiteSpace(MemoryEmbeddingBaseUrl) &&
        !string.IsNullOrWhiteSpace(MemoryEmbeddingModel);

    public bool IsAdvancedLlmConfigured =>
        !string.IsNullOrWhiteSpace(AdvancedLlmBaseUrl) &&
        !string.IsNullOrWhiteSpace(AdvancedLlmModel);

    public bool IsVisionConfigured =>
        VisionEnabled &&
        !string.IsNullOrWhiteSpace(VisionBaseUrl) &&
        !string.IsNullOrWhiteSpace(VisionModel);

    public bool IsSearchConfigured =>
        !string.IsNullOrWhiteSpace(SearchBaseUrl) &&
        !string.IsNullOrWhiteSpace(SearchApiKey);

    public bool IsYouTubeObserverConfigured =>
        !string.IsNullOrWhiteSpace(YouTubeObserverBaseUrl) &&
        !string.IsNullOrWhiteSpace(YouTubeObserverApiKey) &&
        !string.IsNullOrWhiteSpace(YouTubeObserverModel);

    public static CompanionSettings Load(string? persistedActiveCharacterId = null)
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
            return fileValues.TryGetValue(key, out string? fileValue) && !string.IsNullOrWhiteSpace(fileValue)
                ? fileValue
                : fallback;
        }

        string Resolve(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value))
                return value;
            return Path.GetFullPath(Path.Combine(root, value));
        }

        string GetWithFallbackKey(string key, string fallbackKey)
        {
            string value = Get(key);
            return string.IsNullOrWhiteSpace(value) ? Get(fallbackKey) : value;
        }

        bool HasConfiguredValue(string key)
        {
            string? environmentValue = Environment.GetEnvironmentVariable(key);
            return !string.IsNullOrWhiteSpace(environmentValue) ||
                (fileValues.TryGetValue(key, out string? fileValue) && !string.IsNullOrWhiteSpace(fileValue));
        }

        string configuredCharacterId = Get("ACTIVE_CHARACTER");
        bool isActiveCharacterExplicit = !string.IsNullOrWhiteSpace(configuredCharacterId);
        CharacterProfileSelection characterSelection = CharacterProfileRegistry.Select(
            root,
            isActiveCharacterExplicit ? configuredCharacterId : persistedActiveCharacterId);
        CharacterProfile profile = characterSelection.Profile;
        string[] profileOverrideKeys =
        [
            "CHARACTER_CONFIG",
            "AVATAR_DIRECTORY",
            "AVATAR_MODEL_NAME",
            "EMOTION_MAP_CONFIG",
            "LONG_TERM_MEMORY_DB",
            "GPT_SOVITS_CONFIG",
            "GPT_SOVITS_REF_AUDIO",
            "GPT_SOVITS_PROMPT_TEXT",
            "GPT_SOVITS_PROMPT_LANG",
            "GPT_SOVITS_REF_FREE",
            "GPT_SOVITS_SEED",
        ];

        return new CompanionSettings
        {
            ProjectRoot = root,
            CharacterProfile = profile,
            IsActiveCharacterExplicit = isActiveCharacterExplicit,
            UsedCharacterFallback = characterSelection.UsedFallback,
            CharacterProfileDiagnostic = characterSelection.Diagnostic,
            ProfileOverrideKeys = profileOverrideKeys.Where(HasConfiguredValue).ToArray(),
            FastLlmBaseUrl = Get("FAST_LLM_BASE_URL"),
            FastLlmApiKey = Get("FAST_LLM_API_KEY"),
            FastLlmModel = Get("FAST_LLM_MODEL"),
            AdvancedLlmBaseUrl = Get("ADVANCED_LLM_BASE_URL"),
            AdvancedLlmApiKey = Get("ADVANCED_LLM_API_KEY"),
            AdvancedLlmModel = Get("ADVANCED_LLM_MODEL"),
            GptSovitsUrl = Get("GPT_SOVITS_URL", profile.GptSovitsUrl),
            GptSovitsRefAudio = Resolve(Get(
                "GPT_SOVITS_REF_AUDIO",
                profile.GptSovitsRefAudio)),
            GptSovitsPromptText = Get(
                "GPT_SOVITS_PROMPT_TEXT",
                profile.GptSovitsPromptText),
            GptSovitsPromptLang = Get("GPT_SOVITS_PROMPT_LANG", profile.GptSovitsPromptLang),
            GptSovitsRefFree = ParseBool(
                Get("GPT_SOVITS_REF_FREE", profile.GptSovitsRefFree.ToString(CultureInfo.InvariantCulture)),
                profile.GptSovitsRefFree),
            GptSovitsConfigPath = Resolve(Get("GPT_SOVITS_CONFIG", profile.GptSovitsConfigPath)),
            GptSovitsSeed = ParseInt(
                Get("GPT_SOVITS_SEED", profile.GptSovitsSeed.ToString(CultureInfo.InvariantCulture)),
                profile.GptSovitsSeed,
                -1,
                int.MaxValue),
            CharacterConfigPath = Resolve(Get("CHARACTER_CONFIG", profile.CharacterConfigPath)),
            AvatarDirectory = Resolve(Get("AVATAR_DIRECTORY", profile.AvatarDirectory)),
            AvatarModelName = Get("AVATAR_MODEL_NAME", profile.AvatarModelName),
            AudioOutputDirectory = Resolve(Get("TTS_OUTPUT_DIR", "artifacts/audio")),
            LongTermMemoryDatabasePath = Resolve(Get("LONG_TERM_MEMORY_DB", profile.MemoryDatabasePath)),
            MemoryEmbeddingBaseUrl = Get("MEMORY_EMBEDDING_BASE_URL"),
            MemoryEmbeddingApiKey = Get("MEMORY_EMBEDDING_API_KEY", Get("FAST_LLM_API_KEY")),
            MemoryEmbeddingModel = Get("MEMORY_EMBEDDING_MODEL"),
            EmotionMapPath = Resolve(Get("EMOTION_MAP_CONFIG", profile.EmotionMapPath)),
            WhisperUrl = Get("WHISPER_URL", "http://127.0.0.1:10300"),
            WhisperLanguage = Get("WHISPER_LANGUAGE", "zh"),
            VisionProvider = Get("VISION_PROVIDER", "deepseek"),
            VisionBaseUrl = GetWithFallbackKey("VISION_BASE_URL", "FAST_LLM_BASE_URL"),
            VisionApiKey = GetWithFallbackKey("VISION_API_KEY", "FAST_LLM_API_KEY"),
            VisionModel = Get("VISION_MODEL", "deepseek-v4-flash-vision-exp"),
            YouTubeObserverBaseUrl = Get("YOUTUBE_OBSERVER_BASE_URL", "https://openrouter.ai/api/v1"),
            YouTubeObserverApiKey = Get("YOUTUBE_OBSERVER_API_KEY", Get("OPENROUTER_API_KEY")),
            YouTubeObserverModel = Get("YOUTUBE_OBSERVER_MODEL", "google/gemini-3.7-flash"),
            ToolPermissionsPath = Resolve(Get("TOOL_PERMISSIONS_FILE", "config/tool_permissions.json")),
            SearchProvider = Get("SEARCH_PROVIDER", "glm"),
            SearchBaseUrl = Get("SEARCH_BASE_URL", "https://open.bigmodel.cn/api/paas/v4"),
            SearchApiKey = Get("SEARCH_API_KEY"),
            SearchEngine = Get("SEARCH_ENGINE", "search_pro"),
            CalendarProvider = Get("CALENDAR_PROVIDER", "ics"),
            CalendarIcsPath = Resolve(Get("CALENDAR_ICS_PATH")),
            WeatherProvider = Get("WEATHER_PROVIDER", "open_meteo"),
            WeatherDefaultLocation = Get("WEATHER_DEFAULT_LOCATION"),
            WeatherGeocodingBaseUrl = Get("WEATHER_GEOCODING_BASE_URL", "https://geocoding-api.open-meteo.com/v1"),
            WeatherForecastBaseUrl = Get("WEATHER_FORECAST_BASE_URL", "https://api.open-meteo.com/v1/forecast"),
            HistoryMessageLimit = ParseInt(Get("WORKING_MEMORY_MESSAGES"), 30, 2, 100),
            MemoryWriteIntervalTurns = ParseInt(Get("MEMORY_WRITE_INTERVAL_TURNS"), 3, 1, 20),
            MemoryRetrievalLimit = ParseInt(Get("MEMORY_RETRIEVAL_LIMIT"), 6, 1, 12),
            MemoryEmbeddingTimeoutSeconds = ParseInt(Get("MEMORY_EMBEDDING_TIMEOUT_SECONDS"), 5, 2, 60),
            AvatarLlmPlannerEnabled = ParseBool(Get("AVATAR_LLM_PLANNER_ENABLED", "true"), true),
            VoiceInputEnabled = ParseBool(Get("VOICE_INPUT_ENABLED", "true"), true),
            WhisperMinimumRecordingMilliseconds = ParseInt(Get("WHISPER_MIN_RECORDING_MS"), 350, 150, 5_000),
            WhisperTimeoutSeconds = ParseInt(Get("WHISPER_TIMEOUT_SECONDS"), 90, 10, 300),
            VisionEnabled = ParseBool(Get("VISION_ENABLED", "true"), true),
            VisionSaveImages = ParseBool(Get("VISION_SAVE_IMAGES", "false"), false),
            VisionMaxWidth = ParseInt(Get("VISION_MAX_WIDTH"), 1280, 320, 4096),
            VisionMaxHeight = ParseInt(Get("VISION_MAX_HEIGHT"), 1280, 320, 4096),
            VisionJpegQuality = ParseInt(Get("VISION_JPEG_QUALITY"), 85, 40, 100),
            VisionTimeoutSeconds = ParseInt(Get("VISION_TIMEOUT_SECONDS"), 60, 10, 300),
            GameVisionModel = Get("GAME_VISION_MODEL"),
            GameVisionTimeoutSeconds = ParseInt(Get("GAME_VISION_TIMEOUT_SECONDS"), 25, 5, 120),
            GameVisionMaxTokens = ParseInt(Get("GAME_VISION_MAX_TOKENS"), 500, 200, 2000),
            VisionMaxInputMb = ParseInt(Get("VISION_MAX_INPUT_MB"), 20, 1, 100),
            YouTubeObserverTimeoutSeconds = ParseInt(Get("YOUTUBE_OBSERVER_TIMEOUT_SECONDS"), 240, 30, 900),
            SearchEnabled = ParseBool(Get("SEARCH_ENABLED", "true"), true),
            SearchResultCount = ParseInt(Get("SEARCH_RESULT_COUNT"), 6, 1, 20),
            SearchTimeoutSeconds = ParseInt(Get("SEARCH_TIMEOUT_SECONDS"), 20, 3, 120),
            CalendarEnabled = ParseBool(Get("CALENDAR_ENABLED", "false"), false),
            WeatherEnabled = ParseBool(Get("WEATHER_ENABLED", "true"), true),
            WeatherTimeoutSeconds = ParseInt(Get("WEATHER_TIMEOUT_SECONDS"), 15, 3, 60),
            TtsStreamingMode = ParseInt(Get("GPT_SOVITS_STREAMING_MODE"), 1, 0, 3),
            Temperature = ParseDouble(Get("FAST_LLM_TEMPERATURE"), 0.8, 0, 2),
            MemoryEngine = "v4", // v3 retrieval was removed; MEMORY_ENGINE is ignored
            MemoryLocalModelDirectory = Resolve(Get("MEMORY_LOCAL_EMBEDDING_DIR", ".runtime/models/bge-small-zh-v1.5")),
            ContextHistoryCharBudget = ParseInt(Get("CONTEXT_HISTORY_CHAR_BUDGET"), 6000, 1500, 40000),
            AffectEnabled = ParseBool(Get("AFFECT_ENABLED", "true"), true)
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
