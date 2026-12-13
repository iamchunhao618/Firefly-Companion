using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Firefly.Companion.Affect;

/// <summary>Persists per-character self state and emotion pulses in the shared SQLite file.</summary>
internal sealed class AffectStore
{
    private readonly string _connectionString;
    private bool _initialized;

    public AffectStore(string databasePath)
    {
        string fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    public async Task<(AffectAxes State, DateTimeOffset UpdatedAt)?> GetStateAsync(string characterId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand read = connection.CreateCommand();
        read.CommandText = "SELECT mood, energy, control, certainty, safety, updated_at FROM affect_state WHERE character_id = $c;";
        read.Parameters.AddWithValue("$c", characterId);
        await using SqliteDataReader r = await read.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
            return null;
        return (new AffectAxes(r.GetDouble(0), r.GetDouble(1), r.GetDouble(2), r.GetDouble(3), r.GetDouble(4)), Parse(r.GetString(5)));
    }

    public async Task SaveStateAsync(string characterId, AffectAxes state, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand upsert = connection.CreateCommand();
        upsert.CommandText = """
            INSERT INTO affect_state(character_id, mood, energy, control, certainty, safety, updated_at)
            VALUES ($c, $m, $e, $ct, $ce, $s, $u)
            ON CONFLICT(character_id) DO UPDATE SET mood = $m, energy = $e, control = $ct, certainty = $ce, safety = $s, updated_at = $u;
            """;
        upsert.Parameters.AddWithValue("$c", characterId);
        upsert.Parameters.AddWithValue("$m", state.Mood);
        upsert.Parameters.AddWithValue("$e", state.Energy);
        upsert.Parameters.AddWithValue("$ct", state.Control);
        upsert.Parameters.AddWithValue("$ce", state.Certainty);
        upsert.Parameters.AddWithValue("$s", state.Safety);
        upsert.Parameters.AddWithValue("$u", updatedAt.ToString("O"));
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddPulseAsync(AffectPulse pulse, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO affect_pulses(id, character_id, kind, mood, energy, control, certainty, safety, half_life_minutes, created_at, source)
            VALUES ($id, $c, $k, $m, $e, $ct, $ce, $s, $h, $at, $src);
            """;
        insert.Parameters.AddWithValue("$id", pulse.Id);
        insert.Parameters.AddWithValue("$c", pulse.CharacterId);
        insert.Parameters.AddWithValue("$k", pulse.Kind);
        insert.Parameters.AddWithValue("$m", pulse.Delta.Mood);
        insert.Parameters.AddWithValue("$e", pulse.Delta.Energy);
        insert.Parameters.AddWithValue("$ct", pulse.Delta.Control);
        insert.Parameters.AddWithValue("$ce", pulse.Delta.Certainty);
        insert.Parameters.AddWithValue("$s", pulse.Delta.Safety);
        insert.Parameters.AddWithValue("$h", pulse.HalfLifeMinutes);
        insert.Parameters.AddWithValue("$at", pulse.CreatedAt.ToString("O"));
        insert.Parameters.AddWithValue("$src", pulse.Source);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Returns pulses still above 3% strength and deletes the expired ones.</summary>
    public async Task<IReadOnlyList<AffectPulse>> GetActivePulsesAsync(string characterId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<AffectPulse> pulses = [];
        List<string> expired = [];
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using (SqliteCommand read = connection.CreateCommand())
        {
            read.CommandText = """
                SELECT id, kind, mood, energy, control, certainty, safety, half_life_minutes, created_at, source
                FROM affect_pulses WHERE character_id = $c ORDER BY created_at DESC;
                """;
            read.Parameters.AddWithValue("$c", characterId);
            await using SqliteDataReader r = await read.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                AffectPulse pulse = new(
                    r.GetString(0), characterId, r.GetString(1),
                    new AffectAxes(r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6)),
                    r.GetDouble(7), Parse(r.GetString(8)), r.GetString(9));
                if (pulse.RemainingAt(now) < 0.03)
                    expired.Add(pulse.Id);
                else
                    pulses.Add(pulse);
            }
        }
        foreach (string id in expired)
        {
            await using SqliteCommand delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM affect_pulses WHERE id = $id;";
            delete.Parameters.AddWithValue("$id", id);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        return pulses;
    }

    /// <summary>Moves a pulse's start time back (ages it), e.g. by one half-life once the conversation has moved on.</summary>
    public async Task AgePulseAsync(string pulseId, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand update = connection.CreateCommand();
        update.CommandText = "UPDATE affect_pulses SET created_at = $at WHERE id = $id;";
        update.Parameters.AddWithValue("$at", createdAt.ToString("O"));
        update.Parameters.AddWithValue("$id", pulseId);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearPulsesAsync(string characterId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM affect_pulses WHERE character_id = $c;";
        delete.Parameters.AddWithValue("$c", characterId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ResetStateAsync(string characterId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM affect_state WHERE character_id = $c;";
        delete.Parameters.AddWithValue("$c", characterId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand init = connection.CreateCommand();
        init.CommandText = _initialized
            ? "PRAGMA busy_timeout = 5000;"
            : """
                PRAGMA busy_timeout = 5000;
                CREATE TABLE IF NOT EXISTS affect_state (
                    character_id TEXT PRIMARY KEY,
                    mood REAL NOT NULL, energy REAL NOT NULL, control REAL NOT NULL,
                    certainty REAL NOT NULL, safety REAL NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS affect_pulses (
                    id TEXT PRIMARY KEY,
                    character_id TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    mood REAL NOT NULL, energy REAL NOT NULL, control REAL NOT NULL,
                    certainty REAL NOT NULL, safety REAL NOT NULL,
                    half_life_minutes REAL NOT NULL,
                    created_at TEXT NOT NULL,
                    source TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_affect_pulses_character ON affect_pulses(character_id, created_at);
                """;
        await init.ExecuteNonQueryAsync(cancellationToken);
        _initialized = true;
        return connection;
    }

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
}
