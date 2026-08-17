using Firefly.Companion.Memory;
using Microsoft.Data.Sqlite;

string root = Path.Combine(Path.GetTempPath(), "FireflyMemoryPhase45", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string databasePath = Path.Combine(root, "memory.sqlite3");
LongTermMemoryStore store = new(databasePath);
MemoryWriter writer = new(store, writeIntervalTurns: 1);

MemoryWriteResult question = await WriteAsync(writer, store, "你喜欢喝什么？");
Assert(question.SemanticWrites == 0, "A question must never become a preference memory.");

MemoryWriteResult explicitPreference = await WriteAsync(writer, store, "我喜欢喝美式咖啡。");
Assert(explicitPreference.SemanticWrites == 1, "An explicit drink preference must be saved.");

MemoryWriteResult multiFact = await WriteAsync(
    writer,
    store,
    "我平时喜欢喝美式咖啡，不太喜欢太甜的饮料。");
Assert(multiFact.SemanticWrites == 2, "One message with two explicit preferences must create two candidates.");

MemoryWriteResult project = await WriteAsync(writer, store, "我最近正在做一个 STM 压电马达项目。");
Assert(project.SemanticWrites == 1, "A clear current project must be saved.");

MemoryWriteResult milestone = await WriteAsync(writer, store, "我终于完成了驱动板调试，今天特别开心。");
Assert(milestone.EpisodicWrites == 1, "A concrete milestone must create episodic memory.");

MemoryWriteResult lowSignal = await WriteAsync(writer, store, "哈哈");
Assert(lowSignal.SemanticWrites == 0 && lowSignal.EpisodicWrites == 0, "Low-information chat must not create memory.");

await WriteAsync(writer, store, "我喜欢喝拿铁。");
await WriteAsync(writer, store, "我喜欢喝美式咖啡。");
await WriteAsync(writer, store, "我喜欢喝美式咖啡。");

await using (SqliteConnection connection = new($"Data Source={databasePath}"))
{
    await connection.OpenAsync();
    await using SqliteCommand questionLeak = connection.CreateCommand();
    questionLeak.CommandText = "SELECT COUNT(*) FROM semantic_memories WHERE object LIKE '%什么%';";
    Assert(Convert.ToInt32(await questionLeak.ExecuteScalarAsync()) == 0, "Question placeholders must not enter SQLite.");

    await using SqliteCommand versions = connection.CreateCommand();
    versions.CommandText = """
        SELECT
            SUM(CASE WHEN status = 'active' THEN 1 ELSE 0 END),
            SUM(CASE WHEN status = 'superseded' THEN 1 ELSE 0 END),
            COUNT(*)
        FROM semantic_memories
        WHERE normalized_key = 'user|preferred_drink';
        """;
    await using SqliteDataReader reader = await versions.ExecuteReaderAsync();
    Assert(await reader.ReadAsync(), "Preference versions should exist.");
    Assert(reader.GetInt32(0) == 1, "Exactly one value per normalized fact slot may be active.");
    Assert(reader.GetInt32(1) >= 1, "A changed preference must supersede the prior version.");
    Assert(reader.GetInt32(2) <= 2, "Reasserting the same value must not create duplicate rows.");
}

MemoryWriter defensiveWriter = new(store, 1, new UnsafeQuestionExtractor());
MemoryWriteResult rejected = await WriteAsync(defensiveWriter, store, "你喜欢喝什么？");
Assert(rejected.SemanticWrites == 0 && rejected.RejectedCandidates == 1,
    "Code validation must reject question-like candidates even if an extractor emits one.");

Console.WriteLine("memory phase 4.5 extraction/conflict: question rejection, explicit facts, multi-fact, and versioning passed");
Console.WriteLine($"test database: {databasePath}");
return 0;

static async Task<MemoryWriteResult> WriteAsync(MemoryWriter writer, LongTermMemoryStore store, string text)
{
    PersistedMessage message = await store.StoreMessageAsync("user", text, CancellationToken.None);
    return await writer.ConsolidateAsync(message, CancellationToken.None);
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class UnsafeQuestionExtractor : IMemoryExtractionProvider
{
    public Task<MemoryExtractionResponse> ExtractAsync(
        MemoryExtractionRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(new MemoryExtractionResponse(
            """{"schema_version":2,"episodic":[],"semantic":[{"subject":"user","predicate":"preferred_drink","object":"喝什么","confidence":0.99,"importance":0.9,"normalized_key":"user|preferred_drink","status":"active"}]}""",
            "unsafe_test",
            "unsafe_test"));
}
