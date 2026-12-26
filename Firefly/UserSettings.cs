using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Firefly;

internal sealed class UserSettings
{
    public string ActiveCharacterId { get; set; } = "firefly";

    public bool PetMode { get; set; } = true;

    public bool AlwaysOnTop { get; set; } = true;

    public bool WindowLocked { get; set; }

    public double Scale { get; set; } = 0.5;

    public double Opacity { get; set; } = 1.0;

    public bool EnableF2Voice { get; set; } = true;

    public bool ShowSpeechBubble { get; set; } = true;

    public int BubbleDurationSeconds { get; set; } = 8;

    public int BubbleMaxLines { get; set; } = 4;

    public int BubbleMaxCharacters { get; set; } = 80;

    public string BubblePosition { get; set; } = BubblePositions.Auto;

    public string InputDeviceId { get; set; } = "default";

    public string OutputDeviceId { get; set; } = "default";

    public bool DebugMode { get; set; }

    public bool EnableProactiveEvents { get; set; } = true;

    public int ProactiveMaxEventsPerDay { get; set; } = 2;

    public double ProactiveMinimumIntervalHours { get; set; } = 8;

    public string ProactiveQuietHoursStart { get; set; } = "23:00";

    public string ProactiveQuietHoursEnd { get; set; } = "08:00";

    public double ProactiveMemoryCallbackProbability { get; set; } = 0.35;

    public double ProactiveAbsenceProbability { get; set; } = 0.18;

    /// <summary>0 off, 1 quiet, 2 balanced (default), 3 lively, 4 very talkative.</summary>
    public int ProactivityLevel { get; set; } = 2;

    public bool ProactiveVoice { get; set; } = true;

    public bool ProactiveActivityAwareness { get; set; } = true;

    public bool ProactiveShareWindowTitles { get; set; }

    public string GameCommentaryMode { get; set; } = "Normal";

    public bool GameCustomCommentaryFrequencyEnabled { get; set; }

    public int GameCommentaryTargetIntervalSeconds { get; set; } = 30;

    public int GameCommentaryMinimumIntervalSeconds { get; set; } = 20;

    public int GameCommentaryMaximumPerTenMinutes { get; set; } = 20;

    public double GameCommentaryMinimumScore { get; set; } = 0.42;

    public bool GameExperimentalAlwaysRespond { get; set; }

    public bool GameExperimentalDisableStaleRejection { get; set; }

    /// <summary>React briefly during cutscenes and dialogue instead of staying silent.</summary>
    public bool GameTalkDuringCutscenes { get; set; } = true;

    /// <summary>Seconds between screen observations; 0 = by commentary mode (Quiet 15, Normal 8, Chatty 5).</summary>
    public double GameVisionIntervalSeconds { get; set; }

    /// <summary>Vision requests allowed in flight at once (1–4).</summary>
    public int GameVisionConcurrency { get; set; } = 2;

    public bool GameBlockSpoilers { get; set; } = true;

    public bool GameBlockBackseatGaming { get; set; } = true;

    public bool YouTubeUseGameCommentarySettings { get; set; } = true;

    public string YouTubeCommentaryMode { get; set; } = "Normal";

    public bool YouTubeCustomCommentaryFrequencyEnabled { get; set; }

    public int YouTubeCommentaryTargetIntervalSeconds { get; set; } = 30;

    public int YouTubeCommentaryMinimumIntervalSeconds { get; set; } = 20;

    public int YouTubeCommentaryMaximumPerTenMinutes { get; set; } = 20;

    public double YouTubeCommentaryMinimumScore { get; set; } = 0.42;

    public bool YouTubeExperimentalAlwaysRespond { get; set; }

    public bool MinecraftChatIntegrationEnabled { get; set; } = true;

    /// <summary>The Minecraft teammate thinks of goals itself, proposes them and works on them.</summary>
    public bool MinecraftAutonomyEnabled { get; set; } = true;

    public int? PetWindowX { get; set; }

    public int? PetWindowY { get; set; }

    public void Normalize()
    {
        ActiveCharacterId = string.IsNullOrWhiteSpace(ActiveCharacterId)
            ? "firefly"
            : ActiveCharacterId.Trim().ToLowerInvariant();
        Scale = Math.Clamp(Scale, 0.35, 2.0);
        Opacity = Math.Clamp(Opacity, 0.0, 1.0);
        BubbleDurationSeconds = Math.Clamp(BubbleDurationSeconds, 2, 30);
        BubbleMaxLines = Math.Clamp(BubbleMaxLines, 2, 6);
        BubbleMaxCharacters = Math.Clamp(BubbleMaxCharacters, 40, 160);
        BubblePosition = BubblePositions.Normalize(BubblePosition);
        InputDeviceId = string.IsNullOrWhiteSpace(InputDeviceId) ? "default" : InputDeviceId;
        OutputDeviceId = string.IsNullOrWhiteSpace(OutputDeviceId) ? "default" : OutputDeviceId;
        ProactiveMaxEventsPerDay = Math.Clamp(ProactiveMaxEventsPerDay, 0, 12);
        ProactiveMinimumIntervalHours = Math.Clamp(ProactiveMinimumIntervalHours, 0.25, 168);
        ProactiveQuietHoursStart = NormalizeTime(ProactiveQuietHoursStart, "23:00");
        ProactiveQuietHoursEnd = NormalizeTime(ProactiveQuietHoursEnd, "08:00");
        ProactiveMemoryCallbackProbability = Math.Clamp(ProactiveMemoryCallbackProbability, 0, 1);
        ProactiveAbsenceProbability = Math.Clamp(ProactiveAbsenceProbability, 0, 1);
        ProactivityLevel = Math.Clamp(ProactivityLevel, 0, 4);
        GameVisionIntervalSeconds = GameVisionIntervalSeconds <= 0 ? 0 : Math.Clamp(GameVisionIntervalSeconds, 1, 120);
        GameVisionConcurrency = Math.Clamp(GameVisionConcurrency, 1, 4);
        GameCommentaryMode = NormalizeGameCommentaryMode(GameCommentaryMode);
        GameCommentaryTargetIntervalSeconds = Math.Clamp(GameCommentaryTargetIntervalSeconds, 10, 600);
        GameCommentaryMinimumIntervalSeconds = Math.Clamp(
            GameCommentaryMinimumIntervalSeconds,
            5,
            GameCommentaryTargetIntervalSeconds);
        GameCommentaryMaximumPerTenMinutes = Math.Clamp(GameCommentaryMaximumPerTenMinutes, 1, 60);
        GameCommentaryMinimumScore = Math.Clamp(GameCommentaryMinimumScore, 0.20, 0.90);
        YouTubeCommentaryMode = NormalizeGameCommentaryMode(YouTubeCommentaryMode);
        YouTubeCommentaryTargetIntervalSeconds = Math.Clamp(YouTubeCommentaryTargetIntervalSeconds, 10, 600);
        YouTubeCommentaryMinimumIntervalSeconds = Math.Clamp(
            YouTubeCommentaryMinimumIntervalSeconds,
            5,
            YouTubeCommentaryTargetIntervalSeconds);
        YouTubeCommentaryMaximumPerTenMinutes = Math.Clamp(YouTubeCommentaryMaximumPerTenMinutes, 1, 60);
        YouTubeCommentaryMinimumScore = Math.Clamp(YouTubeCommentaryMinimumScore, 0.20, 0.90);
    }

    private static string NormalizeTime(string? value, string fallback) =>
        TimeOnly.TryParse(value, out TimeOnly parsed) ? parsed.ToString("HH:mm") : fallback;

    private static string NormalizeGameCommentaryMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "quiet" => "Quiet",
        "chatty" => "Chatty",
        _ => "Normal",
    };
}

internal static class BubblePositions
{
    public const string Auto = "Auto";
    public const string Top = "Top";
    public const string Side = "Side";

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "top" => Top,
        "side" => Side,
        _ => Auto,
    };
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UserSettings))]
internal partial class UserSettingsJsonContext : JsonSerializerContext;

internal static class UserSettingsStore
{
    private static readonly object Gate = new();

    public static string SettingsPath { get; } = ResolveSettingsPath();

    public static UserSettings Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath);
                    UserSettings settings = JsonSerializer.Deserialize(
                        json,
                        UserSettingsJsonContext.Default.UserSettings) ?? new UserSettings();
                    settings.Normalize();
                    return settings;
                }
            }
            catch
            {
                // A malformed or temporarily inaccessible UI settings file must
                // never prevent the companion from starting.
            }

            return new UserSettings();
        }
    }

    public static void Save(UserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();

        lock (Gate)
        {
            try
            {
                string? directory = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string temporaryPath = SettingsPath + ".tmp";
                string json = JsonSerializer.Serialize(
                    settings,
                    UserSettingsJsonContext.Default.UserSettings);
                File.WriteAllText(temporaryPath, json);
                File.Move(temporaryPath, SettingsPath, true);
            }
            catch
            {
                // UI preferences are best-effort and must not break chat, voice,
                // rendering, or shutdown if the install directory is read-only.
            }
        }
    }

    private static string ResolveSettingsPath()
    {
        string workingDirectoryConfig = Path.Combine(Environment.CurrentDirectory, "config");
        if (Directory.Exists(workingDirectoryConfig))
            return Path.Combine(workingDirectoryConfig, "user-settings.json");

        return Path.Combine(AppContext.BaseDirectory, "config", "user-settings.json");
    }
}
