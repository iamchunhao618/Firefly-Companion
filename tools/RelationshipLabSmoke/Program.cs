using Firefly.RelationshipLab;
using Firefly.Companion.Events;
using System.Text.Json;

string root = Path.Combine(Path.GetTempPath(), "FireflyRelationshipLab", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string databasePath = Path.Combine(root, "memory.sqlite3");
// The v3 Memory Lab tab was removed; the memory graph is covered by tools/MemoryV4Smoke.

string configDirectory = Path.Combine(root, "config");
Directory.CreateDirectory(configDirectory);
string settingsPath = Path.Combine(configDirectory, "user-settings.json");
await File.WriteAllTextAsync(settingsPath, """
{
  "activeCharacterId": "march7",
  "scale": 0.75,
  "enableProactiveEvents": false,
  "proactiveMaxEventsPerDay": 1,
  "proactiveMinimumIntervalHours": 6,
  "proactiveQuietHoursStart": "22:30",
  "proactiveQuietHoursEnd": "08:30",
  "proactiveMemoryCallbackProbability": 0.2,
  "proactiveAbsenceProbability": 0.1
}
""");
LabSettingsStore settingsStore = new(root);
Assert(settingsStore.ActiveCharacterId == "march7", "The Lab must follow the active character selection.");
ProactiveLabSettings loadedPolicy = settingsStore.LoadProactiveSettings();
Assert(!loadedPolicy.Enabled && loadedPolicy.Level == 2 && loadedPolicy.Voice && loadedPolicy.QuietStart == new TimeOnly(22, 30),
    "The Lab must load the companion's proactive settings, with defaults for keys an older file lacks.");
Assert(loadedPolicy.ToEngineSettings().Level == 0, "Disabled proactive interaction maps to engine level 0.");
settingsStore.SaveProactiveSettings(new ProactiveLabSettings(true, 3, false, true, false, new TimeOnly(0, 30), new TimeOnly(9, 15)));
using JsonDocument savedSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
JsonElement savedRoot = savedSettings.RootElement;
Assert(savedRoot.GetProperty("activeCharacterId").GetString() == "march7" &&
       Math.Abs(savedRoot.GetProperty("scale").GetDouble() - 0.75) < 0.001,
    "Saving proactive settings must preserve unrelated user settings.");
Assert(savedRoot.GetProperty("proactivityLevel").GetInt32() == 3 &&
       !savedRoot.GetProperty("proactiveVoice").GetBoolean() &&
       savedRoot.GetProperty("proactiveQuietHoursStart").GetString() == "00:30",
    "The Lab must persist proactive settings in the companion's format.");

GameCommentaryLabSettings initialGameSettings = settingsStore.LoadGameCommentarySettings();
Assert(!initialGameSettings.CustomFrequencyEnabled && initialGameSettings.TargetIntervalSeconds == 30,
    "The Lab must provide safe custom-commentary defaults for older settings files.");
settingsStore.SaveGameCommentarySettings(new GameCommentaryLabSettings(true, 30, 20, 20, 0.42, true, true));
using JsonDocument savedGameSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
JsonElement savedGameRoot = savedGameSettings.RootElement;
Assert(savedGameRoot.GetProperty("gameCustomCommentaryFrequencyEnabled").GetBoolean() &&
       savedGameRoot.GetProperty("gameCommentaryTargetIntervalSeconds").GetInt32() == 30 &&
       Math.Abs(savedGameRoot.GetProperty("gameCommentaryMinimumScore").GetDouble() - 0.42) < 0.001 &&
       savedGameRoot.GetProperty("gameExperimentalAlwaysRespond").GetBoolean() &&
       savedGameRoot.GetProperty("gameExperimentalDisableStaleRejection").GetBoolean(),
    "The Lab must persist the custom game-commentary policy in the companion's format.");
Assert(savedGameRoot.GetProperty("activeCharacterId").GetString() == "march7" &&
       savedGameRoot.GetProperty("proactivityLevel").GetInt32() == 3,
    "Saving game-commentary settings must preserve character and proactive-event settings.");

YouTubeCommentaryLabSettings initialYouTubeSettings = settingsStore.LoadYouTubeCommentarySettings();
Assert(initialYouTubeSettings.UseGameSettings && initialYouTubeSettings.CommentaryMode == "Normal",
    "Older settings files must keep YouTube commentary following the game policy by default.");
settingsStore.SaveYouTubeCommentarySettings(new YouTubeCommentaryLabSettings(
    false, "Chatty", true, 30, 15, 20, 0.38, true));
using JsonDocument savedYouTubeSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
JsonElement savedYouTubeRoot = savedYouTubeSettings.RootElement;
Assert(!savedYouTubeRoot.GetProperty("youTubeUseGameCommentarySettings").GetBoolean() &&
       savedYouTubeRoot.GetProperty("youTubeCommentaryMode").GetString() == "Chatty" &&
       savedYouTubeRoot.GetProperty("youTubeCustomCommentaryFrequencyEnabled").GetBoolean() &&
       savedYouTubeRoot.GetProperty("youTubeCommentaryTargetIntervalSeconds").GetInt32() == 30 &&
       savedYouTubeRoot.GetProperty("youTubeCommentaryMinimumIntervalSeconds").GetInt32() == 15 &&
       Math.Abs(savedYouTubeRoot.GetProperty("youTubeCommentaryMinimumScore").GetDouble() - 0.38) < 0.001 &&
       savedYouTubeRoot.GetProperty("youTubeExperimentalAlwaysRespond").GetBoolean(),
    "The Lab must persist the independent YouTube commentary policy in the companion's format.");
Assert(savedYouTubeRoot.GetProperty("gameExperimentalDisableStaleRejection").GetBoolean() &&
       savedYouTubeRoot.GetProperty("activeCharacterId").GetString() == "march7",
    "Saving YouTube commentary settings must preserve game experiments and character selection.");

Console.WriteLine("Relationship Lab smoke passed: profile-aware event, game, and YouTube commentary settings.");
Console.WriteLine($"test database: {databasePath}");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
