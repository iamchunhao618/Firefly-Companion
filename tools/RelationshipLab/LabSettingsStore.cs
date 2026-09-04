using Firefly.Companion.Events;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Firefly.RelationshipLab;

internal sealed record GameCommentaryLabSettings(
    bool CustomFrequencyEnabled,
    int TargetIntervalSeconds,
    int MinimumIntervalSeconds,
    int MaximumPerTenMinutes,
    double MinimumScore,
    bool ExperimentalAlwaysRespond = false,
    bool ExperimentalDisableStaleRejection = false)
{
    public GameCommentaryLabSettings Normalize()
    {
        int target = Math.Clamp(TargetIntervalSeconds, 10, 600);
        return this with
        {
            TargetIntervalSeconds = target,
            MinimumIntervalSeconds = Math.Clamp(MinimumIntervalSeconds, 5, target),
            MaximumPerTenMinutes = Math.Clamp(MaximumPerTenMinutes, 1, 60),
            MinimumScore = Math.Clamp(MinimumScore, 0.20, 0.90),
        };
    }
}

internal sealed record YouTubeCommentaryLabSettings(
    bool UseGameSettings,
    string CommentaryMode,
    bool CustomFrequencyEnabled,
    int TargetIntervalSeconds,
    int MinimumIntervalSeconds,
    int MaximumPerTenMinutes,
    double MinimumScore,
    bool ExperimentalAlwaysRespond = false)
{
    public YouTubeCommentaryLabSettings Normalize()
    {
        int target = Math.Clamp(TargetIntervalSeconds, 10, 600);
        string mode = CommentaryMode?.Trim().ToLowerInvariant() switch
        {
            "quiet" => "Quiet",
            "chatty" => "Chatty",
            _ => "Normal",
        };
        return this with
        {
            CommentaryMode = mode,
            TargetIntervalSeconds = target,
            MinimumIntervalSeconds = Math.Clamp(MinimumIntervalSeconds, 5, target),
            MaximumPerTenMinutes = Math.Clamp(MaximumPerTenMinutes, 1, 60),
            MinimumScore = Math.Clamp(MinimumScore, 0.20, 0.90),
        };
    }
}

/// <summary>
/// Reads and updates only the shared UI settings owned by the companion. The
/// Lab deliberately preserves every unrelated setting so it can safely run
/// alongside the desktop application.
/// </summary>
internal sealed class LabSettingsStore
{
    private readonly string _settingsPath;

    public LabSettingsStore(string projectRoot) =>
        _settingsPath = Path.Combine(projectRoot, "config", "user-settings.json");

    public string ActiveCharacterId => ReadString("activeCharacterId", "firefly");

    public EventPolicySettings LoadEventPolicy()
    {
        JsonObject? root = ReadRoot();
        return new EventPolicySettings(
            ReadBoolean(root, "enableProactiveEvents", true),
            ReadInteger(root, "proactiveMaxEventsPerDay", 2),
            ReadDouble(root, "proactiveMinimumIntervalHours", 8),
            ReadTime(root, "proactiveQuietHoursStart", new TimeOnly(23, 0)),
            ReadTime(root, "proactiveQuietHoursEnd", new TimeOnly(8, 0)),
            ReadDouble(root, "proactiveMemoryCallbackProbability", 0.35),
            ReadDouble(root, "proactiveAbsenceProbability", 0.18)).Normalize();
    }

    public GameCommentaryLabSettings LoadGameCommentarySettings()
    {
        JsonObject? root = ReadRoot();
        return new GameCommentaryLabSettings(
            ReadBoolean(root, "gameCustomCommentaryFrequencyEnabled", false),
            ReadInteger(root, "gameCommentaryTargetIntervalSeconds", 30),
            ReadInteger(root, "gameCommentaryMinimumIntervalSeconds", 20),
            ReadInteger(root, "gameCommentaryMaximumPerTenMinutes", 20),
            ReadDouble(root, "gameCommentaryMinimumScore", 0.42),
            ReadBoolean(root, "gameExperimentalAlwaysRespond", false),
            ReadBoolean(root, "gameExperimentalDisableStaleRejection", false)).Normalize();
    }

    public void SaveGameCommentarySettings(GameCommentaryLabSettings settings)
    {
        GameCommentaryLabSettings normalized = settings.Normalize();
        JsonObject root = ReadRoot() ?? [];
        root["gameCustomCommentaryFrequencyEnabled"] = normalized.CustomFrequencyEnabled;
        root["gameCommentaryTargetIntervalSeconds"] = normalized.TargetIntervalSeconds;
        root["gameCommentaryMinimumIntervalSeconds"] = normalized.MinimumIntervalSeconds;
        root["gameCommentaryMaximumPerTenMinutes"] = normalized.MaximumPerTenMinutes;
        root["gameCommentaryMinimumScore"] = normalized.MinimumScore;
        root["gameExperimentalAlwaysRespond"] = normalized.ExperimentalAlwaysRespond;
        root["gameExperimentalDisableStaleRejection"] = normalized.ExperimentalDisableStaleRejection;
        SaveRoot(root);
    }

    public YouTubeCommentaryLabSettings LoadYouTubeCommentarySettings()
    {
        JsonObject? root = ReadRoot();
        return new YouTubeCommentaryLabSettings(
            ReadBoolean(root, "youTubeUseGameCommentarySettings", true),
            ReadString(root, "youTubeCommentaryMode", "Normal"),
            ReadBoolean(root, "youTubeCustomCommentaryFrequencyEnabled", false),
            ReadInteger(root, "youTubeCommentaryTargetIntervalSeconds", 30),
            ReadInteger(root, "youTubeCommentaryMinimumIntervalSeconds", 20),
            ReadInteger(root, "youTubeCommentaryMaximumPerTenMinutes", 20),
            ReadDouble(root, "youTubeCommentaryMinimumScore", 0.42),
            ReadBoolean(root, "youTubeExperimentalAlwaysRespond", false)).Normalize();
    }

    public void SaveYouTubeCommentarySettings(YouTubeCommentaryLabSettings settings)
    {
        YouTubeCommentaryLabSettings normalized = settings.Normalize();
        JsonObject root = ReadRoot() ?? [];
        root["youTubeUseGameCommentarySettings"] = normalized.UseGameSettings;
        root["youTubeCommentaryMode"] = normalized.CommentaryMode;
        root["youTubeCustomCommentaryFrequencyEnabled"] = normalized.CustomFrequencyEnabled;
        root["youTubeCommentaryTargetIntervalSeconds"] = normalized.TargetIntervalSeconds;
        root["youTubeCommentaryMinimumIntervalSeconds"] = normalized.MinimumIntervalSeconds;
        root["youTubeCommentaryMaximumPerTenMinutes"] = normalized.MaximumPerTenMinutes;
        root["youTubeCommentaryMinimumScore"] = normalized.MinimumScore;
        root["youTubeExperimentalAlwaysRespond"] = normalized.ExperimentalAlwaysRespond;
        SaveRoot(root);
    }

    public void SaveEventPolicy(EventPolicySettings policy)
    {
        EventPolicySettings normalized = policy.Normalize();
        JsonObject root = ReadRoot() ?? [];
        root["enableProactiveEvents"] = normalized.Enabled;
        root["proactiveMaxEventsPerDay"] = normalized.MaxEventsPerDay;
        root["proactiveMinimumIntervalHours"] = normalized.MinimumIntervalHours;
        root["proactiveQuietHoursStart"] = normalized.QuietHoursStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        root["proactiveQuietHoursEnd"] = normalized.QuietHoursEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
        root["proactiveMemoryCallbackProbability"] = normalized.MemoryCallbackProbability;
        root["proactiveAbsenceProbability"] = normalized.AbsenceProbability;

        SaveRoot(root);
    }

    private string ReadString(string key, string fallback)
    {
        JsonObject? root = ReadRoot();
        string? value = ReadString(root, key, fallback);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().ToLowerInvariant();
    }

    private static string ReadString(JsonObject? root, string key, string fallback) =>
        root?[key] is JsonValue jsonValue && jsonValue.TryGetValue(out string? parsed) && !string.IsNullOrWhiteSpace(parsed)
            ? parsed.Trim()
            : fallback;

    private JsonObject? ReadRoot()
    {
        try
        {
            return File.Exists(_settingsPath)
                ? JsonNode.Parse(File.ReadAllText(_settingsPath)) as JsonObject
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SaveRoot(JsonObject root)
    {
        string? directory = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        string temporaryPath = _settingsPath + ".tmp";
        File.WriteAllText(temporaryPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporaryPath, _settingsPath, true);
    }

    private static bool ReadBoolean(JsonObject? root, string key, bool fallback) =>
        root?[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : fallback;

    private static int ReadInteger(JsonObject? root, string key, int fallback) =>
        root?[key] is JsonValue value && value.TryGetValue(out int parsed) ? parsed : fallback;

    private static double ReadDouble(JsonObject? root, string key, double fallback) =>
        root?[key] is JsonValue value && value.TryGetValue(out double parsed) ? parsed : fallback;

    private static TimeOnly ReadTime(JsonObject? root, string key, TimeOnly fallback) =>
        root?[key] is JsonValue value &&
        value.TryGetValue(out string? text) &&
        TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly parsed)
            ? parsed
            : fallback;
}
