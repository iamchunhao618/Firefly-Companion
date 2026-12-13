using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

/// <summary>
/// Persists the raw conversation (the <c>messages</c> table), which feeds memory
/// extraction. Durable memories live in the memory v4 graph
/// (<see cref="V4.MemoryGraphStore"/>); the v3 episodic/semantic tables are no
/// longer created or written and are only read once by the v4 migration.
/// The class name and constructor are kept for existing callers (e.g. the VRChat bridge).
/// </summary>
internal sealed class LongTermMemoryStore : IDisposable
{
    private readonly string _connectionString;
    private readonly Guid _sessionId = Guid.CreateVersion7();
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private readonly IDisposable? _ownedEmbeddingProvider;
    private bool _initialized;

    /// <param name="databasePath">The shared companion SQLite file.</param>
    /// <param name="embeddingProvider">Unused since memory v4 (kept for source compatibility); disposed with the store.</param>
    /// <param name="diagnostics">Unused since memory v4 (kept for source compatibility).</param>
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
        _ownedEmbeddingProvider = embeddingProvider as IDisposable;
        _ = diagnostics;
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
        command.Parameters.AddWithValue("$createdAt", message.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return message;
    }

    /// <summary>Messages created after <paramref name="after"/> and before <paramref name="before"/>, oldest first.</summary>
    public async Task<IReadOnlyList<PersistedMessage>> GetMessagesBetweenAsync(
        DateTimeOffset after, DateTimeOffset before, int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using SqliteConnection connection = await OpenConnectionAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, role, content, created_at FROM (
                SELECT id, session_id, role, content, created_at FROM messages
                WHERE created_at > $after AND created_at < $before
                ORDER BY created_at DESC LIMIT $limit)
            ORDER BY created_at;
            """;
        command.Parameters.AddWithValue("$after", after.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$before", before.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<PersistedMessage> messages = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new PersistedMessage(
                Guid.TryParseExact(reader.GetString(0), "N", out Guid id) ? id : Guid.Empty,
                Guid.TryParseExact(reader.GetString(1), "N", out Guid session) ? session : Guid.Empty,
                reader.GetString(2),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return messages;
    }

    public Guid SessionId => _sessionId;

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
        await using SqliteCommand busyTimeout = connection.CreateCommand();
        busyTimeout.CommandText = "PRAGMA busy_timeout = 5000;";
        await busyTimeout.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    public void Dispose()
    {
        _initializationLock.Dispose();
        _ownedEmbeddingProvider?.Dispose();
    }
}
