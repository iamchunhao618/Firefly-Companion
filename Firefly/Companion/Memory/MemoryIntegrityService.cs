using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Firefly.Companion.Memory;

internal sealed record MemoryIntegrityReport(
    bool AlreadyApplied,
    int MessagesScanned,
    int InvalidEpisodicRemoved,
    int SemanticFactsRecovered,
    int EpisodicEventsRecovered);

/// <summary>
/// One-time, idempotent repair for memory data created before the stronger
/// grounding rules. It removes ungrounded episodic rows and locally backfills
/// explicit facts that older interval-based consolidation could skip.
/// </summary>
internal sealed class MemoryIntegrityService(
    LongTermMemoryStore store,
    MemoryDiagnosticsLogger? diagnostics = null)
{
    private const string RepairKey = "grounding_and_backfill_v3";

    public async Task<MemoryIntegrityReport> RunOnceAsync(CancellationToken cancellationToken)
    {
        await store.GetActiveSemanticBackgroundAsync(1, cancellationToken);
        await using SqliteConnection connection = new($"Data Source={store.DatabasePath};Mode=ReadWriteCreate;Cache=Shared");
        await connection.OpenAsync(cancellationToken);
        await using (SqliteCommand setup = connection.CreateCommand())
        {
            setup.CommandText = """
                PRAGMA busy_timeout = 5000;
                CREATE TABLE IF NOT EXISTS memory_maintenance (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """;
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (SqliteCommand check = connection.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM memory_maintenance WHERE key = $key LIMIT 1;";
            check.Parameters.AddWithValue("$key", RepairKey);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
                return new(true, 0, 0, 0, 0);
        }

        int invalidRemoved = await RemoveUngroundedEpisodicAsync(connection, cancellationToken);
        List<HistoricalMessage> messages = await ReadRecentMessagesAsync(connection, 1000, cancellationToken);
        MemoryWriter localWriter = new(store, 1, new RuleBasedMemoryExtractionProvider(), diagnostics);
        Queue<string> context = new();
        int semanticRecovered = 0;
        int episodicRecovered = 0;
        int userMessages = 0;
        Guid? currentSession = null;
        foreach (HistoricalMessage historical in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (currentSession != historical.Message.SessionId)
            {
                context.Clear();
                currentSession = historical.Message.SessionId;
            }
            if (historical.Role == "user")
            {
                userMessages++;
                string[] contextForTurn = context
                    .Append($"user: {historical.Message.Content}")
                    .ToArray();
                MemoryWriteResult result = await localWriter.ConsolidateAsync(
                    historical.Message,
                    contextForTurn,
                    cancellationToken);
                semanticRecovered += result.SemanticWrites;
                episodicRecovered += result.EpisodicWrites;
            }
            context.Enqueue($"{historical.Role}: {historical.Message.Content}");
            while (context.Count > 8)
                context.Dequeue();
        }

        await using (SqliteCommand complete = connection.CreateCommand())
        {
            complete.CommandText = """
                INSERT OR REPLACE INTO memory_maintenance (key, value, updated_at)
                VALUES ($key, $value, $updatedAt);
                """;
            complete.Parameters.AddWithValue("$key", RepairKey);
            complete.Parameters.AddWithValue(
                "$value",
                $"scanned={userMessages};removed={invalidRemoved};semantic={semanticRecovered};episodic={episodicRecovered}");
            complete.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            await complete.ExecuteNonQueryAsync(cancellationToken);
        }

        diagnostics?.Record("integrity_repair_complete", null, new Dictionary<string, object?>
        {
            ["messages_scanned"] = userMessages,
            ["invalid_episodic_removed"] = invalidRemoved,
            ["semantic_facts_recovered"] = semanticRecovered,
            ["episodic_events_recovered"] = episodicRecovered
        });
        return new(false, userMessages, invalidRemoved, semanticRecovered, episodicRecovered);
    }

    private static async Task<int> RemoveUngroundedEpisodicAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        List<string> invalidIds = [];
        await using (SqliteCommand inspect = connection.CreateCommand())
        {
            inspect.CommandText = """
                SELECT e.id, m.role, m.content
                FROM episodic_memories e
                LEFT JOIN messages m ON m.id = e.source_message_id;
                """;
            await using SqliteDataReader reader = await inspect.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string role = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                string source = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                if (role != "user" || !MemoryCanonicalizer.LooksLikeDurableEvent(source))
                    invalidIds.Add(reader.GetString(0));
            }
        }
        if (invalidIds.Count == 0)
            return 0;

        await using SqliteCommand delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM episodic_memories WHERE id = $id;";
        SqliteParameter id = delete.Parameters.Add("$id", SqliteType.Text);
        foreach (string invalidId in invalidIds)
        {
            id.Value = invalidId;
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        return invalidIds.Count;
    }

    private static async Task<List<HistoricalMessage>> ReadRecentMessagesAsync(
        SqliteConnection connection,
        int limit,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, role, content, created_at
            FROM (
                SELECT id, session_id, role, content, created_at
                FROM messages
                ORDER BY created_at DESC
                LIMIT $limit
            )
            ORDER BY created_at;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<HistoricalMessage> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            string role = reader.GetString(2);
            result.Add(new HistoricalMessage(
                role,
                new PersistedMessage(
                    Guid.ParseExact(reader.GetString(0), "N"),
                    Guid.ParseExact(reader.GetString(1), "N"),
                    role,
                    reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture))));
        }
        return result;
    }

    private sealed record HistoricalMessage(string Role, PersistedMessage Message);
}
