using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Events;

internal sealed class EventStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    public EventStore(string databasePath)
    {
        string fullPath = System.IO.Path.GetFullPath(databasePath);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public async Task<CompanionEventRecord?> TryCreateAsync(EventCandidate candidate, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        string id = Guid.CreateVersion7().ToString("N");
        string timestamp = FormatDate(candidate.CreatedAt);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO events
                (id, type, priority, status, created_at, updated_at, scheduled_for,
                 trigger_reason, payload_json, dedup_key, delivered_content, handled_at, rejection_reason)
            VALUES
                ($id, $type, $priority, 'pending', $createdAt, $updatedAt, $scheduledFor,
                 $reason, $payload, $dedupKey, NULL, NULL, NULL);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$type", candidate.Type);
        command.Parameters.AddWithValue("$priority", candidate.Priority);
        command.Parameters.AddWithValue("$createdAt", timestamp);
        command.Parameters.AddWithValue("$updatedAt", timestamp);
        command.Parameters.AddWithValue(
            "$scheduledFor",
            candidate.ScheduledFor is DateTimeOffset scheduledFor
                ? FormatDate(scheduledFor)
                : DBNull.Value);
        command.Parameters.AddWithValue("$reason", candidate.TriggerReason);
        command.Parameters.AddWithValue("$payload", candidate.PayloadJson);
        command.Parameters.AddWithValue("$dedupKey", candidate.DedupKey);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            return null;
        return await GetByIdAsync(connection, id, cancellationToken);
    }

    public async Task<CompanionEventRecord> RecordMilestoneAsync(
        CompanionInteractionCompleted interaction,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        EventCandidate candidate = new(
            CompanionEventTypes.Milestone,
            80,
            "用户在对话中分享了一个里程碑；保留为未来自然回顾的依据。",
            payloadJson,
            $"milestone:{interaction.SourceMessageId:N}",
            interaction.CompletedAt);
        CompanionEventRecord? created = await TryCreateAsync(candidate, cancellationToken);
        if (created is not null)
        {
            await MarkAsync(created.Id, CompanionEventStatuses.Generated, null, null, cancellationToken);
            return (await GetAsync(created.Id, cancellationToken))!;
        }
        return (await GetByDedupKeyAsync(candidate.DedupKey, cancellationToken))!;
    }

    public async Task MarkAsync(
        string id,
        string status,
        string? deliveredContent,
        string? rejectionReason,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE events
            SET status = $status,
                updated_at = $updatedAt,
                delivered_content = COALESCE($content, delivered_content),
                rejection_reason = $rejection,
                handled_at = CASE WHEN $handled = 1 THEN $updatedAt ELSE handled_at END
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$updatedAt", FormatDate(now));
        command.Parameters.AddWithValue("$content", (object?)deliveredContent ?? DBNull.Value);
        command.Parameters.AddWithValue("$rejection", (object?)rejectionReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$handled", status is CompanionEventStatuses.Sent or CompanionEventStatuses.Ignored or CompanionEventStatuses.Expired or CompanionEventStatuses.Replied ? 1 : 0);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CompanionEventRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM events ORDER BY created_at DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<CompanionEventRecord> result = [];
        while (await reader.ReadAsync(cancellationToken))
            result.Add(Read(reader));
        return result;
    }

    public async Task<IReadOnlyList<CompanionEventRecord>> GetDuePendingAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM events
            WHERE status = 'pending'
              AND scheduled_for IS NOT NULL
              AND scheduled_for <= $now
            ORDER BY priority DESC, scheduled_for ASC, created_at ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", FormatDate(now));
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<CompanionEventRecord> result = [];
        while (await reader.ReadAsync(cancellationToken))
            result.Add(Read(reader));
        return result;
    }

    public async Task<int> CountSentSinceAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM events WHERE status = 'sent' AND handled_at >= $since;";
        command.Parameters.AddWithValue("$since", FormatDate(since));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task<DateTimeOffset?> GetLastSentAtAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT handled_at FROM events WHERE status = 'sent' AND handled_at IS NOT NULL ORDER BY handled_at DESC LIMIT 1;";
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string timestamp ? ParseDate(timestamp) : null;
    }

    public async Task<CompanionEventRecord?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        return await GetByIdAsync(connection, id, cancellationToken);
    }

    private async Task<CompanionEventRecord?> GetByDedupKeyAsync(string key, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM events WHERE dedup_key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static async Task<CompanionEventRecord?> GetByIdAsync(SqliteConnection connection, string id, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM events WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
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
                CREATE TABLE IF NOT EXISTS events (
                    id TEXT PRIMARY KEY,
                    type TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    scheduled_for TEXT,
                    trigger_reason TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    dedup_key TEXT NOT NULL UNIQUE,
                    delivered_content TEXT,
                    handled_at TEXT,
                    rejection_reason TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_events_status_created ON events(status, created_at);
                CREATE INDEX IF NOT EXISTS ix_events_type_handled ON events(type, handled_at);
                CREATE TABLE IF NOT EXISTS proactive_state (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static CompanionEventRecord Read(SqliteDataReader reader) => new(
        reader.GetString(reader.GetOrdinal("id")),
        reader.GetString(reader.GetOrdinal("type")),
        reader.GetInt32(reader.GetOrdinal("priority")),
        reader.GetString(reader.GetOrdinal("status")),
        ParseDate(reader.GetString(reader.GetOrdinal("created_at"))),
        ParseDate(reader.GetString(reader.GetOrdinal("updated_at"))),
        ReadDate(reader, "scheduled_for"),
        reader.GetString(reader.GetOrdinal("trigger_reason")),
        reader.GetString(reader.GetOrdinal("payload_json")),
        reader.GetString(reader.GetOrdinal("dedup_key")),
        ReadString(reader, "delivered_content"),
        ReadDate(reader, "handled_at"),
        ReadString(reader, "rejection_reason"));

    private static string? ReadString(SqliteDataReader reader, string name)
    {
        int ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset? ReadDate(SqliteDataReader reader, string name)
    {
        string? value = ReadString(reader, name);
        return value is null ? null : ParseDate(value);
    }

    private static string FormatDate(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>Opaque state of the proactive engine (JSON), keyed by name.</summary>
    public async Task<string?> GetStateAsync(string key, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM proactive_state WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task SetStateAsync(string key, string value, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO proactive_state(key, value, updated_at) VALUES ($key, $value, $at)
            ON CONFLICT(key) DO UPDATE SET value = $value, updated_at = $at;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$at", FormatDate(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public void Dispose() => _initializationLock.Dispose();
}
