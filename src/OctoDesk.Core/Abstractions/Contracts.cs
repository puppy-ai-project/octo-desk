using OctoDesk.Core.Models;

namespace OctoDesk.Core.Abstractions;

/// <summary>
/// 真实 SSH/SFTP 会话与远端操作服务（基于 SSH.NET，按 sessionId 严格隔离）。
/// </summary>
public interface ISshSessionManager
{
    Task<(long Length, DateTime ModifiedUtc)> StatRegularFileAsync(Guid sessionId, string path, CancellationToken token)
        => throw new NotSupportedException("当前后端不支持读取元数据。");

    Task<byte[]> ReadRangeAsync(Guid sessionId, string path, long offset, int count, CancellationToken token)
        => throw new NotSupportedException("当前后端不支持随机读取。");

    Task SaveTextAsync(Guid sessionId, string path, byte[] content, string? expectedHash, DateTime? expectedModifiedUtc, CancellationToken token)
        => throw new NotSupportedException("当前后端不支持安全保存。");

    Task<Stream> ReadRegularFileAsync(Guid sessionId, string path, long maximumBytes, CancellationToken token)
        => throw new NotSupportedException("当前后端不支持读取文件。");

    bool IsRealBackendAvailable { get; }

    Task<OperationResult<SessionConnectResult>> ConnectHostAsync(
        HostProfile host,
        string? runtimeSecret,
        bool trustPresentedHostKey,
        CancellationToken cancellationToken);

    Task<OperationResult<ConnectionTestResult>> TestConnectionAsync(
        CreateHostRequest request,
        CancellationToken cancellationToken);

    Task<OperationResult<RemoteDirectoryListing>> ListDirectoryAsync(
        Guid sessionId,
        string? path,
        CancellationToken cancellationToken);

    Task<IReadOnlySet<string>> ProbeUnreadableDirectoriesAsync(
        Guid sessionId,
        string directoryPath,
        IReadOnlyList<string> directoryNames,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

    Task<OperationResult<string>> RenameEntryAsync(
        Guid sessionId,
        string directoryPath,
        string oldName,
        string newName,
        bool isDirectory,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> CreateDirectoryAsync(
        Guid sessionId,
        string directoryPath,
        string folderName,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> CreateFileAsync(
        Guid sessionId,
        string directoryPath,
        string fileName,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> DeleteEntryAsync(
        Guid sessionId,
        string directoryPath,
        string entryName,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> CopyOrMoveSameSessionAsync(
        Guid sessionId,
        string sourceDirectory,
        string entryName,
        string destinationDirectory,
        string targetName,
        bool isMove,
        CancellationToken cancellationToken)
        => throw new NotSupportedException("当前后端不支持同机复制或移动。");

    Task<OperationResult<int>> TransferBetweenSessionsAsync(
        Guid sourceSessionId,
        Guid targetSessionId,
        Guid taskId,
        string sourceDirectory,
        string entryName,
        bool isDirectory,
        string destinationDirectory,
        string targetName,
        bool deleteSourceAfterVerified,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken)
        => throw new NotSupportedException("当前后端不支持跨服务器文件传输。");

    Task<OperationResult<string>> CompressPathAsync(
        Guid sessionId,
        Guid taskId,
        string workingDirectory,
        IReadOnlyList<string>? targetEntryNames,
        string archiveName,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> ExtractArchiveAsync(
        Guid sessionId,
        Guid taskId,
        string directoryPath,
        string archiveName,
        string destinationFolderName,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken);

    Task<OperationResult<SystemMetricsSnapshot>> SampleMetricsAsync(
        Guid sessionId,
        CancellationToken cancellationToken);

    /// <summary>
    /// 安全结束远端进程：先复核 PID 与启动时间防止 PID 复用误杀，默认发送 SIGTERM，forceKill=true 发送 SIGKILL。
    /// </summary>
    Task<OperationResult<string>> TerminateProcessAsync(
        Guid sessionId,
        int pid,
        string expectedStartTime,
        bool forceKill,
        CancellationToken cancellationToken);

    Task<OperationResult<IReadOnlyList<RemoteServiceEntry>>> ListServicesAsync(
        Guid sessionId,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> ExecuteServiceActionAsync(
        Guid sessionId,
        string unitName,
        string action,
        CancellationToken cancellationToken);

    Task<OperationResult<RemoteWorkspaceSettings>> LoadRemoteSettingsAsync(
        Guid sessionId,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> SaveRemoteSettingsAsync(
        Guid sessionId,
        RemoteWorkspaceSettings settings,
        CancellationToken cancellationToken);

    Task<OperationResult<string>> SaveRemoteWallpaperAsync(
        Guid sessionId,
        string localImagePath,
        CancellationToken cancellationToken)
        => throw new NotSupportedException("当前后端不支持上传远端桌面壁纸。");

    Task DeleteRemoteWallpaperAsync(
        Guid sessionId,
        string? remotePath,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    Task<OperationResult<int>> UploadLocalPathAsync(
        Guid sessionId,
        Guid taskId,
        string localPath,
        string remoteDestinationDirectory,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken);

    Task<OperationResult<int>> DownloadRemotePathAsync(
        Guid sessionId,
        Guid taskId,
        string remoteSourcePath,
        bool isDirectory,
        string localDestinationDirectory,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken,
        string? preferredLocalName = null);

    Task<bool> CheckSessionAliveAsync(Guid sessionId, CancellationToken cancellationToken);

    Task DisconnectAsync(Guid sessionId, CancellationToken cancellationToken);
}

/// <summary>
/// 本地服务器配置与主机指纹持久化仓储（基于 SQLite，仅保存配置、凭据引用与受信任指纹）。
/// </summary>
public interface IHostRepository
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HostProfile>> ListHostsAsync(CancellationToken cancellationToken);

    Task SaveHostAsync(HostProfile host, CancellationToken cancellationToken);

    Task DeleteHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<TrustedHostKey?> GetHostKeyAsync(Guid hostId, CancellationToken cancellationToken);

    Task SaveHostKeyAsync(TrustedHostKey hostKey, CancellationToken cancellationToken);
}

/// <summary>
/// 系统凭据库抽象（macOS Keychain / Windows Credential Manager）。不可用时必须报错，禁止降级明文。
/// </summary>
public interface ICredentialStore
{
    string ProviderName { get; }

    Task SaveSecretAsync(string credentialRef, string secret, CancellationToken cancellationToken);

    Task<string?> GetSecretAsync(string credentialRef, CancellationToken cancellationToken);

    Task DeleteSecretAsync(string credentialRef, CancellationToken cancellationToken);
}
