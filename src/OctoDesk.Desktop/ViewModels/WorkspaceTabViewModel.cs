using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.ViewModels;

/// <summary>
/// 单个真实服务器工作区 Tab 的视图模型，严格隔离会话身份、目录状态、监控与服务数据。
/// </summary>
public sealed partial class WorkspaceTabViewModel : ObservableObject
{
    private readonly List<string> _pathHistory = [];
    private int _historyIndex = -1;

    public WorkspaceTabViewModel(HostProfile host, Guid ownerWindowId)
    {
        WorkspaceId = Guid.NewGuid();
        OwnerWindowId = ownerWindowId;
        Host = host;
        OsSummary = host.OsSummary;
        Files = [];
        Services = [];
        Breadcrumbs = [];
        Uploads = [];
    }

    public Guid WorkspaceId { get; }
    public Guid OwnerWindowId { get; }
    public HostProfile Host { get; private set; }

    public void UpdateHost(HostProfile updated)
    {
        Host = updated;
        OnPropertyChanged(string.Empty);
    }

    public Guid SessionId { get; set; }
    public long Generation { get; set; }
    public string HomeDirectory { get; set; } = "/";

    public string Name => Host.Name;
    public string AddressDisplay => $"{Host.Username}@{Host.Address}:{Host.Port}";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivacyAddressDisplay))]
    [NotifyPropertyChangedFor(nameof(AddressVisibilityHint))]
    private bool _isAddressRevealed;

    public string PrivacyAddressDisplay => IsAddressRevealed ? AddressDisplay :
        $"{(string.IsNullOrEmpty(Host.Username) ? "*" : Host.Username[..1] + "**")}@**{(Host.Address.Length > 2 ? Host.Address[^2..] : "**")}:{Host.Port}";
    public string AddressVisibilityHint => IsAddressRevealed ? "隐藏连接信息" : "显示连接信息";

    [RelayCommand]
    private void ToggleAddressVisibility() => IsAddressRevealed = !IsAddressRevealed;
    public string HostPortDisplay => $"{Host.Address}:{Host.Port}";
    public string UsernameDisplay => Host.Username;
    public string GroupName => string.IsNullOrWhiteSpace(Host.GroupName) ? "默认分组" : Host.GroupName;
    public bool IsFavorite => Host.IsFavorite;
    public bool IsPrivateKeyAuth => Host.AuthType == AuthType.PrivateKey;
    public string AuthTypeDisplay => Host.AuthType == AuthType.PrivateKey ? "私钥认证" : "密码认证";
    public bool HasSavedCredential => !string.IsNullOrWhiteSpace(Host.CredentialRef);
    public ServerEnvironment Environment => Host.Environment;
    public bool IsProduction => Environment == ServerEnvironment.Production;
    public bool IsStaging => Environment == ServerEnvironment.Staging;
    public bool IsDatabase => Environment == ServerEnvironment.Database;
    public bool IsDevelopment => Environment == ServerEnvironment.Development;

    public string EnvironmentBadgeText => Environment switch
    {
        ServerEnvironment.Production => "生产",
        ServerEnvironment.Staging => "测试",
        ServerEnvironment.Database => "数据库",
        _ => "开发"
    };

    [ObservableProperty]
    private IReadOnlyList<RemoteFileEntry> _files;

    public ObservableCollection<RemoteServiceEntry> Services { get; }
    public ObservableCollection<PathBreadcrumbSegment> Breadcrumbs { get; }
    public ObservableCollection<UploadTransferItem> Uploads { get; }

    public bool HasUploads => Uploads.Count > 0;

    public void NotifyUploadsChanged() => OnPropertyChanged(nameof(HasUploads));

    [ObservableProperty]
    private string _osSummary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    [NotifyPropertyChangedFor(nameof(IsConnectingOrReconnecting))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    [NotifyPropertyChangedFor(nameof(ConnectButtonText))]
    [NotifyPropertyChangedFor(nameof(ConnectionStatusText))]
    [NotifyPropertyChangedFor(nameof(IsMetricsStale))]
    private ConnectionState _state = ConnectionState.Disconnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStatusText))]
    private int? _latencyMs;

    [ObservableProperty]
    private string _cpuSummary = "未知";

    [ObservableProperty]
    private string _memorySummary = "未知";

    [ObservableProperty]
    private string _diskSummary = "未知";

    [ObservableProperty]
    private SystemMetricsSnapshot? _metrics;

    [ObservableProperty]
    private string _currentPath = "/";

    [ObservableProperty]
    private string _currentDirectoryName = "/";

    [ObservableProperty]
    private string? _fileManagerMessage;

    [ObservableProperty]
    private string? _servicesMessage;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isFileGridView;

    [ObservableProperty]
    private bool _showHiddenFiles = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStatusText))]
    [NotifyPropertyChangedFor(nameof(IsConnectingOrReconnecting))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    [NotifyPropertyChangedFor(nameof(ConnectButtonText))]
    private bool _isAutoReconnecting;

    /// <summary>
    /// 标记是否为用户主动点击「断开」。仅在非用户主动断开时允许心跳触发 1 秒间隔自动重连。
    /// </summary>
    public bool IsUserDisconnected { get; set; }

    /// <summary>
    /// 运行期内存暂存凭据（绝不落盘、绝不记录日志），用于非用户断线时无感自动重连；主动断开时立即清空。
    /// </summary>
    internal string? RuntimeReconnectSecret { get; set; }

    public bool IsConnected => State == ConnectionState.Ready;
    public bool IsConnecting => State is ConnectionState.Connecting or ConnectionState.VerifyingHost or ConnectionState.Authenticating or ConnectionState.Probing;
    public bool IsConnectingOrReconnecting => IsConnecting || IsAutoReconnecting;
    public bool IsDisconnected => !IsConnected;
    public string PrimaryActionText => IsConnected ? "进入桌面" : IsConnectingOrReconnecting ? "连接中…" : "连接";
    public string ConnectButtonText => IsConnectingOrReconnecting ? "正在连接…" : "建立 SSH 连接";

    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _pathHistory.Count - 1;

    public string ConnectionStatusText => IsAutoReconnecting
        ? "连接断开，正在重连…"
        : State switch
        {
            ConnectionState.Ready => $"已连接 · {LatencyMs ?? 0}ms",
            ConnectionState.Connecting => "连接中…",
            ConnectionState.VerifyingHost => "校验主机指纹…",
            ConnectionState.Authenticating => "身份认证中…",
            ConnectionState.Probing => "探测系统能力…",
            _ => "未连接"
        };

    public void RecordPathVisit(string path, bool pushHistory = true)
    {
        var normalized = NormalizePath(path);
        CurrentPath = normalized;
        CurrentDirectoryName = normalized == "/"
            ? Host.Name
            : normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "/";

        if (pushHistory)
        {
            if (_historyIndex < _pathHistory.Count - 1)
            {
                _pathHistory.RemoveRange(_historyIndex + 1, _pathHistory.Count - _historyIndex - 1);
            }

            if (_pathHistory.Count == 0 || !string.Equals(_pathHistory[^1], normalized, StringComparison.Ordinal))
            {
                _pathHistory.Add(normalized);
                _historyIndex = _pathHistory.Count - 1;
            }
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        RebuildBreadcrumbs(normalized);
    }

    public string? TryMoveBack()
    {
        if (!CanGoBack) return null;
        _historyIndex--;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        return _pathHistory[_historyIndex];
    }

    public string? TryMoveForward()
    {
        if (!CanGoForward) return null;
        _historyIndex++;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        return _pathHistory[_historyIndex];
    }

    private const int MaxMetricsHistoryPoints = 60;
    private readonly List<double> _cpuHistoryBuffer = [];
    private readonly List<double> _memoryHistoryBuffer = [];
    private readonly List<double> _netRxHistoryBuffer = [];
    private readonly List<double> _netTxHistoryBuffer = [];
    private readonly List<double> _diskReadHistoryBuffer = [];
    private readonly List<double> _diskWriteHistoryBuffer = [];

    [ObservableProperty]
    private IReadOnlyList<double> _cpuHistory = [];

    [ObservableProperty]
    private IReadOnlyList<double> _memoryHistory = [];

    [ObservableProperty]
    private IReadOnlyList<double> _networkRxHistory = [];

    [ObservableProperty]
    private IReadOnlyList<double> _networkTxHistory = [];

    [ObservableProperty]
    private IReadOnlyList<double> _diskReadHistory = [];

    [ObservableProperty]
    private IReadOnlyList<double> _diskWriteHistory = [];

    [ObservableProperty]
    private string _networkRxSummary = "未知";

    [ObservableProperty]
    private string _networkTxSummary = "未知";

    [ObservableProperty]
    private string _diskReadSummary = "未知";

    [ObservableProperty]
    private string _diskWriteSummary = "未知";

    public bool IsMetricsStale => !IsConnected && Metrics is not null;

    public void ApplyMetrics(SystemMetricsSnapshot snapshot)
    {
        Metrics = snapshot;
        OsSummary = snapshot.OsPrettyName;
        CpuSummary = snapshot.CpuPercent.HasValue ? $"{snapshot.CpuPercent.Value:0.#}%" : "采样中";
        MemorySummary = snapshot.MemoryPercent.HasValue ? $"{snapshot.MemoryPercent.Value:0.#}%" : "未知";
        DiskSummary = snapshot.DiskRootPercent.HasValue ? $"{snapshot.DiskRootPercent.Value:0.#}%" : "未知";

        NetworkRxSummary = snapshot.NetworkRxBytesPerSec.HasValue ? FormatRate(snapshot.NetworkRxBytesPerSec.Value) : "未知";
        NetworkTxSummary = snapshot.NetworkTxBytesPerSec.HasValue ? FormatRate(snapshot.NetworkTxBytesPerSec.Value) : "未知";
        DiskReadSummary = snapshot.DiskReadBytesPerSec.HasValue ? FormatRate(snapshot.DiskReadBytesPerSec.Value) : "未知";
        DiskWriteSummary = snapshot.DiskWriteBytesPerSec.HasValue ? FormatRate(snapshot.DiskWriteBytesPerSec.Value) : "未知";

        if (snapshot.CpuPercent.HasValue)
        {
            AppendHistoryPoint(_cpuHistoryBuffer, snapshot.CpuPercent.Value);
            CpuHistory = _cpuHistoryBuffer.ToArray();
        }

        if (snapshot.MemoryPercent.HasValue)
        {
            AppendHistoryPoint(_memoryHistoryBuffer, snapshot.MemoryPercent.Value);
            MemoryHistory = _memoryHistoryBuffer.ToArray();
        }

        if (snapshot.NetworkRxBytesPerSec.HasValue && snapshot.NetworkTxBytesPerSec.HasValue)
        {
            AppendHistoryPoint(_netRxHistoryBuffer, snapshot.NetworkRxBytesPerSec.Value);
            AppendHistoryPoint(_netTxHistoryBuffer, snapshot.NetworkTxBytesPerSec.Value);
            NetworkRxHistory = _netRxHistoryBuffer.ToArray();
            NetworkTxHistory = _netTxHistoryBuffer.ToArray();
        }

        if (snapshot.DiskReadBytesPerSec.HasValue && snapshot.DiskWriteBytesPerSec.HasValue)
        {
            AppendHistoryPoint(_diskReadHistoryBuffer, snapshot.DiskReadBytesPerSec.Value);
            AppendHistoryPoint(_diskWriteHistoryBuffer, snapshot.DiskWriteBytesPerSec.Value);
            DiskReadHistory = _diskReadHistoryBuffer.ToArray();
            DiskWriteHistory = _diskWriteHistoryBuffer.ToArray();
        }

        OnPropertyChanged(nameof(IsMetricsStale));
    }

    private static void AppendHistoryPoint(List<double> buffer, double value)
    {
        buffer.Add(Math.Max(0, value));
        if (buffer.Count > MaxMetricsHistoryPoints)
        {
            buffer.RemoveAt(0);
        }
    }

    private static string FormatRate(double bytesPerSecond)
    {
        var clamped = Math.Max(0, bytesPerSecond);
        if (clamped >= 1_073_741_824) return $"{clamped / 1_073_741_824.0:F2} GB/s";
        if (clamped >= 1_048_576) return $"{clamped / 1_048_576.0:F1} MB/s";
        if (clamped >= 1024) return $"{clamped / 1024.0:F0} KB/s";
        return $"{clamped:F0} B/s";
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteWallpaper))]
    private string? _remoteWallpaperPath;

    [ObservableProperty]
    private Bitmap? _remoteWallpaperBitmap;

    public bool HasRemoteWallpaper => !string.IsNullOrWhiteSpace(RemoteWallpaperPath);

    /// <summary>
    /// 当前服务器虚拟桌面上各图标的自定义坐标（按图标 Key 索引，与具体 Host 绑定）。
    /// </summary>
    public Dictionary<string, DesktopIconPosition> DesktopIconPositions { get; } = new(StringComparer.Ordinal);

    internal bool HasLoadedLocalDesktopIconPositions { get; set; }

    public void ApplyRemoteSettings(RemoteWorkspaceSettings settings)
    {
        IsFileGridView = settings.IsGridView;
        ShowHiddenFiles = settings.ShowHiddenFiles;
        RemoteWallpaperPath = string.IsNullOrWhiteSpace(settings.WallpaperRemotePath)
            ? null
            : settings.WallpaperRemotePath.Trim();

        if (settings.DesktopIconPositions is { Count: > 0 })
        {
            foreach (var (key, pos) in settings.DesktopIconPositions)
            {
                if (!string.IsNullOrWhiteSpace(key) &&
                    pos is not null &&
                    !double.IsNaN(pos.Left) &&
                    !double.IsNaN(pos.Top) &&
                    !DesktopIconPositions.ContainsKey(key))
                {
                    DesktopIconPositions[key] = pos;
                }
            }
        }
    }

    public RemoteWorkspaceSettings ToRemoteSettings() => new(
        SchemaVersion: "1.0",
        FileManagerViewMode: IsFileGridView ? "grid" : "list",
        ShowHiddenFiles: ShowHiddenFiles,
        UpdatedAt: DateTimeOffset.UtcNow,
        WallpaperRemotePath: string.IsNullOrWhiteSpace(RemoteWallpaperPath) ? null : RemoteWallpaperPath.Trim(),
        DesktopIconPositions: DesktopIconPositions.Count > 0
            ? new Dictionary<string, DesktopIconPosition>(DesktopIconPositions, StringComparer.Ordinal)
            : null);

    private void RebuildBreadcrumbs(string normalizedPath)
    {
        Breadcrumbs.Clear();
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Breadcrumbs.Add(new PathBreadcrumbSegment(Host.Name, "/", IsHostRoot: true, IsCurrent: segments.Length == 0));

        var acc = string.Empty;
        for (var i = 0; i < segments.Length; i++)
        {
            acc += "/" + segments[i];
            Breadcrumbs.Add(new PathBreadcrumbSegment(
                segments[i],
                acc,
                IsHostRoot: false,
                IsCurrent: i == segments.Length - 1));
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var trimmed = path.Trim();
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }
}
