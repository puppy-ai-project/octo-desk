using System.Text.Json;
using OctoDesk.Application.Services;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;
using OctoDesk.Infrastructure.Storage;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class HostManagementTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public HostManagementTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"octodesk-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "octodesk.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class InMemoryCredentialStore : ICredentialStore
    {
        public string ProviderName => "Test Keychain";
        public Dictionary<string, string> Secrets { get; } = [];

        public Task SaveSecretAsync(string credentialRef, string secret, CancellationToken cancellationToken)
        {
            Secrets[credentialRef] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> GetSecretAsync(string credentialRef, CancellationToken cancellationToken)
            => Task.FromResult(Secrets.TryGetValue(credentialRef, out var s) ? s : null);

        public Task DeleteSecretAsync(string credentialRef, CancellationToken cancellationToken)
        {
            Secrets.Remove(credentialRef);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task UpdateHost_WithBlankSecret_PreservesSavedCredential()
    {
        var creds = new InMemoryCredentialStore();
        var service = new HostManagementService(new SqliteHostRepository(_dbPath), creds);
        var request = new CreateHostRequest("server", "host.example", 22, "user", AuthType.Password,
            ServerEnvironment.Development, "group", false, null, "secret", true);
        var added = await service.AddHostAsync(request, CancellationToken.None);
        var updated = await service.UpdateHostAsync(added.Data!, request with { Address = "new.example", Secret = "", SaveCredentialToKeychain = false }, CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, updated.Status);
        Assert.Equal(added.Data!.CredentialRef, updated.Data!.CredentialRef);
        Assert.Equal("secret", await service.GetHostSecretAsync(updated.Data, CancellationToken.None));
    }

    [Fact]
    public async Task AddHostAndReload_ShouldPersistToSqliteAndIsolateSecretInCredentialStore()
    {
        var repo = new SqliteHostRepository(_dbPath);
        var creds = new InMemoryCredentialStore();
        var service = new HostManagementService(repo, creds);

        const string secretPassword = "SuperSecret!Password#2026";
        var result = await service.AddHostAsync(new CreateHostRequest(
            Name: "生产 API 节点",
            Address: "10.24.0.99",
            Port: 2222,
            Username: "deploy",
            AuthType: AuthType.Password,
            Environment: ServerEnvironment.Production,
            GroupName: "核心集群",
            IsFavorite: true,
            PrivateKeyPath: null,
            Secret: secretPassword,
            SaveCredentialToKeychain: true), CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, result.Status);
        Assert.NotNull(result.Data);
        Assert.NotNull(result.Data!.CredentialRef);
        Assert.Single(creds.Secrets);
        Assert.Equal(secretPassword, creds.Secrets[result.Data.CredentialRef!]);

        // 模拟应用重启：新建仓储实例从同一个 SQLite 文件重新加载
        var reloadedRepo = new SqliteHostRepository(_dbPath);
        var hosts = await reloadedRepo.ListHostsAsync(CancellationToken.None);
        Assert.Single(hosts);
        Assert.Equal("生产 API 节点", hosts[0].Name);
        Assert.Equal("10.24.0.99", hosts[0].Address);
        Assert.Equal(2222, hosts[0].Port);
        Assert.Equal(result.Data.CredentialRef, hosts[0].CredentialRef);

        // 确认 SQLite 原始文件中绝不包含明文密码
        var rawDbBytes = await File.ReadAllBytesAsync(_dbPath);
        var rawText = System.Text.Encoding.UTF8.GetString(rawDbBytes);
        Assert.DoesNotContain(secretPassword, rawText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportHostsAsync_ShouldWriteJsonWithoutCredentials()
    {
        var repo = new SqliteHostRepository(_dbPath);
        var creds = new InMemoryCredentialStore();
        var service = new HostManagementService(repo, creds);

        const string secretPassword = "NeverExportThisPassword999";
        await service.AddHostAsync(new CreateHostRequest(
            Name: "测试服务器",
            Address: "192.168.10.20",
            Port: 22,
            Username: "ubuntu",
            AuthType: AuthType.Password,
            Environment: ServerEnvironment.Staging,
            GroupName: "测试组",
            IsFavorite: false,
            PrivateKeyPath: null,
            Secret: secretPassword,
            SaveCredentialToKeychain: true), CancellationToken.None);

        var exportPath = Path.Combine(_tempDir, "exported-hosts.json");
        var exportResult = await service.ExportHostsAsync(exportPath, CancellationToken.None);

        Assert.Equal(OperationStatus.Ok, exportResult.Status);
        Assert.Equal(1, exportResult.Data.ExportedCount);
        Assert.True(File.Exists(exportPath));

        var json = await File.ReadAllTextAsync(exportPath);
        Assert.DoesNotContain(secretPassword, json, StringComparison.Ordinal);
        Assert.Contains("\"credentialsExcluded\": true", json, StringComparison.Ordinal);

        using var parsed = JsonDocument.Parse(json);
        Assert.True(parsed.RootElement.GetProperty("credentialsExcluded").GetBoolean());
        Assert.Equal(1, parsed.RootElement.GetProperty("hosts").GetArrayLength());
    }

    [Fact]
    public async Task AddHostAsync_ShouldRejectInvalidPort()
    {
        var service = new HostManagementService(new SqliteHostRepository(_dbPath), new InMemoryCredentialStore());
        var result = await service.AddHostAsync(new CreateHostRequest(
            Name: "非法端口主机",
            Address: "10.0.0.1",
            Port: 70000,
            Username: "root",
            AuthType: AuthType.Password,
            Environment: ServerEnvironment.Development,
            GroupName: "默认分组",
            IsFavorite: false,
            PrivateKeyPath: null,
            Secret: null,
            SaveCredentialToKeychain: false), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Contains("1 到 65535", result.Error);
    }
}
