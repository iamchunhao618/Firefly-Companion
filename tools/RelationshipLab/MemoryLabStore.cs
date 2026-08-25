using Firefly.Companion.Memory;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Firefly.RelationshipLab;

/// <summary>
/// Administrative access for the standalone Lab. It intentionally uses the
/// same SQLite tables as Firefly but keeps all inspection and manual-edit
/// behavior outside the companion's runtime pipeline.
/// </summary>
internal sealed class MemoryLabStore
{
    private static readonly HashSet<string> ValueScopedPredicates = new(StringComparer.Ordinal)
    {
        "preference", "dislike", "hobby", "interest", "goal", "important_fact"
    };

    private static readonly HashSet<string> SupportedPredicates = new(StringComparer.Ordinal)
    {
        "name", "current_project", "preferred_drink", "disliked_drink",
        "preferred_food", "disliked_food", "preferred_software", "preference",
        "dislike", "location", "occupation", "birthday", "hobby", "interest",
        "goal", "important_fact"
    };

    private readonly string _connectionString;
    private readonly HashEmbeddingProvider _localEmbeddingProvider = new();
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    public MemoryLabStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task<MemoryLabSummary> GetSummaryAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        int currentFacts = await CountAsync(connection, "SELECT COUNT(*) FROM semantic_memories WHERE status = 'active';", cancellationToken);
        int historicalFacts = await CountAsync(connection, "SELECT COUNT(*) FROM semantic_memories WHERE status <> 'active';", cancellationToken);
        int events = await CountAsync(connection, "SELECT COUNT(*) FROM episodic_memories;", cancellationToken);
        IReadOnlyList<MemoryLabItem> current = await ReadItemsAsync(connection, string.Empty, false, cancellationToken);
        return new MemoryLabSummary(currentFacts, historicalFacts, events, current.Where(item => item.IsSemantic && item.IsCurrent).ToArray());
    }

    public async Task<IReadOnlyList<MemoryLabItem>> SearchAsync(
        string search,
        bool includeHistory,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        return await ReadItemsAsync(connection, search, includeHistory, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryEventCandidate>> GetEventCandidatesAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, 'semantic', '用户 ' || predicate || ' ' || object,
                   predicate, confidence, importance, source_message_id,
                   created_at, updated_at, last_accessed_at
            FROM semantic_memories WHERE status = 'active'
            UNION ALL
            SELECT id, 'episodic', content, NULL, 1.0, importance, source_message_id,
                   created_at, created_at, last_accessed_at
            FROM episodic_memories
            ORDER BY importance DESC, updated_at DESC
            LIMIT 200;
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<MemoryEventCandidate> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            string sourceId = reader.GetString(6);
            result.Add(new(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetDouble(4), reader.GetDouble(5),
                Guid.TryParseExact(sourceId, "N", out Guid parsed) ? parsed : Guid.Empty,
                ParseDate(reader.GetString(7)), ParseDate(reader.GetString(8)), ParseDate(reader.GetString(9))));
        }
        return result;
    }

    public async Task<MemoryLabItem> SaveAsync(
        MemoryLabEdit edit,
        MemoryLabItem? selected,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        string kind = edit.Kind.Trim().ToLowerInvariant();
        return kind switch
        {
            "semantic" => await SaveSemanticAsync(edit, selected, cancellationToken),
            "episodic" => await SaveEpisodicAsync(edit, selected, cancellationToken),
            _ => throw new InvalidOperationException("未知的记忆类型。")
        };
    }

    public async Task DeleteAsync(MemoryLabItem item, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        if (item.IsSemantic)
        {
            await using SqliteCommand clearPointer = connection.CreateCommand();
            clearPointer.Transaction = transaction;
            clearPointer.CommandText = "UPDATE semantic_memories SET superseded_by = NULL WHERE superseded_by = $id;";
            clearPointer.Parameters.AddWithValue("$id", item.Id);
            await clearPointer.ExecuteNonQueryAsync(cancellationToken);
        }
        await using SqliteCommand delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = item.IsSemantic
            ? "DELETE FROM semantic_memories WHERE id = $id;"
            : "DELETE FROM episodic_memories WHERE id = $id;";
        delete.Parameters.AddWithValue("$id", item.Id);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<MemoryLabItem> RestoreAsync(MemoryLabItem item, CancellationToken cancellationToken)
    {
        if (!item.IsSemantic)
            throw new InvalidOperationException("只有“已被覆盖”的认识版本可以恢复。" );
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int nextVersion = await GetNextVersionAsync(connection, transaction, item.NormalizedKey ?? string.Empty, cancellationToken);
        string? activeId = await FindActiveIdAsync(connection, transaction, item.NormalizedKey ?? string.Empty, cancellationToken);
        if (!string.IsNullOrEmpty(activeId) && !string.Equals(activeId, item.Id, StringComparison.Ordinal))
            await SupersedeAsync(connection, transaction, activeId, item.Id, now, cancellationToken);

        await using SqliteCommand restore = connection.CreateCommand();
        restore.Transaction = transaction;
        restore.CommandText = """
            UPDATE semantic_memories
            SET status = 'active', superseded_by = NULL, version = $version, updated_at = $updatedAt
            WHERE id = $id;
            """;
        restore.Parameters.AddWithValue("$version", nextVersion);
        restore.Parameters.AddWithValue("$updatedAt", FormatDate(now));
        restore.Parameters.AddWithValue("$id", item.Id);
        await restore.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetByIdAsync(item.Id, cancellationToken)
            ?? throw new InvalidOperationException("恢复后未能读取记忆。" );
    }

    /// <summary>
    /// Repairs only structural inconsistencies: missing canonical keys and
    /// multiple active rows for a single identity. It never deletes a memory.
    /// </summary>
    public async Task<MemoryReorganizeReport> ReorganizeAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        List<(string Id, string ExpectedKey)> keyUpdates = [];
        await using (SqliteCommand read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT id, subject, predicate, object, normalized_key FROM semantic_memories;";
            await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string expected = BuildNormalizedKey(reader.GetString(1), reader.GetString(2), reader.GetString(3));
                string current = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                if (!string.Equals(expected, current, StringComparison.Ordinal))
                    keyUpdates.Add((reader.GetString(0), expected));
            }
        }

        foreach ((string id, string key) in keyUpdates)
        {
            await using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE semantic_memories SET normalized_key = $key WHERE id = $id;";
            update.Parameters.AddWithValue("$key", key);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        Dictionary<string, List<StructuralRow>> groups = new(StringComparer.Ordinal);
        await using (SqliteCommand readGroups = connection.CreateCommand())
        {
            readGroups.Transaction = transaction;
            readGroups.CommandText = """
                SELECT id, normalized_key, status, confidence, updated_at
                FROM semantic_memories
                ORDER BY updated_at DESC, confidence DESC;
                """;
            await using SqliteDataReader reader = await readGroups.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string key = reader.GetString(1);
                if (!groups.TryGetValue(key, out List<StructuralRow>? group))
                    groups[key] = group = [];
                group.Add(new StructuralRow(
                    reader.GetString(0),
                    reader.GetString(2),
                    reader.GetDouble(3),
                    ParseDate(reader.GetString(4))));
            }
        }

        int conflictsResolved = 0;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (List<StructuralRow> group in groups.Values)
        {
            List<StructuralRow> active = group.Where(row => row.Status == "active").ToList();
            if (active.Count <= 1)
                continue;
            StructuralRow winner = active
                .OrderByDescending(row => row.UpdatedAt)
                .ThenByDescending(row => row.Confidence)
                .First();
            foreach (StructuralRow row in active.Where(row => row.Id != winner.Id))
            {
                await SupersedeAsync(connection, transaction, row.Id, winner.Id, now, cancellationToken);
                conflictsResolved++;
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return new MemoryReorganizeReport(keyUpdates.Count, conflictsResolved);
    }

    public async Task<IReadOnlyList<MemoryRecallDiagnostic>> GetRecallDiagnosticsAsync(
        string projectRoot,
        MemoryLabItem? selected,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(projectRoot, "logs", "memory-intelligence.jsonl");
        if (!File.Exists(path))
            return [];

        string selectedContent = selected?.RuntimeRetrievalContent ?? string.Empty;
        List<MemoryRecallDiagnostic> diagnostics = [];
        foreach (string line in File.ReadLines(path).Reverse().Take(600).Reverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("event_name", out JsonElement name) ||
                    !string.Equals(name.GetString(), "retrieval_ranked", StringComparison.Ordinal))
                    continue;
                JsonElement details = root.GetProperty("details");
                string query = details.GetProperty("query").GetString() ?? string.Empty;
                DateTimeOffset timestamp = root.TryGetProperty("timestamp_utc", out JsonElement timestampValue)
                    ? ParseDate(timestampValue.GetString() ?? string.Empty)
                    : DateTimeOffset.UtcNow;
                if (!details.TryGetProperty("top_results", out JsonElement results) || results.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (JsonElement result in results.EnumerateArray())
                {
                    string content = result.GetProperty("content").GetString() ?? string.Empty;
                    bool isSelected = selected is not null && string.Equals(content, selectedContent, StringComparison.Ordinal);
                    if (selected is not null && !isSelected)
                        continue;
                    diagnostics.Add(new MemoryRecallDiagnostic(
                        timestamp,
                        query,
                        content,
                        GetJsonDouble(result, "semantic"),
                        GetJsonDouble(result, "lexical"),
                        GetJsonDouble(result, "entity"),
                        GetJsonDouble(result, "importance"),
                        GetJsonDouble(result, "score"),
                        isSelected));
                }
            }
            catch (JsonException)
            {
                // A partial line can exist while Firefly is currently appending diagnostics.
            }
            catch (FormatException)
            {
                // Ignore a malformed legacy row rather than hiding the remaining diagnostics.
            }
        }
        return diagnostics
            .OrderByDescending(item => item.Timestamp)
            .Take(60)
            .ToArray();
    }

    private async Task<MemoryLabItem> SaveSemanticAsync(
        MemoryLabEdit edit,
        MemoryLabItem? selected,
        CancellationToken cancellationToken)
    {
        string subject = string.IsNullOrWhiteSpace(edit.Subject) ? "user" : edit.Subject.Trim().ToLowerInvariant();
        if (subject is not ("user" or "用户" or "我"))
            throw new InvalidOperationException("语义记忆的主体必须是用户。" );
        subject = "user";
        string predicate = edit.Predicate.Trim();
        if (!SupportedPredicates.Contains(predicate))
            throw new InvalidOperationException("请选择一个受支持的认识类别。" );
        string value = edit.Object.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 300)
            throw new InvalidOperationException("请填写 1–300 个字符的事实内容。" );

        string normalizedKey = BuildNormalizedKey(subject, predicate, value);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string display = $"用户{MemoryCanonicalizer.DisplayPredicate(predicate)} {value}";
        MemoryEmbedding embedding = (await _localEmbeddingProvider.CreateEmbeddingsAsync([display], cancellationToken))[0];
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        string sourceId = await InsertManualSourceAsync(connection, transaction, $"我在 Memory Lab 手动确认：{display}", now, cancellationToken);
        string? activeId = await FindActiveIdAsync(connection, transaction, normalizedKey, cancellationToken);
        int nextVersion = await GetNextVersionAsync(connection, transaction, normalizedKey, cancellationToken);
        string? existingId = await FindExactSemanticIdAsync(connection, transaction, subject, predicate, value, cancellationToken);
        bool selectedIsSameActive = selected?.IsSemantic == true &&
                                    string.Equals(selected.Id, activeId, StringComparison.Ordinal) &&
                                    string.Equals(selected.Id, existingId, StringComparison.Ordinal);
        string targetId;
        int version;
        if (selectedIsSameActive)
        {
            targetId = selected!.Id;
            version = selected.Version;
            await UpdateSemanticAsync(connection, transaction, targetId, subject, predicate, value, normalizedKey,
                version, edit.Confidence, edit.Importance, sourceId, embedding, now, cancellationToken);
        }
        else
        {
            targetId = existingId ?? Guid.CreateVersion7().ToString("N");
            version = nextVersion;
            if (!string.IsNullOrWhiteSpace(activeId) && !string.Equals(activeId, targetId, StringComparison.Ordinal))
                await SupersedeAsync(connection, transaction, activeId, targetId, now, cancellationToken);
            if (existingId is null)
            {
                await InsertSemanticAsync(connection, transaction, targetId, subject, predicate, value, normalizedKey,
                    version, edit.Confidence, edit.Importance, sourceId, embedding, now, cancellationToken);
            }
            else
            {
                await UpdateSemanticAsync(connection, transaction, targetId, subject, predicate, value, normalizedKey,
                    version, edit.Confidence, edit.Importance, sourceId, embedding, now, cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return await GetByIdAsync(targetId, cancellationToken)
            ?? throw new InvalidOperationException("保存后未能读取记忆。" );
    }

    private async Task<MemoryLabItem> SaveEpisodicAsync(
        MemoryLabEdit edit,
        MemoryLabItem? selected,
        CancellationToken cancellationToken)
    {
        string content = edit.Content.Trim();
        if (content.Length is < 1 or > 500)
            throw new InvalidOperationException("事件内容应为 1–500 个字符。" );
        string emotion = edit.Emotion.Trim().ToLowerInvariant() switch
        {
            "positive" => "positive",
            "negative" => "negative",
            _ => "neutral"
        };
        IReadOnlyList<string> tags = edit.Tags
            .Select(tag => tag.Trim())
            .Where(tag => tag.Length is > 0 and <= 48)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToArray();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MemoryEmbedding embedding = (await _localEmbeddingProvider.CreateEmbeddingsAsync([content], cancellationToken))[0];
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        string sourceId = await InsertManualSourceAsync(connection, transaction, content, now, cancellationToken);
        string id = selected is { IsSemantic: false } ? selected.Id : Guid.CreateVersion7().ToString("N");
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = selected is { IsSemantic: false }
            ? """
                UPDATE episodic_memories SET content = $content, importance = $importance, emotion = $emotion,
                    tags_json = $tags, source_message_id = $source, embedding = $embedding,
                    embedding_model = $model, last_accessed_at = $accessedAt WHERE id = $id;
                """
            : """
                INSERT INTO episodic_memories
                    (id, content, importance, emotion, tags_json, source_message_id, embedding, embedding_model, created_at, last_accessed_at)
                VALUES ($id, $content, $importance, $emotion, $tags, $source, $embedding, $model, $createdAt, $accessedAt);
                """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$importance", ClampUnit(edit.Importance));
        command.Parameters.AddWithValue("$emotion", emotion);
        command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(tags));
        command.Parameters.AddWithValue("$source", sourceId);
        command.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding.Vector);
        command.Parameters.AddWithValue("$model", embedding.ModelName);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        command.Parameters.AddWithValue("$accessedAt", FormatDate(now));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("保存后未能读取事件。" );
    }

    private async Task<IReadOnlyList<MemoryLabItem>> ReadItemsAsync(
        SqliteConnection connection,
        string search,
        bool includeHistory,
        CancellationToken cancellationToken)
    {
        string match = $"%{search.Trim()}%";
        List<MemoryLabItem> items = [];
        await using (SqliteCommand semantic = connection.CreateCommand())
        {
            semantic.CommandText = """
                SELECT s.id, s.subject, s.predicate, s.object, s.normalized_key, s.status, s.superseded_by,
                       s.version, s.confidence, s.importance, s.source_message_id, s.embedding_model,
                       s.created_at, s.updated_at, s.last_accessed_at, m.role, m.content
                FROM semantic_memories s
                LEFT JOIN messages m ON m.id = s.source_message_id
                WHERE ($includeHistory = 1 OR s.status = 'active')
                  AND ($search = '%%' OR s.subject LIKE $search OR s.predicate LIKE $search OR
                       s.object LIKE $search OR s.normalized_key LIKE $search OR m.content LIKE $search)
                ORDER BY CASE WHEN s.status = 'active' THEN 0 ELSE 1 END, s.updated_at DESC;
                """;
            semantic.Parameters.AddWithValue("$includeHistory", includeHistory ? 1 : 0);
            semantic.Parameters.AddWithValue("$search", match);
            await using SqliteDataReader reader = await semantic.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                items.Add(ReadSemanticItem(reader));
        }
        await using (SqliteCommand episodic = connection.CreateCommand())
        {
            episodic.CommandText = """
                SELECT e.id, e.content, e.importance, e.emotion, e.tags_json, e.source_message_id,
                       e.embedding_model, e.created_at, e.last_accessed_at, m.role, m.content
                FROM episodic_memories e
                LEFT JOIN messages m ON m.id = e.source_message_id
                WHERE ($search = '%%' OR e.content LIKE $search OR e.emotion LIKE $search OR
                       e.tags_json LIKE $search OR m.content LIKE $search)
                ORDER BY e.created_at DESC;
                """;
            episodic.Parameters.AddWithValue("$search", match);
            await using SqliteDataReader reader = await episodic.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                items.Add(ReadEpisodicItem(reader));
        }
        return items
            .OrderByDescending(item => item.IsCurrent)
            .ThenByDescending(item => item.UpdatedAt)
            .ToArray();
    }

    private async Task<MemoryLabItem?> GetByIdAsync(string id, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand semantic = connection.CreateCommand();
        semantic.CommandText = """
            SELECT s.id, s.subject, s.predicate, s.object, s.normalized_key, s.status, s.superseded_by,
                   s.version, s.confidence, s.importance, s.source_message_id, s.embedding_model,
                   s.created_at, s.updated_at, s.last_accessed_at, m.role, m.content
            FROM semantic_memories s LEFT JOIN messages m ON m.id = s.source_message_id WHERE s.id = $id;
            """;
        semantic.Parameters.AddWithValue("$id", id);
        await using SqliteDataReader semanticReader = await semantic.ExecuteReaderAsync(cancellationToken);
        if (await semanticReader.ReadAsync(cancellationToken))
            return ReadSemanticItem(semanticReader);

        await using SqliteCommand episodic = connection.CreateCommand();
        episodic.CommandText = """
            SELECT e.id, e.content, e.importance, e.emotion, e.tags_json, e.source_message_id,
                   e.embedding_model, e.created_at, e.last_accessed_at, m.role, m.content
            FROM episodic_memories e LEFT JOIN messages m ON m.id = e.source_message_id WHERE e.id = $id;
            """;
        episodic.Parameters.AddWithValue("$id", id);
        await using SqliteDataReader episodicReader = await episodic.ExecuteReaderAsync(cancellationToken);
        return await episodicReader.ReadAsync(cancellationToken) ? ReadEpisodicItem(episodicReader) : null;
    }

    private static MemoryLabItem ReadSemanticItem(SqliteDataReader reader) => new(
        reader.GetString(0), "semantic", string.Empty,
        reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7),
        reader.GetDouble(8), reader.GetDouble(9), null, [],
        ParseGuid(reader.GetString(10)), reader.IsDBNull(15) ? null : reader.GetString(15), reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.GetString(11), ParseDate(reader.GetString(12)), ParseDate(reader.GetString(13)), ParseDate(reader.GetString(14)));

    private static MemoryLabItem ReadEpisodicItem(SqliteDataReader reader) => new(
        reader.GetString(0), "episodic", reader.GetString(1), null, null, null, null,
        "active", null, 1, 0, reader.GetDouble(2), reader.GetString(3), ParseTags(reader.GetString(4)),
        ParseGuid(reader.GetString(5)), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetString(6), ParseDate(reader.GetString(7)), ParseDate(reader.GetString(7)), ParseDate(reader.GetString(8)));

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
                    id TEXT PRIMARY KEY, session_id TEXT NOT NULL, role TEXT NOT NULL CHECK(role IN ('user', 'assistant')),
                    content TEXT NOT NULL, created_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS episodic_memories (
                    id TEXT PRIMARY KEY, content TEXT NOT NULL, importance REAL NOT NULL CHECK(importance >= 0 AND importance <= 1),
                    emotion TEXT NOT NULL, tags_json TEXT NOT NULL, source_message_id TEXT NOT NULL,
                    embedding BLOB NOT NULL, embedding_model TEXT NOT NULL, created_at TEXT NOT NULL, last_accessed_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS semantic_memories (
                    id TEXT PRIMARY KEY, subject TEXT NOT NULL, predicate TEXT NOT NULL, object TEXT NOT NULL,
                    normalized_key TEXT, status TEXT NOT NULL DEFAULT 'active', superseded_by TEXT,
                    version INTEGER NOT NULL DEFAULT 1, confidence REAL NOT NULL CHECK(confidence >= 0 AND confidence <= 1),
                    importance REAL NOT NULL CHECK(importance >= 0 AND importance <= 1), source_message_id TEXT NOT NULL,
                    embedding BLOB NOT NULL, embedding_model TEXT NOT NULL, created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL, last_accessed_at TEXT NOT NULL, UNIQUE(subject, predicate, object)
                );
                CREATE INDEX IF NOT EXISTS ix_messages_session_created ON messages(session_id, created_at);
                CREATE INDEX IF NOT EXISTS ix_episodic_created ON episodic_memories(created_at);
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

    private static async Task<int> CountAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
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

    private static async Task<string> InsertManualSourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string content,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string id = Guid.CreateVersion7().ToString("N");
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO messages (id, session_id, role, content, created_at)
            VALUES ($id, $sessionId, 'user', $content, $createdAt);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$sessionId", Guid.CreateVersion7().ToString("N"));
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    private static async Task<string?> FindActiveIdAsync(
        SqliteConnection connection, SqliteTransaction transaction, string normalizedKey, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM semantic_memories WHERE normalized_key = $key AND status = 'active' ORDER BY updated_at DESC LIMIT 1;";
        command.Parameters.AddWithValue("$key", normalizedKey);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<string?> FindExactSemanticIdAsync(
        SqliteConnection connection, SqliteTransaction transaction, string subject, string predicate, string value, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM semantic_memories WHERE subject = $subject AND predicate = $predicate AND object = $object LIMIT 1;";
        command.Parameters.AddWithValue("$subject", subject);
        command.Parameters.AddWithValue("$predicate", predicate);
        command.Parameters.AddWithValue("$object", value);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<int> GetNextVersionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string normalizedKey, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(version), 0) + 1 FROM semantic_memories WHERE normalized_key = $key;";
        command.Parameters.AddWithValue("$key", normalizedKey);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task SupersedeAsync(
        SqliteConnection connection, SqliteTransaction transaction, string id, string supersededBy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE semantic_memories SET status = 'superseded', superseded_by = $supersededBy, updated_at = $updatedAt WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$supersededBy", supersededBy);
        command.Parameters.AddWithValue("$updatedAt", FormatDate(now));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertSemanticAsync(
        SqliteConnection connection, SqliteTransaction transaction, string id, string subject, string predicate, string value,
        string normalizedKey, int version, double confidence, double importance, string sourceId, MemoryEmbedding embedding,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO semantic_memories
                (id, subject, predicate, object, normalized_key, status, superseded_by, version, confidence, importance,
                 source_message_id, embedding, embedding_model, created_at, updated_at, last_accessed_at)
            VALUES ($id, $subject, $predicate, $object, $key, 'active', NULL, $version, $confidence, $importance,
                    $source, $embedding, $model, $createdAt, $updatedAt, $accessedAt);
            """;
        AddSemanticParameters(command, id, subject, predicate, value, normalizedKey, version, confidence, importance, sourceId, embedding, now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateSemanticAsync(
        SqliteConnection connection, SqliteTransaction transaction, string id, string subject, string predicate, string value,
        string normalizedKey, int version, double confidence, double importance, string sourceId, MemoryEmbedding embedding,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE semantic_memories SET subject = $subject, predicate = $predicate, object = $object, normalized_key = $key,
                status = 'active', superseded_by = NULL, version = $version, confidence = $confidence, importance = $importance,
                source_message_id = $source, embedding = $embedding, embedding_model = $model, updated_at = $updatedAt,
                last_accessed_at = $accessedAt WHERE id = $id;
            """;
        AddSemanticParameters(command, id, subject, predicate, value, normalizedKey, version, confidence, importance, sourceId, embedding, now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddSemanticParameters(
        SqliteCommand command, string id, string subject, string predicate, string value, string normalizedKey, int version,
        double confidence, double importance, string sourceId, MemoryEmbedding embedding, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$subject", subject);
        command.Parameters.AddWithValue("$predicate", predicate);
        command.Parameters.AddWithValue("$object", value);
        command.Parameters.AddWithValue("$key", normalizedKey);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$confidence", ClampUnit(confidence));
        command.Parameters.AddWithValue("$importance", ClampUnit(importance));
        command.Parameters.AddWithValue("$source", sourceId);
        command.Parameters.Add("$embedding", SqliteType.Blob).Value = SerializeEmbedding(embedding.Vector);
        command.Parameters.AddWithValue("$model", embedding.ModelName);
        command.Parameters.AddWithValue("$createdAt", FormatDate(now));
        command.Parameters.AddWithValue("$updatedAt", FormatDate(now));
        command.Parameters.AddWithValue("$accessedAt", FormatDate(now));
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

    private static string BuildNormalizedKey(string subject, string predicate, string value)
    {
        string normalizedSubject = subject.Trim().ToLowerInvariant();
        string normalizedPredicate = predicate.Trim().ToLowerInvariant();
        if (!ValueScopedPredicates.Contains(normalizedPredicate))
            return $"{normalizedSubject}|{normalizedPredicate}";
        string valueKey = new(value.ToLowerInvariant().Where(char.IsLetterOrDigit).Take(80).ToArray());
        return $"{normalizedSubject}|{normalizedPredicate}|{valueKey}";
    }

    private static IReadOnlyList<string> ParseTags(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static double GetJsonDouble(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.TryGetDouble(out double result) ? result : 0;

    private static Guid ParseGuid(string value) => Guid.TryParseExact(value, "N", out Guid result) ? result : Guid.Empty;
    private static double ClampUnit(double value) => Math.Clamp(value, 0, 1);
    private static string FormatDate(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static byte[] SerializeEmbedding(float[] embedding)
    {
        byte[] bytes = new byte[embedding.Length * sizeof(float)];
        Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private sealed record StructuralRow(string Id, string Status, double Confidence, DateTimeOffset UpdatedAt);
}
