using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OctoDesk.Applications.Runtime;

/// <summary>SQLite is authoritative. JSON documents can be regenerated after an interrupted replacement.</summary>
internal sealed class ApplicationRegistry : IDisposable
{
    private readonly SqliteConnection _connection;

    public ApplicationRegistry(string directory)
    {
        _connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "registry.db"), Pooling = false
        }.ConnectionString);
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS applications (
                id TEXT PRIMARY KEY, version TEXT NOT NULL, locked TEXT NOT NULL, removed INTEGER NOT NULL,
                generation INTEGER NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public (bool Removed, long Generation, string Lock)? Read(string id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT removed, generation, locked FROM applications WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetBoolean(0), reader.GetInt64(1), reader.GetString(2)) : null;
    }

    public long Commit(string id, string version, string locked, bool removed)
    {
        using var tx = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO applications (id, version, locked, removed, generation) VALUES ($id,$version,$locked,$removed,1)
            ON CONFLICT(id) DO UPDATE SET version=$version,locked=$locked,removed=$removed,generation=generation+1
            RETURNING generation;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$locked", locked);
        command.Parameters.AddWithValue("$removed", removed);
        long generation = (long)command.ExecuteScalar()!;
        tx.Commit();
        return generation;
    }

    public (long Revision, List<JsonElement> Entries) Snapshot()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT generation,removed,locked FROM applications ORDER BY id";
        using var reader = command.ExecuteReader();
        long revision = 0;
        List<JsonElement> entries = [];
        while (reader.Read())
        {
            revision += reader.GetInt64(0);
            if (!reader.GetBoolean(1)) entries.Add(JsonSerializer.Deserialize<JsonElement>(reader.GetString(2)));
        }
        return (revision, entries);
    }

    public void Dispose() => _connection.Dispose();
}
