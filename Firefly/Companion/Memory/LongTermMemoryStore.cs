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
internal sealed class LongTermMemoryStore : IDisposable
{
    private readonly string _connectionString;
    private readonly IMemoryEmbeddingProvider _embeddingProvider;
    private readonly MemoryDiagnosticsLogger? _diagnostics;
    private readonly Guid _sessionId = Guid.CreateVersion7();
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private readonly CancellationTokenSource _migrationCancellation = new();
    private int _embeddingMigrationScheduled;
    private bool _initialized;

    public LongTermMemoryStore(
        string databasePath,
        IMemoryEmbeddingProvider? embeddingProvider = null,
        MemoryDiagnosticsLogger? diagnostics = null)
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
        _diagnostics = diagnostics;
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
        MemoryEmbedding embedding = (await _embeddingProvider.CreateEmbeddingsAsync(
            [candidate.Content], cancellationToken))[0];
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        string? existingId = null;
        await using (SqliteCommand find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id FROM episodic_memories WHERE content = $content LIMIT 1;";
            find.Parameters.AddWithValue("$content", candidate.Content);
            existingId = (string?)await find.ExecuteScalarAsync(cancellationToken);
        }
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = existingId is null
            ? """
                INSERT INTO episodic_memories
                    (id, content, importance, emotion, tags_json, source_message_id, embedding, embedding_model, created_at, last_accessed_at)
                VALUES
                    ($id, $content, $importance, $emotion, $tags, $sourceMessageId, $embedding, $embeddingModel, $createdAt, $lastAccessedAt);
                """
            : """
                UPDATE episodic_memories
                SET importance = MAX(importance, $importance),
                    emotion = $emotion,
                    tags_json = $tags,
                    source_message_id = $sourceMessageId,
                    embedding = $embedding,
                    embedding_model = $embeddingModel,
                    last_accessed_at = $lastAccessedAt
                WHERE id = $id;
                """;
        command.Parameters.AddWithValue("$id", existingId ?? Guid.CreateVersion7().ToString("N"));
        command.Parameters.AddWithValue("$content", candidate.Content);
        command.Parameters.AddWithValue("$importance", candidate.Importance);
        command.Parameters.AddWithValue("$emotion", candidate.Emotion);
        command.Parameters.AddWithValue("$tags", System.Text.Json.JsonSerializer.Serialize(candidate.Tags));
        command.Parameters.AddWithValue("$sourceMessageId", sourceMessageId.ToString("N"));
        command.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding.Vector);
        command.Parameters.AddWithValue("$embeddingModel", embedding.ModelName);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        command.Parameters.AddWithValue("$lastAccessedAt", FormatDate(now));
        await command.ExecuteNonQueryAsync(cancellationToken);
        transaction.Commit();
    }

    public async Task UpsertSemanticAsync(
        SemanticMemoryCandidate candidate,
        Guid sourceMessageId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string content = $"用户 {MemoryCanonicalizer.DisplayPredicate(candidate.Predicate)} {candidate.Object}";
        MemoryEmbedding embedding = (await _embeddingProvider.CreateEmbeddingsAsync(
            [content], cancellationToken))[0];
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();

        string? activeId = null;
        string? activeObject = null;
        int activeVersion = 0;
        await using (SqliteCommand readActive = connection.CreateCommand())
        {
            readActive.Transaction = transaction;
            readActive.CommandText = """
                SELECT id, object, version
                FROM semantic_memories
                WHERE normalized_key = $normalizedKey AND status = 'active'
                ORDER BY updated_at DESC
                LIMIT 1;
                """;
            readActive.Parameters.AddWithValue("$normalizedKey", candidate.NormalizedKey);
            await using SqliteDataReader reader = await readActive.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                activeId = reader.GetString(0);
                activeObject = reader.GetString(1);
                activeVersion = reader.GetInt32(2);
            }
        }

        if (activeId is not null && string.Equals(activeObject, candidate.Object, StringComparison.OrdinalIgnoreCase))
        {
            await UpdateSemanticRowAsync(
                connection,
                transaction,
                activeId,
                candidate,
                sourceMessageId,
                embedding,
                now,
                activeVersion,
                cancellationToken);
            transaction.Commit();
            RecordConflict(candidate, sourceMessageId, "duplicate_refreshed", activeId, null, activeVersion, embedding.ModelName);
            return;
        }

        string? reusableId = null;
        await using (SqliteCommand readSameObject = connection.CreateCommand())
        {
            readSameObject.Transaction = transaction;
            readSameObject.CommandText = """
                SELECT id FROM semantic_memories
                WHERE subject = $subject AND predicate = $predicate AND object = $object
                LIMIT 1;
                """;
            readSameObject.Parameters.AddWithValue("$subject", candidate.Subject);
            readSameObject.Parameters.AddWithValue("$predicate", candidate.Predicate);
            readSameObject.Parameters.AddWithValue("$object", candidate.Object);
            reusableId = (string?)await readSameObject.ExecuteScalarAsync(cancellationToken);
        }

        string newId = reusableId ?? Guid.CreateVersion7().ToString("N");
        int nextVersion = Math.Max(1, activeVersion + 1);
        if (activeId is not null)
        {
            await using SqliteCommand supersede = connection.CreateCommand();
            supersede.Transaction = transaction;
            supersede.CommandText = """
                UPDATE semantic_memories
                SET status = 'superseded', superseded_by = $supersededBy, updated_at = $updatedAt
                WHERE id = $id;
                """;
            supersede.Parameters.AddWithValue("$supersededBy", newId);
            supersede.Parameters.AddWithValue("$updatedAt", FormatDate(now));
            supersede.Parameters.AddWithValue("$id", activeId);
            await supersede.ExecuteNonQueryAsync(cancellationToken);
        }

        if (reusableId is not null)
        {
            await UpdateSemanticRowAsync(
                connection,
                transaction,
                reusableId,
                candidate,
                sourceMessageId,
                embedding,
                now,
                nextVersion,
                cancellationToken);
        }
        else
        {
            await using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO semantic_memories
                    (id, subject, predicate, object, normalized_key, status, superseded_by, version,
                     confidence, importance, source_message_id, embedding, embedding_model,
                     created_at, updated_at, last_accessed_at)
                VALUES
                    ($id, $subject, $predicate, $object, $normalizedKey, 'active', NULL, $version,
                     $confidence, $importance, $sourceMessageId, $embedding, $embeddingModel,
                     $createdAt, $updatedAt, $lastAccessedAt);
                """;
            AddSemanticParameters(insert, newId, candidate, sourceMessageId, embedding, now, nextVersion);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
        RecordConflict(
            candidate,
            sourceMessageId,
            activeId is null ? "inserted" : "superseded_previous_value",
            newId,
            activeId,
            nextVersion,
            embedding.ModelName);
    }

    public async Task<IReadOnlyList<string>> GetActiveSemanticBackgroundAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT subject, predicate, object
            FROM semantic_memories
            WHERE status = 'active'
            ORDER BY importance DESC, updated_at DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<string> facts = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            facts.Add($"{reader.GetString(0)} {MemoryCanonicalizer.DisplayPredicate(reader.GetString(1))} {reader.GetString(2)}");
        }
        return facts;
    }

    public async Task<IReadOnlyList<MemoryEventCandidate>> GetEventCandidatesAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, 'semantic' AS kind,
                   '用户 ' || predicate || ' ' || object AS content,
                   predicate, confidence, importance, source_message_id,
                   created_at, updated_at, last_accessed_at
            FROM semantic_memories
            WHERE status = 'active'
            UNION ALL
            SELECT id, 'episodic', content, NULL, 1.0, importance, source_message_id,
                   created_at, created_at, last_accessed_at
            FROM episodic_memories
            ORDER BY importance DESC, updated_at DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<MemoryEventCandidate> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            string sourceId = reader.GetString(6);
            result.Add(new(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetDouble(4),
                reader.GetDouble(5),
                Guid.TryParseExact(sourceId, "N", out Guid parsedSource) ? parsedSource : Guid.Empty,
                ParseDate(reader.GetString(7)),
                ParseDate(reader.GetString(8)),
                ParseDate(reader.GetString(9))));
        }
        return result;
    }

    public async Task<MemoryRetrievalResult> RetrieveAsync(string query, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return MemoryRetrievalResult.Empty;

        await EnsureInitializedAsync(cancellationToken);
        MemoryEmbedding queryEmbedding = (await _embeddingProvider.CreateEmbeddingsAsync(
            [query], cancellationToken))[0];
        List<StoredMemory> candidates = [];
        await using (SqliteConnection connection = await OpenConnectionAsync(cancellationToken))
        {
            candidates.AddRange(await ReadEpisodicAsync(connection, queryEmbedding, cancellationToken));
            candidates.AddRange(await ReadSemanticAsync(connection, queryEmbedding, cancellationToken));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool overviewQuery = MemoryCanonicalizer.IsOverviewQuery(query);
        List<RankedMemory> ranked = candidates
            .Select(memory => Rank(memory, query, queryEmbedding.Vector, now, overviewQuery))
            .Where(result => IsRelevant(result, queryEmbedding.ModelName, overviewQuery))
            .OrderByDescending(result => result.Score)
            .ThenByDescending(result => result.Memory.CreatedAt)
            .Take(limit)
            .ToList();

        if (!queryEmbedding.UsedFallback && candidates.Any(memory => memory.Embedding is null))
            ScheduleEmbeddingMigration(queryEmbedding.ModelName);

        _diagnostics?.Record("retrieval_ranked", null, new Dictionary<string, object?>
        {
            ["query"] = query,
            ["embedding_model"] = queryEmbedding.ModelName,
            ["embedding_fallback"] = queryEmbedding.UsedFallback,
            ["embedding_fallback_reason"] = queryEmbedding.FallbackReason,
            ["candidate_count"] = candidates.Count,
            ["returned_count"] = ranked.Count,
            ["top_results"] = ranked.Select(result => new
            {
                result.Memory.Kind,
                result.Memory.Content,
                semantic = Math.Round(result.Similarity, 4),
                lexical = Math.Round(result.Lexical, 4),
                entity = Math.Round(result.EntityMatch, 4),
                importance = Math.Round(result.Memory.Importance, 4),
                score = Math.Round(result.Score, 4)
            }).ToList()
        });

        if (ranked.Count == 0)
            return MemoryRetrievalResult.Empty;

        await UpdateLastAccessedAsync(ranked.Select(result => result.Memory), now, cancellationToken);
        return new MemoryRetrievalResult(ranked.Select(result => new RetrievedMemory(
            result.Memory.Kind,
            result.Memory.Content,
            result.Score,
            result.Memory.Importance,
            result.Memory.SourceMessageId,
            result.Memory.CreatedAt,
            result.Reason)).ToList());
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
                    normalized_key TEXT,
                    status TEXT NOT NULL DEFAULT 'active',
                    superseded_by TEXT,
                    version INTEGER NOT NULL DEFAULT 1,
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
            await EnsureSemanticV2ColumnsAsync(connection, cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private static async Task EnsureSemanticV2ColumnsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        HashSet<string> columns = new(StringComparer.OrdinalIgnoreCase);
        await using (SqliteCommand inspect = connection.CreateCommand())
        {
            inspect.CommandText = "PRAGMA table_info(semantic_memories);";
            await using SqliteDataReader reader = await inspect.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                columns.Add(reader.GetString(1));
        }

        (string Name, string Definition)[] additions =
        [
            ("normalized_key", "TEXT"),
            ("status", "TEXT NOT NULL DEFAULT 'active'"),
            ("superseded_by", "TEXT"),
            ("version", "INTEGER NOT NULL DEFAULT 1")
        ];
        foreach ((string name, string definition) in additions)
        {
            if (columns.Contains(name))
                continue;
            await using SqliteCommand alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE semantic_memories ADD COLUMN {name} {definition};";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }

        await using SqliteCommand migrate = connection.CreateCommand();
        migrate.CommandText = """
            UPDATE semantic_memories
            SET normalized_key = lower(trim(subject)) || '|' || lower(trim(predicate))
            WHERE normalized_key IS NULL OR trim(normalized_key) = '';
            UPDATE semantic_memories SET status = 'active' WHERE status IS NULL OR trim(status) = '';
            UPDATE semantic_memories SET version = 1 WHERE version IS NULL OR version < 1;
            CREATE INDEX IF NOT EXISTS ix_semantic_normalized_status
                ON semantic_memories(normalized_key, status, updated_at);
            """;
        await migrate.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task UpdateSemanticRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        SemanticMemoryCandidate candidate,
        Guid sourceMessageId,
        MemoryEmbedding embedding,
        DateTimeOffset now,
        int version,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE semantic_memories SET
                subject = $subject,
                predicate = $predicate,
                object = $object,
                normalized_key = $normalizedKey,
                status = 'active',
                superseded_by = NULL,
                version = $version,
                confidence = MAX(confidence, $confidence),
                importance = MAX(importance, $importance),
                source_message_id = $sourceMessageId,
                embedding = $embedding,
                embedding_model = $embeddingModel,
                updated_at = $updatedAt,
                last_accessed_at = $lastAccessedAt
            WHERE id = $id;
            """;
        AddSemanticParameters(update, id, candidate, sourceMessageId, embedding, now, version);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private void AddSemanticParameters(
        SqliteCommand command,
        string id,
        SemanticMemoryCandidate candidate,
        Guid sourceMessageId,
        MemoryEmbedding embedding,
        DateTimeOffset now,
        int version)
    {
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$subject", candidate.Subject);
        command.Parameters.AddWithValue("$predicate", candidate.Predicate);
        command.Parameters.AddWithValue("$object", candidate.Object);
        command.Parameters.AddWithValue("$normalizedKey", candidate.NormalizedKey);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$confidence", candidate.Confidence);
        command.Parameters.AddWithValue("$importance", candidate.Importance);
        command.Parameters.AddWithValue("$sourceMessageId", sourceMessageId.ToString("N"));
        command.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding.Vector);
        command.Parameters.AddWithValue("$embeddingModel", embedding.ModelName);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        command.Parameters.AddWithValue("$updatedAt", FormatDate(now));
        command.Parameters.AddWithValue("$lastAccessedAt", FormatDate(now));
    }

    private void RecordConflict(
        SemanticMemoryCandidate candidate,
        Guid sourceMessageId,
        string action,
        string activeId,
        string? supersededId,
        int version,
        string embeddingModel)
    {
        _diagnostics?.Record("semantic_upsert", sourceMessageId, new Dictionary<string, object?>
        {
            ["normalized_key"] = candidate.NormalizedKey,
            ["predicate"] = candidate.Predicate,
            ["object"] = candidate.Object,
            ["conflict_action"] = action,
            ["active_id"] = activeId,
            ["superseded_id"] = supersededId,
            ["version"] = version,
            ["embedding_model"] = embeddingModel
        });
    }

    private async Task<List<StoredMemory>> ReadEpisodicAsync(
        SqliteConnection connection,
        MemoryEmbedding queryEmbedding,
        CancellationToken cancellationToken)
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
            string embeddingModel = reader.GetString(5);
            float[]? embedding = ReadCompatibleEmbedding(
                reader.GetFieldValue<byte[]>(4),
                embeddingModel,
                queryEmbedding.ModelName,
                queryEmbedding.Vector.Length);
            result.Add(new(
                reader.GetString(0),
                "episodic",
                reader.GetString(1),
                reader.GetDouble(2),
                Guid.ParseExact(reader.GetString(3), "N"),
                embedding,
                embeddingModel,
                null,
                ParseDate(reader.GetString(6))));
        }
        return result;
    }

    private async Task<List<StoredMemory>> ReadSemanticAsync(
        SqliteConnection connection,
        MemoryEmbedding queryEmbedding,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, subject, predicate, object, confidence, importance, source_message_id, embedding, embedding_model, created_at
            FROM semantic_memories
            WHERE status = 'active';
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<StoredMemory> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            string embeddingModel = reader.GetString(8);
            float[]? embedding = ReadCompatibleEmbedding(
                reader.GetFieldValue<byte[]>(7),
                embeddingModel,
                queryEmbedding.ModelName,
                queryEmbedding.Vector.Length);
            string content = $"用户 {MemoryCanonicalizer.DisplayPredicate(reader.GetString(2))} {reader.GetString(3)}";
            double combinedImportance = (reader.GetDouble(4) + reader.GetDouble(5)) / 2;
            result.Add(new(
                reader.GetString(0),
                "semantic",
                content,
                combinedImportance,
                Guid.ParseExact(reader.GetString(6), "N"),
                embedding,
                embeddingModel,
                reader.GetString(2),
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

    private RankedMemory Rank(
        StoredMemory memory,
        string query,
        float[] queryEmbedding,
        DateTimeOffset now,
        bool overviewQuery)
    {
        double similarity = memory.Embedding is null
            ? 0
            : Math.Max(0, CosineSimilarity(queryEmbedding, memory.Embedding));
        double lexical = LexicalSimilarity(query, memory.Content);
        double entityMatch = MemoryCanonicalizer.QuerySlotMatch(query, memory.Predicate);
        double recency = Math.Exp(-Math.Max(0, (now - memory.CreatedAt).TotalDays) / 45);
        double overviewBoost = overviewQuery && memory.Kind == "semantic" ? 0.18 : 0;
        double score = (0.38 * similarity) +
                       (0.22 * lexical) +
                       (0.25 * entityMatch) +
                       (0.10 * memory.Importance) +
                       (0.05 * recency) +
                       overviewBoost;
        string reason = $"semantic={similarity:F3}; lexical={lexical:F3}; entity={entityMatch:F3}; overview={overviewBoost:F3}; importance={memory.Importance:F3}; recency={recency:F3}";
        return new(memory, similarity, lexical, entityMatch, score, reason);
    }

    private static bool IsRelevant(RankedMemory result, string embeddingModel, bool overviewQuery)
    {
        if (overviewQuery && result.Memory.Kind == "semantic")
            return result.Memory.Importance >= 0.45;
        if (embeddingModel.StartsWith("local-hash-", StringComparison.Ordinal))
        {
            if (result.Memory.Kind == "episodic")
                return result.Similarity >= 0.32 || result.Lexical >= 0.18;
            return result.Similarity >= 0.30 ||
                   result.Lexical >= 0.16 ||
                   result.EntityMatch >= 0.5;
        }
        return result.Similarity >= 0.18 ||
               result.Lexical >= 0.12 ||
               result.EntityMatch >= 0.5;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand busyTimeout = connection.CreateCommand();
        busyTimeout.CommandText = "PRAGMA busy_timeout = 5000;";
        await busyTimeout.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private void ScheduleEmbeddingMigration(string targetModel)
    {
        if (Interlocked.Exchange(ref _embeddingMigrationScheduled, 1) != 0)
            return;
        _diagnostics?.Record("embedding_migration_scheduled", null, new Dictionary<string, object?>
        {
            ["target_model"] = targetModel,
            ["batch_limit"] = 64
        });
        _ = Task.Run(async () =>
        {
            try
            {
                await ReembedIncompatibleAsync(targetModel, 64, _migrationCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                // Application shutdown cancelled background migration.
            }
            catch (Exception ex)
            {
                _diagnostics?.Record("embedding_migration_failed", null, new Dictionary<string, object?>
                {
                    ["target_model"] = targetModel,
                    ["reason"] = ex.Message
                });
            }
        });
    }

    private async Task ReembedIncompatibleAsync(
        string targetModel,
        int limit,
        CancellationToken cancellationToken)
    {
        List<MigrationRow> rows = [];
        await using (SqliteConnection connection = await OpenConnectionAsync(cancellationToken))
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT 'episodic', id, content
                FROM episodic_memories
                WHERE embedding_model <> $targetModel
                UNION ALL
                SELECT 'semantic', id, '用户 ' || predicate || ' ' || object
                FROM semantic_memories
                WHERE embedding_model <> $targetModel
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$targetModel", targetModel);
            command.Parameters.AddWithValue("$limit", limit);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new MigrationRow(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        if (rows.Count == 0)
            return;

        IReadOnlyList<MemoryEmbedding> embeddings = await _embeddingProvider.CreateEmbeddingsAsync(
            rows.Select(row => row.Content).ToList(),
            cancellationToken);
        int updated = 0;
        await using SqliteConnection updateConnection = await OpenConnectionAsync(cancellationToken);
        for (int index = 0; index < rows.Count && index < embeddings.Count; index++)
        {
            MemoryEmbedding embedding = embeddings[index];
            if (!string.Equals(embedding.ModelName, targetModel, StringComparison.Ordinal))
                continue;
            string table = rows[index].Kind == "semantic" ? "semantic_memories" : "episodic_memories";
            await using SqliteCommand update = updateConnection.CreateCommand();
            update.CommandText = $"UPDATE {table} SET embedding = $embedding, embedding_model = $model WHERE id = $id;";
            update.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding.Vector);
            update.Parameters.AddWithValue("$model", embedding.ModelName);
            update.Parameters.AddWithValue("$id", rows[index].Id);
            updated += await update.ExecuteNonQueryAsync(cancellationToken);
        }
        _diagnostics?.Record("embedding_migration_complete", null, new Dictionary<string, object?>
        {
            ["target_model"] = targetModel,
            ["candidate_count"] = rows.Count,
            ["updated_count"] = updated
        });
    }

    private static float[]? ReadCompatibleEmbedding(
        byte[] bytes,
        string model,
        string expectedModel,
        int expectedDimensions)
    {
        if (!string.Equals(model, expectedModel, StringComparison.Ordinal) ||
            bytes.Length != expectedDimensions * sizeof(float))
            return null;
        float[] result = new float[expectedDimensions];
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

    private static double LexicalSimilarity(string left, string right)
    {
        HashSet<string> leftFeatures = LexicalFeatures(left);
        HashSet<string> rightFeatures = LexicalFeatures(right);
        if (leftFeatures.Count == 0 || rightFeatures.Count == 0)
            return 0;
        int intersection = leftFeatures.Count(rightFeatures.Contains);
        return intersection / Math.Sqrt(leftFeatures.Count * rightFeatures.Count);
    }

    private static HashSet<string> LexicalFeatures(string text)
    {
        const string stopCharacters = "我你她他它的了吗呢什么请还记得平时最近用户";
        string normalized = new(text
            .ToLowerInvariant()
            .Where(character => char.IsLetterOrDigit(character))
            .Where(character => !stopCharacters.Contains(character))
            .ToArray());
        HashSet<string> features = new(StringComparer.Ordinal);
        for (int index = 0; index < normalized.Length; index++)
        {
            features.Add(normalized[index].ToString());
            if (index + 1 < normalized.Length)
                features.Add(normalized.Substring(index, 2));
        }
        return features;
    }

    private static string FormatDate(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose()
    {
        _migrationCancellation.Cancel();
        _migrationCancellation.Dispose();
        _initializationLock.Dispose();
        if (_embeddingProvider is IDisposable disposable)
            disposable.Dispose();
    }

    private sealed record MigrationRow(string Kind, string Id, string Content);

    private sealed record StoredMemory(
        string Id,
        string Kind,
        string Content,
        double Importance,
        Guid SourceMessageId,
        float[]? Embedding,
        string EmbeddingModel,
        string? Predicate,
        DateTimeOffset CreatedAt);

    private sealed record RankedMemory(
        StoredMemory Memory,
        double Similarity,
        double Lexical,
        double EntityMatch,
        double Score,
        string Reason);
}
