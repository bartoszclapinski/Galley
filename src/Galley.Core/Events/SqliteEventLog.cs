using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace Galley.Core.Events;

/// <summary>
/// Event log in a SQLite file. Append-only is enforced by the database itself:
/// triggers reject UPDATE and DELETE on the events table.
/// </summary>
public sealed class SqliteEventLog : IEventLog
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;

        CREATE TABLE IF NOT EXISTS events (
            sequence     INTEGER PRIMARY KEY AUTOINCREMENT,
            event_id     TEXT    NOT NULL UNIQUE,
            run_id       TEXT    NOT NULL,
            type         TEXT    NOT NULL,
            occurred_at  TEXT    NOT NULL,
            payload_json TEXT    NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_events_run ON events (run_id, sequence);

        CREATE TRIGGER IF NOT EXISTS events_no_update BEFORE UPDATE ON events
        BEGIN SELECT RAISE(ABORT, 'events are append-only'); END;

        CREATE TRIGGER IF NOT EXISTS events_no_delete BEFORE DELETE ON events
        BEGIN SELECT RAISE(ABORT, 'events are append-only'); END;
        """;

    private readonly string _connectionString;

    private SqliteEventLog(string connectionString) => _connectionString = connectionString;

    /// <summary>Opens (and creates if needed) the event log at the given file path.</summary>
    public static async Task<SqliteEventLog> OpenAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();

        var log = new SqliteEventLog(connectionString);
        await using var connection = await log.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = Schema;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return log;
    }

    public async Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
    {
        var payload = EventJson.Serialize(@event);
        var type = EventJson.TypeOf(payload);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO events (event_id, run_id, type, occurred_at, payload_json)
            VALUES ($event_id, $run_id, $type, $occurred_at, $payload_json)
            RETURNING sequence;
            """;
        command.Parameters.AddWithValue("$event_id", @event.EventId.ToString());
        command.Parameters.AddWithValue("$run_id", @event.RunId);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$occurred_at", @event.OccurredAt.ToString("O"));
        command.Parameters.AddWithValue("$payload_json", payload);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result);
    }

    public async IAsyncEnumerable<StoredEvent> ReadRunAsync(
        string runId,
        long afterSequence = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT sequence, payload_json FROM events
            WHERE run_id = $run_id AND sequence > $after
            ORDER BY sequence;
            """;
        await foreach (var stored in QueryAsync(sql, [("$run_id", runId), ("$after", afterSequence)], cancellationToken))
        {
            yield return stored;
        }
    }

    public async IAsyncEnumerable<StoredEvent> ReadAfterAsync(
        long afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT sequence, payload_json FROM events
            WHERE sequence > $after
            ORDER BY sequence;
            """;
        await foreach (var stored in QueryAsync(sql, [("$after", afterSequence)], cancellationToken))
        {
            yield return stored;
        }
    }

    private async IAsyncEnumerable<StoredEvent> QueryAsync(
        string sql,
        (string Name, object Value)[] parameters,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return new StoredEvent(reader.GetInt64(0), EventJson.Deserialize(reader.GetString(1)));
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
