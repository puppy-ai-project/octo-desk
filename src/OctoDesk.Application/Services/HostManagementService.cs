using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;

namespace OctoDesk.Application.Services;

/// <summary>
/// 服务器配置管理与一键导出应用服务。
/// 负责参数校验、系统凭据库分离保存、SQLite 持久化以及不含敏感凭据的 JSON 一键导出。
/// </summary>
public sealed class HostManagementService
{
    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IHostRepository _hostRepository;
    private readonly ICredentialStore _credentialStore;

    public HostManagementService(
        IHostRepository hostRepository,
        ICredentialStore credentialStore)
    {
        _hostRepository = hostRepository;
        _credentialStore = credentialStore;
    }

    public string CredentialProviderName => _credentialStore.ProviderName;

    public static string? ValidateHostRequest(CreateHostRequest request, bool requirePassword = true)
        => ValidateRequest(request, requirePassword);

    public Task<IReadOnlyList<HostProfile>> ListSavedHostsAsync(CancellationToken cancellationToken)
        => _hostRepository.ListHostsAsync(cancellationToken);

    public async Task<string?> GetHostSecretAsync(HostProfile host, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host.CredentialRef))
        {
            return null;
        }

        try
        {
            return await _credentialStore.GetSecretAsync(host.CredentialRef, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<OperationResult<HostProfile>> AddHostAsync(
        CreateHostRequest request,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var validationError = ValidateRequest(request);
        if (validationError is not null)
        {
            return new OperationResult<HostProfile>(
                requestId,
                OperationStatus.Failed,
                null,
                null,
                validationError,
                0);
        }

        var hostId = Guid.NewGuid();
        string? credentialRef = null;

        if (request.SaveCredentialToKeychain && !string.IsNullOrEmpty(request.Secret))
        {
            credentialRef = $"host:{hostId:D}";
            try
            {
                await _credentialStore.SaveSecretAsync(credentialRef, request.Secret, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new OperationResult<HostProfile>(
                    requestId,
                    OperationStatus.Failed,
                    null,
                    null,
                    $"凭据未能保存到 {_credentialStore.ProviderName}：{ex.Message}",
                    0);
            }
        }

        var groupName = string.IsNullOrWhiteSpace(request.GroupName)
            ? "默认分组"
            : request.GroupName.Trim();

        var profile = new HostProfile(
            HostId: hostId,
            Name: request.Name.Trim(),
            Address: request.Address.Trim(),
            Port: request.Port,
            Username: request.Username.Trim(),
            Environment: request.Environment,
            GroupName: groupName,
            OsSummary: "已保存 · 待连接探测",
            IsFavorite: request.IsFavorite,
            AuthType: request.AuthType,
            CredentialRef: credentialRef,
            PrivateKeyPath: request.AuthType == AuthType.PrivateKey ? request.PrivateKeyPath?.Trim() : null,
            CreatedAt: DateTimeOffset.UtcNow);

        try
        {
            await _hostRepository.SaveHostAsync(profile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (credentialRef is not null)
            {
                await _credentialStore.DeleteSecretAsync(credentialRef, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return new OperationResult<HostProfile>(
                requestId,
                OperationStatus.Failed,
                null,
                null,
                $"保存服务器到本地数据库失败：{ex.Message}",
                0);
        }

        return new OperationResult<HostProfile>(
            requestId,
            OperationStatus.Ok,
            0,
            profile,
            null,
            0);
    }

    public async Task DeleteHostAsync(HostProfile host, CancellationToken cancellationToken)
    {
        await _hostRepository.DeleteHostAsync(host.HostId, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(host.CredentialRef))
        {
            await _credentialStore.DeleteSecretAsync(host.CredentialRef, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<OperationResult<HostProfile>> UpdateHostAsync(HostProfile host, CreateHostRequest request, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var canKeepExistingPassword = host.AuthType == AuthType.Password && !string.IsNullOrWhiteSpace(host.CredentialRef);
        var error = ValidateRequest(request, requirePassword: !canKeepExistingPassword);
        if (error is not null) return new(id, OperationStatus.Failed, null, null, error, 0);
        string? newRef = null;
        try
        {
            if (request.SaveCredentialToKeychain && !string.IsNullOrEmpty(request.Secret))
            {
                newRef = $"host:{host.HostId:D}:{Guid.NewGuid():N}";
                await _credentialStore.SaveSecretAsync(newRef, request.Secret, cancellationToken).ConfigureAwait(false);
            }
            var sameAuth = host.AuthType == request.AuthType;
            var credentialRef = newRef ?? (sameAuth ? host.CredentialRef : null);
            var updated = host with { Name = request.Name.Trim(), Address = request.Address.Trim(), Port = request.Port,
                Username = request.Username.Trim(), Environment = request.Environment,
                GroupName = string.IsNullOrWhiteSpace(request.GroupName) ? "默认分组" : request.GroupName.Trim(),
                IsFavorite = request.IsFavorite, AuthType = request.AuthType, CredentialRef = credentialRef,
                PrivateKeyPath = request.AuthType == AuthType.PrivateKey ? request.PrivateKeyPath?.Trim() : null };
            await _hostRepository.SaveHostAsync(updated, cancellationToken).ConfigureAwait(false);
            if (host.CredentialRef is not null && host.CredentialRef != credentialRef)
                await _credentialStore.DeleteSecretAsync(host.CredentialRef, cancellationToken).ConfigureAwait(false);
            return new(id, OperationStatus.Ok, 0, updated, null, 0);
        }
        catch (Exception ex)
        {
            return new(id, OperationStatus.Failed, null, null, $"更新服务器失败：{ex.Message}", 0);
        }
    }

    /// <summary>
    /// 为已保存但尚未绑定凭据引用的主机补存密码/口令至系统凭据库，并更新本地 SQLite 的 credential_ref。
    /// </summary>
    public async Task<OperationResult<HostProfile>> SaveHostCredentialAsync(
        HostProfile host,
        string secret,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        if (string.IsNullOrEmpty(secret))
        {
            return new OperationResult<HostProfile>(requestId, OperationStatus.Failed, null, null, "密码为空，未保存。", 0);
        }

        var credentialRef = string.IsNullOrWhiteSpace(host.CredentialRef)
            ? $"host:{host.HostId:D}"
            : host.CredentialRef;

        try
        {
            await _credentialStore.SaveSecretAsync(credentialRef, secret, cancellationToken).ConfigureAwait(false);
            var updated = host with { CredentialRef = credentialRef };
            await _hostRepository.SaveHostAsync(updated, cancellationToken).ConfigureAwait(false);
            return new OperationResult<HostProfile>(requestId, OperationStatus.Ok, 0, updated, null, 0);
        }
        catch (Exception ex)
        {
            return new OperationResult<HostProfile>(
                requestId,
                OperationStatus.Failed,
                null,
                null,
                $"保存到 {_credentialStore.ProviderName} 失败：{ex.Message}",
                0);
        }
    }

    /// <summary>
    /// 快速切换服务器收藏状态并持久化到本地 SQLite。
    /// </summary>
    public async Task<OperationResult<HostProfile>> SetHostFavoriteAsync(
        HostProfile host,
        bool isFavorite,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        try
        {
            var updated = host with { IsFavorite = isFavorite };
            await _hostRepository.SaveHostAsync(updated, cancellationToken).ConfigureAwait(false);
            return new OperationResult<HostProfile>(requestId, OperationStatus.Ok, 0, updated, null, 0);
        }
        catch (Exception ex)
        {
            return new OperationResult<HostProfile>(
                requestId,
                OperationStatus.Failed,
                null,
                null,
                $"更新收藏状态失败：{ex.Message}",
                0);
        }
    }

    /// <summary>
    /// 从 JSON 导出文件批量导入服务器配置（自动按地址、端口与用户名去重，跳过已存在主机）。
    /// </summary>
    public async Task<OperationResult<(IReadOnlyList<HostProfile> ImportedHosts, int SkippedCount)>> ImportHostsAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new OperationResult<(IReadOnlyList<HostProfile>, int)>(
                requestId,
                OperationStatus.Failed,
                null,
                default,
                "未找到所选的服务器配置文件。",
                0);
        }

        HostExportDocument? doc;
        try
        {
            var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            doc = JsonSerializer.Deserialize<HostExportDocument>(json, ExportJsonOptions);
        }
        catch (Exception ex)
        {
            return new OperationResult<(IReadOnlyList<HostProfile>, int)>(
                requestId,
                OperationStatus.Failed,
                null,
                default,
                $"配置文件解析失败：{ex.Message}",
                0);
        }

        if (doc?.Hosts is null || doc.Hosts.Count == 0)
        {
            return new OperationResult<(IReadOnlyList<HostProfile>, int)>(
                requestId,
                OperationStatus.Failed,
                null,
                default,
                "文件中未包含任何可导入的服务器条目。",
                0);
        }

        var existingHosts = await _hostRepository.ListHostsAsync(cancellationToken).ConfigureAwait(false);
        var existingKeys = new HashSet<string>(
            existingHosts.Select(h => $"{h.Username.Trim()}@{h.Address.Trim()}:{h.Port}"),
            StringComparer.OrdinalIgnoreCase);

        var imported = new List<HostProfile>();
        var skipped = 0;

        foreach (var entry in doc.Hosts)
        {
            if (string.IsNullOrWhiteSpace(entry.Name) ||
                string.IsNullOrWhiteSpace(entry.Address) ||
                string.IsNullOrWhiteSpace(entry.Username) ||
                entry.Port is < 1 or > 65535)
            {
                skipped++;
                continue;
            }

            var dedupKey = $"{entry.Username.Trim()}@{entry.Address.Trim()}:{entry.Port}";
            if (!existingKeys.Add(dedupKey))
            {
                skipped++;
                continue;
            }

            var authType = Enum.TryParse<AuthType>(entry.AuthType, ignoreCase: true, out var parsedAuth)
                ? parsedAuth
                : AuthType.Password;
            var environment = Enum.TryParse<ServerEnvironment>(entry.Environment, ignoreCase: true, out var parsedEnv)
                ? parsedEnv
                : ServerEnvironment.Development;
            var groupName = string.IsNullOrWhiteSpace(entry.GroupName) ? "默认分组" : entry.GroupName.Trim();

            var profile = new HostProfile(
                HostId: Guid.NewGuid(),
                Name: entry.Name.Trim(),
                Address: entry.Address.Trim(),
                Port: entry.Port,
                Username: entry.Username.Trim(),
                Environment: environment,
                GroupName: groupName,
                OsSummary: "已导入 · 待连接探测",
                IsFavorite: entry.IsFavorite,
                AuthType: authType,
                CredentialRef: null,
                PrivateKeyPath: authType == AuthType.PrivateKey ? entry.PrivateKeyPath?.Trim() : null,
                CreatedAt: DateTimeOffset.UtcNow);

            await _hostRepository.SaveHostAsync(profile, cancellationToken).ConfigureAwait(false);
            imported.Add(profile);
        }

        return new OperationResult<(IReadOnlyList<HostProfile>, int)>(
            requestId,
            OperationStatus.Ok,
            0,
            (imported, skipped),
            null,
            0);
    }

    /// <summary>
    /// 一键导出本地已保存的服务器列表为 JSON（强制排除密码与私钥口令）。
    /// </summary>
    public async Task<OperationResult<(string FilePath, int ExportedCount)>> ExportHostsAsync(
        string? targetFilePath,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var hosts = await _hostRepository.ListHostsAsync(cancellationToken).ConfigureAwait(false);

        if (hosts.Count == 0)
        {
            return new OperationResult<(string, int)>(
                requestId,
                OperationStatus.Failed,
                null,
                default,
                "本地尚未保存任何服务器配置，请先添加服务器后再导出。",
                0);
        }

        var outputPath = string.IsNullOrWhiteSpace(targetFilePath)
            ? BuildDefaultExportPath()
            : targetFilePath;

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var exportedEntries = hosts
            .Select(h => new ExportedHostEntry(
                Name: h.Name,
                Address: h.Address,
                Port: h.Port,
                Username: h.Username,
                AuthType: h.AuthType.ToString(),
                Environment: h.Environment.ToString(),
                GroupName: h.GroupName,
                IsFavorite: h.IsFavorite,
                PrivateKeyPath: h.PrivateKeyPath))
            .ToArray();

        var doc = new HostExportDocument(
            SchemaVersion: "1.0",
            ExportedAt: DateTimeOffset.UtcNow,
            CredentialsExcluded: true,
            Hosts: exportedEntries);

        var json = JsonSerializer.Serialize(doc, ExportJsonOptions);
        await File.WriteAllTextAsync(outputPath, json, new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        return new OperationResult<(string, int)>(
            requestId,
            OperationStatus.Ok,
            0,
            (outputPath, exportedEntries.Length),
            null,
            0);
    }

    private static string BuildDefaultExportPath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloadsDir = Path.Combine(userProfile, "Downloads");
        var baseDir = Directory.Exists(downloadsDir) ? downloadsDir : userProfile;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(baseDir, $"octodesk-hosts-{stamp}.json");
    }

    private static string? ValidateRequest(CreateHostRequest request, bool requirePassword = true)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "请输入服务器名称。";
        }

        if (string.IsNullOrWhiteSpace(request.Address))
        {
            return "请输入主机地址或 IP。";
        }

        if (request.Port is < 1 or > 65535)
        {
            return "端口号必须在 1 到 65535 之间。";
        }

        if (string.IsNullOrWhiteSpace(request.Username))
        {
            return "请输入 SSH 用户名。";
        }

        if (request.AuthType == AuthType.Password && requirePassword && string.IsNullOrWhiteSpace(request.Secret))
        {
            return "密码认证模式下请输入登录密码。";
        }

        if (request.AuthType == AuthType.PrivateKey)
        {
            if (string.IsNullOrWhiteSpace(request.PrivateKeyPath))
            {
                return "私钥认证模式下请填写私钥文件路径。";
            }

            var expandedKeyPath = ExpandHomePath(request.PrivateKeyPath.Trim());
            if (!File.Exists(expandedKeyPath))
            {
                return $"私钥文件不存在，请检查路径：{request.PrivateKeyPath.Trim()}";
            }
        }

        return null;
    }

    private static string ExpandHomePath(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }

        return path;
    }
}
