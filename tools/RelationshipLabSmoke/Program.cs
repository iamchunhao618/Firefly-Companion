using Firefly.RelationshipLab;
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

Console.WriteLine("Relationship & Memory Lab smoke passed: source, versioning, restore, event edit, reorganize and delete.");
Console.WriteLine($"test database: {databasePath}");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
