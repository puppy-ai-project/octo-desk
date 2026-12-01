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
    ServiceManager,
    EditTasks,
    ServerPreferences,
    Application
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
/// 远端主机挂载点磁盘容量信息（由 df -P 采集）。
/// </summary>
public sealed record DiskMountInfo(
    string Device,
    string MountPoint,
    long UsedBytes,
    long TotalBytes,
    double UsagePercent,
    string DetailDisplay,
    long AvailableBytes = 0,
    string AvailableDisplay = "")
{
    public bool IsWarning => UsagePercent >= 80 && UsagePercent < 95;
    public bool IsCritical => UsagePercent >= 95;
    public string PercentDisplay => $"{UsagePercent:F0}%";
}

/// <summary>
/// 远端 Linux 进程信息（由 ps 结构化字段采集，不解析交互式 top 屏幕）。
/// </summary>
public sealed record RemoteProcessEntry(
    int Pid,
    string User,
    double CpuPercent,
    double MemoryPercent,
    long RssBytes,
    string ElapsedTime,
    string State,
    string StartTime,
    string Command)
{
    public string UniqueKey => $"{Pid}:{StartTime}";
    public string CpuDisplay => $"{CpuPercent:F1}%";
    public string MemoryDisplay => $"{MemoryPercent:F1}%";
    public string RssDisplay => RssBytes >= 1_073_741_824
        ? $"{RssBytes / 1_073_741_824.0:F2} GB"
        : RssBytes >= 1_048_576
            ? $"{RssBytes / 1_048_576.0:F1} MB"
            : RssBytes >= 1024
                ? $"{RssBytes / 1024.0:F0} KB"
                : $"{RssBytes} B";
    public string ShortName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Command)) return "unknown";
            var firstToken = Command.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Command;
            var slashIdx = firstToken.LastIndexOf('/');
            return slashIdx >= 0 && slashIdx < firstToken.Length - 1
                ? firstToken[(slashIdx + 1)..]
                : firstToken;
        }
    }
    public bool IsHighCpu => CpuPercent >= 50.0;
    public bool IsHighMemory => MemoryPercent >= 25.0;
}

/// <summary>
/// 真实系统资源快照（由 /proc、df 与 ps 独立采样，缺失指标为 null 而非伪造 0）。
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
    DateTimeOffset SampledAt,
    string LoadAverageDisplay = "未知",
    double? SwapPercent = null,
    string SwapDetail = "未知",
    string MemoryCacheDetail = "未知",
    double? NetworkRxBytesPerSec = null,
    double? NetworkTxBytesPerSec = null,
    double? DiskReadBytesPerSec = null,
    double? DiskWriteBytesPerSec = null,
    IReadOnlyList<DiskMountInfo>? DiskMounts = null,
    IReadOnlyList<RemoteProcessEntry>? Processes = null,
    double? DiskTotalPercent = null,
    string DiskTotalDetail = "未知",
    string DiskTotalAvailableDetail = "未知",
    string DiskTotalCapacityDisplay = "未知",
    string DiskTotalUsedDisplay = "未知")
{
    public string DiskTotalPercentDisplay => DiskTotalPercent.HasValue
        ? $"{DiskTotalPercent.Value:F1}%"
        : DiskRootPercent.HasValue
            ? $"{DiskRootPercent.Value:F1}%"
            : "未知";
}

/// <summary>
/// 底部路径栏面包屑节点。
/// </summary>
public sealed record PathBreadcrumbSegment(
    string Label,
    string FullPath,
    bool IsHostRoot,
    bool IsCurrent);

/// <summary>
/// 桌面图标在虚拟桌面中的坐标位置（DIP）。
/// </summary>
public sealed record DesktopIconPosition(double Left, double Top);

/// <summary>
/// 保存在远端服务器 ~/.octoDesk/setting.json 的每主机界面偏好配置（不含任何凭据或敏感信息）。
/// </summary>
public sealed record RemoteWorkspaceSettings(
    string SchemaVersion = "1.0",
    string FileManagerViewMode = "list",
    bool ShowHiddenFiles = true,
    DateTimeOffset? UpdatedAt = null,
    string? WallpaperRemotePath = null,
    Dictionary<string, DesktopIconPosition>? DesktopIconPositions = null)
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
/// 流行文件类型语义分类，用于统一图标库与语义配色映射。
/// </summary>
public enum RemoteFileKind
{
    Directory,
    Image,
    Code,
    Config,
    Archive,
    Pdf,
    Video,
    Audio,
    Database,
    Text,
    Document
}

/// <summary>
/// 文件条目视图模型。
/// </summary>
public sealed record RemoteFileEntry(
    string Name,
    bool IsDirectory,
    string SizeDisplay,
    string ModifiedDisplay,
    string Permissions,
    string Owner,
    bool IsSymbolicLink = false,
    bool IsHardLink = false,
    bool IsAccessDenied = false)
{
    public RemoteFileKind FileKind => ResolveFileKind(Name, IsDirectory);
    public bool IsLink => IsSymbolicLink || IsHardLink;

    public bool IsImage => FileKind == RemoteFileKind.Image;
    public bool IsCode => FileKind == RemoteFileKind.Code;
    public bool IsConfig => FileKind == RemoteFileKind.Config;
    public bool IsArchive => FileKind == RemoteFileKind.Archive;
    public bool IsPdf => FileKind == RemoteFileKind.Pdf;
    public bool IsVideo => FileKind == RemoteFileKind.Video;
    public bool IsAudio => FileKind == RemoteFileKind.Audio;
    public bool IsDatabase => FileKind == RemoteFileKind.Database;
    public bool IsText => FileKind == RemoteFileKind.Text;
    public bool IsDocument => FileKind == RemoteFileKind.Document;

    public bool IsHidden => Name.StartsWith('.');
    public double ItemOpacity => IsHidden ? 0.56 : 1.0;

    /// <summary>
    /// 网格视图下显示的短扩展名角标（如 PNG、PROTO、JSON、PDF；目录或无后缀文件为空）。
    /// </summary>
    public string ExtensionBadge => ResolveExtensionBadge(Name, IsDirectory);
    public bool HasExtensionBadge => !string.IsNullOrEmpty(ExtensionBadge);

    /// <summary>
    /// 对应 OctoDeskIcons.axaml 中的统一矢量图标资源键名。
    /// </summary>
    public string IconResourceKey => FileKind switch
    {
        RemoteFileKind.Directory => "IconFolderFill",
        RemoteFileKind.Image => "IconFileImage",
        RemoteFileKind.Code => "IconFileCode",
        RemoteFileKind.Config => "IconFileConfig",
        RemoteFileKind.Archive => "IconFileArchive",
        RemoteFileKind.Pdf => "IconFilePdf",
        RemoteFileKind.Video => "IconFileVideo",
        RemoteFileKind.Audio => "IconFileAudio",
        RemoteFileKind.Database => "IconFileDatabase",
        RemoteFileKind.Text => "IconFileText",
        _ => "IconFileDoc"
    };

    /// <summary>
    /// 对应 OctoDeskIcons.axaml 中的语义画刷资源键名。
    /// </summary>
    public string IconBrushKey => FileKind switch
    {
        RemoteFileKind.Directory => "FolderBlueBrush",
        RemoteFileKind.Image => "ImageIconBrush",
        RemoteFileKind.Code => "CodeIconBrush",
        RemoteFileKind.Config => "ConfigIconBrush",
        RemoteFileKind.Archive => "ArchiveIconBrush",
        RemoteFileKind.Pdf => "PdfIconBrush",
        RemoteFileKind.Video => "VideoIconBrush",
        RemoteFileKind.Audio => "AudioIconBrush",
        RemoteFileKind.Database => "DatabaseIconBrush",
        RemoteFileKind.Text => "TextIconBrush",
        _ => "DocIconBrush"
    };

    private static RemoteFileKind ResolveFileKind(string name, bool isDirectory)
    {
        if (isDirectory) return RemoteFileKind.Directory;
        if (string.IsNullOrWhiteSpace(name)) return RemoteFileKind.Document;

        var lower = name.ToLowerInvariant();

        // 常见无后缀命名文件
        if (lower is "dockerfile" or "makefile" or "cmakelists.txt" or "vagrantfile" or "procfile"
            or ".gitignore" or ".gitattributes" or ".dockerignore" or ".editorconfig" or ".env"
            or ".bashrc" or ".zshrc" or ".profile")
        {
            return RemoteFileKind.Config;
        }

        // 复合压缩包扩展名优先判断
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.bz2", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.xz", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.zst", StringComparison.Ordinal))
        {
            return RemoteFileKind.Archive;
        }

        var ext = Path.GetExtension(lower);
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp" or ".ico" or ".heif" or ".heic" or ".tiff" or ".avif"
                => RemoteFileKind.Image,

            ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" or ".py" or ".go" or ".rs"
                or ".java" or ".kt" or ".kts" or ".c" or ".cpp" or ".cc" or ".h" or ".hpp" or ".swift"
                or ".php" or ".rb" or ".sh" or ".bash" or ".zsh" or ".ps1" or ".bat" or ".cmd"
                or ".sql" or ".proto" or ".graphql" or ".html" or ".htm" or ".css" or ".scss" or ".less"
                or ".vue" or ".svelte" or ".axaml" or ".xaml" or ".csproj" or ".sln" or ".lua" or ".dart"
                => RemoteFileKind.Code,

            ".json" or ".jsonc" or ".yaml" or ".yml" or ".toml" or ".ini" or ".conf" or ".cfg"
                or ".xml" or ".plist" or ".properties" or ".env" or ".lock" or ".service" or ".socket" or ".timer"
                => RemoteFileKind.Config,

            ".zip" or ".tar" or ".gz" or ".tgz" or ".7z" or ".rar" or ".bz2" or ".xz" or ".zst"
                or ".dmg" or ".iso" or ".deb" or ".rpm" or ".apk" or ".jar" or ".war"
                => RemoteFileKind.Archive,

            ".pdf"
                => RemoteFileKind.Pdf,

            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".flv" or ".m4v" or ".wmv"
                => RemoteFileKind.Video,

            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma"
                => RemoteFileKind.Audio,

            ".db" or ".sqlite" or ".sqlite3" or ".mdb" or ".parquet" or ".duckdb"
                => RemoteFileKind.Database,

            ".md" or ".markdown" or ".txt" or ".log" or ".csv" or ".tsv" or ".rtf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx"
                => RemoteFileKind.Text,

            _ => RemoteFileKind.Document
        };
    }

    private static string ResolveExtensionBadge(string name, bool isDirectory)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(name)) return string.Empty;

        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal)) return "TGZ";
        if (lower.EndsWith(".tar.xz", StringComparison.Ordinal)) return "TXZ";

        var lastDot = name.LastIndexOf('.');
        if (lastDot <= 0 || lastDot >= name.Length - 1) return string.Empty;

        var ext = name[(lastDot + 1)..].ToUpperInvariant();
        return ext.Length <= 5 ? ext : ext[..5];
    }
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
