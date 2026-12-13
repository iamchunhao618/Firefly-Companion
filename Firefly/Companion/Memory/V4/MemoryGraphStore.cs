using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Firefly.Companion.Memory.V4;

/// <summary>
/// Memory v4: a weighted memory graph in the existing SQLite database.
/// Nodes carry kind, time validity, stage and a dynamic weight; edges link
/// episodes, topics and superseded versions. Retrieval combines lexical,
/// semantic, graph-spread and weight scores with stage, importance and
/// freshness priors. Weights decay only when the session context is
/// compressed (never by wall clock) and hits reinforce with diminishing
/// returns. Nothing is deleted automatically; low-weight nodes are archived.
/// </summary>
internal sealed class MemoryGraphStore : IDisposable
{
    private const double SemanticNoopThreshold = 0.93;
    private const double SemanticJudgeThreshold = 0.80;
    private const double ReinforceStep = 0.08;
    private const double CompressionDecay = 0.03;

    private static readonly (string Term, string[] Expansions)[] Synonyms =
    [
        ("画图", ["画画", "出图", "配图", "生图"]),
        ("报错", ["出错", "错误", "异常", "traceback"]),
        ("余额", ["额度", "花销", "费用"]),
        ("mc", ["minecraft", "我的世界"]),
        ("我的世界", ["minecraft", "mc"]),
        ("minecraft", ["我的世界", "mc"]),
        ("工作", ["上班", "项目", "公司"]),
        ("学习", ["考试", "上课", "作业"]),
        ("喜欢", ["爱", "偏好", "最爱"]),
        ("讨厌", ["不喜欢", "反感"]),
        ("名字", ["称呼", "叫"]),
        ("生日", ["出生"]),
        ("游戏", ["玩", "打"]),
    ];

    private readonly string _connectionString;
    private readonly IMemoryEmbeddingProvider _embeddings;
    private readonly IMemoryReconcileJudge? _judge;
    private readonly Action<string, IReadOnlyDictionary<string, object?>>? _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<MemoryNode> _nodes = [];
    private Dictionary<string, List<MemoryEdge>> _edges = new(StringComparer.Ordinal);
    private long _loadedRevision = -1;
    private bool _initialized;

    public MemoryGraphStore(
        string databasePath,
        IMemoryEmbeddingProvider embeddings,
        IMemoryReconcileJudge? judge = null,
        Action<string, IReadOnlyDictionary<string, object?>>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        DatabasePath = fullPath;
        _embeddings = embeddings;
        _judge = judge;
        _log = log;
    }

    public string DatabasePath { get; }

    public string EmbeddingModel => _embeddings.PreferredModelName;

    // ------------------------------------------------------------------ schema & migration

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
            return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
                return;
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            await ExecAsync(connection, """
                CREATE TABLE IF NOT EXISTS memory_nodes (
                    id TEXT PRIMARY KEY,
                    kind TEXT NOT NULL,
                    content TEXT NOT NULL,
                    summary TEXT NOT NULL DEFAULT '',
                    scope TEXT NOT NULL DEFAULT 'user_shared',
                    perspective TEXT NOT NULL DEFAULT 'none',
                    importance REAL NOT NULL DEFAULT 0.5,
                    weight REAL NOT NULL DEFAULT 0.5,
                    stage TEXT NOT NULL DEFAULT 'active',
                    protected INTEGER NOT NULL DEFAULT 0,
                    confidence REAL NOT NULL DEFAULT 0.8,
                    valence REAL NOT NULL DEFAULT 0,
                    arousal REAL NOT NULL DEFAULT 0,
                    state_key TEXT,
                    subject TEXT,
                    predicate TEXT,
                    object TEXT,
                    occurred_at TEXT NOT NULL,
                    ingested_at TEXT NOT NULL,
                    valid_to TEXT,
                    expires_at TEXT,
                    source_message_id TEXT NOT NULL DEFAULT '',
                    hit_count INTEGER NOT NULL DEFAULT 0,
                    last_hit_at TEXT,
                    embedding BLOB,
                    embedding_model TEXT,
                    content_hash TEXT NOT NULL,
                    origin TEXT NOT NULL DEFAULT ''
                );
                CREATE UNIQUE INDEX IF NOT EXISTS ux_memory_nodes_hash ON memory_nodes(kind, content_hash);
                CREATE INDEX IF NOT EXISTS ix_memory_nodes_state_key ON memory_nodes(state_key);
                CREATE INDEX IF NOT EXISTS ix_memory_nodes_source ON memory_nodes(source_message_id);
                CREATE TABLE IF NOT EXISTS memory_edges (
                    source_id TEXT NOT NULL,
                    target_id TEXT NOT NULL,
                    type TEXT NOT NULL,
                    weight REAL NOT NULL DEFAULT 0.5,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (source_id, target_id, type)
                );
                CREATE INDEX IF NOT EXISTS ix_memory_edges_target ON memory_edges(target_id);
                CREATE TABLE IF NOT EXISTS memory_meta (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                INSERT OR IGNORE INTO memory_meta(key, value) VALUES ('revision', '0');
                """, cancellationToken);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
        await MigrateFromV3Async(cancellationToken);
        await UpgradeSemanticContentAsync(cancellationToken);
    }

    /// <summary>
    /// One-time rewrite of fact nodes stored as "user preferred_drink 冰美式" (before
    /// 2026-12-13) into readable Chinese, clearing their vectors for the backfill.
    /// Without it, questions such as "我喜欢喝什么" never matched them.
    /// </summary>
    private async Task UpgradeSemanticContentAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            if (await GetMetaAsync(connection, "semantic_content_v2", cancellationToken) is not null)
                return;
            List<(string Id, string Kind, string Content)> rewrites = [];
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.CommandText = "SELECT id, kind, content, subject, predicate, object FROM memory_nodes WHERE predicate IS NOT NULL AND object IS NOT NULL;";
                await using SqliteDataReader r = await read.ExecuteReaderAsync(cancellationToken);
                while (await r.ReadAsync(cancellationToken))
                {
                    string content = SemanticContent(r.IsDBNull(3) ? "user" : r.GetString(3), r.GetString(4), r.GetString(5));
                    if (content != r.GetString(2))
                        rewrites.Add((r.GetString(0), r.GetString(1), content));
                }
            }
            using SqliteTransaction transaction = connection.BeginTransaction();
            int rewritten = 0;
            foreach ((string id, string kind, string content) in rewrites)
            {
                await using SqliteCommand update = connection.CreateCommand();
                update.Transaction = transaction;
                // OR IGNORE: if the readable form already exists as another node, keep both rows as they are
                update.CommandText = """
                    UPDATE OR IGNORE memory_nodes
                    SET content = $c, summary = $s, content_hash = $h, embedding = NULL, embedding_model = NULL
                    WHERE id = $id;
                    """;
                update.Parameters.AddWithValue("$c", content);
                update.Parameters.AddWithValue("$s", content.Length <= 60 ? content : content[..60]);
                update.Parameters.AddWithValue("$h", Hash(content));
                update.Parameters.AddWithValue("$id", id);
                rewritten += await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await SetMetaAsync(connection, transaction, "semantic_content_v2", DateTimeOffset.UtcNow.ToString("O"), cancellationToken);
            await BumpRevisionAsync(connection, transaction, cancellationToken);
            transaction.Commit();
            Log("v4_semantic_content_upgraded", new Dictionary<string, object?> { ["nodes"] = rewritten });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Copies v3 episodic/semantic memories into graph nodes once (idempotent).</summary>
    public async Task<int> MigrateFromV3Async(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            if (await GetMetaAsync(connection, "migrated_v3", cancellationToken) is not null)
                return 0;

            // one consistent snapshot of the pre-v4 database, even while the app has it open
            string backup = DatabasePath + ".pre-v4.bak";
            if (!File.Exists(backup) && await TableExistsAsync(connection, "messages", cancellationToken))
            {
                await using SqliteCommand vacuum = connection.CreateCommand();
                vacuum.CommandText = "VACUUM INTO $path;";
                vacuum.Parameters.AddWithValue("$path", backup);
                await vacuum.ExecuteNonQueryAsync(cancellationToken);
                Log("v4_backup_created", new Dictionary<string, object?> { ["path"] = backup });
            }

            List<MemoryNode> imported = [];
            if (await TableExistsAsync(connection, "episodic_memories", cancellationToken))
            {
                await using SqliteCommand read = connection.CreateCommand();
                read.CommandText = "SELECT id, content, importance, emotion, tags_json, source_message_id, created_at, last_accessed_at FROM episodic_memories;";
                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    string content = reader.GetString(1);
                    double importance = reader.GetDouble(2);
                    imported.Add(NewNode(
                        MemoryNodeKinds.Event, content, importance,
                        ParseDate(reader.GetString(6)), reader.GetString(5), $"v3:episodic:{reader.GetString(0)}") with
                    {
                        Valence = EmotionToValence(reader.GetString(3)),
                    });
                }
            }
            if (await TableExistsAsync(connection, "semantic_memories", cancellationToken))
            {
                await using SqliteCommand read = connection.CreateCommand();
                read.CommandText = """
                    SELECT id, subject, predicate, object, normalized_key, status, confidence, importance,
                           source_message_id, created_at, updated_at
                    FROM semantic_memories;
                    """;
                await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    string subject = reader.GetString(1), predicate = reader.GetString(2), obj = reader.GetString(3);
                    string status = reader.GetString(5);
                    string? normalizedKey = reader.IsDBNull(4) ? null : reader.GetString(4);
                    MemoryNode node = SemanticNode(subject, predicate, obj, normalizedKey,
                        reader.GetDouble(6), reader.GetDouble(7), ParseDate(reader.GetString(9)),
                        reader.GetString(8), $"v3:semantic:{reader.GetString(0)}");
                    if (!string.Equals(status, "active", StringComparison.OrdinalIgnoreCase))
                        node = node with { ValidTo = ParseDate(reader.GetString(10)), Stage = MemoryStages.Cold };
                    imported.Add(node);
                }
            }

            using SqliteTransaction transaction = connection.BeginTransaction();
            foreach (MemoryNode node in imported)
                await InsertNodeAsync(connection, transaction, node, ignoreDuplicate: true, cancellationToken);
            await SetMetaAsync(connection, transaction, "migrated_v3", DateTimeOffset.UtcNow.ToString("O"), cancellationToken);
            await BumpRevisionAsync(connection, transaction, cancellationToken);
            transaction.Commit();
            Log("v4_migrated_from_v3", new Dictionary<string, object?> { ["nodes"] = imported.Count });
            return imported.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Embeds nodes whose vector is missing or from another model. Safe to run in background.</summary>
    public async Task<int> BackfillEmbeddingsAsync(int maxNodes, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        List<MemoryNode> pending = _nodes
            .Where(node => node.Embedding is null || node.EmbeddingModel != EmbeddingModel)
            .Take(maxNodes)
            .ToList();
        int done = 0;
        foreach (MemoryNode node in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MemoryEmbedding embedding = (await _embeddings.CreateEmbeddingsAsync([EmbeddingText(node)], cancellationToken))[0];
            if (embedding.UsedFallback)
                break; // the preferred model is unavailable right now; try again later
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using SqliteConnection connection = await OpenAsync(cancellationToken);
                await using SqliteCommand update = connection.CreateCommand();
                update.CommandText = "UPDATE memory_nodes SET embedding = $e, embedding_model = $m WHERE id = $id;";
                update.Parameters.Add("$e", SqliteType.Blob).Value = Serialize(embedding.Vector);
                update.Parameters.AddWithValue("$m", embedding.ModelName);
                update.Parameters.AddWithValue("$id", node.Id);
                await update.ExecuteNonQueryAsync(cancellationToken);
                int index = _nodes.FindIndex(item => item.Id == node.Id);
                if (index >= 0)
                    _nodes[index] = _nodes[index] with { Embedding = embedding.Vector, EmbeddingModel = embedding.ModelName };
            }
            finally
            {
                _gate.Release();
            }
            done++;
        }
        return done;
    }

    // ------------------------------------------------------------------ writes

    public Task<MemoryReconcileOutcome> IngestEpisodicAsync(
        EpisodicMemoryCandidate candidate,
        Guid sourceMessageId,
        DateTimeOffset occurredAt,
        string perspective,
        CancellationToken cancellationToken)
    {
        MemoryNode node = NewNode(MemoryNodeKinds.Event, candidate.Content, candidate.Importance,
            occurredAt, sourceMessageId.ToString("N"), "extraction") with
        {
            Valence = EmotionToValence(candidate.Emotion),
            Arousal = EmotionToArousal(candidate.Emotion),
            Perspective = perspective,
        };
        return ReconcileAndWriteAsync(node, candidate.Tags, cancellationToken);
    }

    public Task<MemoryReconcileOutcome> IngestSemanticAsync(
        SemanticMemoryCandidate candidate,
        Guid sourceMessageId,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        MemoryNode node = SemanticNode(candidate.Subject, candidate.Predicate, candidate.Object,
            candidate.NormalizedKey, candidate.Confidence, candidate.Importance, occurredAt,
            sourceMessageId.ToString("N"), "extraction");
        IReadOnlyList<string> topics = candidate.Object.Length is > 0 and <= 12 ? [candidate.Object] : [];
        return ReconcileAndWriteAsync(node, topics, cancellationToken);
    }

    /// <summary>Adds a node directly (Lab "new memory", tests). Still reconciled against duplicates.</summary>
    public Task<MemoryReconcileOutcome> AddManualAsync(string kind, string content, double importance, CancellationToken cancellationToken)
    {
        MemoryNode node = NewNode(kind, content, importance, DateTimeOffset.UtcNow, "", "manual") with
        {
            Protected = MemoryNodeKinds.IsProtectedByDefault(kind),
        };
        return ReconcileAndWriteAsync(node, [], cancellationToken);
    }

    private async Task<MemoryReconcileOutcome> ReconcileAndWriteAsync(
        MemoryNode candidate,
        IReadOnlyList<string> topics,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        MemoryEmbedding embedding = (await _embeddings.CreateEmbeddingsAsync([EmbeddingText(candidate)], cancellationToken))[0];
        candidate = candidate with { Embedding = embedding.Vector, EmbeddingModel = embedding.ModelName };
        DateTimeOffset now = DateTimeOffset.UtcNow;

        MemoryReconcileDecision decision = await DecideAsync(candidate, now, cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            using SqliteTransaction transaction = connection.BeginTransaction();
            string nodeId = candidate.Id;
            switch (decision.Operation)
            {
                case MemoryReconcileOperation.Noop when decision.TargetId is not null:
                    await ReinforceAsync(connection, transaction, decision.TargetId, now, cancellationToken);
                    nodeId = decision.TargetId;
                    break;
                case MemoryReconcileOperation.Invalidate when decision.TargetId is not null:
                    await InvalidateAsync(connection, transaction, decision.TargetId, now, cancellationToken);
                    nodeId = decision.TargetId;
                    break;
                case MemoryReconcileOperation.Update when decision.TargetId is not null:
                    await InvalidateAsync(connection, transaction, decision.TargetId, now, cancellationToken);
                    await InsertNodeAsync(connection, transaction, candidate, ignoreDuplicate: true, cancellationToken);
                    await UpsertEdgeAsync(connection, transaction, candidate.Id, decision.TargetId, MemoryEdgeTypes.Supersedes, 1.0, now, cancellationToken);
                    break;
                default:
                    if (!await InsertNodeAsync(connection, transaction, candidate, ignoreDuplicate: true, cancellationToken))
                    {
                        // identical content already stored: reinforce instead
                        string? existing = await FindByHashAsync(connection, transaction, candidate, cancellationToken);
                        if (existing is not null)
                        {
                            await ReinforceAsync(connection, transaction, existing, now, cancellationToken);
                            nodeId = existing;
                            decision = decision with { Operation = MemoryReconcileOperation.Noop, TargetId = existing, Reason = "same content" };
                        }
                    }
                    break;
            }

            if (decision.Operation is MemoryReconcileOperation.Add or MemoryReconcileOperation.Update &&
                candidate.Kind == MemoryNodeKinds.State && candidate.StateKey is not null)
            {
                // A new state also retires older ones with the same key that merely expired
                // (e.g. migrated v3 projects): they would otherwise still look current.
                foreach (MemoryNode stale in _nodes.Where(node =>
                             node.Kind == MemoryNodeKinds.State && node.StateKey == candidate.StateKey &&
                             node.ValidTo is null && node.Id != candidate.Id && node.Id != decision.TargetId).ToList())
                    await InvalidateAsync(connection, transaction, stale.Id, now, cancellationToken);
            }

            if (decision.Operation is MemoryReconcileOperation.Add or MemoryReconcileOperation.Update)
            {
                // same_episode: link nodes produced from the same message
                if (candidate.SourceMessageId.Length > 0)
                {
                    foreach (MemoryNode sibling in _nodes.Where(node =>
                                 node.SourceMessageId == candidate.SourceMessageId && node.Id != candidate.Id))
                        await UpsertEdgeAsync(connection, transaction, candidate.Id, sibling.Id, MemoryEdgeTypes.SameEpisode, 0.6, now, cancellationToken);
                }
                // mentions: tags / short objects become topic nodes
                foreach (string topic in topics.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()).Distinct().Take(5))
                {
                    MemoryNode topicNode = NewNode(MemoryNodeKinds.Topic, topic, 0.4, now, candidate.SourceMessageId, "topic");
                    await InsertNodeAsync(connection, transaction, topicNode, ignoreDuplicate: true, cancellationToken);
                    string topicId = await FindByHashAsync(connection, transaction, topicNode, cancellationToken) ?? topicNode.Id;
                    await UpsertEdgeAsync(connection, transaction, candidate.Id, topicId, MemoryEdgeTypes.Mentions, 0.7, now, cancellationToken);
                }
            }

            await BumpRevisionAsync(connection, transaction, cancellationToken);
            transaction.Commit();
            MemoryReconcileOutcome outcome = new(decision.Operation.ToString().ToUpperInvariant(), nodeId, decision.TargetId, decision.Reason);
            Log("v4_reconciled", new Dictionary<string, object?>
            {
                ["operation"] = outcome.Operation,
                ["kind"] = candidate.Kind,
                ["content"] = candidate.Content,
                ["target"] = decision.TargetId,
                ["reason"] = decision.Reason,
            });
            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MemoryReconcileDecision> DecideAsync(MemoryNode candidate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<MemoryNode> live = _nodes.Where(node => node.IsValidAt(now) && node.Kind != MemoryNodeKinds.Topic).ToList();

        // 1. exact duplicate
        MemoryNode? same = live.FirstOrDefault(node => node.Kind == candidate.Kind && node.ContentHash == candidate.ContentHash);
        if (same is not null)
            return new(MemoryReconcileOperation.Noop, same.Id, "same content");

        // 2. a state with the same key is superseded without asking
        if (candidate.Kind == MemoryNodeKinds.State && candidate.StateKey is not null)
        {
            MemoryNode? previous = live.FirstOrDefault(node => node.Kind == MemoryNodeKinds.State && node.StateKey == candidate.StateKey);
            if (previous is not null)
                return new(MemoryReconcileOperation.Update, previous.Id, $"state {candidate.StateKey} replaced");
        }

        // 3. semantic neighbours
        List<(MemoryNode Node, double Similarity)> similar = live
            .Where(node => node.Embedding is not null && node.EmbeddingModel == candidate.EmbeddingModel)
            .Select(node => (node, Cosine(candidate.Embedding!, node.Embedding!)))
            .Where(pair => pair.Item2 >= SemanticJudgeThreshold)
            .OrderByDescending(pair => pair.Item2)
            .Take(4)
            .ToList();
        // same subject + predicate with a different object (single-valued facts) is a candidate update
        if (candidate.Subject is not null && candidate.Predicate is not null)
        {
            foreach (MemoryNode node in live.Where(node =>
                         node.Subject == candidate.Subject && node.Predicate == candidate.Predicate && node.Object != candidate.Object))
            {
                if (similar.All(pair => pair.Node.Id != node.Id))
                    similar.Add((node, SemanticJudgeThreshold));
            }
        }
        if (similar.Count == 0)
            return new(MemoryReconcileOperation.Add, null, "new");

        if (_judge is not null)
        {
            try
            {
                MemoryReconcileDecision? judged = await _judge.DecideAsync(
                    candidate.Content, similar.Select(pair => pair.Node).ToList(), cancellationToken);
                if (judged is not null &&
                    (judged.TargetId is null || similar.Any(pair => pair.Node.Id == judged.TargetId)))
                    return judged.Operation == MemoryReconcileOperation.Add ? judged with { TargetId = null } : judged;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("v4_judge_failed", new Dictionary<string, object?> { ["message"] = ex.Message });
            }
        }
        (MemoryNode best, double score) = similar[0];
        return score >= SemanticNoopThreshold
            ? new(MemoryReconcileOperation.Noop, best.Id, $"near duplicate {score:F2}")
            : new(MemoryReconcileOperation.Add, null, $"similar {score:F2}, kept separately");
    }

    // ------------------------------------------------------------------ retrieval

    public async Task<IReadOnlyList<MemorySearchHit>> SearchAsync(
        string query,
        MemorySearchOptions options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        List<MemoryNode> pool = _nodes.Where(node =>
                node.Kind != MemoryNodeKinds.Secret &&
                (options.IncludeArchived || node.Stage != MemoryStages.Archive) &&
                (options.IncludeInvalid || node.IsValidAt(now)))
            .ToList();
        if (pool.Count == 0)
            return [];

        HashSet<string> queryGrams = Grams(ExpandQuery(query));
        string queryLower = query.ToLowerInvariant();
        bool wantSemantic = options.Deep;
        bool overview = IsOverviewQuery(query);
        bool asksCharacterName = ContainsAny(query, "你叫", "你的名字");
        Dictionary<string, double> lexical = new(StringComparer.Ordinal);
        foreach (MemoryNode node in pool)
        {
            // A question about a slot ("我喜欢喝什么" -> preferred_drink, "我叫什么" -> name)
            // counts as keyword evidence even when the stored value shares no characters with it.
            double slot = node.Predicate is null ? 0 : MemoryCanonicalizer.QuerySlotMatch(query, node.Predicate);
            if (overview && MemoryNodeKinds.IsKnowledge(node.Kind))
                slot = Math.Max(slot, 0.5);
            lexical[node.Id] = Math.Max(LexicalScore(queryGrams, queryLower, node), 0.8 * slot);
        }

        // fast lane falls through to the deep lane when keyword evidence is weak
        if (!wantSemantic && lexical.Values.DefaultIfEmpty(0).Max() < 0.35)
            wantSemantic = true;

        Dictionary<string, double> semantic = new(StringComparer.Ordinal);
        if (wantSemantic)
        {
            MemoryEmbedding q = (await _embeddings.CreateEmbeddingsAsync([query], cancellationToken))[0];
            foreach (MemoryNode node in pool)
            {
                if (node.Embedding is not null && node.EmbeddingModel == q.ModelName)
                    semantic[node.Id] = Math.Max(0, Cosine(q.Vector, node.Embedding));
            }
        }

        Dictionary<string, double> direct = pool.ToDictionary(
            node => node.Id,
            node => 0.45 * lexical[node.Id] + 0.35 * semantic.GetValueOrDefault(node.Id),
            StringComparer.Ordinal);

        Dictionary<string, MemoryNode> byId = pool.ToDictionary(node => node.Id, StringComparer.Ordinal);
        // graph spread from the strongest direct matches (1 hop fast, 2 hops deep)
        Dictionary<string, double> spread = new(StringComparer.Ordinal);
        foreach (string seed in direct.Where(pair => pair.Value > 0.15).OrderByDescending(pair => pair.Value).Take(8).Select(pair => pair.Key))
        {
            Spread(seed, direct[seed], 1, options.Deep ? 2 : 1, spread, new HashSet<string>(StringComparer.Ordinal) { seed });
        }

        List<MemorySearchHit> hits = [];
        foreach (MemoryNode node in pool)
        {
            double lex = lexical[node.Id];
            double sem = semantic.GetValueOrDefault(node.Id);
            double spr = Math.Min(1, spread.GetValueOrDefault(node.Id));
            double baseScore = 0.45 * lex + 0.35 * sem + 0.15 * spr + 0.05 * node.Weight;
            if (node.Kind == MemoryNodeKinds.Topic)
                continue; // topics only carry activation to the memories that mention them
            if (asksCharacterName && node.Predicate == "name")
                continue; // "你叫什么名字" is about the character, not the user's name
            if (lex < 0.05 && sem < 0.45 && spr < 0.05)
                continue;

            // chat-like nodes are demoted, knowledge promoted; a strong semantic match lifts chat back up
            double kindAdjust = node.Kind is MemoryNodeKinds.Context or MemoryNodeKinds.Event ? -0.35 : 0;
            if (MemoryNodeKinds.IsKnowledge(node.Kind))
                kindAdjust = 0.15;
            if (kindAdjust < 0 && sem >= 0.55)
                kindAdjust = 0.10;
            double prior = MemoryStages.Prior(node.Stage, node.Protected)
                           * (1 + 0.05 * Math.Round(node.Importance * 10))
                           * Freshness(node, now)
                           * (1 + kindAdjust);
            double score = baseScore * prior;
            string reason = $"lex={lex:F2} sem={sem:F2} graph={spr:F2} w={node.Weight:F2} stage={node.Stage} kind={node.Kind}";
            hits.Add(new MemorySearchHit(node, score, lex, sem, spr, prior, reason));
        }

        // MMR-style de-duplication and a character budget
        List<MemorySearchHit> selected = [];
        int usedChars = 0;
        foreach (MemorySearchHit hit in hits.OrderByDescending(item => item.Score))
        {
            if (selected.Count >= options.Limit)
                break;
            if (hit.Score < 0.08)
                break;
            if (selected.Any(other => other.Node.Embedding is not null && hit.Node.Embedding is not null &&
                                      other.Node.EmbeddingModel == hit.Node.EmbeddingModel &&
                                      Cosine(other.Node.Embedding, hit.Node.Embedding) > 0.95))
                continue;
            if (usedChars + hit.Node.Content.Length > options.TokenBudgetChars && selected.Count > 0)
                continue;
            selected.Add(hit);
            usedChars += hit.Node.Content.Length;
        }

        if (options.RecordHits && selected.Count > 0)
            await RecordHitsAsync(selected.Select(hit => hit.Node.Id).ToList(), now, cancellationToken);
        Log("v4_search", new Dictionary<string, object?>
        {
            ["query"] = query,
            ["deep"] = wantSemantic,
            ["pool"] = pool.Count,
            ["results"] = selected.Select(hit => new { hit.Node.Kind, hit.Node.Content, score = Math.Round(hit.Score, 3), hit.Reason }).ToList(),
        });
        return selected;

        void Spread(string from, double energy, int depth, int maxDepth, Dictionary<string, double> into, HashSet<string> visited)
        {
            if (!_edges.TryGetValue(from, out List<MemoryEdge>? edges))
                return;
            foreach (MemoryEdge edge in edges)
            {
                string other = edge.SourceId == from ? edge.TargetId : edge.SourceId;
                if (!byId.ContainsKey(other) || !visited.Add(other))
                    continue;
                double gained = energy * 0.25 * Math.Clamp(edge.Weight, 0, 1) * (edge.Type == MemoryEdgeTypes.Supersedes ? 0.3 : 1);
                into[other] = into.GetValueOrDefault(other) + gained * 4; // normalise so a strong 1-hop neighbour reaches ~1
                if (depth < maxDepth)
                    Spread(other, gained, depth + 1, maxDepth, into, visited);
            }
        }
    }

    private async Task RecordHitsAsync(IReadOnlyList<string> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            using SqliteTransaction transaction = connection.BeginTransaction();
            foreach (string id in ids)
                await ReinforceAsync(connection, transaction, id, now, cancellationToken);
            // the top results recalled together become associated
            List<string> top = ids.Take(3).ToList();
            for (int i = 0; i < top.Count; i++)
            {
                for (int j = i + 1; j < top.Count; j++)
                    await UpsertEdgeAsync(connection, transaction, top[i], top[j], MemoryEdgeTypes.CoOccurs, 0.15, now, cancellationToken, increment: true);
            }
            await BumpRevisionAsync(connection, transaction, cancellationToken);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ compression / forgetting

    /// <summary>
    /// Called when older turns are folded into a session summary. Stores the
    /// summary as a low-weight context node, reinforces at most six existing
    /// nodes that the summary actually mentions, then decays every other
    /// unprotected node once and re-stages. Idempotent per summary hash.
    /// </summary>
    public async Task<int> ApplyCompressionAsync(string summary, double emotionalIntensity, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(summary))
            return 0;
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        string hash = Hash(summary);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        HashSet<string> grams = Grams(summary.ToLowerInvariant());
        List<string> activated = _nodes
            .Where(node => node.Kind is not (MemoryNodeKinds.Context or MemoryNodeKinds.Topic) && node.IsValidAt(now))
            .Select(node => (node.Id, Score: LexicalScore(grams, summary.ToLowerInvariant(), node)))
            .Where(pair => pair.Score >= 0.45)
            .OrderByDescending(pair => pair.Score)
            .Take(6)
            .Select(pair => pair.Id)
            .ToList();

        MemoryEmbedding embedding = (await _embeddings.CreateEmbeddingsAsync([summary], cancellationToken))[0];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            if (await GetMetaAsync(connection, "compression:" + hash, cancellationToken) is not null)
                return 0;
            using SqliteTransaction transaction = connection.BeginTransaction();

            MemoryNode context = NewNode(MemoryNodeKinds.Context, summary, 0.3 + 0.3 * Math.Clamp(emotionalIntensity, 0, 1), now, "", "compression") with
            {
                Embedding = embedding.Vector,
                EmbeddingModel = embedding.ModelName,
            };
            await InsertNodeAsync(connection, transaction, context, ignoreDuplicate: true, cancellationToken);
            foreach (string id in activated)
            {
                await ReinforceAsync(connection, transaction, id, now, cancellationToken);
                await UpsertEdgeAsync(connection, transaction, context.Id, id, MemoryEdgeTypes.Evidence, 0.5, now, cancellationToken);
            }

            HashSet<string> keep = new(activated, StringComparer.Ordinal) { context.Id };
            int decayed = 0;
            foreach (MemoryNode node in _nodes.Where(node => !node.Protected && !keep.Contains(node.Id)))
            {
                double weight = node.Weight * (1 - CompressionDecay);
                string stage = StageFor(weight, node.Importance, node.Protected);
                await using SqliteCommand update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE memory_nodes SET weight = $w, stage = $s WHERE id = $id;";
                update.Parameters.AddWithValue("$w", weight);
                update.Parameters.AddWithValue("$s", stage);
                update.Parameters.AddWithValue("$id", node.Id);
                await update.ExecuteNonQueryAsync(cancellationToken);
                decayed++;
            }
            await SetMetaAsync(connection, transaction, "compression:" + hash, now.ToString("O"), cancellationToken);
            await BumpRevisionAsync(connection, transaction, cancellationToken);
            transaction.Commit();
            Log("v4_compression", new Dictionary<string, object?> { ["activated"] = activated.Count, ["decayed"] = decayed });
            return decayed;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ Lab operations

    public async Task<IReadOnlyList<MemoryNode>> ListAsync(
        string? kind, string? stage, string? text, bool includeInvalid, int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return _nodes
            .Where(node => kind is null || node.Kind == kind)
            .Where(node => stage is null || node.Stage == stage)
            .Where(node => includeInvalid || node.IsValidAt(now))
            .Where(node => string.IsNullOrWhiteSpace(text) || node.Content.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(node => node.Weight)
            .ThenByDescending(node => node.IngestedAt)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<(MemoryEdge Edge, MemoryNode? Other)>> GetEdgesAsync(string nodeId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        if (!_edges.TryGetValue(nodeId, out List<MemoryEdge>? edges))
            return [];
        return edges.Select(edge =>
        {
            string other = edge.SourceId == nodeId ? edge.TargetId : edge.SourceId;
            return (edge, _nodes.FirstOrDefault(node => node.Id == other));
        }).ToList();
    }

    public async Task UpdateNodeAsync(string id, string content, string kind, double importance, bool isProtected, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        MemoryEmbedding embedding = (await _embeddings.CreateEmbeddingsAsync([content], cancellationToken))[0];
        await ExecuteWriteAsync(async (connection, transaction) =>
        {
            await using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE memory_nodes SET content = $c, kind = $k, importance = $i, protected = $p,
                    content_hash = $h, embedding = $e, embedding_model = $m, origin = 'lab'
                WHERE id = $id;
                """;
            update.Parameters.AddWithValue("$c", content.Trim());
            update.Parameters.AddWithValue("$k", kind);
            update.Parameters.AddWithValue("$i", Math.Clamp(importance, 0, 1));
            update.Parameters.AddWithValue("$p", isProtected ? 1 : 0);
            update.Parameters.AddWithValue("$h", Hash(content.Trim()));
            update.Parameters.Add("$e", SqliteType.Blob).Value = Serialize(embedding.Vector);
            update.Parameters.AddWithValue("$m", embedding.ModelName);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public Task SetStageAsync(string id, string stage, CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = stage == MemoryStages.Active
                ? "UPDATE memory_nodes SET stage = $s, weight = MAX(weight, 0.6), valid_to = NULL WHERE id = $id;"
                : "UPDATE memory_nodes SET stage = $s WHERE id = $id;";
            update.Parameters.AddWithValue("$s", stage);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);

    public Task InvalidateNodeAsync(string id, CancellationToken cancellationToken) =>
        ExecuteWriteAsync((connection, transaction) => InvalidateAsync(connection, transaction, id, DateTimeOffset.UtcNow, cancellationToken), cancellationToken);

    /// <summary>Physical delete. Only for explicit user action in the Lab.</summary>
    public Task DeleteNodeAsync(string id, CancellationToken cancellationToken) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            foreach (string sql in new[]
                     {
                         "DELETE FROM memory_edges WHERE source_id = $id OR target_id = $id;",
                         "DELETE FROM memory_nodes WHERE id = $id;",
                     })
            {
                await using SqliteCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("$id", id);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }, cancellationToken);

    /// <summary>
    /// Identity that should be in every prompt whatever the question: how the user
    /// wants to be called and their current states (e.g. current project).
    /// </summary>
    public async Task<IReadOnlyList<MemoryNode>> GetCoreMemoriesAsync(int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return _nodes
            .Where(node => node.IsValidAt(now) && node.Stage != MemoryStages.Archive &&
                           (node.Predicate == "name" || node.Kind == MemoryNodeKinds.State))
            .OrderBy(node => node.Predicate == "name" ? 0 : 1)
            .ThenByDescending(node => node.IngestedAt)
            .Take(Math.Clamp(limit, 0, 10))
            .ToList();
    }

    /// <summary>Creation time of the newest user message already extracted (null before the first one).</summary>
    public async Task<DateTimeOffset?> GetExtractionCursorAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        string? value = await GetMetaAsync(connection, "extraction_cursor", cancellationToken);
        return value is null ? null : ParseDate(value);
    }

    /// <summary>Moves the extraction cursor forward (never back).</summary>
    public async Task AdvanceExtractionCursorAsync(DateTimeOffset messageCreatedAt, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        string? current = await GetMetaAsync(connection, "extraction_cursor", cancellationToken);
        if (current is not null && ParseDate(current) >= messageCreatedAt)
            return;
        using SqliteTransaction transaction = connection.BeginTransaction();
        await SetMetaAsync(connection, transaction, "extraction_cursor", messageCreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), cancellationToken);
        transaction.Commit();
    }

    /// <summary>
    /// Current facts as short lines ("user 喜欢喝的饮料 冰镇橙汁"), most important first.
    /// Given to the extractor as background so it can recognise updates.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetBackgroundFactsAsync(int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return _nodes
            .Where(node => node.IsValidAt(now) && node.Predicate is not null && node.Object is not null &&
                           node.Kind is not (MemoryNodeKinds.Event or MemoryNodeKinds.Topic or MemoryNodeKinds.Context))
            .OrderByDescending(node => node.Importance).ThenByDescending(node => node.IngestedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(node => SemanticContent(node.Subject ?? "user", node.Predicate!, node.Object!))
            .ToList();
    }

    /// <summary>
    /// Valid facts and events in the shape the proactive event engine expects
    /// (Kind "semantic" with its predicate, or "episodic").
    /// </summary>
    public async Task<IReadOnlyList<MemoryEventCandidate>> GetEventCandidatesAsync(int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return _nodes
            .Where(node => node.IsValidAt(now) &&
                           (node.Kind == MemoryNodeKinds.Event || node.Predicate is not null) &&
                           node.Kind is not (MemoryNodeKinds.Topic or MemoryNodeKinds.Context or MemoryNodeKinds.Secret))
            .OrderByDescending(node => node.Importance).ThenByDescending(node => node.IngestedAt)
            .Take(Math.Clamp(limit, 1, 200))
            .Select(node => new MemoryEventCandidate(
                node.Id,
                node.Kind == MemoryNodeKinds.Event ? "episodic" : "semantic",
                node.Content,
                node.Kind == MemoryNodeKinds.Event ? null : node.Predicate,
                node.Confidence,
                node.Importance,
                Guid.TryParseExact(node.SourceMessageId, "N", out Guid source) ? source : Guid.Empty,
                node.OccurredAt,
                node.IngestedAt,
                node.LastHitAt ?? node.IngestedAt))
            .ToList();
    }

    public async Task<MemoryGraphStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await RefreshCacheAsync(cancellationToken);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        bool migrated = await GetMetaAsync(connection, "migrated_v3", cancellationToken) is not null;
        return new MemoryGraphStats(
            _nodes.Count,
            _edges.Values.Sum(list => list.Count) / 2,
            _nodes.GroupBy(node => node.Kind).ToDictionary(group => group.Key, group => group.Count()),
            _nodes.GroupBy(node => node.Stage).ToDictionary(group => group.Key, group => group.Count()),
            _nodes.Count(node => node.Embedding is null || node.EmbeddingModel != EmbeddingModel),
            migrated,
            EmbeddingModel);
    }

    // ------------------------------------------------------------------ helpers: node construction

    private static MemoryNode NewNode(string kind, string content, double importance, DateTimeOffset occurredAt, string sourceMessageId, string origin)
    {
        string trimmed = content.Trim();
        double clamped = Math.Clamp(importance, 0, 1);
        double weight = 0.4 + 0.5 * clamped;
        bool isProtected = MemoryNodeKinds.IsProtectedByDefault(kind);
        return new MemoryNode
        {
            Id = Guid.CreateVersion7().ToString("N"),
            Kind = kind,
            Content = trimmed,
            Summary = trimmed.Length <= 60 ? trimmed : trimmed[..60],
            Importance = clamped,
            Weight = weight,
            Stage = StageFor(weight, clamped, isProtected),
            Protected = isProtected,
            OccurredAt = occurredAt,
            IngestedAt = DateTimeOffset.UtcNow,
            SourceMessageId = sourceMessageId,
            ContentHash = Hash(trimmed),
            Origin = origin,
        };
    }

    /// <summary>
    /// Readable content for a fact ("用户 喜欢喝的饮料 冰美式"). Search matches the
    /// user's Chinese questions against it, so canonical keys such as
    /// preferred_drink stay in <see cref="MemoryNode.Predicate"/> only.
    /// </summary>
    internal static string SemanticContent(string subject, string predicate, string obj)
    {
        string who = subject.Trim() is "user" or "User" or "用户" or "我" ? "用户" : subject.Trim();
        return $"{who} {MemoryCanonicalizer.DisplayPredicate(predicate.Trim())} {obj.Trim()}".Trim();
    }

    private static MemoryNode SemanticNode(
        string subject, string predicate, string obj, string? normalizedKey,
        double confidence, double importance, DateTimeOffset occurredAt, string sourceMessageId, string origin)
    {
        string kind = ClassifyPredicate(predicate, normalizedKey);
        string content = SemanticContent(subject, predicate, obj);
        MemoryNode node = NewNode(kind, content, importance, occurredAt, sourceMessageId, origin) with
        {
            Subject = subject,
            Predicate = predicate,
            Object = obj,
            Confidence = Math.Clamp(confidence, 0, 1),
        };
        return kind switch
        {
            MemoryNodeKinds.State => node with
            {
                StateKey = string.IsNullOrWhiteSpace(normalizedKey) ? $"{subject}|{predicate}" : normalizedKey,
                ExpiresAt = occurredAt.AddDays(45),
            },
            MemoryNodeKinds.Plan => node with { ExpiresAt = occurredAt.AddDays(30) },
            MemoryNodeKinds.Preference => node with { Protected = node.Importance >= 0.7 },
            _ => node,
        };
    }

    internal static string ClassifyPredicate(string predicate, string? normalizedKey)
    {
        string text = (predicate + " " + normalizedKey).ToLowerInvariant();
        if (ContainsAny(text, "正在", "目前", "最近", "现在", "当前", "在做", "current", "recent"))
            return MemoryNodeKinds.State;
        if (ContainsAny(text, "计划", "打算", "准备", "将要", "想去", "plan"))
            return MemoryNodeKinds.Plan;
        if (ContainsAny(text, "喜欢", "爱", "偏好", "讨厌", "不喜欢", "最爱", "想要", "prefer", "like"))
            return MemoryNodeKinds.Preference;
        if (ContainsAny(text, "会", "擅长", "学会", "skill"))
            return MemoryNodeKinds.Skill;
        return MemoryNodeKinds.Fact;
    }

    internal static string StageFor(double weight, double importance, bool isProtected)
    {
        if (isProtected || weight >= 0.6)
            return MemoryStages.Active;
        if (weight >= 0.35)
            return MemoryStages.Warm;
        if (weight >= 0.12 || importance >= 0.8)
            return MemoryStages.Cold;
        return MemoryStages.Archive;
    }

    private static double Freshness(MemoryNode node, DateTimeOffset now)
    {
        if (node.Kind is not (MemoryNodeKinds.Event or MemoryNodeKinds.Context))
            return 1;
        double days = Math.Max(0, (now - node.OccurredAt).TotalDays);
        return 0.75 + 0.25 * Math.Exp(-days / 30);
    }

    private static string EmbeddingText(MemoryNode node) => node.Content;

    // ------------------------------------------------------------------ helpers: lexical

    /// <summary>"你还记得我吗" / "你对我了解多少": general questions about the user.</summary>
    internal static bool IsOverviewQuery(string query) =>
        ContainsAny(query, "了解我", "记得我吗", "还记得我", "关于我", "我是谁", "认识我", "我是个什么样") ||
        (query.Contains("了解", StringComparison.Ordinal) && ContainsAny(query, "对我", "我的"));

    internal static string ExpandQuery(string query)
    {
        string lower = query.ToLowerInvariant();
        StringBuilder builder = new(lower);
        // "你叫什么名字" asks for the character's name, not the user's
        bool asksCharacterName = ContainsAny(lower, "你叫", "你的名字");
        foreach ((string term, string[] expansions) in Synonyms)
        {
            if (term == "名字" && asksCharacterName)
                continue;
            if (lower.Contains(term, StringComparison.Ordinal))
                builder.Append(' ').Append(string.Join(' ', expansions));
        }
        return builder.ToString();
    }

    internal static HashSet<string> Grams(string text)
    {
        HashSet<string> grams = new(StringComparer.Ordinal);
        StringBuilder ascii = new();
        string lower = text.ToLowerInvariant();
        char? previous = null;
        foreach (char c in lower)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                ascii.Append(c);
                previous = null;
                continue;
            }
            if (ascii.Length >= 2)
                grams.Add(ascii.ToString());
            ascii.Clear();
            if (char.IsLetter(c))
            {
                if (previous is char p)
                    grams.Add(string.Concat(p, c));
                previous = c;
            }
            else
            {
                previous = null;
            }
        }
        if (ascii.Length >= 2)
            grams.Add(ascii.ToString());
        return grams;
    }

    private static double LexicalScore(HashSet<string> queryGrams, string queryLower, MemoryNode node)
    {
        if (queryGrams.Count == 0)
            return 0;
        HashSet<string> nodeGrams = Grams(node.Content);
        if (nodeGrams.Count == 0)
            return 0;
        int overlap = queryGrams.Count(nodeGrams.Contains);
        double coverage = (double)overlap / Math.Min(queryGrams.Count, Math.Max(4, nodeGrams.Count));
        // short topic / object names fully contained in the query count as a direct hit
        if (node.Content.Length is >= 2 and <= 12 && queryLower.Contains(node.Content.ToLowerInvariant(), StringComparison.Ordinal))
            coverage = Math.Max(coverage, 0.9);
        return Math.Clamp(coverage, 0, 1);
    }

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(needle => text.Contains(needle, StringComparison.Ordinal));

    private static double Cosine(float[] a, float[] b)
    {
        int length = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    private static double EmotionToValence(string? emotion) => (emotion ?? "").ToLowerInvariant() switch
    {
        "happy" or "joy" or "excited" or "proud" or "grateful" or "开心" => 0.6,
        "sad" or "angry" or "anxious" or "afraid" or "tired" or "难过" => -0.6,
        _ => 0,
    };

    private static double EmotionToArousal(string? emotion) => (emotion ?? "").ToLowerInvariant() switch
    {
        "excited" or "angry" or "afraid" or "surprised" => 0.8,
        "happy" or "anxious" => 0.5,
        "sad" or "tired" or "calm" => 0.2,
        _ => 0.3,
    };

    // ------------------------------------------------------------------ helpers: SQL

    private async Task ExecuteWriteAsync(Func<SqliteConnection, SqliteTransaction, Task> action, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            using SqliteTransaction transaction = connection.BeginTransaction();
            await action(connection, transaction);
            await BumpRevisionAsync(connection, transaction, cancellationToken);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshCacheAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken);
            long revision = long.Parse(await GetMetaAsync(connection, "revision", cancellationToken) ?? "0", CultureInfo.InvariantCulture);
            if (revision == _loadedRevision)
                return;

            List<MemoryNode> nodes = [];
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.CommandText = """
                    SELECT id, kind, content, summary, scope, perspective, importance, weight, stage, protected, confidence,
                           valence, arousal, state_key, subject, predicate, object, occurred_at, ingested_at, valid_to,
                           expires_at, source_message_id, hit_count, last_hit_at, embedding, embedding_model, content_hash, origin
                    FROM memory_nodes;
                    """;
                await using SqliteDataReader r = await read.ExecuteReaderAsync(cancellationToken);
                while (await r.ReadAsync(cancellationToken))
                {
                    nodes.Add(new MemoryNode
                    {
                        Id = r.GetString(0),
                        Kind = r.GetString(1),
                        Content = r.GetString(2),
                        Summary = r.GetString(3),
                        Scope = r.GetString(4),
                        Perspective = r.GetString(5),
                        Importance = r.GetDouble(6),
                        Weight = r.GetDouble(7),
                        Stage = r.GetString(8),
                        Protected = r.GetInt64(9) != 0,
                        Confidence = r.GetDouble(10),
                        Valence = r.GetDouble(11),
                        Arousal = r.GetDouble(12),
                        StateKey = r.IsDBNull(13) ? null : r.GetString(13),
                        Subject = r.IsDBNull(14) ? null : r.GetString(14),
                        Predicate = r.IsDBNull(15) ? null : r.GetString(15),
                        Object = r.IsDBNull(16) ? null : r.GetString(16),
                        OccurredAt = ParseDate(r.GetString(17)),
                        IngestedAt = ParseDate(r.GetString(18)),
                        ValidTo = r.IsDBNull(19) ? null : ParseDate(r.GetString(19)),
                        ExpiresAt = r.IsDBNull(20) ? null : ParseDate(r.GetString(20)),
                        SourceMessageId = r.GetString(21),
                        HitCount = (int)r.GetInt64(22),
                        LastHitAt = r.IsDBNull(23) ? null : ParseDate(r.GetString(23)),
                        Embedding = r.IsDBNull(24) ? null : Deserialize((byte[])r[24]),
                        EmbeddingModel = r.IsDBNull(25) ? null : r.GetString(25),
                        ContentHash = r.GetString(26),
                        Origin = r.GetString(27),
                    });
                }
            }
            Dictionary<string, List<MemoryEdge>> edges = new(StringComparer.Ordinal);
            await using (SqliteCommand read = connection.CreateCommand())
            {
                read.CommandText = "SELECT source_id, target_id, type, weight, updated_at FROM memory_edges;";
                await using SqliteDataReader r = await read.ExecuteReaderAsync(cancellationToken);
                while (await r.ReadAsync(cancellationToken))
                {
                    MemoryEdge edge = new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetDouble(3), ParseDate(r.GetString(4)));
                    Add(edge.SourceId, edge);
                    Add(edge.TargetId, edge);
                }
            }
            _nodes = nodes;
            _edges = edges;
            _loadedRevision = revision;

            void Add(string key, MemoryEdge edge)
            {
                if (!edges.TryGetValue(key, out List<MemoryEdge>? list))
                    edges[key] = list = [];
                list.Add(edge);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<bool> InsertNodeAsync(SqliteConnection connection, SqliteTransaction transaction, MemoryNode node, bool ignoreDuplicate, CancellationToken cancellationToken)
    {
        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"""
            INSERT {(ignoreDuplicate ? "OR IGNORE" : "")} INTO memory_nodes
                (id, kind, content, summary, scope, perspective, importance, weight, stage, protected, confidence, valence, arousal,
                 state_key, subject, predicate, object, occurred_at, ingested_at, valid_to, expires_at, source_message_id,
                 hit_count, last_hit_at, embedding, embedding_model, content_hash, origin)
            VALUES
                ($id, $kind, $content, $summary, $scope, $perspective, $importance, $weight, $stage, $protected, $confidence, $valence, $arousal,
                 $stateKey, $subject, $predicate, $object, $occurred, $ingested, $validTo, $expires, $source,
                 0, NULL, $embedding, $embeddingModel, $hash, $origin);
            """;
        insert.Parameters.AddWithValue("$id", node.Id);
        insert.Parameters.AddWithValue("$kind", node.Kind);
        insert.Parameters.AddWithValue("$content", node.Content);
        insert.Parameters.AddWithValue("$summary", node.Summary);
        insert.Parameters.AddWithValue("$scope", node.Scope);
        insert.Parameters.AddWithValue("$perspective", node.Perspective);
        insert.Parameters.AddWithValue("$importance", node.Importance);
        insert.Parameters.AddWithValue("$weight", node.Weight);
        insert.Parameters.AddWithValue("$stage", node.Stage);
        insert.Parameters.AddWithValue("$protected", node.Protected ? 1 : 0);
        insert.Parameters.AddWithValue("$confidence", node.Confidence);
        insert.Parameters.AddWithValue("$valence", node.Valence);
        insert.Parameters.AddWithValue("$arousal", node.Arousal);
        insert.Parameters.AddWithValue("$stateKey", (object?)node.StateKey ?? DBNull.Value);
        insert.Parameters.AddWithValue("$subject", (object?)node.Subject ?? DBNull.Value);
        insert.Parameters.AddWithValue("$predicate", (object?)node.Predicate ?? DBNull.Value);
        insert.Parameters.AddWithValue("$object", (object?)node.Object ?? DBNull.Value);
        insert.Parameters.AddWithValue("$occurred", node.OccurredAt.ToString("O"));
        insert.Parameters.AddWithValue("$ingested", node.IngestedAt.ToString("O"));
        insert.Parameters.AddWithValue("$validTo", node.ValidTo is { } validTo ? validTo.ToString("O") : DBNull.Value);
        insert.Parameters.AddWithValue("$expires", node.ExpiresAt is { } expires ? expires.ToString("O") : DBNull.Value);
        insert.Parameters.AddWithValue("$source", node.SourceMessageId);
        insert.Parameters.Add("$embedding", SqliteType.Blob).Value = node.Embedding is null ? DBNull.Value : Serialize(node.Embedding);
        insert.Parameters.AddWithValue("$embeddingModel", (object?)node.EmbeddingModel ?? DBNull.Value);
        insert.Parameters.AddWithValue("$hash", node.ContentHash);
        insert.Parameters.AddWithValue("$origin", node.Origin);
        return await insert.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task<string?> FindByHashAsync(SqliteConnection connection, SqliteTransaction transaction, MemoryNode node, CancellationToken cancellationToken)
    {
        await using SqliteCommand find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT id FROM memory_nodes WHERE kind = $k AND content_hash = $h LIMIT 1;";
        find.Parameters.AddWithValue("$k", node.Kind);
        find.Parameters.AddWithValue("$h", node.ContentHash);
        return (string?)await find.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task ReinforceAsync(SqliteConnection connection, SqliteTransaction transaction, string id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        double weight, importance;
        long hits;
        bool isProtected;
        await using (SqliteCommand read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT weight, importance, hit_count, protected FROM memory_nodes WHERE id = $id;";
            read.Parameters.AddWithValue("$id", id);
            await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return;
            weight = reader.GetDouble(0);
            importance = reader.GetDouble(1);
            hits = reader.GetInt64(2);
            isProtected = reader.GetInt64(3) != 0;
        }
        // diminishing returns: the step shrinks with ln(1 + hit_count)
        double next = Math.Min(1.0, weight + ReinforceStep / (1.0 + Math.Log(1.0 + hits)));
        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE memory_nodes SET hit_count = hit_count + 1, last_hit_at = $now, weight = $w, stage = $s WHERE id = $id;";
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$w", next);
        update.Parameters.AddWithValue("$s", StageFor(next, importance, isProtected));
        update.Parameters.AddWithValue("$id", id);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InvalidateAsync(SqliteConnection connection, SqliteTransaction transaction, string id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE memory_nodes SET valid_to = $now, stage = CASE WHEN protected = 1 THEN stage ELSE 'cold' END WHERE id = $id;";
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$id", id);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertEdgeAsync(
        SqliteConnection connection, SqliteTransaction transaction, string source, string target, string type,
        double weight, DateTimeOffset now, CancellationToken cancellationToken, bool increment = false)
    {
        if (source == target)
            return;
        if (string.CompareOrdinal(source, target) > 0 && type is MemoryEdgeTypes.CoOccurs or MemoryEdgeTypes.SameEpisode)
            (source, target) = (target, source); // undirected types are stored once
        await using SqliteCommand upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = increment
            ? """
                INSERT INTO memory_edges(source_id, target_id, type, weight, created_at, updated_at)
                VALUES ($s, $t, $type, $w, $now, $now)
                ON CONFLICT(source_id, target_id, type) DO UPDATE SET
                    weight = MIN(1.0, weight + $w / (1.0 + weight * 4)), updated_at = $now;
                """
            : """
                INSERT INTO memory_edges(source_id, target_id, type, weight, created_at, updated_at)
                VALUES ($s, $t, $type, $w, $now, $now)
                ON CONFLICT(source_id, target_id, type) DO UPDATE SET weight = MAX(weight, $w), updated_at = $now;
                """;
        upsert.Parameters.AddWithValue("$s", source);
        upsert.Parameters.AddWithValue("$t", target);
        upsert.Parameters.AddWithValue("$type", type);
        upsert.Parameters.AddWithValue("$w", weight);
        upsert.Parameters.AddWithValue("$now", now.ToString("O"));
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $n;";
        command.Parameters.AddWithValue("$n", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<string?> GetMetaAsync(SqliteConnection connection, string key, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM memory_meta WHERE key = $k;";
        command.Parameters.AddWithValue("$k", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task SetMetaAsync(SqliteConnection connection, SqliteTransaction transaction, string key, string value, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO memory_meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v;";
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$v", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BumpRevisionAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE memory_meta SET value = CAST(CAST(value AS INTEGER) + 1 AS TEXT) WHERE key = 'revision';";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static string Hash(string text)
    {
        string normalized = new string(text.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)).ToArray()).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..32];
    }

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

    private static byte[] Serialize(float[] vector)
    {
        byte[] bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] Deserialize(byte[] bytes)
    {
        float[] vector = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, vector, 0, vector.Length * sizeof(float));
        return vector;
    }

    private void Log(string name, IReadOnlyDictionary<string, object?> details) => _log?.Invoke(name, details);

    public void Dispose() => _gate.Dispose();
}
