using System.Diagnostics;
using Firefly.Companion.Affect;
using Firefly.Companion.Memory;
using Firefly.Companion.Memory.V4;

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "Firefly.slnx")))
    root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Project root not found.");

int failures = 0;
void Check(bool condition, string name)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}");
    if (!condition) failures++;
}

string work = Path.Combine(root, "artifacts", "memory-v4-smoke");
if (Directory.Exists(work))
    Directory.Delete(work, recursive: true);
Directory.CreateDirectory(work);

// 1. local embedding model -------------------------------------------------------------
using OnnxEmbeddingProvider? onnx = OnnxEmbeddingProvider.TryCreate(OnnxEmbeddingProvider.DefaultDirectory(root), out string? reason);
Check(onnx is not null, $"local bge-small-zh loads ({reason ?? "ok"})");
IMemoryEmbeddingProvider embeddings = onnx is null ? new HashEmbeddingProvider() : onnx;
if (onnx is not null)
{
    Stopwatch watch = Stopwatch.StartNew();
    float[] juice = onnx.Embed("我喜欢喝橙汁");
    long firstMs = watch.ElapsedMilliseconds;
    watch.Restart();
    float[] fruit = onnx.Embed("我爱喝果汁");
    float[] exam = onnx.Embed("明天要考高数");
    long warmMs = watch.ElapsedMilliseconds / 2;
    double related = Dot(juice, fruit), unrelated = Dot(juice, exam);
    Check(juice.Length == 512, "embedding has 512 dimensions");
    Check(related > unrelated + 0.1, $"semantic: 橙汁~果汁 {related:F2} > 橙汁~考试 {unrelated:F2}");
    Console.WriteLine($"      embed latency: first {firstMs} ms, warm ~{warmMs} ms");
}

// 2. synthetic graph -------------------------------------------------------------------
using (MemoryGraphStore graph = new(Path.Combine(work, "synthetic.sqlite3"), embeddings))
{
    Guid m1 = Guid.CreateVersion7(), m2 = Guid.CreateVersion7(), m3 = Guid.CreateVersion7(), m4 = Guid.CreateVersion7();
    DateTimeOffset now = DateTimeOffset.UtcNow;
    MemoryReconcileOutcome a = await graph.IngestSemanticAsync(new SemanticMemoryCandidate("用户", "喜欢喝", "橙汁", 0.9, 0.7), m1, now, default);
    MemoryReconcileOutcome b = await graph.IngestSemanticAsync(new SemanticMemoryCandidate("用户", "喜欢喝", "橙汁", 0.9, 0.7), m1, now, default);
    Check(a.Operation == "ADD" && b.Operation == "NOOP", $"duplicate fact is reconciled as NOOP ({a.Operation}/{b.Operation})");

    MemoryReconcileOutcome s1 = await graph.IngestSemanticAsync(new SemanticMemoryCandidate("用户", "最近在做", "毕业设计", 0.9, 0.6), m2, now, default);
    MemoryReconcileOutcome s2 = await graph.IngestSemanticAsync(new SemanticMemoryCandidate("用户", "最近在做", "Firefly 桌宠项目", 0.9, 0.6), m3, now, default);
    Check(s2.Operation == "UPDATE" && s2.TargetId == s1.NodeId, $"state with same key supersedes the old one ({s2.Operation})");

    MemoryReconcileOutcome oldState = await graph.IngestSemanticAsync(new SemanticMemoryCandidate("用户", "目前住在", "旧公寓", 0.9, 0.6), Guid.CreateVersion7(), now.AddDays(-90), default);
    MemoryReconcileOutcome newState = await graph.IngestSemanticAsync(new SemanticMemoryCandidate("用户", "目前住在", "新公寓", 0.9, 0.6), Guid.CreateVersion7(), now, default);
    MemoryNode? staleHome = (await graph.ListAsync(MemoryNodeKinds.State, null, "旧公寓", true, 10, default)).FirstOrDefault();
    Check(staleHome?.ValidTo is not null,
        $"a new state retires an expired one with the same key ({oldState.Operation}/{newState.Operation}, valid_to={staleHome?.ValidTo?.ToString("O") ?? "null"})");

    await graph.IngestEpisodicAsync(new EpisodicMemoryCandidate("用户今天通过了驾照科目二考试，很开心", 0.8, "happy", ["驾照"]), m4, now, "march7", default);

    IReadOnlyList<MemorySearchHit> drink = await graph.SearchAsync("我平时喜欢喝什么", new MemorySearchOptions(Limit: 3, RecordHits: false), default);
    Check(drink.Count > 0 && drink[0].Node.Content.Contains("橙汁"), $"retrieves preference: {Top(drink)}");
    IReadOnlyList<MemorySearchHit> busy = await graph.SearchAsync("我最近在忙什么", new MemorySearchOptions(Limit: 3, RecordHits: false), default);
    Check(busy.Any(hit => hit.Node.Content.Contains("Firefly")) && busy.All(hit => !hit.Node.Content.Contains("毕业设计")),
        $"current state only, superseded hidden: {Top(busy)}");
    IReadOnlyList<MemorySearchHit> license = await graph.SearchAsync("驾照怎么样了", new MemorySearchOptions(Limit: 3, RecordHits: false), default);
    Check(license.Any(hit => hit.Node.Kind == MemoryNodeKinds.Event), $"event found via keyword/topic: {Top(license)}");
    IReadOnlyList<MemorySearchHit> history = await graph.SearchAsync("我以前在做什么", new MemorySearchOptions(Limit: 5, IncludeInvalid: true, RecordHits: false), default);
    Check(history.Any(hit => hit.Node.Content.Contains("毕业设计")), "old versions are kept (invalidated, not deleted)");

    IReadOnlyList<(MemoryEdge Edge, MemoryNode? Other)> edges = await graph.GetEdgesAsync(s2.NodeId, default);
    Check(edges.Any(item => item.Edge.Type == MemoryEdgeTypes.Supersedes), "supersedes edge recorded");

    int first = await graph.ApplyCompressionAsync("用户提到最近在做 Firefly 桌宠项目，还说喜欢喝橙汁。", 0.2, default);
    int second = await graph.ApplyCompressionAsync("用户提到最近在做 Firefly 桌宠项目，还说喜欢喝橙汁。", 0.2, default);
    Check(first > 0 && second == 0, $"compression decays once and is idempotent ({first}/{second})");
    MemoryGraphStats stats = await graph.GetStatsAsync(default);
    Console.WriteLine($"      synthetic graph: {stats.Nodes} nodes, {stats.Edges} edges, model {stats.EmbeddingModel}");
}

// 3. migration on a copy of the real database ------------------------------------------
string real = Path.Combine(root, "data", "firefly-memory.sqlite3");
if (File.Exists(real))
{
    string copy = Path.Combine(work, "real-copy.sqlite3");
    File.Copy(real, copy);
    foreach (string suffix in new[] { "-wal", "-shm" })
    {
        if (File.Exists(real + suffix))
            File.Copy(real + suffix, copy + suffix);
    }
    using MemoryGraphStore graph = new(copy, embeddings);
    Stopwatch watch = Stopwatch.StartNew();
    await graph.EnsureInitializedAsync(default);
    long migrateMs = watch.ElapsedMilliseconds;
    watch.Restart();
    int embedded = await graph.BackfillEmbeddingsAsync(5000, default);
    long embedMs = watch.ElapsedMilliseconds;
    MemoryGraphStats stats = await graph.GetStatsAsync(default);
    Check(stats.MigratedFromV3 && stats.Nodes > 0, $"real data migrated: {stats.Nodes} nodes ({string.Join(", ", stats.ByKind.Select(pair => $"{pair.Key}={pair.Value}"))})");
    Check(stats.MissingEmbeddings == 0 || onnx is null, $"embeddings backfilled: {embedded} in {embedMs} ms, missing {stats.MissingEmbeddings}");
    int again = await graph.MigrateFromV3Async(default);
    Check(again == 0, "migration is idempotent");
    IReadOnlyList<MemoryNode> realFacts = await graph.ListAsync(null, null, null, true, 500, default);
    Check(realFacts.Where(node => node.Predicate is not null).All(node => !node.Content.StartsWith("user ")),
        "real data: every fact node is in readable form after the upgrade");
    watch.Restart();
    IReadOnlyList<MemorySearchHit> fast = await graph.SearchAsync("我叫什么名字", new MemorySearchOptions(RecordHits: false), default);
    long fastMs = watch.ElapsedMilliseconds;
    watch.Restart();
    IReadOnlyList<MemorySearchHit> deep = await graph.SearchAsync("最近有什么烦心事", new MemorySearchOptions(Deep: true, RecordHits: false), default);
    long deepMs = watch.ElapsedMilliseconds;
    Console.WriteLine($"      migrate {migrateMs} ms; search fast {fastMs} ms ({fast.Count} hits), deep {deepMs} ms ({deep.Count} hits)");
}
else
{
    Console.WriteLine("SKIP  real-data migration (data/firefly-memory.sqlite3 not found)");
}

// 3a. recall after a restart (regression: live test 2026-12-13) --------------------------------
// The writer stores canonical keys (preferred_drink, name); a fresh store instance stands in for
// the restarted app, so nothing can come from the in-session conversation history.
string restartDb = Path.Combine(work, "restart.sqlite3");
DateTimeOffset told = DateTimeOffset.UtcNow;
using (MemoryGraphStore before = new(restartDb, embeddings))
{
    await before.IngestSemanticAsync(new SemanticMemoryCandidate("user", "preferred_drink", "冰美式", 0.9, 0.7), Guid.CreateVersion7(), told, default);
    await before.IngestSemanticAsync(new SemanticMemoryCandidate("user", "name", "Alex", 0.95, 0.8), Guid.CreateVersion7(), told, default);
    await before.IngestSemanticAsync(new SemanticMemoryCandidate("user", "current_project", "VRChat 陪伴项目", 0.9, 0.7), Guid.CreateVersion7(), told, default);
    await before.IngestEpisodicAsync(new EpisodicMemoryCandidate("我今天在公司楼下吃了兰州拉面", 0.5, "positive", ["午饭"]), Guid.CreateVersion7(), told, "march7", default);
    await before.AdvanceExtractionCursorAsync(told, default);
}
using (MemoryGraphStore after = new(restartDb, embeddings))
{
    MemorySearchOptions recall = new(RecordHits: false);
    IReadOnlyList<MemorySearchHit> drinkAfter = await after.SearchAsync("你知道我喜欢喝什么吗", recall, default);
    Check(drinkAfter.Any(hit => hit.Node.Content.Contains("冰美式")), $"after restart: 我喜欢喝什么 -> {Top(drinkAfter)}");
    IReadOnlyList<MemorySearchHit> nameAfter = await after.SearchAsync("我叫什么", recall, default);
    Check(nameAfter.Any(hit => hit.Node.Content.Contains("Alex")), $"after restart: 我叫什么 -> {Top(nameAfter)}");
    IReadOnlyList<MemorySearchHit> busyAfter = await after.SearchAsync("我最近在忙什么", recall, default);
    Check(busyAfter.Any(hit => hit.Node.Content.Contains("VRChat")), $"after restart: 我最近在忙什么 -> {Top(busyAfter)}");
    IReadOnlyList<MemorySearchHit> overview = await after.SearchAsync("你还记得我吗", recall, default);
    Check(overview.Count(hit => MemoryNodeKinds.IsKnowledge(hit.Node.Kind)) >= 2, $"after restart: 你还记得我吗 -> {Top(overview)}");
    IReadOnlyList<MemorySearchHit> howWell = await after.SearchAsync("你对我有多少了解？随便说说。", recall, default);
    Check(howWell.Count(hit => MemoryNodeKinds.IsKnowledge(hit.Node.Kind)) >= 3, $"after restart: 你对我有多少了解 -> {Top(howWell)}");
    IReadOnlyList<MemorySearchHit> yourName = await after.SearchAsync("你叫什么名字", recall, default);
    Check(yourName.All(hit => !hit.Node.Content.Contains("Alex")), $"asking the character's name does not pull the user's ({Top(yourName)})");
    IReadOnlyList<MemoryNode> core = await after.GetCoreMemoriesAsync(3, default);
    Check(core.Count >= 2 && core[0].Content.Contains("Alex") && core.Any(node => node.Content.Contains("VRChat")),
        $"core memories: {string.Join(" / ", core.Select(node => node.Content))}");
    Check(drinkAfter.Concat(nameAfter).All(hit => !hit.Node.Content.Contains("preferred_") && !hit.Node.Content.StartsWith("user ")),
        "facts are stored as readable Chinese, not canonical keys");
    DateTimeOffset? cursor = await after.GetExtractionCursorAsync(default);
    Check(cursor is not null && Math.Abs((cursor.Value - told).TotalSeconds) < 1, "extraction cursor survives a restart");
}

// old-format nodes ("user preferred_drink 冰美式") are rewritten once on start
string legacyDb = Path.Combine(work, "legacy-format.sqlite3");
using (MemoryGraphStore legacy = new(legacyDb, embeddings))
    await legacy.IngestSemanticAsync(new SemanticMemoryCandidate("user", "preferred_drink", "乌龙茶", 0.9, 0.7), Guid.CreateVersion7(), told, default);
using (Microsoft.Data.Sqlite.SqliteConnection raw = new($"Data Source={legacyDb};Pooling=False"))
{
    raw.Open();
    using Microsoft.Data.Sqlite.SqliteCommand downgrade = raw.CreateCommand();
    downgrade.CommandText = """
        UPDATE memory_nodes SET content = 'user preferred_drink 乌龙茶' WHERE predicate = 'preferred_drink';
        DELETE FROM memory_meta WHERE key = 'semantic_content_v2';
        """;
    downgrade.ExecuteNonQuery();
}
using (MemoryGraphStore upgraded = new(legacyDb, embeddings))
{
    await upgraded.EnsureInitializedAsync(default);
    await upgraded.BackfillEmbeddingsAsync(100, default);
    IReadOnlyList<MemorySearchHit> tea = await upgraded.SearchAsync("我喜欢喝什么", new MemorySearchOptions(RecordHits: false), default);
    Check(tea.Any(hit => hit.Node.Content == "用户 喜欢喝的饮料 乌龙茶"), $"old-format node upgraded and found: {Top(tea)}");
}

// 3b. extraction slot rules -------------------------------------------------------------
bool clauseName = MemoryCanonicalizer.TryNormalize(
    new SemanticMemoryCandidate("用户", "name", "今天真的好累，加班到很晚，有点想哭", 0.8, 0.6),
    "今天真的好累，加班到很晚，有点想哭。", out _, out string clauseReason);
bool realName = MemoryCanonicalizer.TryNormalize(
    new SemanticMemoryCandidate("用户", "name", "小周", 0.9, 0.7), "以后叫我小周就行", out _, out string realReason);
Check(!clauseName && realName, $"name slot rejects a clause ({clauseReason}) and keeps a short name ({(realName ? "ok" : realReason)})");

// 4. affect ----------------------------------------------------------------------------
AffectEngine affect = new(new AffectStore(Path.Combine(work, "affect.sqlite3")));
AffectAxes baseline = AffectEngine.DefaultBaseline("march7");
AffectRelationView close = new(0.6, 0.5, 0.5, 0.5, 0.3);
DateTimeOffset noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.FromHours(8));
AffectSnapshot praised = await affect.ProcessTurnAsync("march7", baseline, "谢谢你，你好厉害！", close, noon.AddHours(-1), noon, default);
Check(praised.ActivePulses.Any(item => item.Pulse.Kind == "praise") && praised.Current.Mood > baseline.Mood,
    $"praise raises mood ({baseline.Mood:F2} -> {praised.Current.Mood:F2}), stance {praised.Stance.Mode}/{praised.Stance.EmojiTier}");
AffectSnapshot sad = await affect.ProcessTurnAsync("march7", baseline, "今天好累，有点想哭", close, noon, noon.AddMinutes(5), default);
Check(sad.Stance.Mode == "安慰" && sad.Stance.EmojiTier == 0 && !sad.Stance.AllowTease, $"distress switches to comfort mode ({sad.Stance.Mode})");
AffectSnapshot movedOn1 = await affect.ProcessTurnAsync("march7", baseline, "对了，我周末想去看电影", close, noon, noon.AddMinutes(6), default);
AffectSnapshot movedOn2 = await affect.ProcessTurnAsync("march7", baseline, "你觉得哪部好看", close, noon, noon.AddMinutes(7), default);
Check(movedOn2.Stance.Mode != "安慰", $"comfort fades after two ordinary turns ({movedOn1.Stance.Mode} -> {movedOn2.Stance.Mode})");
await affect.ClearPulsesAsync("march7", default);
AffectSnapshot hurt = await affect.ProcessTurnAsync("march7", baseline, "你真没用，笨蛋", close, noon, noon.AddMinutes(10), default);
AffectSnapshot repaired = await affect.ProcessTurnAsync("march7", baseline, "对不起，刚才是我太凶了", close, noon, noon.AddMinutes(12), default);
Check(hurt.Stance.Mode == "收敛" && repaired.ActivePulses.Any(item => item.Pulse.Kind == "apology"), $"criticism then apology: {hurt.Stance.Mode} -> pulses [{string.Join(",", repaired.ActivePulses.Select(item => item.Pulse.Kind))}]");
AffectSnapshot later = await affect.SnapshotAsync("march7", baseline, close, noon.AddHours(30), default);
Check(Math.Abs(later.Mood.Mood - baseline.Mood) < 0.03 && later.ActivePulses.Count == 0, "mood regresses to baseline and pulses expire after a day");
AffectSnapshot reunion = await affect.ProcessTurnAsync("march7", baseline, "我回来啦", close, noon.AddDays(-5), noon.AddHours(31), default);
Check(reunion.Stance.Mode == "重逢" && !reunion.Stance.PromptText.Contains("0."), $"absence triggers reunion, numbers never in stance text ({reunion.Stance.Mode})");
AffectEngine fresh = new(new AffectStore(Path.Combine(work, "affect-fade.sqlite3")));
AffectSnapshot cheered = await fresh.ProcessTurnAsync("march7", baseline, "谢谢你，你真厉害！", close, noon, noon, default);
AffectSnapshot calm = cheered;
for (int turn = 1; turn <= 4; turn++)
    calm = await fresh.ProcessTurnAsync("march7", baseline, "我们聊聊别的吧", close, noon, noon.AddMinutes(turn), default);
Check(cheered.Stance.Mode == "兴奋" && calm.Stance.Mode == "日常", $"excitement fades after a few ordinary turns ({cheered.Stance.Mode} -> {calm.Stance.Mode})");
Console.WriteLine("      stance sample: " + sad.Stance.PromptText.Replace("\n", " "));

Console.WriteLine(failures == 0 ? "memory-v4: all checks passed" : $"memory-v4: {failures} check(s) failed");
return failures == 0 ? 0 : 1;

static double Dot(float[] a, float[] b)
{
    double sum = 0;
    for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        sum += a[i] * b[i];
    return sum;
}

static string Top(IReadOnlyList<MemorySearchHit> hits) =>
    hits.Count == 0 ? "(none)" : string.Join(" | ", hits.Take(3).Select(hit => $"{hit.Node.Content} [{hit.Score:F2}]"));
