namespace OctoDesk.Core.Models;

/// <summary>
/// 服务器环境标识。生产环境在 UI 中必须使用文字徽章加颜色双重提示。
/// </summary>
public enum ServerEnvironment
{
    Production,
    Staging,
    Development,
    Database
}

/// <summary>
/// SSH 会话生命周期状态（对齐技术方案 v2.1 第 5 节）。
/// </summary>
public enum ConnectionState
{
    Disconnected,
    Connecting,
    VerifyingHost,
    Authenticating,
    Probing,
    Ready,
    Reconnecting,
    Closed
}

/// <summary>
/// 虚拟应用窗口类型。
/// </summary>
public enum VirtualWindowKind
{
    FileManager,
    Terminal,
    SystemMonitor,
    ServiceManager
}

/// <summary>
/// 命令操作执行结果状态（对齐技术方案 v2.1 第 6 节）。
/// </summary>
public enum OperationStatus
{
    Ok,
    Failed,
    Timeout,
    Cancelled,
    Unknown
}

/// <summary>
/// 语义化远程操作请求。
/// </summary>
public sealed record OperationRequest(
    Guid SessionId,
    string OperationId,
    IReadOnlyDictionary<string, object?> Parameters,
    Guid RequestId);

/// <summary>
/// 语义化远程操作结构化结果。
/// </summary>
public sealed record OperationResult<T>(
    Guid RequestId,
    OperationStatus Status,
    int? ExitCode,
    T? Data,
    string? Error,
    long DurationMs);

/// <summary>
/// SSH 认证方式。
/// </summary>
public enum AuthType
{
    Password,
    PrivateKey
}

/// <summary>
/// 逻辑主机配置摘要（不含明文密码或私钥口令，SQLite 仅保存 CredentialRef）。
/// </summary>
public sealed record HostProfile(
    Guid HostId,
    string Name,
    string Address,
    int Port,
    string Username,
    ServerEnvironment Environment,
    string GroupName,
    string OsSummary,
    bool IsFavorite,
    AuthType AuthType = AuthType.Password,
    string? CredentialRef = null,
    string? PrivateKeyPath = null,
    DateTimeOffset? CreatedAt = null);

/// <summary>
/// 新建/保存服务器表单输入模型。Secret 仅用于传入系统凭据库，绝不写入数据库或日志。
/// </summary>
public sealed record CreateHostRequest(
    string Name,
    string Address,
    int Port,
    string Username,
    AuthType AuthType,
    ServerEnvironment Environment,
    string GroupName,
    bool IsFavorite,
    string? PrivateKeyPath,
    string? Secret,
    bool SaveCredentialToKeychain);

/// <summary>
/// 服务器配置导出条目（强制不包含任何密码、口令或凭据引用值）。
/// </summary>
public sealed record ExportedHostEntry(
    string Name,
    string Address,
    int Port,
    string Username,
    string AuthType,
    string Environment,
    string GroupName,
    bool IsFavorite,
    string? PrivateKeyPath);

/// <summary>
/// 一键导出文档根结构。
/// </summary>
public sealed record HostExportDocument(
    string SchemaVersion,
    DateTimeOffset ExportedAt,
    bool CredentialsExcluded,
    IReadOnlyList<ExportedHostEntry> Hosts);

/// <summary>
/// 测试 SSH 连接结果（包含真实 SHA-256 主机指纹与耗时，绝不含敏感凭据）。
/// </summary>
public sealed record ConnectionTestResult(
    bool Succeeded,
    string Message,
    string? HostKeyAlgorithm,
    string? HostKeySha256Fingerprint,
    long DurationMs);

/// <summary>
/// 已信任主机密钥记录（保存在 SQLite host_keys 表）。
/// </summary>
public sealed record TrustedHostKey(
    Guid HostId,
    string Algorithm,
    string FingerprintSha256,
    DateTimeOffset TrustedAt);

/// <summary>
/// 真实连接结果（支持首次指纹确认与指纹变更阻断）。
/// </summary>
public sealed record SessionConnectResult(
    bool Connected,
    Guid SessionId,
    long Generation,
    int? LatencyMs,
    string? HomeDirectory,
    string? OsPrettyName,
    string? KernelRelease,
    bool RequiresHostKeyTrust,
    bool HostKeyMismatch,
    string? HostKeyAlgorithm,
    string? HostKeySha256Fingerprint,
    string? ExpectedFingerprintSha256,
    string? ErrorMessage);

/// <summary>
/// 真实远端目录列表结果。
/// </summary>
public sealed record RemoteDirectoryListing(
    string CurrentPath,
    IReadOnlyList<RemoteFileEntry> Entries);

/// <summary>
/// 真实系统资源快照（由 /proc 与 df 独立采样，缺失指标为 null 而非伪造 0）。
/// </summary>
public sealed record SystemMetricsSnapshot(
    string OsPrettyName,
    string KernelRelease,
    string UptimeDisplay,
    int CpuCores,
    double? CpuPercent,
    double? MemoryPercent,
    string MemoryDetail,
    double? DiskRootPercent,
    string DiskRootDetail,
    DateTimeOffset SampledAt);

/// <summary>
/// 底部路径栏面包屑节点。
/// </summary>
public sealed record PathBreadcrumbSegment(
    string Label,
    string FullPath,
    bool IsHostRoot,
    bool IsCurrent);

/// <summary>
/// 保存在远端服务器 ~/.octoDesk/setting.json 的每主机界面偏好配置（不含任何凭据或敏感信息）。
/// </summary>
public sealed record RemoteWorkspaceSettings(
    string SchemaVersion = "1.0",
    string FileManagerViewMode = "list",
    bool ShowHiddenFiles = true,
    DateTimeOffset? UpdatedAt = null)
{
    public bool IsGridView => string.Equals(FileManagerViewMode, "grid", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 服务器工作区权威模型（绑定明确会话身份与代次，禁止跨主机污染）。
/// </summary>
public sealed record WorkspaceModel(
    Guid WorkspaceId,
    Guid OwnerWindowId,
    HostProfile Host,
    Guid SessionId,
    long Generation,
    ConnectionState State,
    int? LatencyMs,
    string CpuSummary,
    string MemorySummary,
    string DiskSummary,
    bool IsDemoMode);

/// <summary>
/// 虚拟应用窗口布局与状态模型。
/// </summary>
public sealed record VirtualWindowModel(
    string WindowKey,
    VirtualWindowKind Kind,
    string Title,
    string Subtitle,
    double Left,
    double Top,
    double Width,
    double Height,
    int ZIndex,
    bool IsOpen,
    bool IsMinimized,
    bool IsMaximized,
    bool IsFocused);

/// <summary>
/// 文件条目演示/视图模型。
/// </summary>
public sealed record RemoteFileEntry(
    string Name,
    bool IsDirectory,
    string SizeDisplay,
    string ModifiedDisplay,
    string Permissions,
    string Owner)
{
    public bool IsArchive => !IsDirectory && (
        Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
        Name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
        Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
        Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase));

    public bool IsDocument => !IsDirectory && !IsArchive;
    public bool IsHidden => Name.StartsWith('.');
    public double ItemOpacity => IsHidden ? 0.56 : 1.0;
}

/// <summary>
/// Systemd 服务条目模型。
/// </summary>
public sealed record RemoteServiceEntry(
    string UnitName,
    string ActiveState,
    bool IsRunning,
    string AutoStartState,
    string Description,
    string MainPidDisplay,
    string MemoryDisplay);

/// <summary>
/// 跨服务器/本地上传传输任务模型（对齐技术方案 v2.1 第 14 节）。
/// </summary>
public sealed record TransferTaskItem(
    Guid TaskId,
    string SourceHostName,
    string DestinationHostName,
    string FileName,
    string DestinationPath,
    double ProgressPercent,
    string StatusText,
    string DetailText,
    bool IsCompleted);

/// <summary>
/// 实时上传进度回调快照（节流推送，严禁包含敏感信息）。
/// </summary>
public sealed record UploadProgressReport(
    Guid TaskId,
    string StateText,
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    int CompletedFiles,
    int TotalFiles,
    string? CurrentItemName,
    string? ResolvedItemName = null,
    string? ResolvedDestinationPath = null);
