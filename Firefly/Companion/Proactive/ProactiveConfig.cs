using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Firefly.Companion.Proactive;

/// <summary>Behaviour of one proactivity level (0 off … 4 very talkative).</summary>
internal sealed record ProactiveLevelProfile(
    [property: JsonPropertyName("min_gap_minutes")] double MinGapMinutes,
    [property: JsonPropertyName("daily_cap")] int DailyCap,
    [property: JsonPropertyName("score_threshold")] double ScoreThreshold,
    [property: JsonPropertyName("follow_up_nudge")] bool FollowUpNudge);

internal sealed record IntentTuning(
    [property: JsonPropertyName("enabled")] bool Enabled = true,
    [property: JsonPropertyName("weight")] double Weight = 1.0,
    [property: JsonPropertyName("cooldown_minutes")] double CooldownMinutes = 60);

/// <summary>Process name (lower case, no .exe) or title keyword mapped to an activity category.</summary>
internal sealed record CategoryRule(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("processes")] IReadOnlyList<string>? Processes = null,
    [property: JsonPropertyName("title_keywords")] IReadOnlyList<string>? TitleKeywords = null);

/// <summary>
/// Tunables of the proactive engine, loaded from config/proactive.json. Every value has a
/// default here, so a missing or partial file still gives a working engine.
/// </summary>
internal sealed record ProactiveConfig
{
    [JsonPropertyName("tick_seconds")] public double TickSeconds { get; init; } = 30;
    [JsonPropertyName("away_minutes")] public double AwayMinutes { get; init; } = 12;
    [JsonPropertyName("return_window_minutes")] public double ReturnWindowMinutes { get; init; } = 4;
    [JsonPropertyName("focus_break_minutes")] public double FocusBreakMinutes { get; init; } = 90;
    [JsonPropertyName("lull_min_minutes")] public double LullMinMinutes { get; init; } = 4;
    [JsonPropertyName("lull_max_minutes")] public double LullMaxMinutes { get; init; } = 20;
    [JsonPropertyName("quiet_share_after_minutes")] public double ShareAfterMinutes { get; init; } = 45;
    [JsonPropertyName("reply_window_minutes")] public double ReplyWindowMinutes { get; init; } = 8;
    [JsonPropertyName("follow_up_after_minutes")] public double FollowUpAfterMinutes { get; init; } = 3;
    [JsonPropertyName("after_user_turn_minutes")] public double AfterUserTurnMinutes { get; init; } = 2;
    [JsonPropertyName("retry_after_skip_minutes")] public double RetryAfterSkipMinutes { get; init; } = 6;
    [JsonPropertyName("ignore_backoff_factor")] public double IgnoreBackoffFactor { get; init; } = 1.6;
    [JsonPropertyName("ignore_backoff_max")] public double IgnoreBackoffMax { get; init; } = 4;
    [JsonPropertyName("snooze_minutes")] public double SnoozeMinutes { get; init; } = 60;
    [JsonPropertyName("late_night_overrides_quiet_hours")] public bool LateNightOverridesQuietHours { get; init; } = true;

    [JsonPropertyName("levels")]
    public Dictionary<string, ProactiveLevelProfile> Levels { get; init; } = new()
    {
        ["1"] = new(90, 6, 0.70, false),
        ["2"] = new(35, 14, 0.50, false),
        ["3"] = new(15, 30, 0.40, true),
        ["4"] = new(6, 80, 0.30, true),
    };

    [JsonPropertyName("intents")]
    public Dictionary<string, IntentTuning> Intents { get; init; } = new(StringComparer.Ordinal)
    {
        [InitiativeIntents.Greeting] = new(true, 1.0, 600),
        [InitiativeIntents.WelcomeBack] = new(true, 1.0, 30),
        [InitiativeIntents.FocusBreak] = new(true, 1.0, 80),
        [InitiativeIntents.ActivityCuriosity] = new(true, 1.0, 120),
        [InitiativeIntents.ConversationLull] = new(true, 1.0, 15),
        [InitiativeIntents.MemoryFollowUp] = new(true, 1.0, 90),
        [InitiativeIntents.CharacterShare] = new(true, 1.0, 50),
        [InitiativeIntents.Lunch] = new(true, 1.0, 600),
        [InitiativeIntents.Evening] = new(true, 1.0, 600),
        [InitiativeIntents.LateNight] = new(true, 1.0, 120),
        [InitiativeIntents.FollowUpNudge] = new(true, 1.0, 10),
        [InitiativeIntents.Preset] = new(true, 1.0, 1),
    };

    [JsonPropertyName("snooze_phrases")]
    public IReadOnlyList<string> SnoozePhrases { get; init; } =
        ["别打扰我", "先别说话", "安静一会", "安静一下", "让我专心", "我要专心", "别吵", "等会再聊", "晚点再聊", "我在忙"];

    [JsonPropertyName("unsnooze_phrases")]
    public IReadOnlyList<string> UnsnoozePhrases { get; init; } =
        ["可以说话了", "不用安静了", "陪我聊聊", "我忙完了", "我回来了"];

    [JsonPropertyName("categories")]
    public IReadOnlyList<CategoryRule> Categories { get; init; } =
    [
        new("Companion", ["fireflycompanion", "relationshiplab"]),
        new("Meeting", ["zoom", "teams", "ms-teams", "wemeetapp", "voovmeeting", "webex", "ciscowebex"], ["会议中", "Meeting", "腾讯会议"]),
        new("Video", ["vlc", "potplayer", "potplayermini64", "potplayermini", "mpc-hc64", "mpc-be64", "mpv", "wmplayer", "bilibili", "video.ui", "iqiyi", "qqlive", "youku"],
            ["YouTube", "bilibili", "哔哩哔哩", "Netflix", "爱奇艺", "优酷", "腾讯视频", "Twitch", "斗鱼", "虎牙"]),
        new("Music", ["spotify", "cloudmusic", "qqmusic", "kugou", "kwmusic", "foobar2000", "applemusic", "itunes"]),
        new("Game", ["chiaki-ng", "chiaki", "genshinimpact", "yuanshen", "starrail", "zenlesszonezero", "javaw", "minecraft", "leagueclientux", "league of legends", "valorant", "cs2", "dota2", "eldenring", "overwatch", "steam", "epicgameslauncher"],
            ["Minecraft"]),
        new("Chat", ["wechat", "weixin", "qq", "tim", "telegram", "discord", "slack", "dingtalk", "feishu", "lark"]),
        new("Coding", ["devenv", "code", "cursor", "rider64", "pycharm64", "idea64", "clion64", "webstorm64", "goland64", "sublime_text", "notepad++", "windowsterminal", "wt", "powershell", "pwsh", "cmd", "claude", "codex"]),
        new("Reading", ["acrobat", "acrord32", "foxitpdfreader", "sumatrapdf", "kindle", "calibre"]),
        new("Work", ["winword", "excel", "powerpnt", "onenote", "outlook", "notion", "obsidian", "wps", "et", "wpp", "figma", "photoshop", "blender"]),
        new("Browsing", ["chrome", "msedge", "firefox", "opera", "brave", "arc", "vivaldi"]),
    ];

    public ProactiveLevelProfile LevelProfile(int level) =>
        Levels.TryGetValue(Math.Clamp(level, 1, 4).ToString(System.Globalization.CultureInfo.InvariantCulture), out ProactiveLevelProfile? profile)
            ? profile
            : new ProactiveLevelProfile(35, 14, 0.5, false);

    public IntentTuning Tuning(string intent) =>
        Intents.TryGetValue(intent, out IntentTuning? tuning) ? tuning : new IntentTuning();

    /// <summary>Maps a foreground window to a category. Title keywords win over the process name.</summary>
    public ActivityCategory Categorize(string processName, string title, bool fullscreen)
    {
        string process = processName.Trim().ToLowerInvariant();
        if (process.EndsWith(".exe", StringComparison.Ordinal))
            process = process[..^4];
        foreach (CategoryRule rule in Categories)
        {
            if (rule.TitleKeywords is { Count: > 0 } keywords &&
                keywords.Any(keyword => title.Contains(keyword, StringComparison.OrdinalIgnoreCase)) &&
                Enum.TryParse(rule.Category, true, out ActivityCategory byTitle))
            {
                // a video site in a browser is watching, not browsing; a meeting title in a chat app is a meeting
                return byTitle;
            }
        }
        foreach (CategoryRule rule in Categories)
        {
            if (rule.Processes is { Count: > 0 } processes &&
                processes.Contains(process, StringComparer.OrdinalIgnoreCase) &&
                Enum.TryParse(rule.Category, true, out ActivityCategory byProcess))
                return byProcess;
        }
        // an unknown full-screen program is most likely a game
        return fullscreen ? ActivityCategory.Game : ActivityCategory.Unknown;
    }

    public static ProactiveConfig Load(string projectRoot, Action<string>? onWarning = null)
    {
        string path = Path.Combine(projectRoot, "config", "proactive.json");
        if (!File.Exists(path))
            return new ProactiveConfig();
        try
        {
            ProactiveConfig? loaded = JsonSerializer.Deserialize<ProactiveConfig>(
                File.ReadAllText(path),
                new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (loaded is null)
                return new ProactiveConfig();
            ProactiveConfig defaults = new();
            // a partial file keeps the defaults for whatever it leaves out
            Dictionary<string, IntentTuning> intents = new(defaults.Intents, StringComparer.Ordinal);
            foreach ((string key, IntentTuning value) in loaded.Intents)
                intents[key] = value;
            Dictionary<string, ProactiveLevelProfile> levels = new(defaults.Levels);
            foreach ((string key, ProactiveLevelProfile value) in loaded.Levels)
                levels[key] = value;
            return loaded with { Intents = intents, Levels = levels };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"config/proactive.json could not be read, using defaults: {ex.Message}");
            return new ProactiveConfig();
        }
    }
}
