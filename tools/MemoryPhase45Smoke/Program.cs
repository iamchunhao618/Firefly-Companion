using Firefly.Companion.Memory;
using Firefly.Companion.LLM;
using Microsoft.Data.Sqlite;
using System.Runtime.CompilerServices;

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

MemoryWriter unsafeEpisodicWriter = new(store, 1, new UnsafeEpisodicExtractor());
MemoryWriteResult unsafeEpisode = await WriteAsync(unsafeEpisodicWriter, store, "我不喜欢吃");
Assert(unsafeEpisode.EpisodicWrites == 0 && unsafeEpisode.RejectedCandidates == 1,
    "An LLM-authored event that is not grounded in a durable user event must be rejected.");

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

MemoryRetrievalResult drinkRecall = await store.RetrieveAsync("你记得我平时喜欢喝什么吗？", 4, CancellationToken.None);
Assert(drinkRecall.Memories.Count > 0 && drinkRecall.Memories[0].Content.Contains("美式咖啡", StringComparison.Ordinal),
    "Hybrid retrieval should rank the active drink preference first.");
Assert(drinkRecall.Memories.All(memory => !memory.Content.Contains("拿铁", StringComparison.Ordinal)),
    "Superseded preference values must not be retrieved.");
Assert(drinkRecall.Memories[0].RetrievalReason.Contains("semantic=", StringComparison.Ordinal),
    "Retrieval should expose its ranking reason for diagnostics.");

MemoryRetrievalResult unrelated = await store.RetrieveAsync("明天的天气和气温如何？", 4, CancellationToken.None);
Assert(unrelated.Memories.Count == 0, "An unrelated query should not receive a low-relevance memory.");

MemoryRetrievalResult overview = await store.RetrieveAsync("你对我有什么了解啊？", 4, CancellationToken.None);
Assert(overview.Memories.Any(memory => memory.Kind == "semantic"),
    "A user-profile overview question should return important active semantic memories.");

MemoryWriter defensiveWriter = new(store, 1, new UnsafeQuestionExtractor());
MemoryWriteResult rejected = await WriteAsync(defensiveWriter, store, "你喜欢喝什么？");
Assert(rejected.SemanticWrites == 0 && rejected.RejectedCandidates == 1,
    "Code validation must reject question-like candidates even if an extractor emits one.");

await VerifyEmbeddingFallbackAsync(root);
await VerifyEmbeddingMigrationAsync(root);
await VerifyLlmExtractionRoutingAsync(root);
await VerifyPreviouslyMissedAssertionsAsync(root);
await VerifyIntegrityRepairAsync(root);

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

static async Task VerifyEmbeddingFallbackAsync(string root)
{
    string path = Path.Combine(root, "fallback.sqlite3");
    using LongTermMemoryStore fallbackStore = new(
        path,
        new FallbackMemoryEmbeddingProvider(new ThrowingEmbeddingProvider(), new HashEmbeddingProvider()));
    MemoryWriter fallbackWriter = new(fallbackStore, 1);
    MemoryWriteResult write = await WriteAsync(fallbackWriter, fallbackStore, "我喜欢喝美式咖啡。");
    Assert(write.SemanticWrites == 1, "Embedding failure must not prevent a durable memory write.");
    MemoryRetrievalResult recall = await fallbackStore.RetrieveAsync("我喜欢喝什么？", 3, CancellationToken.None);
    Assert(recall.Memories.Any(memory => memory.Content.Contains("美式咖啡", StringComparison.Ordinal)),
        "Hash fallback plus hybrid retrieval must remain usable.");
}

static async Task VerifyEmbeddingMigrationAsync(string root)
{
    string path = Path.Combine(root, "migration.sqlite3");
    using (LongTermMemoryStore hashStore = new(path))
    {
        MemoryWriter writer = new(hashStore, 1);
        await WriteAsync(writer, hashStore, "我最近正在做一个机械键盘项目。");
    }

    using LongTermMemoryStore semanticStore = new(path, new DeterministicSemanticEmbeddingProvider());
    MemoryRetrievalResult firstRead = await semanticStore.RetrieveAsync("我最近在做什么项目？", 3, CancellationToken.None);
    Assert(firstRead.Memories.Any(memory => memory.Content.Contains("机械键盘", StringComparison.Ordinal)),
        "Lexical/entity ranking must bridge an embedding model migration immediately.");

    string? model = null;
    for (int attempt = 0; attempt < 20 && model != "semantic-test-v1"; attempt++)
    {
        await Task.Delay(50);
        await using SqliteConnection connection = new($"Data Source={path}");
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT embedding_model FROM semantic_memories WHERE status = 'active' LIMIT 1;";
        model = (string?)await command.ExecuteScalarAsync();
    }
    Assert(model == "semantic-test-v1", "Incompatible stored vectors should be re-embedded in the background.");
}

static async Task VerifyLlmExtractionRoutingAsync(string root)
{
    string path = Path.Combine(root, "llm-extraction.sqlite3");
    using LongTermMemoryStore llmStore = new(path);
    const string validJson = """
        {"schema_version":2,"episodic":[],"semantic":[{"subject":"user","predicate":"preferred_software","object":"VS Code","confidence":0.96,"importance":0.8,"normalized_key":"user|preferred_software","status":"active"}]}
        """;
    MemoryWriter fastWriter = new(
        llmStore,
        1,
        new LlmMemoryExtractionProvider(
            new FixedLlmProvider(validJson),
            "fast-test-model",
            new RuleBasedMemoryExtractionProvider()));
    MemoryWriteResult fast = await WriteAsync(fastWriter, llmStore, "我喜欢用 VS Code。");
    Assert(fast.SemanticWrites == 1 && fast.ExtractionProvider == "fast_llm" && fast.ExtractionModel == "fast-test-model",
        "Valid strict JSON should use the configured fast extraction model.");

    MemoryWriter fallbackWriter = new(
        llmStore,
        1,
        new LlmMemoryExtractionProvider(
            new FixedLlmProvider("not-json"),
            "fast-test-model",
            new RuleBasedMemoryExtractionProvider()));
    MemoryWriteResult fallback = await WriteAsync(fallbackWriter, llmStore, "我喜欢喝乌龙茶。");
    Assert(fallback.SemanticWrites == 1 && fallback.ExtractionProvider == "local_rule_fallback",
        "Malformed model output must fall back to deterministic extraction.");

    const string advancedJson = """
        {"schema_version":2,"episodic":[],"semantic":[{"subject":"user","predicate":"preferred_drink","object":"美式咖啡","confidence":0.97,"importance":0.8,"normalized_key":"user|preferred_drink","status":"active"}]}
        """;
    MemoryWriter advancedWriter = new(
        llmStore,
        1,
        new LlmMemoryExtractionProvider(
            new FixedLlmProvider("not-json"),
            "fast-test-model",
            new RuleBasedMemoryExtractionProvider(),
            new FixedLlmProvider(advancedJson),
            "advanced-test-model"));
    MemoryWriteResult advanced = await WriteAsync(
        advancedWriter,
        llmStore,
        "我以前喜欢喝拿铁，不过现在改成美式咖啡。");
    Assert(advanced.SemanticWrites == 1 && advanced.ExtractionProvider == "advanced_llm",
        "Only a complex message with failed fast extraction should escalate to the advanced model.");
}

static async Task VerifyPreviouslyMissedAssertionsAsync(string root)
{
    string path = Path.Combine(root, "missed-assertions.sqlite3");
    using LongTermMemoryStore missedStore = new(path);
    MemoryWriter sparseWriter = new(missedStore, 20);
    await WriteAsync(sparseWriter, missedStore, "你好");
    MemoryWriteResult embeddedQuestion = await WriteAsync(
        sparseWriter,
        missedStore,
        "你知道我特别喜欢喝美式吗？");
    Assert(embeddedQuestion.Attempted && embeddedQuestion.SemanticWrites == 1,
        "An explicit self-assertion inside a question must bypass interval scheduling and be stored.");

    PersistedMessage shortAnswer = await missedStore.StoreMessageAsync("user", "冰美式", CancellationToken.None);
    MemoryWriteResult contextual = await sparseWriter.ConsolidateAsync(
        shortAnswer,
        ["assistant: 你平时喜欢喝什么饮料？"],
        CancellationToken.None);
    Assert(contextual.Attempted && contextual.SemanticWrites == 1,
        "A compact answer to a stable-profile question should be interpreted using nearby context.");

    MemoryRetrievalResult recall = await missedStore.RetrieveAsync("你知道我喜欢喝什么吗？", 3, CancellationToken.None);
    Assert(recall.Memories.Count > 0 && recall.Memories[0].Content.Contains("冰美式", StringComparison.Ordinal),
        "The contextual answer should be retrievable through slot-aware ranking.");

    const string normalizedJson = """
        {"schema_version":2,"episodic":[],"semantic":[{"subject":"user","predicate":"preferred_drink","object":"美式咖啡","confidence":0.94,"importance":0.8,"normalized_key":"user|preferred_drink","status":"active"}]}
        """;
    MemoryWriter normalizedWriter = new(
        missedStore,
        20,
        new LlmMemoryExtractionProvider(
            new FixedLlmProvider(normalizedJson),
            "normalizing-test-model",
            new RuleBasedMemoryExtractionProvider()));
    MemoryWriteResult normalized = await WriteAsync(
        normalizedWriter,
        missedStore,
        "你知道我特别喜欢喝美式吗？");
    Assert(normalized.SemanticWrites == 1,
        "A concise model normalization with strong source overlap should pass grounding.");
}

static async Task VerifyIntegrityRepairAsync(string root)
{
    string path = Path.Combine(root, "integrity-repair.sqlite3");
    using LongTermMemoryStore repairStore = new(path);
    PersistedMessage incomplete = await repairStore.StoreMessageAsync("user", "我不喜欢吃", CancellationToken.None);
    await repairStore.UpsertEpisodicAsync(
        new EpisodicMemoryCandidate("用户表示不喜欢吃虚构蛋糕", 0.8, "negative", ["hallucinated"]),
        incomplete.Id,
        CancellationToken.None);
    await repairStore.StoreMessageAsync("assistant", "知道了。", CancellationToken.None);
    await repairStore.StoreMessageAsync("user", "你知道我特别喜欢喝美式吗？", CancellationToken.None);
    using (LongTermMemoryStore questionSession = new(path))
        await questionSession.StoreMessageAsync("assistant", "你平时喜欢吃什么？", CancellationToken.None);
    using (LongTermMemoryStore greetingSession = new(path))
        await greetingSession.StoreMessageAsync("user", "hello hello", CancellationToken.None);

    MemoryIntegrityReport first = await new MemoryIntegrityService(repairStore)
        .RunOnceAsync(CancellationToken.None);
    Assert(!first.AlreadyApplied && first.InvalidEpisodicRemoved == 1 && first.SemanticFactsRecovered >= 1,
        "Integrity repair must remove old hallucinated events and backfill skipped explicit facts.");

    await using (SqliteConnection connection = new($"Data Source={path}"))
    {
        await connection.OpenAsync();
        await using SqliteCommand count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM episodic_memories WHERE content LIKE '%虚构蛋糕%';";
        Assert(Convert.ToInt32(await count.ExecuteScalarAsync()) == 0,
            "The invalid historical episodic row must be deleted.");
        count.CommandText = "SELECT COUNT(*) FROM semantic_memories WHERE object = 'hello hello';";
        Assert(Convert.ToInt32(await count.ExecuteScalarAsync()) == 0,
            "Repair must never connect a question and answer across different sessions.");
    }

    MemoryIntegrityReport second = await new MemoryIntegrityService(repairStore)
        .RunOnceAsync(CancellationToken.None);
    Assert(second.AlreadyApplied, "The integrity repair must be idempotent and version-marked.");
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

sealed class UnsafeEpisodicExtractor : IMemoryExtractionProvider
{
    public Task<MemoryExtractionResponse> ExtractAsync(
        MemoryExtractionRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(new MemoryExtractionResponse(
            """{"schema_version":2,"episodic":[{"content":"用户表示不喜欢吃虚构蛋糕","importance":0.9,"emotion":"negative","tags":["hallucinated"]}],"semantic":[]}""",
            "unsafe_test",
            "unsafe_test"));
}

sealed class ThrowingEmbeddingProvider : IMemoryEmbeddingProvider
{
    public string PreferredModelName => "unavailable-semantic-v1";

    public Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken) =>
        throw new HttpRequestException("synthetic embedding outage");
}

sealed class DeterministicSemanticEmbeddingProvider : IMemoryEmbeddingProvider
{
    public string PreferredModelName => "semantic-test-v1";

    public Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MemoryEmbedding> result = texts
            .Select(text => new MemoryEmbedding(Vector(text), PreferredModelName))
            .ToList();
        return Task.FromResult(result);
    }

    private static float[] Vector(string text)
    {
        float[] vector = new float[8];
        foreach (char character in text)
            vector[character % vector.Length] += 1;
        double magnitude = Math.Sqrt(vector.Sum(value => value * value));
        for (int index = 0; index < vector.Length; index++)
            vector[index] = magnitude == 0 ? 0 : (float)(vector[index] / magnitude);
        return vector;
    }
}

sealed class FixedLlmProvider(string response) : ILLMProvider
{
    public async IAsyncEnumerable<string> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        yield return response;
    }
}
