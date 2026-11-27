using Microsoft.Data.Sqlite;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;

namespace OctoDesk.Infrastructure.Storage;

/// <summary>
/// 本地 SQLite 服务器配置仓储。全部使用参数化 SQL 与事务化迁移，绝不保存明文密码或私钥口令。
/// </summary>
public sealed class SqliteHostRepository : IHostRepository
{
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteHostRepository(string? databasePath = null)
    {
        if (!string.IsNullOrWhiteSpace(databasePath))
        {
            _databasePath = databasePath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var dir = Path.Combine(appData, "OctoDesk");
            _databasePath = Path.Combine(dir, "octodesk.db");
        }
    }

    public string DatabasePath => _databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            const string migrationSql = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS hosts (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    address TEXT NOT NULL,
                    port INTEGER NOT NULL,
                    username TEXT NOT NULL,
                    auth_type TEXT NOT NULL,
                    credential_ref TEXT NULL,
                    private_key_path TEXT NULL,
                    environment TEXT NOT NULL,
                    group_name TEXT NOT NULL,
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    os_summary TEXT NOT NULL DEFAULT '待连接探测',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS host_keys (
                    host_id TEXT PRIMARY KEY,
                    algorithm TEXT NOT NULL,
                    fingerprint_sha256 TEXT NOT NULL,
                    trusted_at TEXT NOT NULL
                );

                INSERT OR IGNORE INTO schema_migrations (version, applied_at)
                VALUES (1, @appliedAt);
                INSERT OR IGNORE INTO schema_migrations (version, applied_at)
                VALUES (2, @appliedAt);
                """;

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = migrationSql;
            cmd.Parameters.AddWithValue("@appliedAt", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<IReadOnlyList<HostProfile>> ListHostsAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, address, port, username, auth_type, credential_ref,
                   private_key_path, environment, group_name, is_favorite, os_summary, created_at
            FROM hosts
            ORDER BY is_favorite DESC, created_at DESC;
            """;

        var hosts = new List<HostProfile>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = Guid.Parse(reader.GetString(0));
            var name = reader.GetString(1);
            var address = reader.GetString(2);
            var port = reader.GetInt32(3);
            var username = reader.GetString(4);
            var authType = Enum.TryParse<AuthType>(reader.GetString(5), out var parsedAuth)
                ? parsedAuth
                : AuthType.Password;
            var credentialRef = reader.IsDBNull(6) ? null : reader.GetString(6);
            var privateKeyPath = reader.IsDBNull(7) ? null : reader.GetString(7);
            var environment = Enum.TryParse<ServerEnvironment>(reader.GetString(8), out var parsedEnv)
                ? parsedEnv
                : ServerEnvironment.Development;
            var groupName = reader.GetString(9);
            var isFavorite = reader.GetInt32(10) != 0;
            var osSummary = reader.GetString(11);
            var createdAt = DateTimeOffset.TryParse(reader.GetString(12), out var parsedTime)
                ? parsedTime
                : (DateTimeOffset?)null;

            hosts.Add(new HostProfile(
                id,
                name,
                address,
                port,
                username,
                environment,
                groupName,
                osSummary,
                isFavorite,
                authType,
                credentialRef,
                privateKeyPath,
                createdAt));
        }

        return hosts;
    }

    public async Task SaveHostAsync(HostProfile host, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow.ToString("O");
        var created = (host.CreatedAt ?? DateTimeOffset.UtcNow).ToString("O");

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO hosts (
                id, name, address, port, username, auth_type, credential_ref,
                private_key_path, environment, group_name, is_favorite, os_summary, created_at, updated_at
            ) VALUES (
                @id, @name, @address, @port, @username, @authType, @credentialRef,
                @privateKeyPath, @environment, @groupName, @isFavorite, @osSummary, @createdAt, @updatedAt
            )
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                address = excluded.address,
                port = excluded.port,
                username = excluded.username,
                auth_type = excluded.auth_type,
                credential_ref = excluded.credential_ref,
                private_key_path = excluded.private_key_path,
                environment = excluded.environment,
                group_name = excluded.group_name,
                is_favorite = excluded.is_favorite,
                os_summary = excluded.os_summary,
                updated_at = excluded.updated_at;
            """;

        cmd.Parameters.AddWithValue("@id", host.HostId.ToString("D"));
        cmd.Parameters.AddWithValue("@name", host.Name);
        cmd.Parameters.AddWithValue("@address", host.Address);
        cmd.Parameters.AddWithValue("@port", host.Port);
        cmd.Parameters.AddWithValue("@username", host.Username);
        cmd.Parameters.AddWithValue("@authType", host.AuthType.ToString());
        cmd.Parameters.AddWithValue("@credentialRef", (object?)host.CredentialRef ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@privateKeyPath", (object?)host.PrivateKeyPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@environment", host.Environment.ToString());
        cmd.Parameters.AddWithValue("@groupName", host.GroupName);
        cmd.Parameters.AddWithValue("@isFavorite", host.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("@osSummary", host.OsSummary);
        cmd.Parameters.AddWithValue("@createdAt", created);
        cmd.Parameters.AddWithValue("@updatedAt", now);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteHostAsync(Guid hostId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM hosts WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", hostId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<TrustedHostKey?> GetHostKeyAsync(Guid hostId, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT host_id, algorithm, fingerprint_sha256, trusted_at
            FROM host_keys
            WHERE host_id = @hostId;
            """;
        cmd.Parameters.AddWithValue("@hostId", hostId.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new TrustedHostKey(
            HostId: Guid.Parse(reader.GetString(0)),
            Algorithm: reader.GetString(1),
            FingerprintSha256: reader.GetString(2),
            TrustedAt: DateTimeOffset.Parse(reader.GetString(3)));
    }

    public async Task SaveHostKeyAsync(TrustedHostKey hostKey, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO host_keys (host_id, algorithm, fingerprint_sha256, trusted_at)
            VALUES (@hostId, @algorithm, @fingerprint, @trustedAt)
            ON CONFLICT(host_id) DO UPDATE SET
                algorithm = excluded.algorithm,
                fingerprint_sha256 = excluded.fingerprint_sha256,
                trusted_at = excluded.trusted_at;
            """;
        cmd.Parameters.AddWithValue("@hostId", hostKey.HostId.ToString("D"));
        cmd.Parameters.AddWithValue("@algorithm", hostKey.Algorithm);
        cmd.Parameters.AddWithValue("@fingerprint", hostKey.FingerprintSha256);
        cmd.Parameters.AddWithValue("@trustedAt", hostKey.TrustedAt.ToString("O"));

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private SqliteConnection CreateConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        };
        return new SqliteConnection(builder.ToString());
    }
}
