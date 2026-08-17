using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

/// <summary>
/// SQLite-backed long-term memory. Working conversation history intentionally
/// remains outside this store, so reopening the app creates a fresh session
/// while durable memories can still be retrieved as references.
/// </summary>
internal sealed class LongTermMemoryStore
{
    private readonly string _connectionString;
    private readonly IMemoryEmbeddingProvider _embeddingProvider;
    private readonly Guid _sessionId = Guid.CreateVersion7();
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    public LongTermMemoryStore(string databasePath, IMemoryEmbeddingProvider? embeddingProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        DatabasePath = fullPath;
        _embeddingProvider = embeddingProvider ?? new HashEmbeddingProvider();
    }

    public string DatabasePath { get; }

    public async Task<PersistedMessage> StoreMessageAsync(string role, string content, CancellationToken cancellationToken)
    {
        if (role is not ("user" or "assistant"))
            throw new ArgumentException("Only user and assistant messages can be stored.", nameof(role));
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        await EnsureInitializedAsync(cancellationToken);
        PersistedMessage message = new(Guid.CreateVersion7(), _sessionId, role, content.Trim(), DateTimeOffset.UtcNow);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (id, session_id, role, content, created_at)
            VALUES ($id, $sessionId, $role, $content, $createdAt);
            """;
        command.Parameters.AddWithValue("$id", message.Id.ToString("N"));
        command.Parameters.AddWithValue("$sessionId", message.SessionId.ToString("N"));
        command.Parameters.AddWithValue("$role", message.Role);
        command.Parameters.AddWithValue("$content", message.Content);
        command.Parameters.AddWithValue("$createdAt", FormatDate(message.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return message;
    }

    public async Task UpsertEpisodicAsync(
        EpisodicMemoryCandidate candidate,
        Guid sourceMessageId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        float[] embedding = _embeddingProvider.CreateEmbedding(candidate.Content);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO episodic_memories
                (id, content, importance, emotion, tags_json, source_message_id, embedding, embedding_model, created_at, last_accessed_at)
            VALUES
                ($id, $content, $importance, $emotion, $tags, $sourceMessageId, $embedding, $embeddingModel, $createdAt, $lastAccessedAt);
            """;
        command.Parameters.AddWithValue("$id", Guid.CreateVersion7().ToString("N"));
        command.Parameters.AddWithValue("$content", candidate.Content);
        command.Parameters.AddWithValue("$importance", candidate.Importance);
        command.Parameters.AddWithValue("$emotion", candidate.Emotion);
        command.Parameters.AddWithValue("$tags", System.Text.Json.JsonSerializer.Serialize(candidate.Tags));
        command.Parameters.AddWithValue("$sourceMessageId", sourceMessageId.ToString("N"));
        command.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding);
        command.Parameters.AddWithValue("$embeddingModel", _embeddingProvider.ModelName);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        command.Parameters.AddWithValue("$lastAccessedAt", FormatDate(now));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertSemanticAsync(
        SemanticMemoryCandidate candidate,
        Guid sourceMessageId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string content = $"{candidate.Subject} {candidate.Predicate} {candidate.Object}";
        float[] embedding = _embeddingProvider.CreateEmbedding(content);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO semantic_memories
                (id, subject, predicate, object, confidence, importance, source_message_id, embedding, embedding_model, created_at, updated_at, last_accessed_at)
            VALUES
                ($id, $subject, $predicate, $object, $confidence, $importance, $sourceMessageId, $embedding, $embeddingModel, $createdAt, $updatedAt, $lastAccessedAt)
            ON CONFLICT(subject, predicate, object) DO UPDATE SET
                confidence = MAX(semantic_memories.confidence, excluded.confidence),
                importance = MAX(semantic_memories.importance, excluded.importance),
                source_message_id = excluded.source_message_id,
                embedding = excluded.embedding,
                embedding_model = excluded.embedding_model,
                updated_at = excluded.updated_at,
                last_accessed_at = excluded.last_accessed_at;
            """;
        command.Parameters.AddWithValue("$id", Guid.CreateVersion7().ToString("N"));
        command.Parameters.AddWithValue("$subject", candidate.Subject);
        command.Parameters.AddWithValue("$predicate", candidate.Predicate);
        command.Parameters.AddWithValue("$object", candidate.Object);
        command.Parameters.AddWithValue("$confidence", candidate.Confidence);
        command.Parameters.AddWithValue("$importance", candidate.Importance);
        command.Parameters.AddWithValue("$sourceMessageId", sourceMessageId.ToString("N"));
        command.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding);
        command.Parameters.AddWithValue("$embeddingModel", _embeddingProvider.ModelName);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        command.Parameters.AddWithValue("$updatedAt", FormatDate(now));
        command.Parameters.AddWithValue("$lastAccessedAt", FormatDate(now));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MemoryRetrievalResult> RetrieveAsync(string query, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return MemoryRetrievalResult.Empty;

        await EnsureInitializedAsync(cancellationToken);
        float[] queryEmbedding = _embeddingProvider.CreateEmbedding(query);
        List<StoredMemory> candidates = [];
        await using (SqliteConnection connection = await OpenConnectionAsync(cancellationToken))
        {
            candidates.AddRange(await ReadEpisodicAsync(connection, cancellationToken));
            candidates.AddRange(await ReadSemanticAsync(connection, cancellationToken));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<RankedMemory> ranked = candidates
            .Select(memory => Rank(memory, queryEmbedding, now))
            .Where(result => result.Similarity >= 0.025)
            .OrderByDescending(result => result.Score)
            .ThenByDescending(result => result.Memory.CreatedAt)
            .Take(limit)
            .ToList();

        if (ranked.Count == 0)
            return MemoryRetrievalResult.Empty;

        await UpdateLastAccessedAsync(ranked.Select(result => result.Memory), now, cancellationToken);
        return new MemoryRetrievalResult(ranked.Select(result => new RetrievedMemory(
            result.Memory.Kind,
            result.Memory.Content,
            result.Score,
            result.Memory.Importance,
            result.Memory.SourceMessageId,
            result.Memory.CreatedAt)).ToList());
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
            return;

        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS messages (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL,
                    role TEXT NOT NULL CHECK(role IN ('user', 'assistant')),
                    content TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_messages_session_created ON messages(session_id, created_at);

                CREATE TABLE IF NOT EXISTS episodic_memories (
                    id TEXT PRIMARY KEY,
                    content TEXT NOT NULL,
                    importance REAL NOT NULL CHECK(importance >= 0 AND importance <= 1),
                    emotion TEXT NOT NULL,
                    tags_json TEXT NOT NULL,
                    source_message_id TEXT NOT NULL,
                    embedding BLOB NOT NULL,
                    embedding_model TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    last_accessed_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_episodic_created ON episodic_memories(created_at);

                CREATE TABLE IF NOT EXISTS semantic_memories (
                    id TEXT PRIMARY KEY,
                    subject TEXT NOT NULL,
                    predicate TEXT NOT NULL,
                    object TEXT NOT NULL,
                    confidence REAL NOT NULL CHECK(confidence >= 0 AND confidence <= 1),
                    importance REAL NOT NULL CHECK(importance >= 0 AND importance <= 1),
                    source_message_id TEXT NOT NULL,
                    embedding BLOB NOT NULL,
                    embedding_model TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    last_accessed_at TEXT NOT NULL,
                    UNIQUE(subject, predicate, object)
                );
                CREATE INDEX IF NOT EXISTS ix_semantic_updated ON semantic_memories(updated_at);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private async Task<List<StoredMemory>> ReadEpisodicAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, content, importance, source_message_id, embedding, embedding_model, created_at
            FROM episodic_memories;
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<StoredMemory> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            float[]? embedding = ReadCompatibleEmbedding(reader.GetFieldValue<byte[]>(4), reader.GetString(5));
            if (embedding is null)
                continue;
            result.Add(new(
                reader.GetString(0),
                "episodic",
                reader.GetString(1),
                reader.GetDouble(2),
                Guid.ParseExact(reader.GetString(3), "N"),
                embedding,
                ParseDate(reader.GetString(6))));
        }
        return result;
    }

    private async Task<List<StoredMemory>> ReadSemanticAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, subject, predicate, object, confidence, importance, source_message_id, embedding, embedding_model, created_at
            FROM semantic_memories;
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<StoredMemory> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            float[]? embedding = ReadCompatibleEmbedding(reader.GetFieldValue<byte[]>(7), reader.GetString(8));
            if (embedding is null)
                continue;
            string content = $"{reader.GetString(1)} {reader.GetString(2)} {reader.GetString(3)}";
            double combinedImportance = (reader.GetDouble(4) + reader.GetDouble(5)) / 2;
            result.Add(new(
                reader.GetString(0),
                "semantic",
                content,
                combinedImportance,
                Guid.ParseExact(reader.GetString(6), "N"),
                embedding,
                ParseDate(reader.GetString(9))));
        }
        return result;
    }

    private async Task UpdateLastAccessedAsync(IEnumerable<StoredMemory> memories, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<StoredMemory> episodic = memories.Where(memory => memory.Kind == "episodic").ToList();
        List<StoredMemory> semantic = memories.Where(memory => memory.Kind == "semantic").ToList();
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await UpdateLastAccessedForKindAsync(connection, "episodic_memories", episodic, now, cancellationToken);
        await UpdateLastAccessedForKindAsync(connection, "semantic_memories", semantic, now, cancellationToken);
    }

    private static async Task UpdateLastAccessedForKindAsync(
        SqliteConnection connection,
        string table,
        IReadOnlyList<StoredMemory> memories,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (memories.Count == 0)
            return;
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"UPDATE {table} SET last_accessed_at = $lastAccessedAt WHERE id = $id;";
        SqliteParameter timestamp = command.Parameters.AddWithValue("$lastAccessedAt", FormatDate(now));
        SqliteParameter id = command.Parameters.Add("$id", SqliteType.Text);
        foreach (StoredMemory memory in memories)
        {
            id.Value = memory.Id;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private RankedMemory Rank(StoredMemory memory, float[] queryEmbedding, DateTimeOffset now)
    {
        double similarity = Math.Max(0, CosineSimilarity(queryEmbedding, memory.Embedding));
        double recency = Math.Exp(-Math.Max(0, (now - memory.CreatedAt).TotalDays) / 45);
        double score = (0.68 * similarity) + (0.20 * memory.Importance) + (0.12 * recency);
        return new(memory, similarity, score);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private float[]? ReadCompatibleEmbedding(byte[] bytes, string model)
    {
        if (!string.Equals(model, _embeddingProvider.ModelName, StringComparison.Ordinal) ||
            bytes.Length != _embeddingProvider.Dimensions * sizeof(float))
            return null;
        float[] result = new float[_embeddingProvider.Dimensions];
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
        return result;
    }

    private static byte[] SerializeEmbedding(float[] embedding)
    {
        byte[] bytes = new byte[embedding.Length * sizeof(float)];
        Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static double CosineSimilarity(float[] left, float[] right)
    {
        if (left.Length != right.Length)
            return 0;
        double dot = 0;
        double leftMagnitude = 0;
        double rightMagnitude = 0;
        for (int index = 0; index < left.Length; index++)
        {
            dot += left[index] * right[index];
            leftMagnitude += left[index] * left[index];
            rightMagnitude += right[index] * right[index];
        }
        if (leftMagnitude == 0 || rightMagnitude == 0)
            return 0;
        return dot / Math.Sqrt(leftMagnitude * rightMagnitude);
    }

    private static string FormatDate(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private sealed record StoredMemory(
        string Id,
        string Kind,
        string Content,
        double Importance,
        Guid SourceMessageId,
        float[] Embedding,
        DateTimeOffset CreatedAt);

    private sealed record RankedMemory(StoredMemory Memory, double Similarity, double Score);
}
