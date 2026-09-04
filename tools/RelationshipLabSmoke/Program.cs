using Firefly.RelationshipLab;
using Firefly.Companion.Events;
using System.Text.Json;

string root = Path.Combine(Path.GetTempPath(), "FireflyRelationshipLab", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string databasePath = Path.Combine(root, "memory.sqlite3");
MemoryLabStore store = new(databasePath);

MemoryLabSummary initial = await store.GetSummaryAsync(CancellationToken.None);
Assert(initial.CurrentFacts == 0 && initial.EpisodicEvents == 0,
    "A fresh Memory Lab database must begin without memories.");

MemoryLabItem coffee = await store.SaveAsync(
    new MemoryLabEdit("semantic", "user", "preferred_drink", "美式咖啡", "", 0.91, 0.76, "neutral", []),
    null,
    CancellationToken.None);
Assert(coffee.IsCurrent && coffee.Version == 1 && coffee.SourceContent?.Contains("手动确认", StringComparison.Ordinal) == true,
    "Manual semantic creation must create an active, sourced first version.");

MemoryLabItem icedCoffee = await store.SaveAsync(
    new MemoryLabEdit("semantic", "user", "preferred_drink", "冰美式", "", 0.95, 0.80, "neutral", []),
    coffee,
    CancellationToken.None);
Assert(icedCoffee.IsCurrent && icedCoffee.Version == 2,
    "Changing a non-value-scoped fact must create a new active version.");

IReadOnlyList<MemoryLabItem> history = await store.SearchAsync("美式", true, CancellationToken.None);
Assert(history.Count(item => item.IsSemantic) == 2 && history.Count(item => item.IsCurrent) == 1,
    "The Lab must retain an old semantic version while exposing exactly one current version.");
MemoryLabItem oldCoffee = history.Single(item => item.Id == coffee.Id);
Assert(!oldCoffee.IsCurrent && oldCoffee.Status == "superseded",
    "The previous value must be marked as superseded.");

MemoryLabItem restored = await store.RestoreAsync(oldCoffee, CancellationToken.None);
Assert(restored.IsCurrent && restored.Object == "美式咖啡" && restored.Version == 3,
    "Restoring an old fact must make it the new active version without losing history.");

string diagnosticsDirectory = Path.Combine(root, "logs");
Directory.CreateDirectory(diagnosticsDirectory);
string diagnosticJson = JsonSerializer.Serialize(new
{
    timestamp_utc = "2026-01-01T10:00:00.0000000+00:00",
    event_name = "retrieval_ranked",
    details = new
    {
        query = "你知道我喜欢喝什么吗？",
        top_results = new[]
        {
            new { kind = "semantic", content = restored.RuntimeRetrievalContent, semantic = 0.80, lexical = 0.44, entity = 1.00, importance = 0.76, score = 0.83 }
        }
    }
});
await File.WriteAllTextAsync(Path.Combine(diagnosticsDirectory, "memory-intelligence.jsonl"), diagnosticJson + Environment.NewLine);
IReadOnlyList<MemoryRecallDiagnostic> diagnostics = await store.GetRecallDiagnosticsAsync(root, restored, CancellationToken.None);
Assert(diagnostics.Count == 1 && diagnostics[0].IsSelectedMemory && diagnostics[0].Entity > 0.99,
    "Developer diagnostics must match the runtime retrieval content of the selected memory.");

MemoryLabItem episode = await store.SaveAsync(
    new MemoryLabEdit("episodic", "user", "", "", "我终于完成了 STM 设计项目。", 0, 0.88, "positive", ["项目", "里程碑"]),
    null,
    CancellationToken.None);
Assert(!episode.IsSemantic && episode.Tags.Count == 2 && episode.SourceContent == "我终于完成了 STM 设计项目。",
    "Manual episodic memories must retain content, tags, and a source message.");

MemoryReorganizeReport report = await store.ReorganizeAsync(CancellationToken.None);
IReadOnlyList<MemoryLabItem> afterReorganize = await store.SearchAsync(string.Empty, true, CancellationToken.None);
Assert(afterReorganize.Count(item => item.IsSemantic && item.IsCurrent) == 1,
    "Lossless reorganization must never create a second active version.");
Assert(report.KeysNormalized >= 0 && report.ActiveConflictsResolved >= 0,
    "Reorganization did not return a valid report.");

await store.DeleteAsync(episode, CancellationToken.None);
MemoryLabSummary final = await store.GetSummaryAsync(CancellationToken.None);
Assert(final.EpisodicEvents == 0 && final.CurrentFacts == 1 && final.HistoricalFacts == 1,
    "Deleting one selected test event must not affect semantic current/history rows.");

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
EventPolicySettings loadedPolicy = settingsStore.LoadEventPolicy();
Assert(!loadedPolicy.Enabled && loadedPolicy.MaxEventsPerDay == 1 && loadedPolicy.MinimumIntervalHours == 6,
    "The Lab must load the same proactive-event policy used by the companion.");
settingsStore.SaveEventPolicy(new EventPolicySettings(true, 4, 3.5, new TimeOnly(0, 30), new TimeOnly(9, 15), 0.6, 0.4));
using JsonDocument savedSettings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
JsonElement savedRoot = savedSettings.RootElement;
Assert(savedRoot.GetProperty("activeCharacterId").GetString() == "march7" &&
       Math.Abs(savedRoot.GetProperty("scale").GetDouble() - 0.75) < 0.001,
    "Saving event settings must preserve unrelated user settings.");
Assert(savedRoot.GetProperty("proactiveMaxEventsPerDay").GetInt32() == 4 &&
       savedRoot.GetProperty("proactiveQuietHoursStart").GetString() == "00:30",
    "The Lab must persist the active event policy in the companion's format.");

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
       savedGameRoot.GetProperty("proactiveMaxEventsPerDay").GetInt32() == 4,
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

Console.WriteLine("Relationship Lab smoke passed: memory administration plus profile-aware event, game, and YouTube commentary settings.");
Console.WriteLine($"test database: {databasePath}");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
