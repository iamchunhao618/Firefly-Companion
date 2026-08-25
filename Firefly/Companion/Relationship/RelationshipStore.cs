using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Relationship;

internal sealed class RelationshipStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private bool _initialized;

    public RelationshipStore(string databasePath, TimeProvider? timeProvider = null)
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
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DatabasePath { get; }

    public async Task<RelationshipState> GetAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT familiarity, trust, comfort, playfulness, attachment,
                   interaction_count, active_days, last_interaction_at,
                   last_decay_at, created_at, updated_at, recent_events_json
            FROM relationship_state
            WHERE id = 1;
            """;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Relationship state row is missing.");

        IReadOnlyList<RelationshipEvent> events = DeserializeEvents(reader.GetString(11));
        return new RelationshipState(
            reader.GetDouble(0),
            reader.GetDouble(1),
            reader.GetDouble(2),
            reader.GetDouble(3),
            reader.GetDouble(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.IsDBNull(7) ? null : ParseDate(reader.GetString(7)),
            ParseDate(reader.GetString(8)),
            ParseDate(reader.GetString(9)),
            ParseDate(reader.GetString(10)),
            events).Normalize();
    }

    public async Task SaveAsync(RelationshipState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        await EnsureInitializedAsync(cancellationToken);
        RelationshipState normalized = state.Normalize();
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                UPDATE relationship_state
                SET familiarity = $familiarity,
                    trust = $trust,
                    comfort = $comfort,
                    playfulness = $playfulness,
                    attachment = $attachment,
                    interaction_count = $interactionCount,
                    active_days = $activeDays,
                    last_interaction_at = $lastInteractionAt,
                    last_decay_at = $lastDecayAt,
                    updated_at = $updatedAt,
                    recent_events_json = $recentEvents
                WHERE id = 1;
                """;
            command.Parameters.AddWithValue("$familiarity", normalized.Familiarity);
            command.Parameters.AddWithValue("$trust", normalized.Trust);
            command.Parameters.AddWithValue("$comfort", normalized.Comfort);
            command.Parameters.AddWithValue("$playfulness", normalized.Playfulness);
            command.Parameters.AddWithValue("$attachment", normalized.Attachment);
            command.Parameters.AddWithValue("$interactionCount", normalized.InteractionCount);
            command.Parameters.AddWithValue("$activeDays", normalized.ActiveDays);
            command.Parameters.AddWithValue(
                "$lastInteractionAt",
                normalized.LastInteractionAt is null
                    ? DBNull.Value
                    : FormatDate(normalized.LastInteractionAt.Value));
            command.Parameters.AddWithValue("$lastDecayAt", FormatDate(normalized.LastDecayAt));
            command.Parameters.AddWithValue("$updatedAt", FormatDate(normalized.UpdatedAt));
            command.Parameters.AddWithValue("$recentEvents", JsonSerializer.Serialize(normalized.RecentEvents));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _initializationLock.Dispose();
        _writeLock.Dispose();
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
            DateTimeOffset now = _timeProvider.GetUtcNow();
            await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS relationship_state (
                    id INTEGER PRIMARY KEY CHECK(id = 1),
                    familiarity REAL NOT NULL CHECK(familiarity >= 0 AND familiarity <= 1),
                    trust REAL NOT NULL CHECK(trust >= 0 AND trust <= 1),
                    comfort REAL NOT NULL CHECK(comfort >= 0 AND comfort <= 1),
                    playfulness REAL NOT NULL CHECK(playfulness >= 0 AND playfulness <= 1),
                    attachment REAL NOT NULL CHECK(attachment >= 0 AND attachment <= 1),
                    interaction_count INTEGER NOT NULL,
                    active_days INTEGER NOT NULL,
                    last_interaction_at TEXT,
                    last_decay_at TEXT NOT NULL,
                    recent_events_json TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);

            RelationshipState initial = RelationshipState.CreateNew(now);
            await using SqliteCommand seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT OR IGNORE INTO relationship_state
                    (id, familiarity, trust, comfort, playfulness, attachment,
                     interaction_count, active_days, last_interaction_at,
                     last_decay_at, recent_events_json, created_at, updated_at)
                VALUES
                    (1, $familiarity, $trust, $comfort, $playfulness, $attachment,
                     0, 0, NULL, $lastDecayAt, '[]', $createdAt, $updatedAt);
                """;
            seed.Parameters.AddWithValue("$familiarity", initial.Familiarity);
            seed.Parameters.AddWithValue("$trust", initial.Trust);
            seed.Parameters.AddWithValue("$comfort", initial.Comfort);
            seed.Parameters.AddWithValue("$playfulness", initial.Playfulness);
            seed.Parameters.AddWithValue("$attachment", initial.Attachment);
            seed.Parameters.AddWithValue("$lastDecayAt", FormatDate(now));
            seed.Parameters.AddWithValue("$createdAt", FormatDate(now));
            seed.Parameters.AddWithValue("$updatedAt", FormatDate(now));
            await seed.ExecuteNonQueryAsync(cancellationToken);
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
        await using SqliteCommand busyTimeout = connection.CreateCommand();
        busyTimeout.CommandText = "PRAGMA busy_timeout = 5000;";
        await busyTimeout.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static IReadOnlyList<RelationshipEvent> DeserializeEvents(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<RelationshipEvent>>(json)
                ?? [];
        }
        catch (JsonException)
        {
            return Array.Empty<RelationshipEvent>();
        }
    }

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
