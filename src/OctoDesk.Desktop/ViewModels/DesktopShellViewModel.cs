using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OctoDesk.Application.Services;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;
using OctoDesk.Desktop.Services;
using OctoDesk.Desktop.Services.ExternalEditor;

namespace OctoDesk.Desktop.ViewModels;

public sealed record LocalFsItem(string Name, string FullPath, bool IsDirectory, string Subtitle);

/// <summary>
/// 主桌面外壳 ViewModel（纯真实数据模式：从本地 SQLite 加载服务器，所有目录/监控/服务均来自真实 SSH/SFTP 会话）。
/// </summary>
public sealed partial class DesktopShellViewModel : ObservableObject, IDisposable
{
    private readonly ISshSessionManager _sshSessionManager;
    private readonly HostManagementService _hostManagementService;
    private readonly AppUpdateService _appUpdateService;
    private readonly OpenTabsStore _openTabsStore;
    private readonly bool _ownsAppUpdateService;
    private readonly RemoteThumbnailService _thumbnailService;
    private readonly ExternalEditorService _externalEditorService;
    private readonly NativeTerminalLauncherService _terminalLauncher = new();
    private readonly ConcurrentDictionary<Guid, string> _sessionSecrets = new();
    private readonly Dictionary<Guid, ObservableCollection<VirtualWindowViewModel>> _windowsByWorkspace = [];
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _uploadCtsMap = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _heartbeatCtsMap = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _dirProbeCtsMap = new();
    private CancellationTokenSource? _testConnectionCts;
    private CancellationTokenSource? _metricsLoopCts;
    private int _topZIndex = 30;
    private string? _pendingActionUnit;
    private string? _pendingActionType;
    private WorkspaceTabViewModel? _pendingTerminateWorkspace;
    private RemoteProcessEntry? _pendingTerminateProcess;
    private bool _pendingTerminateForceKill;

    [ObservableProperty]
    private int _monitorRefreshIntervalSeconds = 3;

    [ObservableProperty]
    private bool _isMonitorPaused;

    [ObservableProperty]
    private string? _monitorActionFeedback;

    public DesktopShellViewModel(
        ISshSessionManager sshSessionManager,
        HostManagementService hostManagementService,
        OctoDesk.Applications.Runtime.BundledApplication? applications = null,
        AppUpdateService? appUpdateService = null,
        OpenTabsStore? openTabsStore = null)
    {
        _applications = applications;
        _editor = applications?.CreateSibling("text");
        _sshSessionManager = sshSessionManager;
        _hostManagementService = hostManagementService;
        _openTabsStore = openTabsStore ?? OpenTabsStore.CreateInMemory();
        if (appUpdateService is null)
        {
            _appUpdateService = new AppUpdateService();
            _ownsAppUpdateService = true;
        }
        else
        {
            _appUpdateService = appUpdateService;
            _ownsAppUpdateService = false;
        }
        _appUpdateService.StateChanged += OnAppUpdateStateChanged;
        ApplyUpdateState(_appUpdateService.CurrentState);
        _thumbnailService = new RemoteThumbnailService(sshSessionManager);
        _externalEditorService = new ExternalEditorService(sshSessionManager);
        _externalEditorService.SessionsChanged += () =>
        {
            OnPropertyChanged(nameof(HasExternalEditSessions));
            OnPropertyChanged(nameof(ActiveExternalEditCount));
            RefreshActiveWorkspaceEditSessions();
        };
        LoadLocalPreferences();
        SyncExternalEditorSettings();
        _externalEditorService.RestoreRecoverySessions();
        _ = RefreshGlobalWallpaperAsync();

        WindowId = Guid.NewGuid();
        Workspaces = [];
        SavedHosts = [];
        ActiveWindows = [];
        Transfers = [];
    }

    public Func<RemoteFileEntry, string, CancellationToken, Task<Bitmap?>> LoadThumbnailHandler => LoadThumbnailForActiveWorkspaceAsync;

    private Task<Bitmap?> LoadThumbnailForActiveWorkspaceAsync(
        RemoteFileEntry entry,
        string directoryPath,
        CancellationToken cancellationToken)
    {
        var tab = ActiveWorkspace;
        if (tab is null || !tab.IsConnected || tab.SessionId == Guid.Empty)
        {
            return Task.FromResult<Bitmap?>(null);
        }

        var normalizedDir = string.IsNullOrWhiteSpace(directoryPath) ? "/" : directoryPath.TrimEnd('/');
        var remotePath = normalizedDir.Length == 0 ? "/" + entry.Name : $"{normalizedDir}/{entry.Name}";
        return _thumbnailService.GetThumbnailAsync(tab.Host.HostId, tab.SessionId, remotePath, entry, cancellationToken);
    }

    public Guid WindowId { get; }
    public string CredentialProviderHint => $"将密码/口令安全保存到系统凭据库（{_hostManagementService.CredentialProviderName}），不在本地数据库存明文";

    public ObservableCollection<WorkspaceTabViewModel> Workspaces { get; }
    public ObservableCollection<WorkspaceTabViewModel> OpenWorkspaceTabs { get; } = [];
    public ObservableCollection<HostProfile> SavedHosts { get; }
    public ObservableCollection<ServerManagerNavItem> ServerManagerSystemNavItems { get; } = [];
    public ObservableCollection<ServerManagerNavItem> ServerManagerGroupNavItems { get; } = [];
    public ObservableCollection<WorkspaceTabViewModel> FilteredWorkspaces { get; } = [];
    public ObservableCollection<VirtualWindowViewModel> ActiveWindows { get; private set; }
    public ObservableCollection<UploadTransferItem> Transfers { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWorkspace))]
    private WorkspaceTabViewModel? _activeWorkspace;

    [ObservableProperty]
    private RemoteFileEntry? _selectedFile;

    [ObservableProperty]
    private RemoteServiceEntry? _selectedService;

    [ObservableProperty]
    private bool _isTaskCenterOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDesktopTransferOverlay))]
    private bool _isDesktopTransferDismissed;

    [ObservableProperty]
    private bool _isRemoteDragToHostActive;

    [ObservableProperty]
    private bool _isServerManagerOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerManagerSearchQuery))]
    private string _serverManagerSearchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerManagerCardView))]
    private bool _isServerManagerListView;

    partial void OnIsServerManagerListViewChanged(bool value)
    {
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentServerManagerSectionTitle))]
    private string _selectedServerManagerNavKey = "all";

    partial void OnServerManagerSearchQueryChanged(string value) => RefreshServerManagerView();

    public bool IsServerManagerCardView => !IsServerManagerListView;
    public bool HasServerManagerSearchQuery => !string.IsNullOrWhiteSpace(ServerManagerSearchQuery);
    public bool HasServerManagerGroups => ServerManagerGroupNavItems.Count > 0;
    public int ConnectedHostCount => Workspaces.Count(w => w.IsConnected);
    public int FavoriteHostCount => Workspaces.Count(w => w.IsFavorite);
    public int FilteredWorkspaceCount => FilteredWorkspaces.Count;
    public bool IsServerManagerFilterEmpty => !HasNoSavedHosts && FilteredWorkspaces.Count == 0;
    public string CurrentServerManagerSectionTitle => SelectedServerManagerNavKey switch
    {
        "all" => "全部服务器",
        "favorites" => "已收藏",
        "connected" => "在线服务器",
        var key when key.StartsWith("group:", StringComparison.Ordinal) => key["group:".Length..],
        _ => "全部服务器"
    };

    [ObservableProperty]
    private bool _isDarkTheme;

    // ===== 偏好设置（左菜单 + 右内容） =====
    [ObservableProperty]
    private bool _isPreferencesOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPreferencesGeneralTab))]
    [NotifyPropertyChangedFor(nameof(IsPreferencesThemeTab))]
    [NotifyPropertyChangedFor(nameof(IsPreferencesAboutTab))]
    private string _selectedPreferencesSection = "general";

    public bool IsPreferencesGeneralTab => SelectedPreferencesSection == "general";
    public bool IsPreferencesThemeTab => SelectedPreferencesSection == "theme";
    public bool IsPreferencesAboutTab => SelectedPreferencesSection == "about";

    [ObservableProperty]
    private bool _thumbnailEnabled = true;

    [ObservableProperty]
    private int _thumbnailMaxSizeMb = RemoteThumbnailService.DefaultMaxSourceFileMb;

    [ObservableProperty]
    private string _thumbnailMaxSizeMbText = RemoteThumbnailService.DefaultMaxSourceFileMb.ToString();

    [ObservableProperty]
    private string? _preferencesFeedback;

    [ObservableProperty]
    private string _importPreferencesPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomTerminal))]
    private string _preferredTerminalId = NativeTerminalLauncherService.SystemDefaultId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomTerminal))]
    private string _customTerminalPath = string.Empty;

    public bool HasCustomTerminal => !string.IsNullOrWhiteSpace(CustomTerminalPath);

    public string DefaultTerminalWatermark => OperatingSystem.IsMacOS()
        ? "系统默认（macOS 终端 / Terminal.app）"
        : OperatingSystem.IsWindows()
            ? "系统默认（Windows Terminal / PowerShell）"
            : "系统默认终端";

    public string ApplicationsShortcutLabel => OperatingSystem.IsMacOS() ? "应用程序" : "程序目录";

    partial void OnPreferredTerminalIdChanged(string value)
    {
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    partial void OnCustomTerminalPathChanged(string value)
    {
        if (_isLoadingPreferences) return;
        PreferredTerminalId = string.IsNullOrWhiteSpace(value)
            ? NativeTerminalLauncherService.SystemDefaultId
            : NativeTerminalLauncherService.CustomTerminalId;
        SaveLocalPreferences();
    }

    [RelayCommand]
    public void ResetDefaultTerminal()
    {
        CustomTerminalPath = string.Empty;
        PreferredTerminalId = NativeTerminalLauncherService.SystemDefaultId;
        PreferencesFeedback = "已恢复使用系统默认终端。";
    }

    // ===== 外部编辑器配置与远程编辑任务管理（v2.0 §4 / §10） =====
    public ObservableCollection<EditSessionItem> ExternalEditSessions => _externalEditorService.Sessions;
    public bool HasExternalEditSessions => _externalEditorService.Sessions.Count > 0;
    public int ActiveExternalEditCount => _externalEditorService.ActiveSessionCount;

    public ObservableCollection<EditSessionItem> ActiveWorkspaceEditSessions { get; } = [];
    public bool HasActiveWorkspaceEditSessions => ActiveWorkspaceEditSessions.Count > 0;
    public int ActiveWorkspaceEditSessionCount => ActiveWorkspaceEditSessions.Count;

    private EditSessionItem? _pendingClearEditSession;
    private Guid? _pendingClearAllEditSessionsServerId;

    partial void OnActiveWorkspaceChanged(WorkspaceTabViewModel? value)
    {
        RefreshActiveWorkspaceEditSessions();
        ServerPreferencesFeedback = null;
        NotifyEffectiveWallpaperChanged();
    }

    private void RefreshActiveWorkspaceEditSessions()
    {
        var serverId = ActiveWorkspace?.Host.HostId;
        var filtered = serverId.HasValue
            ? _externalEditorService.GetSessionsForServer(serverId.Value)
            : [];

        ActiveWorkspaceEditSessions.Clear();
        foreach (var session in filtered)
        {
            ActiveWorkspaceEditSessions.Add(session);
        }

        OnPropertyChanged(nameof(HasActiveWorkspaceEditSessions));
        OnPropertyChanged(nameof(ActiveWorkspaceEditSessionCount));
    }

    public IReadOnlyList<EditorDescriptor> AvailableExternalEditors { get; } = ExternalEditorRegistryAndLauncher.DiscoverEditors();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedExternalEditor))]
    [NotifyPropertyChangedFor(nameof(IsCustomExternalEditorSelected))]
    private string _externalEditorId = ExternalEditorRegistryAndLauncher.SystemDefaultId;

    [ObservableProperty]
    private string _customExternalEditorPath = string.Empty;

    [ObservableProperty]
    private bool _externalEditorAutoSync = true;

    [ObservableProperty]
    private int _externalEditorMaxSizeMb = 50;

    [ObservableProperty]
    private string _externalEditorMaxSizeMbText = "50";

    public bool IsCustomExternalEditorSelected =>
        string.Equals(ExternalEditorId, ExternalEditorRegistryAndLauncher.CustomEditorId, StringComparison.Ordinal);

    public EditorDescriptor SelectedExternalEditor
    {
        get => AvailableExternalEditors.FirstOrDefault(e => string.Equals(e.Id, ExternalEditorId, StringComparison.Ordinal))
               ?? AvailableExternalEditors[0];
        set
        {
            if (value is null || string.Equals(ExternalEditorId, value.Id, StringComparison.Ordinal)) return;
            ExternalEditorId = value.Id;
        }
    }

    partial void OnExternalEditorIdChanged(string value)
    {
        SyncExternalEditorSettings();
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    partial void OnCustomExternalEditorPathChanged(string value)
    {
        SyncExternalEditorSettings();
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    partial void OnExternalEditorAutoSyncChanged(bool value)
    {
        SyncExternalEditorSettings();
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    partial void OnExternalEditorMaxSizeMbChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 50);
        if (clamped != value) { ExternalEditorMaxSizeMb = clamped; return; }
        ExternalEditorMaxSizeMbText = clamped.ToString();
        SyncExternalEditorSettings();
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    [RelayCommand]
    public void ApplyExternalEditorMaxSize()
    {
        if (!int.TryParse(ExternalEditorMaxSizeMbText?.Trim(), out var mb) || mb < 1 || mb > 50)
        {
            PreferencesFeedback = "外部编辑文件上限需为 1～50 之间的整数（单位：MB）。";
            return;
        }

        ExternalEditorMaxSizeMb = mb;
        PreferencesFeedback = $"已保存：外部编辑最大文件上限为 {ExternalEditorMaxSizeMb} MB。";
    }

    public string ExternalEditorShortName
        => ExternalEditorRegistryAndLauncher.ResolveShortDisplayName(_externalEditorService.Settings, AvailableExternalEditors);

    private void SyncExternalEditorSettings()
    {
        _externalEditorService.Settings = new ExternalEditorSettings(
            ExternalEditorId,
            CustomExternalEditorPath,
            ExternalEditorAutoSync,
            ExternalEditorMaxSizeMb);
        OnPropertyChanged(nameof(ExternalEditorShortName));
    }

    [RelayCommand]
    public void ReopenExternalEdit(EditSessionItem? item)
    {
        if (item is null) return;
        try { _externalEditorService.ReopenInEditor(item); }
        catch (Exception ex) { ShowDialog("重新打开外部编辑器失败", ex.Message); }
    }

    [RelayCommand]
    public void RevealExternalEditLocalFile(EditSessionItem? item)
    {
        if (item is null) return;
        try { _externalEditorService.RevealLocalFile(item); }
        catch (Exception ex) { ShowDialog("打开本地目录失败", ex.Message); }
    }

    [RelayCommand]
    public async Task OpenExternalEditRemoteDirectoryAsync(EditSessionItem? item)
    {
        if (item is null) return;
        var tab = Workspaces.FirstOrDefault(w => w.Host.HostId == item.ServerId);
        if (tab is null || !tab.IsConnected)
        {
            ShowDialog("无法打开服务器目录", "该服务器尚未连接，请先连接服务器后再打开目录。");
            return;
        }

        if (ActiveWorkspace?.WorkspaceId != tab.WorkspaceId)
        {
            SelectWorkspace(tab);
        }

        var remotePath = item.RemotePath.TrimEnd('/');
        var lastSlash = remotePath.LastIndexOf('/');
        var parentDir = lastSlash <= 0 ? "/" : remotePath[..lastSlash];

        await NewFileManagerWindowAsync(parentDir);
        var fmWindow = GetActiveFileManagerWindow(tab);
        if (fmWindow is not null)
        {
            fmWindow.SelectedFile = fmWindow.Files.FirstOrDefault(f => string.Equals(f.Name, item.FileName, StringComparison.Ordinal));
        }
    }

    [RelayCommand]
    public async Task SyncExternalEditNowAsync(EditSessionItem? item)
    {
        if (item is null) return;
        try { await _externalEditorService.SyncNowAsync(item); }
        catch (Exception ex) { ShowDialog("立即同步失败", ex.Message); }
    }

    [RelayCommand]
    public void TogglePauseExternalEdit(EditSessionItem? item)
    {
        if (item is null) return;
        _externalEditorService.TogglePause(item);
    }

    [RelayCommand]
    public async Task ForceOverwriteExternalEditAsync(EditSessionItem? item)
    {
        if (item is null) return;
        try { await _externalEditorService.ForceOverwriteConflictAsync(item); }
        catch (Exception ex) { ShowDialog("强制覆盖失败", ex.Message); }
    }

    [RelayCommand]
    public async Task RedownloadExternalEditAsync(EditSessionItem? item)
    {
        if (item is null) return;
        try { await _externalEditorService.RedownloadRemoteAsync(item); }
        catch (Exception ex) { ShowDialog("重新下载远端版本失败", ex.Message); }
    }

    [RelayCommand]
    public void RequestClearExternalEditSession(EditSessionItem? item)
    {
        if (item is null) return;
        _pendingClearEditSession = item;
        _pendingClearAllEditSessionsServerId = null;
        _pendingActionUnit = null;
        _pendingActionType = null;
        _pendingDeleteWorkspace = null;
        _pendingDeleteWindow = null;
        _pendingDeleteDirectory = null;
        _pendingDeleteEntries = null;
        IsDialogInputConfirmMode = false;
        DialogConfirmInput = string.Empty;
        IsDialogConfirmMode = true;
        DialogConfirmButtonText = "确认清除";
        DialogTitle = "清除文件编辑任务";
        DialogMessage =
            $"确定要清除「{item.FileName}」的编辑任务吗？\n\n" +
            "清除后，在本地编辑的文件不会同步到服务器，同时会移除该任务并清除本地缓存。\n\n" +
            $"服务器路径：{item.RemotePath}\n" +
            $"宿主路径：{item.LocalPath}";
        IsDialogOpen = true;
    }

    [RelayCommand]
    public void RequestClearAllExternalEditSessions()
    {
        var tab = ActiveWorkspace;
        if (tab is null) return;
        var sessions = _externalEditorService.GetSessionsForServer(tab.Host.HostId);
        if (sessions.Count == 0) return;

        _pendingClearEditSession = null;
        _pendingClearAllEditSessionsServerId = tab.Host.HostId;
        _pendingActionUnit = null;
        _pendingActionType = null;
        _pendingDeleteWorkspace = null;
        _pendingDeleteWindow = null;
        _pendingDeleteDirectory = null;
        _pendingDeleteEntries = null;
        IsDialogInputConfirmMode = false;
        DialogConfirmInput = string.Empty;
        IsDialogConfirmMode = true;
        DialogConfirmButtonText = "确认清除全部";
        DialogTitle = "清除所有文件编辑任务";
        DialogMessage =
            $"确定要清除当前服务器（{tab.Name}）的全部 {sessions.Count} 个文件编辑任务吗？\n\n" +
            "清除后，这些在本地编辑的文件都不会再同步到服务器，同时会移除全部任务并清除对应本地缓存。";
        IsDialogOpen = true;
    }

    [RelayCommand]
    public void EndExternalEditSession(EditSessionItem? item)
    {
        if (item is null) return;
        _externalEditorService.EndSession(item);
    }

    private bool _isLoadingPreferences;

    partial void OnThumbnailEnabledChanged(bool value)
    {
        _thumbnailService.IsEnabled = value;
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    partial void OnThumbnailMaxSizeMbChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 100);
        if (clamped != value)
        {
            ThumbnailMaxSizeMb = clamped;
            return;
        }

        _thumbnailService.MaxSourceFileBytes = clamped * 1024L * 1024L;
        ThumbnailMaxSizeMbText = clamped.ToString();
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    [RelayCommand]
    public void TogglePreferences()
    {
        IsPreferencesOpen = !IsPreferencesOpen;
        PreferencesFeedback = null;
    }

    [RelayCommand]
    public void ClosePreferences()
    {
        IsPreferencesOpen = false;
        PreferencesFeedback = null;
    }

    [RelayCommand]
    public void SelectPreferencesSection(string? section)
    {
        if (string.IsNullOrWhiteSpace(section)) return;
        SelectedPreferencesSection = section;
        PreferencesFeedback = null;
        if (string.Equals(section, "about", StringComparison.OrdinalIgnoreCase))
        {
            _ = _appUpdateService.CheckForUpdatesAsync(force: false);
        }
    }

    // ==================== 应用内版本更新（参考 NovaLaunch，双平台 macOS + Windows） ====================
    public Action? RequestShutdownHandler { get; set; }
    public string AppVersionDisplay => $"v{_appUpdateService.CurrentVersion}";

    [ObservableProperty]
    private string _updateStatusText = "点击「检查更新」查看是否有可用的新版本。";

    [ObservableProperty]
    private string _updateDownloadProgressDetail = string.Empty;

    [ObservableProperty]
    private string _updateDownloadSpeedText = string.Empty;

    [ObservableProperty]
    private double _updateDownloadPercent;

    [ObservableProperty]
    private bool _isUpdateDownloadIndeterminate = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateSavedFile))]
    private string? _updateSavedFilePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateInstallFeedback))]
    private string? _updateInstallFeedback;

    [ObservableProperty]
    private string _updateDownloadDirectoryPath = AppUpdateService.ResolveDefaultUpdatesDirectory();

    partial void OnUpdateDownloadDirectoryPathChanged(string value)
    {
        var effective = string.IsNullOrWhiteSpace(value)
            ? AppUpdateService.ResolveDefaultUpdatesDirectory()
            : value.Trim();
        _appUpdateService.SetUpdatesDirectory(effective);
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateCheckButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateCheckButton))]
    private bool _isUpdateChecking;

    [ObservableProperty]
    private bool _isUpdateUpToDate;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateCheckButton))]
    private bool _isUpdateDownloading;

    [ObservableProperty]
    private bool _isUpdateDownloaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateCheckButton))]
    private bool _isUpdateInstalling;

    [ObservableProperty]
    private bool _isUpdateFailed;

    [ObservableProperty]
    private bool _canRetryUpdateDownload;

    [ObservableProperty]
    private bool _hasUpdateReleasePage;

    private string? _updateReleasePageUrl;
    private string? _updateTargetVersion;

    public string UpdateCheckButtonText => IsUpdateChecking ? "检查中…" : "检查更新";
    public bool ShowUpdateCheckButton => !IsUpdateDownloading && !IsUpdateInstalling;
    public bool HasUpdateSavedFile => !string.IsNullOrWhiteSpace(UpdateSavedFilePath);
    public bool HasUpdateInstallFeedback => !string.IsNullOrWhiteSpace(UpdateInstallFeedback);
    public bool ShowTitleBarUpdateBadge => IsUpdateAvailable || IsUpdateDownloading || IsUpdateDownloaded;
    public string TitleBarUpdateBadgeText => IsUpdateDownloaded
        ? $"重启更新 v{_updateTargetVersion}"
        : IsUpdateDownloading
            ? (IsUpdateDownloadIndeterminate ? "下载更新中…" : $"更新中 {(int)Math.Round(UpdateDownloadPercent)}%")
            : $"有更新 v{_updateTargetVersion}";

    private void OnAppUpdateStateChanged(AppUpdateStateSnapshot snapshot)
        => PostToUi(() => ApplyUpdateState(snapshot));

    private void ApplyUpdateState(AppUpdateStateSnapshot s)
    {
        _updateTargetVersion = s.TargetVersion;
        IsUpdateChecking = s.Status == AppUpdateStatus.Checking;
        IsUpdateUpToDate = s.Status == AppUpdateStatus.UpToDate;
        IsUpdateAvailable = s.Status == AppUpdateStatus.Available;
        IsUpdateDownloading = s.Status == AppUpdateStatus.Downloading;
        IsUpdateDownloaded = s.Status == AppUpdateStatus.Downloaded;
        IsUpdateInstalling = s.Status == AppUpdateStatus.Installing;
        IsUpdateFailed = s.Status == AppUpdateStatus.Failed;
        CanRetryUpdateDownload = s.Status == AppUpdateStatus.Failed && s.RetryUrl is not null && s.RetryVersion is not null;
        _updateReleasePageUrl = s.ReleasePageUrl?.AbsoluteUri;
        HasUpdateReleasePage = !string.IsNullOrWhiteSpace(_updateReleasePageUrl);
        UpdateSavedFilePath = s.DownloadedFilePath;

        if (s.Status is AppUpdateStatus.Checking or AppUpdateStatus.Downloading or AppUpdateStatus.Idle)
        {
            UpdateInstallFeedback = null;
        }

        switch (s.Status)
        {
            case AppUpdateStatus.Idle:
                UpdateStatusText = "点击「检查更新」查看是否有可用的新版本。";
                break;
            case AppUpdateStatus.Checking:
                UpdateStatusText = "正在检查更新…";
                break;
            case AppUpdateStatus.UpToDate:
                UpdateStatusText = $"当前已是最新版本（v{s.CurrentVersion}）";
                break;
            case AppUpdateStatus.NoRelease:
                UpdateStatusText = "暂无公开的正式版本。";
                break;
            case AppUpdateStatus.Available:
                UpdateStatusText = $"发现新版本 v{s.TargetVersion}，点击「下载新版」开始下载。";
                break;
            case AppUpdateStatus.Downloading:
                var progress = s.Progress ?? new AppUpdateDownloadProgress(0, -1, 0);
                if (progress.Fraction is { } frac)
                {
                    var pct = (int)Math.Round(frac * 100);
                    IsUpdateDownloadIndeterminate = false;
                    UpdateDownloadPercent = pct;
                    UpdateDownloadProgressDetail =
                        $"正在下载 v{s.TargetVersion} · {pct}%（{AppUpdateService.FormatByteCount(progress.BytesWritten)} / {AppUpdateService.FormatByteCount(progress.TotalBytes)}）";
                }
                else
                {
                    IsUpdateDownloadIndeterminate = true;
                    UpdateDownloadPercent = 0;
                    UpdateDownloadProgressDetail =
                        $"正在下载 v{s.TargetVersion} · 已下载 {AppUpdateService.FormatByteCount(progress.BytesWritten)}";
                }
                UpdateDownloadSpeedText = AppUpdateService.FormatSpeed(progress.BytesPerSecond);
                UpdateStatusText = UpdateDownloadProgressDetail;
                break;
            case AppUpdateStatus.Downloaded:
                UpdateStatusText = $"v{s.TargetVersion} 下载完成，点击「重启安装」自动解压并更新。";
                if (!string.IsNullOrWhiteSpace(s.StatusNote))
                {
                    UpdateInstallFeedback = s.StatusNote;
                }
                break;
            case AppUpdateStatus.Installing:
                UpdateStatusText = $"正在解压 v{s.TargetVersion} 并准备重启安装…";
                break;
            case AppUpdateStatus.Failed:
                UpdateStatusText = string.IsNullOrWhiteSpace(s.ErrorMessage) ? "更新操作失败，请稍后重试。" : s.ErrorMessage;
                break;
        }

        OnPropertyChanged(nameof(ShowTitleBarUpdateBadge));
        OnPropertyChanged(nameof(TitleBarUpdateBadgeText));
    }

    [RelayCommand]
    public void OpenPreferencesUpdateSection()
    {
        IsServerManagerOpen = false;
        IsTaskCenterOpen = false;
        IsPreferencesOpen = true;
        SelectedPreferencesSection = "about";
        PreferencesFeedback = null;
    }

    [RelayCommand]
    public async Task CheckForUpdatesAsync()
    {
        UpdateInstallFeedback = null;
        await _appUpdateService.CheckForUpdatesAsync(force: true);
    }

    [RelayCommand]
    public async Task DownloadUpdateAsync()
    {
        UpdateInstallFeedback = null;
        await _appUpdateService.DownloadUpdateAsync();
    }

    [RelayCommand]
    public void CancelUpdateDownload()
    {
        _appUpdateService.CancelDownload();
    }

    [RelayCommand]
    public async Task InstallAndRestartUpdateAsync()
    {
        UpdateInstallFeedback = null;
        var (shouldTerminate, message) = await _appUpdateService.InstallAndRestartAsync();
        if (!string.IsNullOrWhiteSpace(message))
        {
            UpdateInstallFeedback = message;
        }

        if (shouldTerminate)
        {
            RequestShutdownHandler?.Invoke();
        }
    }

    [RelayCommand]
    public void RevealDownloadedUpdate()
    {
        AppUpdateService.RevealDownloadedFile(UpdateSavedFilePath);
    }

    [RelayCommand]
    public void OpenUpdateReleasePage()
    {
        AppUpdateService.OpenUrlInBrowser(_updateReleasePageUrl);
    }

    [RelayCommand]
    public async Task BrowseUpdateDownloadDirectoryAsync()
    {
        if (PickHostDirectoryHandler is null) return;
        var currentDir = string.IsNullOrWhiteSpace(UpdateDownloadDirectoryPath)
            ? AppUpdateService.ResolveDefaultUpdatesDirectory()
            : UpdateDownloadDirectoryPath;
        var picked = await PickHostDirectoryHandler("选择更新包下载目录", currentDir);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            UpdateDownloadDirectoryPath = picked.Trim();
            UpdateInstallFeedback = $"已更新下载目录：{UpdateDownloadDirectoryPath}";
        }
    }

    [RelayCommand]
    public void ResetUpdateDownloadDirectory()
    {
        UpdateDownloadDirectoryPath = AppUpdateService.ResolveDefaultUpdatesDirectory();
        UpdateInstallFeedback = $"已恢复默认下载目录：{UpdateDownloadDirectoryPath}";
    }

    [RelayCommand]
    public void SetThumbnailMaxSizePreset(string? mbText)
    {
        if (int.TryParse(mbText, out var mb))
        {
            ThumbnailMaxSizeMb = Math.Clamp(mb, 1, 100);
            PreferencesFeedback = $"已设置缩略图加载上限为 {ThumbnailMaxSizeMb} MB，刷新目录或滚动即可生效。";
        }
    }

    [RelayCommand]
    public void ApplyThumbnailMaxSize()
    {
        if (!int.TryParse(ThumbnailMaxSizeMbText?.Trim(), out var mb) || mb < 1 || mb > 100)
        {
            PreferencesFeedback = "请输入 1 到 100 之间的整数（单位：MB）。";
            return;
        }

        ThumbnailMaxSizeMb = mb;
        PreferencesFeedback = $"已保存：单张图片缩略图加载上限为 {ThumbnailMaxSizeMb} MB。";
    }

    [RelayCommand]
    public void ClearThumbnailCache()
    {
        _thumbnailService.ClearCache();
        PreferencesFeedback = "已清空图片缩略图缓存。";
    }

    [RelayCommand]
    public void SetLightTheme()
    {
        if (!IsDarkTheme) return;
        ToggleTheme();
    }

    [RelayCommand]
    public void SetDarkTheme()
    {
        if (IsDarkTheme) return;
        ToggleTheme();
    }

    // ===== 应用内自定义本地文件/保存路径选择器（供偏好设置导出、导入与选择终端复用） =====
    private enum LocalFilePickerMode
    {
        ExportPreferences,
        ImportPreferences,
        SelectTerminal,
        SelectExternalEditor
    }

    private LocalFilePickerMode _localFilePickerMode = LocalFilePickerMode.ExportPreferences;

    [ObservableProperty]
    private bool _isLocalFilePickerOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocalFilePickerConfirmText))]
    private bool _isLocalFilePickerSaveMode = true;

    [ObservableProperty]
    private string _localFilePickerTitle = "选择保存位置";

    [ObservableProperty]
    private string _localFilePickerDirectory = string.Empty;

    [ObservableProperty]
    private string _localFilePickerFileName = string.Empty;

    [ObservableProperty]
    private string? _localFilePickerError;

    [ObservableProperty]
    private LocalFsItem? _selectedLocalFilePickerEntry;

    public ObservableCollection<LocalFsItem> LocalFilePickerEntries { get; } = new();

    public string LocalFilePickerConfirmText => _localFilePickerMode switch
    {
        LocalFilePickerMode.ExportPreferences => "保存到此处",
        LocalFilePickerMode.ImportPreferences => "选择并导入",
        LocalFilePickerMode.SelectTerminal => "选择此终端",
        LocalFilePickerMode.SelectExternalEditor => "选择此编辑器",
        _ => "确定"
    };

    partial void OnSelectedLocalFilePickerEntryChanged(LocalFsItem? value)
    {
        if (value is not null && !value.IsDirectory)
        {
            LocalFilePickerFileName = value.Name;
        }
    }

    [RelayCommand]
    public async Task ExportPreferencesAsync()
    {
        var defaultFileName = $"octodesk-preferences-{DateTime.Now:yyyyMMdd-HHmmss}.json";
        if (PickSaveJsonFileHandler is not null)
        {
            var picked = await PickSaveJsonFileHandler("导出偏好设置", defaultFileName, GetDefaultLocalPickerDirectory());
            if (string.IsNullOrWhiteSpace(picked)) return;
            var fullPath = picked.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? picked : picked + ".json";
            try
            {
                File.WriteAllText(fullPath, SerializePreferences());
                ImportPreferencesPath = fullPath;
                PreferencesFeedback = $"已导出偏好设置到：{fullPath}";
            }
            catch (Exception ex)
            {
                PreferencesFeedback = $"导出失败：{ex.Message}";
            }
            return;
        }

        _localFilePickerMode = LocalFilePickerMode.ExportPreferences;
        IsLocalFilePickerSaveMode = true;
        OnPropertyChanged(nameof(LocalFilePickerConfirmText));
        LocalFilePickerTitle = "导出偏好设置 — 选择保存位置";
        LocalFilePickerFileName = defaultFileName;
        LocalFilePickerError = null;
        NavigateLocalFilePicker(GetDefaultLocalPickerDirectory());
        IsLocalFilePickerOpen = true;
    }

    [RelayCommand]
    public async Task BrowseImportPreferencesFileAsync()
    {
        if (PickOpenJsonFileHandler is not null)
        {
            var picked = await PickOpenJsonFileHandler("选择偏好设置备份 (.json)", GetDefaultLocalPickerDirectory());
            if (!string.IsNullOrWhiteSpace(picked))
            {
                ImportPreferencesPath = picked.Trim();
                PreferencesFeedback = $"已选择配置文件：{ImportPreferencesPath}，点击「导入配置」即可应用。";
            }
            return;
        }

        _localFilePickerMode = LocalFilePickerMode.ImportPreferences;
        IsLocalFilePickerSaveMode = false;
        OnPropertyChanged(nameof(LocalFilePickerConfirmText));
        LocalFilePickerTitle = "导入偏好设置 — 选择 JSON 文件";
        LocalFilePickerFileName = string.Empty;
        LocalFilePickerError = null;
        NavigateLocalFilePicker(GetDefaultLocalPickerDirectory());
        IsLocalFilePickerOpen = true;
    }

    [ObservableProperty]
    private string _downloadDirectoryPath = GetDefaultDownloadDirectory();

    partial void OnDownloadDirectoryPathChanged(string value)
    {
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    public Func<string, Task<string?>>? PickHostApplicationHandler { get; set; }
    public Func<string, string?, Task<string?>>? PickHostDirectoryHandler { get; set; }
    public Func<string, string, string?, Task<string?>>? PickSaveJsonFileHandler { get; set; }
    public Func<string, string?, Task<string?>>? PickOpenJsonFileHandler { get; set; }
    public Func<string, Task<string?>>? PickImageFileHandler { get; set; }

    // ===== 桌面壁纸设置（全局默认跟随宿主机桌面；支持主窗口统一自定义；各服务器可在独立偏好设置中覆盖并保存到服务器） =====
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGlobalWallpaperHostMode))]
    [NotifyPropertyChangedFor(nameof(IsGlobalWallpaperCustomMode))]
    private string _globalWallpaperMode = HostWallpaperService.ModeHostDesktop;

    [ObservableProperty]
    private string _globalWallpaperCustomPath = string.Empty;

    [ObservableProperty]
    private Bitmap? _globalWallpaperBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerPreferencesDesktopSection))]
    [NotifyPropertyChangedFor(nameof(IsServerPreferencesFilesSection))]
    private int _selectedServerPreferencesSectionIndex;

    [ObservableProperty]
    private string? _serverPreferencesFeedback;

    public bool IsGlobalWallpaperHostMode => string.Equals(GlobalWallpaperMode, HostWallpaperService.ModeHostDesktop, StringComparison.OrdinalIgnoreCase);
    public bool IsGlobalWallpaperCustomMode => string.Equals(GlobalWallpaperMode, HostWallpaperService.ModeCustomImage, StringComparison.OrdinalIgnoreCase);

    public bool IsServerPreferencesDesktopSection => SelectedServerPreferencesSectionIndex == 0;
    public bool IsServerPreferencesFilesSection => SelectedServerPreferencesSectionIndex == 1;

    public Bitmap? EffectiveDesktopWallpaper => ActiveWorkspace?.RemoteWallpaperBitmap ?? GlobalWallpaperBitmap;
    public bool HasEffectiveDesktopWallpaper => EffectiveDesktopWallpaper is not null;

    private void NotifyEffectiveWallpaperChanged()
    {
        OnPropertyChanged(nameof(EffectiveDesktopWallpaper));
        OnPropertyChanged(nameof(HasEffectiveDesktopWallpaper));
    }

    [RelayCommand]
    public void SelectServerPreferencesSection(string? sectionIndex)
    {
        if (int.TryParse(sectionIndex, out var idx))
        {
            SelectedServerPreferencesSectionIndex = Math.Clamp(idx, 0, 1);
        }
    }

    [RelayCommand]
    public async Task SelectGlobalWallpaperHostAsync()
    {
        GlobalWallpaperMode = HostWallpaperService.ModeHostDesktop;
        if (!_isLoadingPreferences) SaveLocalPreferences();
        await RefreshGlobalWallpaperAsync();
        PreferencesFeedback = "已设置为跟随宿主机桌面壁纸。";
    }

    [RelayCommand]
    public async Task BrowseGlobalWallpaperImageAsync()
    {
        if (PickImageFileHandler is null) return;
        var picked = await PickImageFileHandler("选择统一桌面壁纸图片");
        if (string.IsNullOrWhiteSpace(picked)) return;

        GlobalWallpaperCustomPath = picked.Trim();
        GlobalWallpaperMode = HostWallpaperService.ModeCustomImage;
        if (!_isLoadingPreferences) SaveLocalPreferences();
        await RefreshGlobalWallpaperAsync();
        PreferencesFeedback = $"已设置全局桌面壁纸：{Path.GetFileName(GlobalWallpaperCustomPath)}";
    }

    public async Task RefreshGlobalWallpaperAsync()
    {
        Bitmap? loaded = null;
        try
        {
            if (IsGlobalWallpaperHostMode)
            {
                loaded = await HostWallpaperService.LoadHostDesktopWallpaperAsync().ConfigureAwait(false);
            }
            else if (IsGlobalWallpaperCustomMode && !string.IsNullOrWhiteSpace(GlobalWallpaperCustomPath))
            {
                loaded = await HostWallpaperService.LoadLocalImageAsync(GlobalWallpaperCustomPath).ConfigureAwait(false);
            }
        }
        catch
        {
            loaded = null;
        }

        PostToUi(() =>
        {
            GlobalWallpaperBitmap = loaded;
            NotifyEffectiveWallpaperChanged();
        });
    }

    [RelayCommand]
    public async Task UploadServerWallpaperAsync(CancellationToken cancellationToken)
    {
        var tab = ActiveWorkspace;
        if (tab is null || !tab.IsConnected || tab.SessionId == Guid.Empty)
        {
            ServerPreferencesFeedback = "服务器未连接，无法上传壁纸。";
            return;
        }

        if (PickImageFileHandler is null) return;
        var picked = await PickImageFileHandler($"选择 {tab.Name} 的专属桌面壁纸");
        if (string.IsNullOrWhiteSpace(picked)) return;

        ServerPreferencesFeedback = "正在上传壁纸到服务器…";
        var uploadResult = await _sshSessionManager.SaveRemoteWallpaperAsync(tab.SessionId, picked, cancellationToken);
        if (uploadResult.Status != OperationStatus.Ok || string.IsNullOrWhiteSpace(uploadResult.Data))
        {
            ServerPreferencesFeedback = uploadResult.Error ?? "上传壁纸失败。";
            return;
        }

        tab.RemoteWallpaperPath = uploadResult.Data;
        var saveResult = await _sshSessionManager.SaveRemoteSettingsAsync(tab.SessionId, tab.ToRemoteSettings(), cancellationToken);
        var bitmap = await HostWallpaperService.LoadLocalImageAsync(picked, cancellationToken);
        tab.RemoteWallpaperBitmap = bitmap;
        NotifyEffectiveWallpaperChanged();

        ServerPreferencesFeedback = saveResult.Status == OperationStatus.Ok
            ? $"壁纸已保存到服务器：{uploadResult.Data}"
            : $"壁纸已上传，但保存远端配置失败：{saveResult.Error}";
    }

    [RelayCommand]
    public async Task ResetServerWallpaperAsync(CancellationToken cancellationToken)
    {
        var tab = ActiveWorkspace;
        if (tab is null || !tab.IsConnected || tab.SessionId == Guid.Empty)
        {
            ServerPreferencesFeedback = "服务器未连接，无法重置壁纸。";
            return;
        }

        var oldPath = tab.RemoteWallpaperPath;
        await _sshSessionManager.DeleteRemoteWallpaperAsync(tab.SessionId, oldPath, cancellationToken);
        tab.RemoteWallpaperPath = null;
        tab.RemoteWallpaperBitmap = null;
        NotifyEffectiveWallpaperChanged();

        var saveResult = await _sshSessionManager.SaveRemoteSettingsAsync(tab.SessionId, tab.ToRemoteSettings(), cancellationToken);
        ServerPreferencesFeedback = saveResult.Status == OperationStatus.Ok
            ? "已恢复跟随全局桌面设置。"
            : $"已恢复默认，但更新远端配置失败：{saveResult.Error}";
    }

    public static string GetDefaultDownloadDirectory()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloadsDir = Path.Combine(userProfile, "Downloads");
        return Directory.Exists(downloadsDir) ? downloadsDir : userProfile;
    }

    public string ResolveEffectiveDownloadDirectory()
    {
        var configured = DownloadDirectoryPath?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                Directory.CreateDirectory(configured);
                return configured;
            }
            catch
            {
                // 若配置的目录不可创建，则回退默认下载目录
            }
        }

        return GetDefaultDownloadDirectory();
    }

    [RelayCommand]
    public async Task BrowseDownloadDirectoryAsync()
    {
        if (PickHostDirectoryHandler is null) return;
        var picked = await PickHostDirectoryHandler("选择下载存储路径", ResolveEffectiveDownloadDirectory());
        if (!string.IsNullOrWhiteSpace(picked))
        {
            DownloadDirectoryPath = picked.Trim();
            PreferencesFeedback = $"已设置下载存储路径：{DownloadDirectoryPath}";
        }
    }

    [RelayCommand]
    public void ResetDownloadDirectory()
    {
        DownloadDirectoryPath = GetDefaultDownloadDirectory();
        PreferencesFeedback = $"已恢复默认下载存储路径：{DownloadDirectoryPath}";
    }

    [RelayCommand]
    public async Task BrowseCustomTerminalAsync()
    {
        if (PickHostApplicationHandler is not null)
        {
            var title = OperatingSystem.IsMacOS()
                ? "选择宿主机终端应用 (.app 或可执行文件)"
                : "选择宿主机终端程序 (.exe)";
            var picked = await PickHostApplicationHandler(title);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                CustomTerminalPath = picked;
                PreferredTerminalId = NativeTerminalLauncherService.CustomTerminalId;
                PreferencesFeedback = $"已设置默认宿主机终端：{picked}";
            }
            return;
        }

        _localFilePickerMode = LocalFilePickerMode.SelectTerminal;
        IsLocalFilePickerSaveMode = false;
        OnPropertyChanged(nameof(LocalFilePickerConfirmText));
        LocalFilePickerTitle = OperatingSystem.IsMacOS()
            ? "选择宿主机终端应用 (.app 或可执行文件)"
            : "选择宿主机终端程序 (.exe)";
        LocalFilePickerFileName = string.Empty;
        LocalFilePickerError = null;
        NavigateLocalFilePicker("applications");
        IsLocalFilePickerOpen = true;
    }

    [RelayCommand]
    public async Task BrowseCustomExternalEditorAsync()
    {
        if (PickHostApplicationHandler is not null)
        {
            var title = OperatingSystem.IsMacOS()
                ? "选择宿主机文本编辑器 (.app 或可执行文件)"
                : "选择宿主机文本编辑器 (.exe)";
            var picked = await PickHostApplicationHandler(title);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                CustomExternalEditorPath = picked;
                ExternalEditorId = ExternalEditorRegistryAndLauncher.CustomEditorId;
                PreferencesFeedback = $"已设置外部编辑器：{picked}";
            }
            return;
        }

        _localFilePickerMode = LocalFilePickerMode.SelectExternalEditor;
        IsLocalFilePickerSaveMode = false;
        OnPropertyChanged(nameof(LocalFilePickerConfirmText));
        LocalFilePickerTitle = OperatingSystem.IsMacOS()
            ? "选择宿主机文本编辑器 (.app 或可执行文件)"
            : "选择宿主机文本编辑器 (.exe)";
        LocalFilePickerFileName = string.Empty;
        LocalFilePickerError = null;
        NavigateLocalFilePicker("applications");
        IsLocalFilePickerOpen = true;
    }

    [RelayCommand]
    public void CloseLocalFilePicker()
    {
        IsLocalFilePickerOpen = false;
        LocalFilePickerError = null;
    }

    [RelayCommand]
    public void NavigateLocalFilePicker(string? target)
    {
        LocalFilePickerError = null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string resolved = target switch
        {
            "applications" => OperatingSystem.IsMacOS()
                ? "/Applications"
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "home" => home,
            "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "downloads" => Path.Combine(home, "Downloads"),
            "up" => Directory.GetParent(LocalFilePickerDirectory)?.FullName ?? LocalFilePickerDirectory,
            _ when !string.IsNullOrWhiteSpace(target) => target.Trim(),
            _ => home
        };

        if (string.IsNullOrWhiteSpace(resolved) || !Directory.Exists(resolved))
        {
            resolved = Directory.Exists(home) ? home : Path.GetPathRoot(Environment.CurrentDirectory) ?? "/";
        }

        try
        {
            var dirInfo = new DirectoryInfo(resolved);
            var items = new List<LocalFsItem>();

            if (_localFilePickerMode is LocalFilePickerMode.SelectTerminal or LocalFilePickerMode.SelectExternalEditor)
            {
                foreach (var sub in dirInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (sub.Name.StartsWith('.')) continue;
                    // macOS 的 .app 包本质是目录，在终端选择模式下作为可直接选中的应用程序展示
                    if (OperatingSystem.IsMacOS() && sub.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(new LocalFsItem(sub.Name, sub.FullName, false, "应用程序"));
                    }
                    else
                    {
                        items.Add(new LocalFsItem(sub.Name, sub.FullName, true, "文件夹"));
                    }
                }

                var pattern = OperatingSystem.IsWindows() ? "*.exe" : "*";
                foreach (var file in dirInfo.EnumerateFiles(pattern).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (file.Name.StartsWith('.')) continue;
                    items.Add(new LocalFsItem(file.Name, file.FullName, false, "可执行文件"));
                }
            }
            else
            {
                foreach (var sub in dirInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (sub.Name.StartsWith('.')) continue;
                    items.Add(new LocalFsItem(sub.Name, sub.FullName, true, "文件夹"));
                }

                foreach (var file in dirInfo.EnumerateFiles("*.json").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (file.Name.StartsWith('.')) continue;
                    var sizeText = file.Length >= 1024 ? $"{file.Length / 1024.0:F1} KB" : $"{file.Length} B";
                    items.Add(new LocalFsItem(file.Name, file.FullName, false, sizeText));
                }
            }

            LocalFilePickerDirectory = dirInfo.FullName;
            LocalFilePickerEntries.Clear();
            foreach (var item in items) LocalFilePickerEntries.Add(item);
            SelectedLocalFilePickerEntry = null;
        }
        catch (Exception ex)
        {
            LocalFilePickerError = $"无法读取目录：{ex.Message}";
        }
    }

    public void ActivateLocalFilePickerEntry(LocalFsItem? item)
    {
        if (item is null) return;
        if (item.IsDirectory)
        {
            NavigateLocalFilePicker(item.FullPath);
            return;
        }

        LocalFilePickerFileName = item.Name;
        if (_localFilePickerMode != LocalFilePickerMode.ExportPreferences)
        {
            ConfirmLocalFilePicker();
        }
    }

    [RelayCommand]
    public void ConfirmLocalFilePicker()
    {
        LocalFilePickerError = null;
        var dir = LocalFilePickerDirectory?.Trim() ?? string.Empty;
        var fileName = LocalFilePickerFileName?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            LocalFilePickerError = "目标目录不存在，请重新选择。";
            return;
        }

        if (string.IsNullOrWhiteSpace(fileName))
        {
            LocalFilePickerError = _localFilePickerMode switch
            {
                LocalFilePickerMode.ExportPreferences => "请输入要保存的文件名。",
                LocalFilePickerMode.ImportPreferences => "请先选择一个 .json 配置文件。",
                LocalFilePickerMode.SelectTerminal => "请先选择一个终端应用或可执行文件。",
                _ => "请先选择目标。"
            };
            return;
        }

        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            LocalFilePickerError = "文件名包含非法字符，请修改后重试。";
            return;
        }

        if (_localFilePickerMode == LocalFilePickerMode.ExportPreferences &&
            !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".json";
        }

        var fullPath = Path.Combine(dir, fileName);

        if (_localFilePickerMode == LocalFilePickerMode.ExportPreferences)
        {
            try
            {
                File.WriteAllText(fullPath, SerializePreferences());
                ImportPreferencesPath = fullPath;
                PreferencesFeedback = $"已导出偏好设置到：{fullPath}";
                IsLocalFilePickerOpen = false;
            }
            catch (Exception ex)
            {
                LocalFilePickerError = $"保存失败：{ex.Message}";
            }
        }
        else if (_localFilePickerMode == LocalFilePickerMode.SelectTerminal)
        {
            var exists = File.Exists(fullPath) ||
                         (OperatingSystem.IsMacOS() && Directory.Exists(fullPath) && fullPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                LocalFilePickerError = "所选终端应用或可执行文件不存在，请重新选择。";
                return;
            }

            CustomTerminalPath = fullPath;
            PreferredTerminalId = NativeTerminalLauncherService.CustomTerminalId;
            PreferencesFeedback = $"已设置默认宿主机终端：{fullPath}";
            IsLocalFilePickerOpen = false;
        }
        else if (_localFilePickerMode == LocalFilePickerMode.SelectExternalEditor)
        {
            var exists = File.Exists(fullPath) ||
                         (OperatingSystem.IsMacOS() && Directory.Exists(fullPath) && fullPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                LocalFilePickerError = "所选外部编辑器应用或可执行文件不存在，请重新选择。";
                return;
            }

            CustomExternalEditorPath = fullPath;
            ExternalEditorId = ExternalEditorRegistryAndLauncher.CustomEditorId;
            PreferencesFeedback = $"已设置外部编辑器：{fullPath}";
            IsLocalFilePickerOpen = false;
        }
        else
        {
            if (!File.Exists(fullPath))
            {
                LocalFilePickerError = "所选文件不存在，请重新选择。";
                return;
            }

            ImportPreferencesPath = fullPath;
            IsLocalFilePickerOpen = false;
            ImportPreferences();
        }
    }

    private static string GetDefaultLocalPickerDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        return Directory.Exists(downloads) ? downloads : home;
    }

    [RelayCommand]
    public void ImportPreferences()
    {
        var rawPath = ImportPreferencesPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            PreferencesFeedback = "请先输入或粘贴要导入的 .json 偏好设置文件路径。";
            return;
        }

        // 支持 ~/ 简写及拖拽/复制时自带的引号
        rawPath = rawPath.Trim('"', '\'');
        if (rawPath.StartsWith("~/", StringComparison.Ordinal) || rawPath.StartsWith("~\\", StringComparison.Ordinal))
        {
            rawPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                rawPath[2..]);
        }

        if (!File.Exists(rawPath))
        {
            PreferencesFeedback = $"未找到配置文件：{rawPath}";
            return;
        }

        try
        {
            var json = File.ReadAllText(rawPath);
            var doc = System.Text.Json.JsonSerializer.Deserialize<LocalPreferencesDto>(
                json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (doc is null)
            {
                PreferencesFeedback = "配置文件内容为空或格式无效。";
                return;
            }

            ApplyPreferencesDto(doc, notifyTheme: true);
            SaveLocalPreferences();
            PreferencesFeedback = $"已导入偏好设置：{(IsDarkTheme ? "深色" : "浅色")}主题，缩略图{(ThumbnailEnabled ? $"已启用（上限 {ThumbnailMaxSizeMb} MB）" : "已关闭")}。";
        }
        catch (Exception ex)
        {
            PreferencesFeedback = $"导入偏好设置失败：{ex.Message}";
        }
    }

    private static string GetPreferencesFilePath()
    {
        var root = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "OctoDesk")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OctoDesk");
        return Path.Combine(root, "preferences.json");
    }

    private string SerializePreferences()
    {
        return System.Text.Json.JsonSerializer.Serialize(
            new LocalPreferencesDto(
                1,
                IsDarkTheme,
                ThumbnailEnabled,
                ThumbnailMaxSizeMb,
                PreferredTerminalId,
                CustomTerminalPath,
                ExternalEditorId,
                CustomExternalEditorPath,
                ExternalEditorAutoSync,
                ExternalEditorMaxSizeMb,
                DownloadDirectoryPath,
                GlobalWallpaperMode,
                GlobalWallpaperCustomPath,
                IsWorkspaceStatusBarVisible,
                MainWindowWidth,
                MainWindowHeight,
                IsServerManagerListView,
                UpdateDownloadDirectoryPath,
                _savedVirtualWindowSizes.Count > 0 ? new Dictionary<string, SavedWindowSizeDto>(_savedVirtualWindowSizes, StringComparer.Ordinal) : null,
                IsBorderlessMode),
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private void ApplyPreferencesDto(LocalPreferencesDto doc, bool notifyTheme)
    {
        _isLoadingPreferences = true;
        try
        {
            var clampedMb = doc.ThumbnailMaxSizeMb <= 0 ? 5 : Math.Clamp(doc.ThumbnailMaxSizeMb, 1, 100);
            ThumbnailEnabled = doc.ThumbnailEnabled;
            ThumbnailMaxSizeMb = clampedMb;
            ThumbnailMaxSizeMbText = clampedMb.ToString();
            _thumbnailService.IsEnabled = ThumbnailEnabled;
            _thumbnailService.MaxSourceFileBytes = clampedMb * 1024L * 1024L;

            PreferredTerminalId = string.IsNullOrWhiteSpace(doc.PreferredTerminalId)
                ? NativeTerminalLauncherService.SystemDefaultId
                : doc.PreferredTerminalId.Trim();
            CustomTerminalPath = doc.CustomTerminalPath?.Trim() ?? string.Empty;

            ExternalEditorId = string.IsNullOrWhiteSpace(doc.ExternalEditorId)
                ? ExternalEditorRegistryAndLauncher.SystemDefaultId
                : doc.ExternalEditorId.Trim();
            CustomExternalEditorPath = doc.CustomExternalEditorPath?.Trim() ?? string.Empty;
            ExternalEditorAutoSync = doc.ExternalEditorAutoSync;
            var editMaxMb = doc.ExternalEditorMaxSizeMb <= 0 ? 50 : Math.Clamp(doc.ExternalEditorMaxSizeMb, 1, 50);
            ExternalEditorMaxSizeMb = editMaxMb;
            ExternalEditorMaxSizeMbText = editMaxMb.ToString();
            SyncExternalEditorSettings();

            DownloadDirectoryPath = string.IsNullOrWhiteSpace(doc.DownloadDirectoryPath)
                ? GetDefaultDownloadDirectory()
                : doc.DownloadDirectoryPath.Trim();

            UpdateDownloadDirectoryPath = string.IsNullOrWhiteSpace(doc.UpdateDownloadDirectoryPath)
                ? AppUpdateService.ResolveDefaultUpdatesDirectory()
                : doc.UpdateDownloadDirectoryPath.Trim();
            _appUpdateService.SetUpdatesDirectory(UpdateDownloadDirectoryPath);

            GlobalWallpaperMode = string.Equals(doc.GlobalWallpaperMode?.Trim(), HostWallpaperService.ModeCustomImage, StringComparison.OrdinalIgnoreCase)
                ? HostWallpaperService.ModeCustomImage
                : HostWallpaperService.ModeHostDesktop;
            GlobalWallpaperCustomPath = doc.GlobalWallpaperCustomPath?.Trim() ?? string.Empty;
            IsWorkspaceStatusBarVisible = doc.IsWorkspaceStatusBarVisible;
            IsBorderlessMode = doc.IsBorderlessMode;
            MainWindowWidth = doc.MainWindowWidth;
            MainWindowHeight = doc.MainWindowHeight;
            IsServerManagerListView = doc.IsServerManagerListView;
            _savedVirtualWindowSizes.Clear();
            if (doc.VirtualWindowSizes is not null)
            {
                foreach (var (key, size) in doc.VirtualWindowSizes)
                {
                    if (!string.IsNullOrWhiteSpace(key) &&
                        double.IsFinite(size.Width) && double.IsFinite(size.Height) &&
                        size.Width >= VirtualWindowCoordinator.MinWindowWidth &&
                        size.Height >= VirtualWindowCoordinator.MinWindowHeight)
                    {
                        _savedVirtualWindowSizes[key] = size;
                    }
                }
            }
            if (notifyTheme)
            {
                _ = RefreshGlobalWallpaperAsync();
            }

            var themeChanged = IsDarkTheme != doc.IsDarkTheme;
            IsDarkTheme = doc.IsDarkTheme;
            if (notifyTheme && themeChanged)
            {
                ThemeChanged?.Invoke(IsDarkTheme);
            }
        }
        finally
        {
            _isLoadingPreferences = false;
        }
    }

    private void LoadLocalPreferences()
    {
        try
        {
            var path = GetPreferencesFilePath();
            if (!File.Exists(path)) return;

            var json = File.ReadAllText(path);
            var doc = System.Text.Json.JsonSerializer.Deserialize<LocalPreferencesDto>(
                json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (doc is null) return;

            ApplyPreferencesDto(doc, notifyTheme: false);
        }
        catch
        {
            // 配置损坏时静默回退默认值（浅色主题、5 MB）
        }
    }

    private void SaveLocalPreferences()
    {
        try
        {
            var path = GetPreferencesFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, SerializePreferences());
        }
        catch
        {
            // 写入失败不阻塞界面
        }
    }

    private sealed record SavedWindowSizeDto(double Width, double Height);

    private sealed record LocalPreferencesDto(
        int SchemaVersion = 1,
        bool IsDarkTheme = false,
        bool ThumbnailEnabled = true,
        int ThumbnailMaxSizeMb = 5,
        string? PreferredTerminalId = NativeTerminalLauncherService.SystemDefaultId,
        string? CustomTerminalPath = "",
        string? ExternalEditorId = ExternalEditorRegistryAndLauncher.SystemDefaultId,
        string? CustomExternalEditorPath = "",
        bool ExternalEditorAutoSync = true,
        int ExternalEditorMaxSizeMb = 50,
        string? DownloadDirectoryPath = "",
        string? GlobalWallpaperMode = HostWallpaperService.ModeHostDesktop,
        string? GlobalWallpaperCustomPath = "",
        bool IsWorkspaceStatusBarVisible = true,
        double MainWindowWidth = 1440,
        double MainWindowHeight = 900,
        bool IsServerManagerListView = false,
        string? UpdateDownloadDirectoryPath = "",
        Dictionary<string, SavedWindowSizeDto>? VirtualWindowSizes = null,
        bool IsBorderlessMode = false);

    private readonly Dictionary<string, SavedWindowSizeDto> _savedVirtualWindowSizes = new(StringComparer.Ordinal);

    public double MainWindowWidth { get; private set; } = 1440;
    public double MainWindowHeight { get; private set; } = 900;

    public void SaveMainWindowSize(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 900 || height < 600) return;
        MainWindowWidth = width;
        MainWindowHeight = height;
        SaveLocalPreferences();
    }

    /// <summary>
    /// 解析指定应用类别的虚拟窗口初始尺寸：优先恢复用户上次调整后的尺寸，否则使用默认尺寸，并按当前桌面视口安全约束。
    /// </summary>
    internal (double Width, double Height) ResolveVirtualWindowSize(string categoryKey, double defaultWidth, double defaultHeight)
    {
        var width = defaultWidth;
        var height = defaultHeight;
        if (!string.IsNullOrWhiteSpace(categoryKey) &&
            _savedVirtualWindowSizes.TryGetValue(categoryKey, out var saved))
        {
            width = saved.Width;
            height = saved.Height;
        }

        width = Math.Max(VirtualWindowCoordinator.MinWindowWidth, width);
        height = Math.Max(VirtualWindowCoordinator.MinWindowHeight, height);

        // 若桌面视口已有有效尺寸，限制窗口不超出可见工作区（留出顶部与 Dock 安全边距）
        if (_desktopViewportWidth > VirtualWindowCoordinator.MinWindowWidth + 40)
        {
            width = Math.Min(width, _desktopViewportWidth - 24);
        }

        if (_desktopViewportHeight > VirtualWindowCoordinator.MinWindowHeight + 90)
        {
            height = Math.Min(height, _desktopViewportHeight - 88);
        }

        return (Math.Round(width), Math.Round(height));
    }

    /// <summary>
    /// 持久化记录用户调整后的虚拟应用窗口大小，下次打开同类窗口或重启应用时自动恢复。
    /// </summary>
    public void SaveVirtualWindowSize(VirtualWindowViewModel? window)
    {
        if (window is null || window.IsMaximized || string.IsNullOrWhiteSpace(window.CategoryKey)) return;
        if (!double.IsFinite(window.Width) || !double.IsFinite(window.Height)) return;

        var width = Math.Round(Math.Max(VirtualWindowCoordinator.MinWindowWidth, window.Width));
        var height = Math.Round(Math.Max(VirtualWindowCoordinator.MinWindowHeight, window.Height));
        if (_savedVirtualWindowSizes.TryGetValue(window.CategoryKey, out var existing) &&
            Math.Abs(existing.Width - width) < 1 &&
            Math.Abs(existing.Height - height) < 1)
        {
            return;
        }

        _savedVirtualWindowSizes[window.CategoryKey] = new SavedWindowSizeDto(width, height);
        SaveLocalPreferences();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkspaceStatusBarToggleDescription))]
    private bool _isWorkspaceStatusBarVisible = true;

    public string WorkspaceStatusBarToggleDescription => IsWorkspaceStatusBarVisible ? "隐藏连接状态栏（当前显示）" : "显示连接状态栏（当前隐藏）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BorderlessModeToggleDescription))]
    private bool _isBorderlessMode;

    public string BorderlessModeToggleDescription => IsBorderlessMode
        ? "退出无边框模式（当前已开启）"
        : "开启无边框模式（隐藏窗口栏，鼠标移至顶部半透明浮现）";

    partial void OnIsBorderlessModeChanged(bool value)
    {
        if (!_isLoadingPreferences)
        {
            SaveLocalPreferences();
        }
    }

    [RelayCommand]
    public void ToggleBorderlessMode()
    {
        IsBorderlessMode = !IsBorderlessMode;
    }

    partial void OnIsWorkspaceStatusBarVisibleChanged(bool value)
    {
        if (!_isLoadingPreferences) SaveLocalPreferences();
    }

    [RelayCommand]
    private void ToggleWorkspaceStatusBar() => IsWorkspaceStatusBarVisible = !IsWorkspaceStatusBarVisible;

    // ===== 通用消息弹窗（DialogHost） =====
    [ObservableProperty]
    private bool _isDialogOpen;

    [ObservableProperty]
    private string _dialogTitle = string.Empty;

    [ObservableProperty]
    private string _dialogMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmDialogAction))]
    private bool _isDialogConfirmMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmDialogAction))]
    private bool _isDialogInputConfirmMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmDialogAction))]
    private string _dialogConfirmInput = string.Empty;

    [ObservableProperty]
    private string _dialogConfirmButtonText = "确认执行";

    public bool CanConfirmDialogAction =>
        !IsDialogInputConfirmMode || string.Equals(DialogConfirmInput.Trim(), "1", StringComparison.Ordinal);

    private WorkspaceTabViewModel? _pendingDeleteWorkspace;
    private VirtualWindowViewModel? _pendingDeleteWindow;
    private string? _pendingDeleteDirectory;
    private IReadOnlyList<RemoteFileEntry>? _pendingDeleteEntries;

    // ===== 应用内部文件剪贴板（不写入操作系统剪贴板，支持同机与跨服务器复制/剪切） =====
    private sealed record InternalFileClipboard(
        Guid SourceWorkspaceId,
        Guid SourceSessionId,
        string SourceHostName,
        string SourceDirectory,
        IReadOnlyList<RemoteFileEntry> Entries,
        bool IsCut);

    private InternalFileClipboard? _internalClipboard;

    [ObservableProperty]
    private bool _hasInternalClipboard;

    [ObservableProperty]
    private string _pasteMenuHeader = "粘贴";

    // ===== 首次主机指纹确认弹窗 =====
    [ObservableProperty]
    private bool _isHostKeyDialogOpen;

    [ObservableProperty]
    private string _pendingHostKeySummary = string.Empty;

    [ObservableProperty]
    private string _pendingHostKeyFingerprint = string.Empty;

    // ===== 按需运行期密码输入弹窗（未保存凭据时） =====
    [ObservableProperty]
    private bool _isPasswordPromptOpen;

    [ObservableProperty]
    private string _passwordPromptTitle = string.Empty;

    [ObservableProperty]
    private string _runtimePasswordInput = string.Empty;

    [ObservableProperty]
    private bool _saveRuntimePasswordToKeychain = true;

    // ===== 添加服务器自定义表单状态 =====
    [ObservableProperty]
    private bool _isAddHostDialogOpen;
    private HostProfile? _editingHost;
    private WorkspaceTabViewModel? _pendingDeleteHost;
    public string HostDialogTitle => _editingHost is null ? "添加服务器" : "修改服务器";
    public string HostSaveButtonText => _editingHost is null ? "保存并连接" : "保存修改";
    public string HostSecretWatermark => _editingHost is null ? "默认隐藏，绝不写入明文数据库或日志" : "留空保留已保存的凭据；输入新密码可替换";

    [ObservableProperty]
    private string _newHostName = string.Empty;

    [ObservableProperty]
    private string _newHostAddress = string.Empty;

    [ObservableProperty]
    private string _newHostPortText = "22";

    [ObservableProperty]
    private string _newHostUsername = "ubuntu";

    [ObservableProperty]
    private string _newHostGroupName = "默认分组";

    [ObservableProperty]
    private int _selectedEnvironmentIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPrivateKeyAuth))]
    [NotifyPropertyChangedFor(nameof(SecretFieldLabel))]
    private int _selectedAuthTypeIndex;

    [ObservableProperty]
    private string _newHostPrivateKeyPath = "~/.ssh/id_ed25519";

    [ObservableProperty]
    private string _newHostSecret = string.Empty;

    [ObservableProperty]
    private bool _newHostSaveCredential;

    [ObservableProperty]
    private bool _newHostIsFavorite;

    [ObservableProperty]
    private string? _addHostError;

    [ObservableProperty]
    private bool _isSavingHost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestConnectionButtonText))]
    private bool _isTestingConnection;

    [ObservableProperty]
    private bool _isTestConnectionSuccess;

    [ObservableProperty]
    private string? _testConnectionFeedback;

    [ObservableProperty]
    private string? _testConnectionFingerprint;

    public bool HasActiveWorkspace => ActiveWorkspace is not null;
    public string TestConnectionButtonText => IsTestingConnection ? "取消测试" : "测试连接";
    public bool IsPrivateKeyAuth => SelectedAuthTypeIndex == 1;
    public string SecretFieldLabel => IsPrivateKeyAuth ? "私钥口令（可选，默认隐藏）" : "登录密码（默认隐藏）";
    public int ActiveTransferCount => Transfers.Count(t => t.IsActive);
    public bool HasNoTransfers => Transfers.Count == 0;
    public bool ShowDesktopTransferOverlay => Transfers.Count > 0 && !IsDesktopTransferDismissed;
    public int SavedHostCount => SavedHosts.Count;
    public bool HasNoSavedHosts => SavedHosts.Count == 0;

    public event Action<bool>? ThemeChanged;

    /// <summary>
    /// 启动后异步从本地 SQLite 加载已保存的真实服务器；若为空则直接打开服务器管理页。
    /// </summary>
    public async Task LoadSavedHostsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var hosts = await _hostManagementService.ListSavedHostsAsync(cancellationToken);
            SavedHosts.Clear();
            foreach (var host in hosts)
            {
                SavedHosts.Add(host);
                EnsureWorkspaceForHost(host);
            }

            OnPropertyChanged(nameof(SavedHostCount));
            OnPropertyChanged(nameof(HasNoSavedHosts));
            RefreshServerManagerView();

            RestoreOpenWorkspaceTabs();
        }
        catch (Exception ex)
        {
            ShowDialog("读取本地服务器列表失败", ex.Message);
        }
    }

    private void RestoreOpenWorkspaceTabs()
    {
        OpenWorkspaceTabs.Clear();
        var workspaceByHostId = Workspaces.ToDictionary(w => w.Host.HostId);
        var snapshot = _openTabsStore.Load();

        if (snapshot is not null)
        {
            foreach (var hostId in snapshot.OpenHostIds)
            {
                if (workspaceByHostId.TryGetValue(hostId, out var tab))
                {
                    OpenWorkspaceTabs.Add(tab);
                }
            }

            // 用户显式关闭了全部 Tab（缓存为空数组）：保留空 Tab 栏并显示服务器管理页
            if (snapshot.OpenHostIds.Count == 0)
            {
                ActiveWorkspace = null;
                IsServerManagerOpen = true;
                return;
            }

            if (OpenWorkspaceTabs.Count > 0)
            {
                var target = snapshot.ActiveHostId.HasValue
                    ? OpenWorkspaceTabs.FirstOrDefault(t => t.Host.HostId == snapshot.ActiveHostId.Value) ?? OpenWorkspaceTabs[0]
                    : OpenWorkspaceTabs[0];
                SelectWorkspace(target);
                IsServerManagerOpen = false;
                return;
            }
        }

        // 首次启动无缓存（或旧缓存中的主机均已不存在）：默认打开首台服务器并写入独立缓存
        if (Workspaces.Count > 0)
        {
            SelectWorkspace(Workspaces[0]);
            IsServerManagerOpen = false;
        }
        else
        {
            ActiveWorkspace = null;
            IsServerManagerOpen = true;
            SaveOpenTabsState();
        }
    }

    private void SaveOpenTabsState()
    {
        _openTabsStore.Save(
            OpenWorkspaceTabs.Select(t => t.Host.HostId),
            ActiveWorkspace?.Host.HostId);
    }

    [RelayCommand]
    public void OpenAddHostDialog()
    {
        _editingHost = null;
        OnPropertyChanged(nameof(HostDialogTitle));
        OnPropertyChanged(nameof(HostSaveButtonText));
        OnPropertyChanged(nameof(HostSecretWatermark));
        AddHostError = null;
        NewHostName = string.Empty;
        NewHostAddress = string.Empty;
        NewHostPortText = "22";
        NewHostUsername = "ubuntu";
        NewHostGroupName = "默认分组";
        SelectedEnvironmentIndex = 0;
        SelectedAuthTypeIndex = 0;
        NewHostPrivateKeyPath = "~/.ssh/id_ed25519";
        NewHostSecret = string.Empty;
        NewHostSaveCredential = true;
        NewHostIsFavorite = false;
        ResetTestConnectionState();
        IsAddHostDialogOpen = true;
    }

    [RelayCommand]
    public void EditHost(WorkspaceTabViewModel? tab)
    {
        if (tab is null) return;
        if (tab.State != ConnectionState.Disconnected) { ShowDialog("请先断开连接", "修改服务器前请先断开该服务器连接。"); return; }
        OpenAddHostDialog();
        _editingHost = tab.Host;
        NewHostName = tab.Host.Name; NewHostAddress = tab.Host.Address; NewHostPortText = tab.Host.Port.ToString();
        NewHostUsername = tab.Host.Username; NewHostGroupName = tab.Host.GroupName;
        SelectedEnvironmentIndex = (int)tab.Host.Environment; SelectedAuthTypeIndex = (int)tab.Host.AuthType;
        NewHostPrivateKeyPath = tab.Host.PrivateKeyPath ?? "~/.ssh/id_ed25519";
        NewHostIsFavorite = tab.Host.IsFavorite; NewHostSaveCredential = true;
        OnPropertyChanged(nameof(HostDialogTitle)); OnPropertyChanged(nameof(HostSaveButtonText));
        OnPropertyChanged(nameof(HostSecretWatermark));
    }

    [RelayCommand]
    public void RequestDeleteHost(WorkspaceTabViewModel? tab)
    {
        if (tab is null) return;
        if (tab.State != ConnectionState.Disconnected) { ShowDialog("请先断开连接", "删除服务器前请先断开该服务器连接。"); return; }
        ShowDialog(
            "删除服务器确认",
            $"确定删除服务器「{tab.Name}」（{tab.AddressDisplay}）及其保存的凭据吗？\n\n此操作不可恢复，请在下方输入 1 以确认删除。");
        _pendingDeleteHost = tab;
        DialogConfirmInput = string.Empty;
        IsDialogConfirmMode = true;
        IsDialogInputConfirmMode = true;
        DialogConfirmButtonText = "确认删除";
    }

    [RelayCommand]
    public void CancelAddHostDialog()
    {
        CancelPendingTestConnection();
        NewHostSecret = string.Empty;
        AddHostError = null;
        ResetTestConnectionState();
        IsAddHostDialogOpen = false;
    }

    [RelayCommand]
    public async Task TestNewHostConnectionAsync()
    {
        if (IsTestingConnection)
        {
            CancelPendingTestConnection();
            return;
        }

        AddHostError = null;
        ResetTestConnectionState();

        if (!int.TryParse(NewHostPortText.Trim(), out var port))
        {
            AddHostError = "端口必须是有效数字（1–65535）。";
            return;
        }

        var request = BuildCreateHostRequest(port);
        var canKeepExistingPassword = _editingHost is { AuthType: AuthType.Password } && !string.IsNullOrWhiteSpace(_editingHost.CredentialRef);
        var validationError = HostManagementService.ValidateHostRequest(request, requirePassword: !canKeepExistingPassword);
        if (validationError is not null)
        {
            AddHostError = validationError;
            return;
        }

        _testConnectionCts = new CancellationTokenSource();
        var token = _testConnectionCts.Token;
        IsTestingConnection = true;
        TestConnectionFeedback = $"正在连接 {request.Username.Trim()}@{request.Address.Trim()}:{request.Port}…";

        try
        {
            var result = await _sshSessionManager.TestConnectionAsync(request, token);
            if (result.Status == OperationStatus.Ok && result.Data is { Succeeded: true } data)
            {
                IsTestConnectionSuccess = true;
                TestConnectionFeedback = data.Message;
                TestConnectionFingerprint = string.IsNullOrWhiteSpace(data.HostKeySha256Fingerprint)
                    ? null
                    : $"主机指纹（{data.HostKeyAlgorithm}）：{data.HostKeySha256Fingerprint}";
            }
            else
            {
                IsTestConnectionSuccess = false;
                TestConnectionFeedback = result.Error ?? result.Data?.Message ?? "连接测试失败。";
            }
        }
        finally
        {
            IsTestingConnection = false;
            _testConnectionCts?.Dispose();
            _testConnectionCts = null;
        }
    }

    [RelayCommand]
    public async Task SaveNewHostAsync(CancellationToken cancellationToken)
    {
        if (IsSavingHost)
        {
            return;
        }

        if (!int.TryParse(NewHostPortText.Trim(), out var port))
        {
            AddHostError = "端口必须是有效数字（1–65535）。";
            return;
        }

        IsSavingHost = true;
        AddHostError = null;

        try
        {
            var request = BuildCreateHostRequest(port);
            var result = _editingHost is null
                ? await _hostManagementService.AddHostAsync(request, cancellationToken)
                : await _hostManagementService.UpdateHostAsync(_editingHost, request, cancellationToken);
            if (result.Status != OperationStatus.Ok || result.Data is null)
            {
                AddHostError = result.Error ?? "保存失败，请检查输入信息。";
                return;
            }

            var savedHost = result.Data;
            if (_editingHost is not null)
            {
                var index = SavedHosts.IndexOf(_editingHost);
                if (index >= 0) SavedHosts[index] = savedHost;
                foreach (var workspace in Workspaces.Where(w => w.Host.HostId == savedHost.HostId)) workspace.UpdateHost(savedHost);
                _editingHost = null; NewHostSecret = string.Empty; IsAddHostDialogOpen = false;
                RefreshServerManagerView();
                return;
            }
            var transientSecret = NewHostSecret;
            NewHostSecret = string.Empty;
            IsAddHostDialogOpen = false;

            SavedHosts.Insert(0, savedHost);
            OnPropertyChanged(nameof(SavedHostCount));
            OnPropertyChanged(nameof(HasNoSavedHosts));

            var tab = EnsureWorkspaceForHost(savedHost);
            RefreshServerManagerView();
            SelectWorkspace(tab);

            // 「保存并连接」完成后立即自动发起真实 SSH 连接（首次主机将弹出指纹确认）
            await ConnectWorkspaceInternalAsync(tab, transientSecret, trustHostKey: false, cancellationToken);
        }
        finally
        {
            IsSavingHost = false;
        }
    }

    [RelayCommand]
    public async Task ExportSavedHostsAsync(CancellationToken cancellationToken)
    {
        var result = await _hostManagementService.ExportHostsAsync(null, cancellationToken);
        if (result.Status != OperationStatus.Ok)
        {
            ShowDialog("导出失败", result.Error ?? "无法导出服务器配置。");
            return;
        }

        var (filePath, count) = result.Data;
        ShowDialog(
            "一键导出完成",
            $"已导出 {count} 台服务器配置到：\n{filePath}\n\n安全说明：导出文件默认不包含任何明文密码或私钥口令。");
    }

    [RelayCommand]
    public async Task ImportSavedHostsAsync(CancellationToken cancellationToken)
    {
        if (PickOpenJsonFileHandler is null)
        {
            ShowDialog("导入不可用", "当前平台文件选择器尚未就绪。");
            return;
        }

        var selectedPath = await PickOpenJsonFileHandler("导入服务器配置（JSON）", null);
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return;
        }

        var result = await _hostManagementService.ImportHostsAsync(selectedPath, cancellationToken);
        if (result.Status != OperationStatus.Ok)
        {
            ShowDialog("导入失败", result.Error ?? "无法导入服务器配置文件。");
            return;
        }

        var (importedHosts, skippedCount) = result.Data;
        foreach (var host in importedHosts)
        {
            SavedHosts.Add(host);
            EnsureWorkspaceForHost(host);
        }

        OnPropertyChanged(nameof(SavedHostCount));
        OnPropertyChanged(nameof(HasNoSavedHosts));
        RefreshServerManagerView();

        ShowDialog(
            "导入服务器完成",
            $"成功导入 {importedHosts.Count} 台服务器" +
            (skippedCount > 0 ? $"，自动跳过 {skippedCount} 台重复或无效记录。" : "。") +
            "\n\n安全提示：导入文件不含凭据，首次连接时按需输入密码或选择私钥。");
    }

    [RelayCommand]
    public async Task ToggleHostFavoriteAsync(WorkspaceTabViewModel? tab, CancellationToken cancellationToken)
    {
        if (tab is null) return;
        var nextFavorite = !tab.IsFavorite;
        var result = await _hostManagementService.SetHostFavoriteAsync(tab.Host, nextFavorite, cancellationToken);
        if (result.Status != OperationStatus.Ok || result.Data is null)
        {
            ShowDialog("更新收藏失败", result.Error ?? "无法更新收藏状态。");
            return;
        }

        var updated = result.Data;
        var idx = SavedHosts.IndexOf(tab.Host);
        if (idx >= 0) SavedHosts[idx] = updated;
        tab.UpdateHost(updated);
        RefreshServerManagerView();
    }

    [RelayCommand]
    public void DuplicateHost(WorkspaceTabViewModel? tab)
    {
        if (tab is null) return;
        OpenAddHostDialog();
        NewHostName = GenerateUniqueDuplicateHostName(tab.Host.Name, SavedHosts.Select(h => h.Name));
        NewHostAddress = tab.Host.Address;
        NewHostPortText = tab.Host.Port.ToString();
        NewHostUsername = tab.Host.Username;
        NewHostGroupName = tab.Host.GroupName;
        SelectedEnvironmentIndex = (int)tab.Host.Environment;
        SelectedAuthTypeIndex = (int)tab.Host.AuthType;
        NewHostPrivateKeyPath = tab.Host.PrivateKeyPath ?? "~/.ssh/id_ed25519";
        NewHostIsFavorite = tab.Host.IsFavorite;
        NewHostSaveCredential = true;

        // 复制配置时一并带出原主机密码/口令（仅驻留内存并默认掩码隐藏，不落盘不记录日志）
        if (!string.IsNullOrEmpty(tab.RuntimeReconnectSecret))
        {
            NewHostSecret = tab.RuntimeReconnectSecret;
            return;
        }

        if (!string.IsNullOrWhiteSpace(tab.Host.CredentialRef))
        {
            var sourceHost = tab.Host;
            _ = LoadDuplicatedHostSecretAsync(sourceHost);
        }
    }

    private async Task LoadDuplicatedHostSecretAsync(HostProfile sourceHost)
    {
        var secret = await _hostManagementService.GetHostSecretAsync(sourceHost, CancellationToken.None).ConfigureAwait(false);
        if (string.IsNullOrEmpty(secret)) return;

        PostToUi(() =>
        {
            if (IsAddHostDialogOpen && _editingHost is null && string.IsNullOrEmpty(NewHostSecret))
            {
                NewHostSecret = secret;
            }
        });
    }

    /// <summary>
    /// 为复制服务器生成不重复的名称：若已有「名称」则依次生成「名称(1)」「名称(2)」……
    /// 若从「名称(1)」继续复制，会自动提取基础名并递增序号，避免出现「名称(1)(1)」。
    /// </summary>
    public static string GenerateUniqueDuplicateHostName(string sourceName, IEnumerable<string> existingNames)
    {
        var trimmed = (sourceName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) trimmed = "服务器";

        var existingSet = new HashSet<string>(
            existingNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);

        // 若源名称本身以 "(数字)" 结尾，提取基础名称
        var baseName = trimmed;
        var openIdx = trimmed.LastIndexOf('(');
        if (openIdx > 0 && trimmed.EndsWith(')'))
        {
            var inner = trimmed.Substring(openIdx + 1, trimmed.Length - openIdx - 2);
            if (int.TryParse(inner, out _))
            {
                baseName = trimmed[..openIdx].TrimEnd();
            }
        }

        if (!existingSet.Contains(baseName))
        {
            return baseName;
        }

        for (var i = 1; i < int.MaxValue; i++)
        {
            var candidate = $"{baseName}({i})";
            if (!existingSet.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{baseName}({Guid.NewGuid():N})";
    }

    [RelayCommand]
    public async Task ConnectOrEnterWorkspaceAsync(WorkspaceTabViewModel? tab, CancellationToken cancellationToken)
    {
        if (tab is null) return;
        SelectWorkspace(tab);
        if (!tab.IsConnected && !tab.IsConnecting)
        {
            await ConnectActiveWorkspaceAsync(cancellationToken);
        }
    }

    [RelayCommand]
    public void SelectServerManagerNav(ServerManagerNavItem? item)
    {
        if (item is null) return;
        SelectedServerManagerNavKey = item.Key;
        RefreshServerManagerView();
    }

    [RelayCommand]
    public void ClearServerManagerSearch()
    {
        ServerManagerSearchQuery = string.Empty;
        if (SelectedServerManagerNavKey != "all")
        {
            SelectedServerManagerNavKey = "all";
            RefreshServerManagerView();
        }
    }

    [RelayCommand]
    public void SetServerManagerCardView() => IsServerManagerListView = false;

    [RelayCommand]
    public void SetServerManagerListView() => IsServerManagerListView = true;

    public void RefreshServerManagerView()
    {
        var allCount = Workspaces.Count;
        var favCount = Workspaces.Count(w => w.IsFavorite);
        var connectedCount = Workspaces.Count(w => w.IsConnected);

        var groups = Workspaces
            .GroupBy(w => w.GroupName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 若当前选中的分组已无服务器，自动回退到“全部服务器”
        if (SelectedServerManagerNavKey.StartsWith("group:", StringComparison.Ordinal))
        {
            var groupName = SelectedServerManagerNavKey["group:".Length..];
            if (!groups.Any(g => string.Equals(g.Key, groupName, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedServerManagerNavKey = "all";
            }
        }

        ServerManagerSystemNavItems.Clear();
        ServerManagerSystemNavItems.Add(new ServerManagerNavItem("all", "全部服务器", "all", allCount, SelectedServerManagerNavKey == "all"));
        ServerManagerSystemNavItems.Add(new ServerManagerNavItem("favorites", "已收藏", "favorites", favCount, SelectedServerManagerNavKey == "favorites"));
        ServerManagerSystemNavItems.Add(new ServerManagerNavItem("connected", "已连接", "connected", connectedCount, SelectedServerManagerNavKey == "connected"));

        ServerManagerGroupNavItems.Clear();
        foreach (var g in groups)
        {
            var key = $"group:{g.Key}";
            ServerManagerGroupNavItems.Add(new ServerManagerNavItem(
                key,
                g.Key,
                "group",
                g.Count(),
                string.Equals(SelectedServerManagerNavKey, key, StringComparison.OrdinalIgnoreCase)));
        }

        IEnumerable<WorkspaceTabViewModel> query = Workspaces;
        query = SelectedServerManagerNavKey switch
        {
            "favorites" => query.Where(w => w.IsFavorite),
            "connected" => query.Where(w => w.IsConnected),
            var key when key.StartsWith("group:", StringComparison.Ordinal) =>
                query.Where(w => string.Equals(w.GroupName, key["group:".Length..], StringComparison.OrdinalIgnoreCase)),
            _ => query
        };

        var keyword = ServerManagerSearchQuery?.Trim();
        if (!string.IsNullOrEmpty(keyword))
        {
            query = query.Where(w =>
                w.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                w.AddressDisplay.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                w.GroupName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                w.EnvironmentBadgeText.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                w.AuthTypeDisplay.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = query
            .OrderByDescending(w => w.IsConnected)
            .ThenByDescending(w => w.IsFavorite)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        FilteredWorkspaces.Clear();
        foreach (var item in ordered)
        {
            FilteredWorkspaces.Add(item);
        }

        OnPropertyChanged(nameof(HasServerManagerGroups));
        OnPropertyChanged(nameof(ConnectedHostCount));
        OnPropertyChanged(nameof(FavoriteHostCount));
        OnPropertyChanged(nameof(FilteredWorkspaceCount));
        OnPropertyChanged(nameof(IsServerManagerFilterEmpty));
        OnPropertyChanged(nameof(CurrentServerManagerSectionTitle));
    }

    [RelayCommand]
    public void SelectWorkspace(WorkspaceTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        if (!OpenWorkspaceTabs.Contains(tab))
        {
            OpenWorkspaceTabs.Add(tab);
        }

        foreach (var item in Workspaces)
        {
            item.IsActive = item.WorkspaceId == tab.WorkspaceId;
        }

        ActiveWorkspace = tab;
        IsServerManagerOpen = false;

        if (_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows))
        {
            ActiveWindows = windows;
            OnPropertyChanged(nameof(ActiveWindows));
            NotifyDockRunningStates();
            OnPropertyChanged(nameof(RunningApplicationWindows));
        }

        SelectedFile = tab.Files.FirstOrDefault();
        SelectedService = tab.Services.FirstOrDefault();

        RestartMetricsPollingIfConnected(tab);
        SaveOpenTabsState();
    }

    [RelayCommand]
    public async Task CloseWorkspaceTabAsync(WorkspaceTabViewModel? tab, CancellationToken cancellationToken)
    {
        if (tab is null) return;

        var removedIndex = OpenWorkspaceTabs.IndexOf(tab);
        if (removedIndex < 0) return;

        // 关闭 Tab 前先安全断开连接并停止心跳（不删除服务器配置，随时可在服务器管理中重新打开）
        if (tab.IsConnected || tab.IsConnectingOrReconnecting)
        {
            await DisconnectWorkspaceAsync(tab, cancellationToken);
        }

        OpenWorkspaceTabs.Remove(tab);
        tab.IsActive = false;

        if (ActiveWorkspace == tab)
        {
            var wasServerManagerOpen = IsServerManagerOpen;
            if (OpenWorkspaceTabs.Count > 0)
            {
                var nextIndex = Math.Clamp(removedIndex, 0, OpenWorkspaceTabs.Count - 1);
                SelectWorkspace(OpenWorkspaceTabs[nextIndex]);
                if (wasServerManagerOpen) IsServerManagerOpen = true;
            }
            else
            {
                StopMetricsPolling();
                ActiveWorkspace = null;
                ActiveWindows = [];
                OnPropertyChanged(nameof(ActiveWindows));
                NotifyDockRunningStates();
                OnPropertyChanged(nameof(RunningApplicationWindows));
                IsServerManagerOpen = true;
                SaveOpenTabsState();
            }
        }
        else
        {
            SaveOpenTabsState();
        }
    }

    public void MoveOpenWorkspaceTab(int fromIndex, int toIndex)
    {
        if (fromIndex == toIndex ||
            fromIndex < 0 || fromIndex >= OpenWorkspaceTabs.Count ||
            toIndex < 0 || toIndex >= OpenWorkspaceTabs.Count)
        {
            return;
        }

        OpenWorkspaceTabs.Move(fromIndex, toIndex);
        SaveOpenTabsState();
    }

    [RelayCommand]
    public async Task ConnectActiveWorkspaceAsync(CancellationToken cancellationToken)
    {
        if (ActiveWorkspace is null || ActiveWorkspace.IsConnecting)
        {
            return;
        }

        var host = ActiveWorkspace.Host;
        if (host.AuthType == AuthType.Password && string.IsNullOrWhiteSpace(host.CredentialRef))
        {
            PasswordPromptTitle = $"连接到 {host.Name}（{host.Username}@{host.Address}:{host.Port}）";
            RuntimePasswordInput = string.Empty;
            IsPasswordPromptOpen = true;
            return;
        }

        await ConnectWorkspaceInternalAsync(ActiveWorkspace, null, trustHostKey: false, cancellationToken);
    }

    [RelayCommand]
    public async Task SubmitRuntimePasswordAsync(CancellationToken cancellationToken)
    {
        var secret = RuntimePasswordInput;
        var shouldSave = SaveRuntimePasswordToKeychain;
        RuntimePasswordInput = string.Empty;
        IsPasswordPromptOpen = false;

        if (ActiveWorkspace is null)
        {
            return;
        }

        if (shouldSave && !string.IsNullOrEmpty(secret))
        {
            var saveCredResult = await _hostManagementService.SaveHostCredentialAsync(
                ActiveWorkspace.Host,
                secret,
                cancellationToken);
            if (saveCredResult.Status == OperationStatus.Ok && saveCredResult.Data is not null)
            {
                ActiveWorkspace.UpdateHost(saveCredResult.Data);
            }
        }

        if (!string.IsNullOrEmpty(secret))
        {
            _sessionSecrets[ActiveWorkspace.WorkspaceId] = secret;
        }

        await ConnectWorkspaceInternalAsync(ActiveWorkspace, secret, trustHostKey: false, cancellationToken);
    }

    [RelayCommand]
    public void CancelRuntimePassword()
    {
        RuntimePasswordInput = string.Empty;
        IsPasswordPromptOpen = false;
    }

    [RelayCommand]
    public async Task TrustHostKeyAndConnectAsync(CancellationToken cancellationToken)
    {
        IsHostKeyDialogOpen = false;
        if (ActiveWorkspace is null)
        {
            return;
        }

        var secret = RuntimePasswordInput;
        RuntimePasswordInput = string.Empty;
        await ConnectWorkspaceInternalAsync(ActiveWorkspace, secret, trustHostKey: true, cancellationToken);
    }

    [RelayCommand]
    public void CancelHostKeyDialog()
    {
        IsHostKeyDialogOpen = false;
        RuntimePasswordInput = string.Empty;
    }

    [RelayCommand]
    public async Task DisconnectActiveWorkspaceAsync(CancellationToken cancellationToken)
    {
        await DisconnectWorkspaceAsync(ActiveWorkspace, cancellationToken);
    }

    [RelayCommand]
    public async Task DisconnectWorkspaceAsync(WorkspaceTabViewModel? tab, CancellationToken cancellationToken)
    {
        if (tab is null) return;
        tab.IsUserDisconnected = true;
        tab.IsAutoReconnecting = false;
        tab.RuntimeReconnectSecret = null;
        StopWorkspaceHeartbeat(tab.WorkspaceId);
        if (ActiveWorkspace == tab) StopMetricsPolling();
        var sessionId = tab.SessionId;
        if (sessionId != Guid.Empty)
        {
            await _sshSessionManager.DisconnectAsync(sessionId, cancellationToken);
        }
        if (tab.SessionId != sessionId) return;
        tab.SessionId = Guid.Empty;
        tab.State = ConnectionState.Disconnected;
        tab.LatencyMs = null;
        tab.CpuSummary = "未知";
        tab.MemorySummary = "未知";
        tab.DiskSummary = "未知";
        _externalEditorService.NotifyWorkspaceDisconnected(tab.Host.HostId);
        RefreshServerManagerView();
    }

    // ===== 真实文件管理器导航命令（支持多窗口各自独立目录状态） =====
    [RelayCommand]
    public async Task NavigateToPathAsync(string? path)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await LoadDirectoryForWindowAsync(ActiveWorkspace, GetActiveFileManagerWindow(ActiveWorkspace), path, pushHistory: true, CancellationToken.None);
    }

    [RelayCommand]
    public async Task NavigateHomeAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        await LoadDirectoryForWindowAsync(ActiveWorkspace, GetActiveFileManagerWindow(ActiveWorkspace), ActiveWorkspace.HomeDirectory, pushHistory: true, CancellationToken.None);
    }

    [RelayCommand]
    public async Task NavigateBackAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        var window = GetActiveFileManagerWindow(ActiveWorkspace);
        var prev = window is not null ? window.TryMoveBack() : ActiveWorkspace.TryMoveBack();
        if (prev is not null)
        {
            await LoadDirectoryForWindowAsync(ActiveWorkspace, window, prev, pushHistory: false, CancellationToken.None);
        }
    }

    [RelayCommand]
    public async Task NavigateForwardAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        var window = GetActiveFileManagerWindow(ActiveWorkspace);
        var next = window is not null ? window.TryMoveForward() : ActiveWorkspace.TryMoveForward();
        if (next is not null)
        {
            await LoadDirectoryForWindowAsync(ActiveWorkspace, window, next, pushHistory: false, CancellationToken.None);
        }
    }

    [RelayCommand]
    public async Task RefreshCurrentDirectoryAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        var window = GetActiveFileManagerWindow(ActiveWorkspace);
        var path = window?.CurrentPath ?? ActiveWorkspace.CurrentPath;
        await LoadDirectoryForWindowAsync(ActiveWorkspace, window, path, pushHistory: false, CancellationToken.None);
    }

    [RelayCommand]
    public async Task OpenFileEntryAsync(RemoteFileEntry? entry)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || entry is null)
        {
            return;
        }

        if (!entry.IsDirectory)
        {
            return;
        }

        var window = GetActiveFileManagerWindow(ActiveWorkspace);
        var basePath = window?.CurrentPath ?? ActiveWorkspace.CurrentPath;
        var nextPath = basePath == "/"
            ? "/" + entry.Name
            : $"{basePath}/{entry.Name}";
        await LoadDirectoryForWindowAsync(ActiveWorkspace, window, nextPath, pushHistory: true, CancellationToken.None);
    }

    /// <summary>
    /// 在当前服务器桌面新建一个文件管理器窗口，并默认打开当前目录路径（支持菜单与 ⌘N / Ctrl+N 快捷键）。
    /// </summary>
    [RelayCommand]
    public async Task NewFileManagerWindowAsync(string? sourcePath = null)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            return;
        }

        var tab = ActiveWorkspace;
        if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows))
        {
            return;
        }

        var anchor = GetActiveFileManagerWindow(tab);
        var targetPath = !string.IsNullOrWhiteSpace(sourcePath)
            ? sourcePath
            : (anchor?.CurrentPath ?? tab.CurrentPath);

        var (defaultWidth, defaultHeight) = ResolveVirtualWindowSize(VirtualWindowKind.FileManager.ToString(), 1040, 640);
        var width = anchor is not null && !anchor.IsMaximized ? anchor.Width : defaultWidth;
        var height = anchor is not null && !anchor.IsMaximized ? anchor.Height : defaultHeight;
        var (left, top) = ComputeNewWindowPosition(windows, VirtualWindowKind.FileManager.ToString(), width, height);

        var newWindowModel = new VirtualWindowModel(
            WindowKey: $"files-{Guid.NewGuid():N}",
            Kind: VirtualWindowKind.FileManager,
            Title: "文件管理器",
            Subtitle: tab.Name,
            Left: left,
            Top: top,
            Width: width,
            Height: height,
            ZIndex: ++_topZIndex,
            IsOpen: true,
            IsMinimized: false,
            IsMaximized: false,
            IsFocused: true);

        var newWindow = CreateWorkspaceWindow(tab, newWindowModel);
        newWindow.RecordPathVisit(targetPath, tab.Name, pushHistory: true);

        foreach (var existing in windows)
        {
            existing.IsFocused = false;
        }

        windows.Add(newWindow);
        await LoadDirectoryForWindowAsync(tab, newWindow, targetPath, pushHistory: false, CancellationToken.None);
    }

    private readonly DesktopIconLayoutStore _desktopIconLayoutStore = new();

    public event Action? DesktopIconLayoutChanged;

    /// <summary>
    /// 获取当前活动服务器工作区的已保存桌面图标位置（首次访问自动从本地持久化文件加载）。
    /// </summary>
    public IReadOnlyDictionary<string, DesktopIconPosition> GetActiveDesktopIconPositions()
    {
        var tab = ActiveWorkspace;
        if (tab is null)
        {
            return new Dictionary<string, DesktopIconPosition>(StringComparer.Ordinal);
        }

        EnsureLocalDesktopIconPositionsLoaded(tab);
        return tab.DesktopIconPositions;
    }

    /// <summary>
    /// 保存当前活动服务器工作区的单个桌面图标坐标（立即原子写入本地，并在已连接时同步远端 setting.json）。
    /// </summary>
    public void SaveDesktopIconPosition(string iconKey, double left, double top)
    {
        if (string.IsNullOrWhiteSpace(iconKey) || double.IsNaN(left) || double.IsNaN(top))
        {
            return;
        }

        var tab = ActiveWorkspace;
        if (tab is null) return;

        EnsureLocalDesktopIconPositionsLoaded(tab);
        tab.DesktopIconPositions[iconKey] = new DesktopIconPosition(Math.Round(left, 1), Math.Round(top, 1));
        _desktopIconLayoutStore.Save(tab.Host.HostId, tab.DesktopIconPositions);

        if (tab.IsConnected && tab.SessionId != Guid.Empty)
        {
            var sessionId = tab.SessionId;
            var settings = tab.ToRemoteSettings();
            _ = _sshSessionManager.SaveRemoteSettingsAsync(sessionId, settings, CancellationToken.None);
        }
    }

    private void EnsureLocalDesktopIconPositionsLoaded(WorkspaceTabViewModel tab)
    {
        if (tab.HasLoadedLocalDesktopIconPositions) return;
        tab.HasLoadedLocalDesktopIconPositions = true;

        var saved = _desktopIconLayoutStore.Load(tab.Host.HostId);
        foreach (var (key, pos) in saved)
        {
            if (!tab.DesktopIconPositions.ContainsKey(key))
            {
                tab.DesktopIconPositions[key] = pos;
            }
        }
    }

    [RelayCommand]
    public async Task SaveActiveWorkspaceSettingsAsync(CancellationToken cancellationToken)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            return;
        }

        var tab = ActiveWorkspace;
        var settings = tab.ToRemoteSettings();
        await _sshSessionManager.SaveRemoteSettingsAsync(tab.SessionId, settings, cancellationToken);
    }

    /// <summary>
    /// 接收宿主机拖拽到本地的多个文件或目录路径，为每一条创建独立并发上传任务并绑定到目标服务器工作区。
    /// </summary>
    [RelayCommand]
    public void UploadLocalPaths(IReadOnlyList<string>? localPaths)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            ShowDialog("无法上传", "请先建立 SSH 连接后再拖拽上传文件或目录。");
            return;
        }

        if (localPaths is null || localPaths.Count == 0)
        {
            return;
        }

        var targetTab = ActiveWorkspace;
        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var targetSessionId = targetTab.SessionId;
        var targetRemoteDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;

        foreach (var rawPath in localPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            var isDir = Directory.Exists(rawPath);
            if (!isDir && !File.Exists(rawPath)) continue;

            var taskId = Guid.NewGuid();
            var itemName = Path.GetFileName(rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(itemName)) itemName = rawPath;

            var transferItem = new UploadTransferItem(
                taskId,
                targetTab.WorkspaceId,
                targetTab.Name,
                itemName,
                targetRemoteDir,
                isDir,
                TransferDirection.UploadToServer,
                sourceHostName: "宿主机",
                sourcePath: rawPath);

            var cts = new CancellationTokenSource();
            _uploadCtsMap[taskId] = cts;

            targetTab.Uploads.Insert(0, transferItem);
            targetTab.NotifyUploadsChanged();
            Transfers.Insert(0, transferItem);
            IsDesktopTransferDismissed = false;
            OnPropertyChanged(nameof(ActiveTransferCount));
            OnPropertyChanged(nameof(HasNoTransfers));
            OnPropertyChanged(nameof(ShowDesktopTransferOverlay));

            _ = ExecuteUploadTaskAsync(targetTab, targetSessionId, transferItem, rawPath, targetRemoteDir, cts);
        }
    }

    /// <summary>
    /// 供文件管理器内联重命名调用：直接由目标服务器原子命令执行（重名即失败），成功后刷新目录并高亮新项。
    /// </summary>
    public Func<RemoteFileEntry, string, Task<bool>> RenameEntryHandler => RenameFileEntryAsync;

    /// <summary>
    /// 供文件管理器拖拽移动调用：将一个或多个文件/目录移动到当前目录下的目标子目录。
    /// </summary>
    public Func<IReadOnlyList<RemoteFileEntry>, RemoteFileEntry, Task<bool>> MoveEntriesToDirectoryHandler => MoveFileEntriesToDirectoryAsync;

    public async Task<bool> MoveFileEntriesToDirectoryAsync(
        IReadOnlyList<RemoteFileEntry> entries,
        RemoteFileEntry targetDirectory)
    {
        if (entries.Count == 0 || targetDirectory is null || !targetDirectory.IsDirectory)
        {
            return false;
        }

        var targetTab = ActiveWorkspace;
        if (targetTab is null || !targetTab.IsConnected || targetTab.SessionId == Guid.Empty)
        {
            ShowDialog("无法移动", "请先建立 SSH 连接后再移动文件或目录。");
            return false;
        }

        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var sourceDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;
        var destinationDir = string.IsNullOrEmpty(sourceDir) || sourceDir == "/"
            ? $"/{targetDirectory.Name}"
            : $"{sourceDir.TrimEnd('/')}/{targetDirectory.Name}";

        // 过滤掉无效项与目标目录自身（严禁将目录移动到其自身）
        var validEntries = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Name)
                        && !string.Equals(e.Name, targetDirectory.Name, StringComparison.Ordinal))
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        if (validEntries.Count == 0)
        {
            return false;
        }

        // 先读取目标目录现有条目以防重名静默覆盖
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        var listing = await _sshSessionManager.ListDirectoryAsync(targetTab.SessionId, destinationDir, CancellationToken.None);
        if (listing.Status == OperationStatus.Ok && listing.Data is not null)
        {
            foreach (var item in listing.Data.Entries)
            {
                existingNames.Add(item.Name);
            }
        }

        var succeeded = 0;
        var failures = new List<string>();
        foreach (var entry in validEntries)
        {
            var resolvedName = FileNameConflictResolver.ResolveUniqueName(entry.Name, entry.IsDirectory, existingNames.Contains);
            existingNames.Add(resolvedName);

            var res = await _sshSessionManager.CopyOrMoveSameSessionAsync(
                targetTab.SessionId,
                sourceDir,
                entry.Name,
                destinationDir,
                resolvedName,
                isMove: true,
                CancellationToken.None);

            if (res.Status == OperationStatus.Ok)
            {
                succeeded++;
            }
            else
            {
                failures.Add($"{entry.Name}：{res.Error ?? "移动失败"}");
            }
        }

        if (succeeded > 0)
        {
            if (targetTab.IsConnected && string.Equals((targetWindow?.CurrentPath ?? targetTab.CurrentPath).TrimEnd('/'), sourceDir.TrimEnd('/'), StringComparison.Ordinal))
            {
                await LoadDirectoryForWindowAsync(targetTab, targetWindow, sourceDir, pushHistory: false, CancellationToken.None);
            }

            // 若同服务器有其他已打开的文件管理器窗口停留在源目录或目标目录，同步刷新
            if (_windowsByWorkspace.TryGetValue(targetTab.WorkspaceId, out var wins))
            {
                foreach (var w in wins.Where(w => w.IsFileManager && !ReferenceEquals(w, targetWindow)))
                {
                    var wPath = w.CurrentPath.TrimEnd('/');
                    if (string.Equals(wPath, sourceDir.TrimEnd('/'), StringComparison.Ordinal)
                        || string.Equals(wPath, destinationDir.TrimEnd('/'), StringComparison.Ordinal))
                    {
                        await LoadDirectoryForWindowAsync(targetTab, w, w.CurrentPath, pushHistory: false, CancellationToken.None);
                    }
                }
            }
        }

        if (failures.Count == 0)
        {
            // 全部移动成功由文件管理器底部轻提示胶囊自动淡出展示，不再占用顶部红色错误栏
            if (targetWindow is not null)
            {
                targetWindow.FileManagerMessage = null;
            }

            targetTab.FileManagerMessage = null;
        }
        else
        {
            var summary = $"移动完成（成功 {succeeded}，失败 {failures.Count}）：{string.Join("；", failures.Take(2))}";
            if (targetWindow is not null)
            {
                targetWindow.FileManagerMessage = summary;
            }

            targetTab.FileManagerMessage = summary;
        }

        if (failures.Count > 0 && succeeded == 0)
        {
            ShowDialog("移动失败", string.Join("\n", failures));
        }

        return succeeded > 0;
    }

    /// <summary>
    /// 供文件管理器空白处右键菜单调用：新建文件夹或新建文件，创建成功后刷新并选中返回新条目以便直接重命名。
    /// </summary>
    public Func<bool, Task<RemoteFileEntry?>> CreateEntryHandler => CreateNewEntryAsync;

    public async Task<RemoteFileEntry?> CreateNewEntryAsync(bool isDirectory)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            ShowDialog("无法创建", "请先建立 SSH 连接后再新建文件或文件夹。");
            return null;
        }

        var targetTab = ActiveWorkspace;
        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var currentDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;
        var existingNames = new HashSet<string>(
            (targetWindow?.Files ?? targetTab.Files).Select(f => f.Name),
            StringComparer.Ordinal);

        var baseName = isDirectory ? "未命名文件夹" : "未命名文件.txt";
        var targetName = FileNameConflictResolver.ResolveUniqueName(baseName, isDirectory, existingNames.Contains);

        var result = isDirectory
            ? await _sshSessionManager.CreateDirectoryAsync(targetTab.SessionId, currentDir, targetName, CancellationToken.None)
            : await _sshSessionManager.CreateFileAsync(targetTab.SessionId, currentDir, targetName, CancellationToken.None);

        if (result.Status != OperationStatus.Ok)
        {
            ShowDialog(isDirectory ? "新建文件夹失败" : "新建文件失败", result.Error ?? "无法在当前目录创建，请检查权限。");
            return null;
        }

        await LoadDirectoryForWindowAsync(targetTab, targetWindow, currentDir, pushHistory: false, CancellationToken.None);
        var filesAfter = targetWindow?.Files ?? targetTab.Files;
        var created = filesAfter.FirstOrDefault(f => string.Equals(f.Name, targetName, StringComparison.Ordinal));
        if (created is not null)
        {
            if (targetWindow is not null) targetWindow.SelectedFile = created;
            SelectedFile = created;
        }

        return created;
    }

    /// <summary>
    /// 将选中的单个或多个远端文件/目录记录到应用内部剪贴板（不写入系统剪贴板），用于同机或跨服务器复制。
    /// </summary>
    [RelayCommand]
    public void CopyEntries(object? target) => SetInternalClipboard(target, isCut: false);

    /// <summary>
    /// 将选中的单个或多个远端文件/目录记录到应用内部剪贴板（不写入系统剪贴板），用于同机或跨服务器剪切（目标校验成功后才删源）。
    /// </summary>
    [RelayCommand]
    public void CutEntries(object? target) => SetInternalClipboard(target, isCut: true);

    private void SetInternalClipboard(object? target, bool isCut)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty || target is null)
        {
            return;
        }

        IReadOnlyList<RemoteFileEntry> entries = target switch
        {
            IReadOnlyList<RemoteFileEntry> list => list
                .Where(e => e is not null)
                .DistinctBy(e => e.Name, StringComparer.Ordinal)
                .ToArray(),
            RemoteFileEntry single => [single],
            _ => []
        };

        if (entries.Count == 0)
        {
            return;
        }

        var tab = ActiveWorkspace;
        var window = GetActiveFileManagerWindow(tab);
        var currentDir = window?.CurrentPath ?? tab.CurrentPath;

        _internalClipboard = new InternalFileClipboard(
            tab.WorkspaceId,
            tab.SessionId,
            tab.Name,
            currentDir,
            entries,
            isCut);
        HasInternalClipboard = true;
        var actionText = isCut ? "移动粘贴" : "粘贴";
        PasteMenuHeader = entries.Count == 1
            ? $"{actionText} \"{entries[0].Name}\""
            : $"{actionText} {entries.Count} 项";
    }

    /// <summary>
    /// 将应用内部剪贴板中的文件/目录粘贴到当前文件管理器目录（自动区分同机操作与跨服务器有界流式传输）。
    /// </summary>
    [RelayCommand]
    public async Task PasteEntriesAsync(CancellationToken cancellationToken)
    {
        var clip = _internalClipboard;
        if (clip is null || clip.Entries.Count == 0)
        {
            return;
        }

        var targetTab = ActiveWorkspace;
        if (targetTab is null || !targetTab.IsConnected || targetTab.SessionId == Guid.Empty)
        {
            ShowDialog("无法粘贴", "请先连接目标服务器后再执行粘贴。");
            return;
        }

        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var targetDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;
        var existingNames = new HashSet<string>(
            (targetWindow?.Files ?? targetTab.Files).Select(f => f.Name),
            StringComparer.Ordinal);

        // 1. 同服务器复制 / 移动
        if (clip.SourceSessionId == targetTab.SessionId)
        {
            var succeeded = 0;
            var failures = new List<string>();
            var sameDir = string.Equals(clip.SourceDirectory.TrimEnd('/'), targetDir.TrimEnd('/'), StringComparison.Ordinal);

            foreach (var entry in clip.Entries)
            {
                if (clip.IsCut && sameDir)
                {
                    continue;
                }

                var targetName = FileNameConflictResolver.ResolveUniqueName(entry.Name, entry.IsDirectory, existingNames.Contains);
                existingNames.Add(targetName);

                var res = await _sshSessionManager.CopyOrMoveSameSessionAsync(
                    targetTab.SessionId,
                    clip.SourceDirectory,
                    entry.Name,
                    targetDir,
                    targetName,
                    clip.IsCut,
                    cancellationToken);

                if (res.Status == OperationStatus.Ok)
                {
                    succeeded++;
                }
                else
                {
                    failures.Add($"{entry.Name}：{res.Error ?? "操作失败"}");
                }
            }

            if (clip.IsCut && failures.Count == 0)
            {
                ClearInternalClipboard();
            }

            if (succeeded > 0)
            {
                if (targetTab.IsConnected && string.Equals(targetWindow?.CurrentPath ?? targetTab.CurrentPath, targetDir, StringComparison.Ordinal))
                {
                    await LoadDirectoryForWindowAsync(targetTab, targetWindow, targetDir, pushHistory: false, cancellationToken);
                }

                // 若同机有其他打开的文件管理器窗口停留在源目录，也同步刷新
                if (clip.IsCut && !sameDir && _windowsByWorkspace.TryGetValue(targetTab.WorkspaceId, out var wins))
                {
                    foreach (var w in wins.Where(w => w.IsFileManager && !ReferenceEquals(w, targetWindow) &&
                                                      string.Equals(w.CurrentPath.TrimEnd('/'), clip.SourceDirectory.TrimEnd('/'), StringComparison.Ordinal)))
                    {
                        await LoadDirectoryForWindowAsync(targetTab, w, w.CurrentPath, pushHistory: false, cancellationToken);
                    }
                }
            }

            if (failures.Count > 0)
            {
                ShowDialog(clip.IsCut ? "部分移动失败" : "部分复制失败", string.Join("\n", failures.Take(8)));
            }

            return;
        }

        // 2. 跨服务器复制 / 移动（有界流式传输，剪切模式必须在目标校验成功后才删除源文件）
        var sourceTab = Workspaces.FirstOrDefault(w => w.WorkspaceId == clip.SourceWorkspaceId);
        if (sourceTab is null || !sourceTab.IsConnected || sourceTab.SessionId != clip.SourceSessionId)
        {
            ShowDialog("无法跨服务器粘贴", $"源服务器「{clip.SourceHostName}」已断开连接，无法读取源文件。");
            return;
        }

        if (clip.IsCut)
        {
            // 先清空剪贴板防止重复触发同一批跨机剪切，真正删除源仍在目标校验成功后执行
            ClearInternalClipboard();
        }

        foreach (var entry in clip.Entries)
        {
            var targetName = FileNameConflictResolver.ResolveUniqueName(entry.Name, entry.IsDirectory, existingNames.Contains);
            existingNames.Add(targetName);

            var taskId = Guid.NewGuid();
            var srcFullPath = clip.SourceDirectory == "/" ? "/" + entry.Name : $"{clip.SourceDirectory.TrimEnd('/')}/{entry.Name}";
            var transferItem = new UploadTransferItem(
                taskId,
                targetTab.WorkspaceId,
                destinationHostName: targetTab.Name,
                itemName: targetName,
                destinationPath: targetDir,
                isDirectory: entry.IsDirectory,
                direction: clip.IsCut ? TransferDirection.CrossServerMove : TransferDirection.CrossServerCopy,
                sourceHostName: clip.SourceHostName,
                sourcePath: srcFullPath);

            var cts = new CancellationTokenSource();
            _uploadCtsMap[taskId] = cts;

            Transfers.Insert(0, transferItem);
            IsDesktopTransferDismissed = false;
            OnPropertyChanged(nameof(ActiveTransferCount));
            OnPropertyChanged(nameof(HasNoTransfers));
            OnPropertyChanged(nameof(ShowDesktopTransferOverlay));

            _ = ExecuteCrossServerTransferTaskAsync(
                sourceTab,
                targetTab,
                targetWindow,
                clip.SourceSessionId,
                targetTab.SessionId,
                clip.SourceDirectory,
                entry,
                targetDir,
                targetName,
                clip.IsCut,
                transferItem,
                cts);
        }
    }

    private void ClearInternalClipboard()
    {
        _internalClipboard = null;
        HasInternalClipboard = false;
        PasteMenuHeader = "粘贴";
    }

    private async Task ExecuteCrossServerTransferTaskAsync(
        WorkspaceTabViewModel sourceTab,
        WorkspaceTabViewModel targetTab,
        VirtualWindowViewModel? targetWindow,
        Guid sourceSessionId,
        Guid targetSessionId,
        string sourceDirectory,
        RemoteFileEntry entry,
        string destinationDirectory,
        string targetName,
        bool deleteSourceAfterVerified,
        UploadTransferItem transferItem,
        CancellationTokenSource cts)
    {
        var progress = new Progress<UploadProgressReport>(report =>
        {
            Dispatcher.UIThread.Post(() => transferItem.ApplyProgress(report));
        });

        try
        {
            var result = await _sshSessionManager.TransferBetweenSessionsAsync(
                sourceSessionId,
                targetSessionId,
                transferItem.TaskId,
                sourceDirectory,
                entry.Name,
                entry.IsDirectory,
                destinationDirectory,
                targetName,
                deleteSourceAfterVerified,
                progress,
                cts.Token);

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (result.Status == OperationStatus.Ok)
                {
                    transferItem.MarkCompleted(Math.Max(1, result.Data));
                    if (targetTab.IsConnected && string.Equals(targetWindow?.CurrentPath ?? targetTab.CurrentPath, destinationDirectory, StringComparison.Ordinal))
                    {
                        await LoadDirectoryForWindowAsync(targetTab, targetWindow, destinationDirectory, pushHistory: false, CancellationToken.None);
                    }

                    if (deleteSourceAfterVerified && sourceTab.IsConnected && _windowsByWorkspace.TryGetValue(sourceTab.WorkspaceId, out var srcWins))
                    {
                        foreach (var w in srcWins.Where(w => w.IsFileManager &&
                                                             string.Equals(w.CurrentPath.TrimEnd('/'), sourceDirectory.TrimEnd('/'), StringComparison.Ordinal)))
                        {
                            await LoadDirectoryForWindowAsync(sourceTab, w, w.CurrentPath, pushHistory: false, CancellationToken.None);
                        }
                    }
                }
                else if (result.Status == OperationStatus.Cancelled)
                {
                    transferItem.MarkCancelled();
                }
                else
                {
                    transferItem.MarkFailed(result.Error ?? "跨服务器传输失败");
                }
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                transferItem.MarkFailed($"传输异常：{ex.Message}"));
        }
        finally
        {
            _uploadCtsMap.TryRemove(transferItem.TaskId, out _);
            cts.Dispose();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(ActiveTransferCount));
                OnPropertyChanged(nameof(ShowDesktopTransferOverlay));
            });
        }
    }

    /// <summary>
    /// 请求永久删除单个或多个文件/目录：弹出高危二次确认框，要求用户输入 1 后才允许删除，并明确提示不可恢复。
    /// </summary>
    [RelayCommand]
    public void RequestDeleteEntry(object? target)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || target is null)
        {
            return;
        }

        IReadOnlyList<RemoteFileEntry> entries = target switch
        {
            IReadOnlyList<RemoteFileEntry> list => list
                .Where(e => e is not null)
                .DistinctBy(e => e.Name, StringComparer.Ordinal)
                .ToArray(),
            RemoteFileEntry single => [single],
            _ => []
        };

        if (entries.Count == 0)
        {
            return;
        }

        var targetTab = ActiveWorkspace;
        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var currentDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;

        _pendingActionUnit = null;
        _pendingActionType = null;
        _pendingDeleteWorkspace = targetTab;
        _pendingDeleteWindow = targetWindow;
        _pendingDeleteDirectory = currentDir;
        _pendingDeleteEntries = entries;

        DialogConfirmInput = string.Empty;
        DialogConfirmButtonText = "确认永久删除";
        IsDialogConfirmMode = true;
        IsDialogInputConfirmMode = true;

        if (entries.Count == 1)
        {
            var entry = entries[0];
            var fullPath = currentDir == "/" ? "/" + entry.Name : $"{currentDir}/{entry.Name}";
            DialogTitle = entry.IsDirectory ? "永久删除目录确认" : "永久删除文件确认";
            DialogMessage =
                $"目标服务器：{targetTab.Name}（{targetTab.AddressDisplay}）\n" +
                $"删除路径：{fullPath}\n\n" +
                "警告：此操作将直接从服务器永久删除该目标，删除后不可恢复（无回收站）。\n" +
                "请在下方输入 1 后点击「确认永久删除」。";
        }
        else
        {
            const int maxPreview = 5;
            var previewNames = string.Join("、", entries.Take(maxPreview).Select(e => e.Name));
            if (entries.Count > maxPreview)
            {
                previewNames += $" 等共 {entries.Count} 项";
            }

            DialogTitle = $"永久删除所选 {entries.Count} 项确认";
            DialogMessage =
                $"目标服务器：{targetTab.Name}（{targetTab.AddressDisplay}）\n" +
                $"所在目录：{currentDir}\n" +
                $"待删除项：{previewNames}\n\n" +
                $"警告：此操作将直接从服务器永久删除这 {entries.Count} 个目标，删除后不可恢复（无回收站）。\n" +
                "请在下方输入 1 后点击「确认永久删除」。";
        }

        IsDialogOpen = true;
    }

    /// <summary>
    /// 压缩选中的单个/多个文件或目录，或（target 为 null 时）压缩当前打开的整个目录为 .tar.gz（压缩前自动检查重名并避让，带进度与取消）。
    /// </summary>
    [RelayCommand]
    public void CompressTarget(object? target)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            ShowDialog("无法压缩", "请先建立 SSH 连接后再执行压缩。");
            return;
        }

        var targetTab = ActiveWorkspace;
        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var currentDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;

        // 在实际压缩前汇总当前目录已有文件名 + 同目录已创建的压缩任务名，自动避让重名
        var existingNames = new HashSet<string>(
            (targetWindow?.Files ?? targetTab.Files).Select(f => f.Name),
            StringComparer.Ordinal);
        foreach (var activeTransfer in Transfers)
        {
            if (activeTransfer.Direction == TransferDirection.Compress &&
                activeTransfer.WorkspaceId == targetTab.WorkspaceId &&
                string.Equals(activeTransfer.DestinationPath, currentDir, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(activeTransfer.ItemName))
            {
                existingNames.Add(activeTransfer.ItemName);
            }
        }

        var dirName = currentDir == "/"
            ? "root"
            : currentDir.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "archive";

        string baseTitle;
        IReadOnlyList<string>? targetEntryNames;
        string sourceDisplayPath;

        if (target is IReadOnlyList<RemoteFileEntry> multiEntries && multiEntries.Count > 1)
        {
            baseTitle = $"{dirName}-{multiEntries.Count}";
            targetEntryNames = multiEntries.Select(e => e.Name).Distinct(StringComparer.Ordinal).ToArray();
            sourceDisplayPath = $"{currentDir}（{targetEntryNames.Count} 项）";
        }
        else if (target is IReadOnlyList<RemoteFileEntry> singleList && singleList.Count == 1)
        {
            var single = singleList[0];
            baseTitle = single.Name;
            targetEntryNames = [single.Name];
            sourceDisplayPath = currentDir == "/" ? "/" + single.Name : $"{currentDir}/{single.Name}";
        }
        else if (target is RemoteFileEntry entry)
        {
            baseTitle = entry.Name;
            targetEntryNames = [entry.Name];
            sourceDisplayPath = currentDir == "/" ? "/" + entry.Name : $"{currentDir}/{entry.Name}";
        }
        else
        {
            baseTitle = currentDir == "/" ? targetTab.Name : dirName;
            targetEntryNames = null;
            sourceDisplayPath = currentDir;
        }

        var archiveName = FileNameConflictResolver.ResolveUniqueName($"{baseTitle}.tar.gz", false, existingNames.Contains);
        var taskId = Guid.NewGuid();
        var transferItem = new UploadTransferItem(
            taskId,
            targetTab.WorkspaceId,
            destinationHostName: targetTab.Name,
            itemName: archiveName,
            destinationPath: currentDir,
            isDirectory: false,
            direction: TransferDirection.Compress,
            sourceHostName: targetTab.Name,
            sourcePath: sourceDisplayPath);

        var cts = new CancellationTokenSource();
        _uploadCtsMap[taskId] = cts;

        Transfers.Insert(0, transferItem);
        IsDesktopTransferDismissed = false;
        OnPropertyChanged(nameof(ActiveTransferCount));
        OnPropertyChanged(nameof(HasNoTransfers));
        OnPropertyChanged(nameof(ShowDesktopTransferOverlay));

        _ = ExecuteCompressTaskAsync(targetTab, targetWindow, targetTab.SessionId, transferItem, currentDir, targetEntryNames, archiveName, cts);
    }

    /// <summary>
    /// 解压选中的归档文件到当前目录的独立子目录（自动防重名、带实时进度与取消）。
    /// </summary>
    [RelayCommand]
    public void ExtractArchive(RemoteFileEntry? entry)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            ShowDialog("无法解压", "请先建立 SSH 连接后再执行解压。");
            return;
        }

        if (entry is null || entry.IsDirectory || !entry.IsArchive)
        {
            return;
        }

        var targetTab = ActiveWorkspace;
        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var currentDir = targetWindow?.CurrentPath ?? targetTab.CurrentPath;
        var existingNames = new HashSet<string>(
            (targetWindow?.Files ?? targetTab.Files).Select(f => f.Name),
            StringComparer.Ordinal);

        var rawBase = StripArchiveExtension(entry.Name);
        var isSingleGz = entry.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) &&
                         !entry.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
        var destName = FileNameConflictResolver.ResolveUniqueName(rawBase, !isSingleGz, existingNames.Contains);
        var sourceDisplayPath = currentDir == "/" ? "/" + entry.Name : $"{currentDir}/{entry.Name}";

        var taskId = Guid.NewGuid();
        var transferItem = new UploadTransferItem(
            taskId,
            targetTab.WorkspaceId,
            destinationHostName: targetTab.Name,
            itemName: destName,
            destinationPath: currentDir,
            isDirectory: !isSingleGz,
            direction: TransferDirection.Extract,
            sourceHostName: targetTab.Name,
            sourcePath: sourceDisplayPath);

        var cts = new CancellationTokenSource();
        _uploadCtsMap[taskId] = cts;

        Transfers.Insert(0, transferItem);
        IsDesktopTransferDismissed = false;
        OnPropertyChanged(nameof(ActiveTransferCount));
        OnPropertyChanged(nameof(HasNoTransfers));
        OnPropertyChanged(nameof(ShowDesktopTransferOverlay));

        _ = ExecuteExtractTaskAsync(targetTab, targetWindow, targetTab.SessionId, transferItem, currentDir, entry.Name, destName, cts);
    }

    private static string StripArchiveExtension(string fileName)
    {
        string[] suffixes = [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tgz", ".zip", ".tar", ".gz"];
        foreach (var suffix in suffixes)
        {
            if (fileName.Length > suffix.Length && fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return fileName[..^suffix.Length];
            }
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        return string.IsNullOrWhiteSpace(stem) ? fileName + "_extracted" : stem;
    }

    private async Task ExecuteCompressTaskAsync(
        WorkspaceTabViewModel targetTab,
        VirtualWindowViewModel? targetWindow,
        Guid sessionId,
        UploadTransferItem item,
        string workingDir,
        IReadOnlyList<string>? targetEntryNames,
        string archiveName,
        CancellationTokenSource cts)
    {
        var progress = new Progress<UploadProgressReport>(report => PostToUi(() => item.ApplyProgress(report)));
        try
        {
            var result = await _sshSessionManager.CompressPathAsync(
                sessionId,
                item.TaskId,
                workingDir,
                targetEntryNames,
                archiveName,
                progress,
                cts.Token);

            PostToUi(() =>
            {
                if (result.Status == OperationStatus.Ok) item.MarkCompleted(1);
                else if (result.Status == OperationStatus.Cancelled) item.MarkCancelled();
                else item.MarkFailed(result.Error ?? "压缩失败");
                OnPropertyChanged(nameof(ActiveTransferCount));
            });

            if (result.Status == OperationStatus.Ok &&
                targetTab.IsConnected &&
                targetTab.SessionId == sessionId &&
                string.Equals(targetWindow?.CurrentPath ?? targetTab.CurrentPath, workingDir, StringComparison.Ordinal))
            {
                await LoadDirectoryForWindowAsync(targetTab, targetWindow, workingDir, pushHistory: false, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            PostToUi(() =>
            {
                item.MarkFailed($"压缩异常：{ex.Message}");
                OnPropertyChanged(nameof(ActiveTransferCount));
            });
        }
        finally
        {
            if (_uploadCtsMap.TryRemove(item.TaskId, out var removed)) removed.Dispose();
        }
    }

    private async Task ExecuteExtractTaskAsync(
        WorkspaceTabViewModel targetTab,
        VirtualWindowViewModel? targetWindow,
        Guid sessionId,
        UploadTransferItem item,
        string workingDir,
        string archiveName,
        string destName,
        CancellationTokenSource cts)
    {
        var progress = new Progress<UploadProgressReport>(report => PostToUi(() => item.ApplyProgress(report)));
        try
        {
            var result = await _sshSessionManager.ExtractArchiveAsync(
                sessionId,
                item.TaskId,
                workingDir,
                archiveName,
                destName,
                progress,
                cts.Token);

            PostToUi(() =>
            {
                if (result.Status == OperationStatus.Ok) item.MarkCompleted(1);
                else if (result.Status == OperationStatus.Cancelled) item.MarkCancelled();
                else item.MarkFailed(result.Error ?? "解压失败");
                OnPropertyChanged(nameof(ActiveTransferCount));
            });

            if (result.Status == OperationStatus.Ok &&
                targetTab.IsConnected &&
                targetTab.SessionId == sessionId &&
                string.Equals(targetWindow?.CurrentPath ?? targetTab.CurrentPath, workingDir, StringComparison.Ordinal))
            {
                await LoadDirectoryForWindowAsync(targetTab, targetWindow, workingDir, pushHistory: false, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            PostToUi(() =>
            {
                item.MarkFailed($"解压异常：{ex.Message}");
                OnPropertyChanged(nameof(ActiveTransferCount));
            });
        }
        finally
        {
            if (_uploadCtsMap.TryRemove(item.TaskId, out var removed)) removed.Dispose();
        }
    }

    public async Task<bool> RenameFileEntryAsync(RemoteFileEntry entry, string newName)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || ActiveWorkspace.SessionId == Guid.Empty)
        {
            ShowDialog("无法重命名", "请先建立 SSH 连接后再执行重命名。");
            return false;
        }

        var trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, entry.Name, StringComparison.Ordinal))
        {
            return false;
        }

        var targetTab = ActiveWorkspace;
        var targetWindow = GetActiveFileManagerWindow(targetTab);
        var originalPath = targetWindow?.CurrentPath ?? targetTab.CurrentPath;
        var originalFiles = targetWindow?.Files ?? targetTab.Files;
        var optimisticEntry = entry with { Name = trimmed };

        // 确认瞬间先乐观显示最新名称，提升响应手感；若远端原子命令失败再回滚恢复实际名称
        var replaced = false;
        var optimisticList = new List<RemoteFileEntry>(originalFiles.Count);
        foreach (var item in originalFiles)
        {
            if (!replaced && ReferenceEquals(item, entry))
            {
                optimisticList.Add(optimisticEntry);
                replaced = true;
            }
            else if (!replaced && string.Equals(item.Name, entry.Name, StringComparison.Ordinal) && item.IsDirectory == entry.IsDirectory)
            {
                optimisticList.Add(optimisticEntry);
                replaced = true;
            }
            else
            {
                optimisticList.Add(item);
            }
        }

        if (replaced)
        {
            if (targetWindow is not null)
            {
                targetWindow.Files = optimisticList;
                targetWindow.SelectedFile = optimisticEntry;
            }

            targetTab.Files = optimisticList;
            SelectedFile = optimisticEntry;
        }

        var result = await _sshSessionManager.RenameEntryAsync(
            targetTab.SessionId,
            originalPath,
            entry.Name,
            trimmed,
            entry.IsDirectory,
            CancellationToken.None);

        if (result.Status != OperationStatus.Ok)
        {
            // 修改失败时变更回实际名称并展示目标主机返回的错误原因
            if (replaced && string.Equals(targetWindow?.CurrentPath ?? targetTab.CurrentPath, originalPath, StringComparison.Ordinal))
            {
                if (targetWindow is not null)
                {
                    targetWindow.Files = originalFiles;
                    targetWindow.SelectedFile = entry;
                }

                targetTab.Files = originalFiles;
                SelectedFile = entry;
            }

            ShowDialog("重命名失败", result.Error ?? "目标名称已存在或无权修改。");
            return false;
        }

        if (string.Equals(targetWindow?.CurrentPath ?? targetTab.CurrentPath, originalPath, StringComparison.Ordinal))
        {
            await LoadDirectoryForWindowAsync(targetTab, targetWindow, originalPath, pushHistory: false, CancellationToken.None);
            var filesAfter = targetWindow?.Files ?? targetTab.Files;
            var renamed = filesAfter.FirstOrDefault(f => string.Equals(f.Name, trimmed, StringComparison.Ordinal));
            if (renamed is not null)
            {
                if (targetWindow is not null) targetWindow.SelectedFile = renamed;
                SelectedFile = renamed;
            }
        }

        return true;
    }

    /// <summary>
    /// 供文件管理器原生拖拽（如 macOS NSFilePromiseProvider）直接把远端文件/目录下载到宿主机指定目录。
    /// </summary>
    public Func<RemoteFileEntry, string, string?, Task<bool>> DownloadToDestinationHandler
        => DownloadRemoteEntryToLocalAsync;

    /// <summary>
    /// 将当前服务器中的文件或目录下载到宿主机（使用偏好设置中配置的下载存储路径），支持多条并发、进度/速率与取消。
    /// </summary>
    [RelayCommand]
    public void DownloadRemoteEntry(RemoteFileEntry? entry)
    {
        if (entry is null) return;
        var localBaseDir = ResolveEffectiveDownloadDirectory();
        _ = DownloadRemoteEntryToLocalAsync(entry, localBaseDir, preferredLocalName: null);
    }

    internal string QueueRemoteFileDownload(WorkspaceTabViewModel tab, Guid targetSessionId, string remotePath)
    {
        var localBaseDir = ResolveEffectiveDownloadDirectory();
        var fileName = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "download.file";
        var entry = new RemoteFileEntry(fileName, IsDirectory: false, SizeDisplay: "—", ModifiedDisplay: string.Empty, Permissions: string.Empty, Owner: string.Empty);
        _ = QueueDownloadAsync(tab, targetSessionId, remotePath, entry, localBaseDir, preferredLocalName: null);
        return localBaseDir;
    }

    /// <summary>
    /// 将当前服务器中的文件或目录流式下载到指定宿主机目录，实时在主窗口桌面显示进度并在完成后返回结果。
    /// </summary>
    public async Task<bool> DownloadRemoteEntryToLocalAsync(
        RemoteFileEntry entry,
        string localDestinationDirectory,
        string? preferredLocalName = null)
    {
        if (string.IsNullOrWhiteSpace(localDestinationDirectory))
        {
            return false;
        }

        var targetTab = ActiveWorkspace;
        if (targetTab is null || !targetTab.IsConnected || targetTab.SessionId == Guid.Empty)
        {
            PostToUi(() => ShowDialog("无法下载", "请先建立 SSH 连接后再下载文件或目录。"));
            return false;
        }

        var targetSessionId = targetTab.SessionId;
        var activeFileWindow = GetActiveFileManagerWindow(targetTab);
        var currentDir = activeFileWindow?.CurrentPath ?? targetTab.CurrentPath;
        var remoteSourcePath = currentDir == "/"
            ? "/" + entry.Name
            : $"{currentDir}/{entry.Name}";

        return await QueueDownloadAsync(targetTab, targetSessionId, remoteSourcePath, entry, localDestinationDirectory, preferredLocalName);
    }

    private async Task<bool> QueueDownloadAsync(WorkspaceTabViewModel tab, Guid targetSessionId, string remoteSourcePath,
        RemoteFileEntry entry, string localDestinationDirectory, string? preferredLocalName)
    {
        var targetWorkspaceId = tab.WorkspaceId;
        var sourceHostName = tab.Name;
        var effectiveName = string.IsNullOrWhiteSpace(preferredLocalName) ? entry.Name : preferredLocalName;
        var localTargetPath = Path.Combine(localDestinationDirectory, effectiveName);

        var taskId = Guid.NewGuid();
        var transferItem = new UploadTransferItem(
            taskId,
            targetWorkspaceId,
            destinationHostName: "宿主机",
            itemName: effectiveName,
            destinationPath: localTargetPath,
            isDirectory: entry.IsDirectory,
            direction: TransferDirection.DownloadToLocal,
            sourceHostName: sourceHostName,
            sourcePath: remoteSourcePath);

        var cts = new CancellationTokenSource();
        _uploadCtsMap[taskId] = cts;

        PostToUi(() =>
        {
            Transfers.Insert(0, transferItem);
            IsDesktopTransferDismissed = false;
            OnPropertyChanged(nameof(ActiveTransferCount));
            OnPropertyChanged(nameof(HasNoTransfers));
            OnPropertyChanged(nameof(ShowDesktopTransferOverlay));
        });

        return await ExecuteDownloadTaskAsync(
            targetSessionId,
            transferItem,
            remoteSourcePath,
            entry.IsDirectory,
            localDestinationDirectory,
            effectiveName,
            cts).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task OpenTransferTargetAsync(UploadTransferItem? item)
    {
        if (item is null || !item.IsCompleted) return;

        if (item.IsUpload || item.IsRemoteArchiveOp)
        {
            var tab = Workspaces.FirstOrDefault(w => w.WorkspaceId == item.WorkspaceId);
            if (tab is null) return;

            SelectWorkspace(tab);
            OpenOrFocusWindow("files");

            if (tab.IsConnected)
            {
                if (!string.Equals(tab.CurrentPath, item.DestinationPath, StringComparison.Ordinal))
                {
                    await LoadDirectoryInternalAsync(tab, item.DestinationPath, pushHistory: true, CancellationToken.None);
                }
                else
                {
                    await LoadDirectoryInternalAsync(tab, tab.CurrentPath, pushHistory: false, CancellationToken.None);
                }

                // 自动高亮选中刚上传的目标文件或目录
                var activeWin = GetActiveFileManagerWindow(tab);
                var matched = (activeWin?.Files ?? tab.Files).FirstOrDefault(f => string.Equals(f.Name, item.ItemName, StringComparison.Ordinal));
                if (matched is not null)
                {
                    if (activeWin is not null) activeWin.SelectedFile = matched;
                    SelectedFile = matched;
                }
            }

            return;
        }

        // 下载到宿主机的任务：在系统文件管理器中打开目标目录并高亮选中
        RevealLocalPath(item.DestinationPath);
    }

    [RelayCommand]
    public void DismissDesktopTransferOverlay()
    {
        IsDesktopTransferDismissed = true;
    }

    [RelayCommand]
    public void CancelUploadTask(Guid taskId)
    {
        if (_uploadCtsMap.TryGetValue(taskId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    [RelayCommand]
    public void ClearCompletedUploads()
    {
        if (ActiveWorkspace is not null)
        {
            for (var i = ActiveWorkspace.Uploads.Count - 1; i >= 0; i--)
            {
                if (!ActiveWorkspace.Uploads[i].IsActive)
                {
                    ActiveWorkspace.Uploads.RemoveAt(i);
                }
            }

            ActiveWorkspace.NotifyUploadsChanged();
        }

        for (var i = Transfers.Count - 1; i >= 0; i--)
        {
            if (!Transfers[i].IsActive)
            {
                Transfers.RemoveAt(i);
            }
        }

        OnPropertyChanged(nameof(ActiveTransferCount));
        OnPropertyChanged(nameof(HasNoTransfers));
        OnPropertyChanged(nameof(ShowDesktopTransferOverlay));
    }

    private async Task<bool> ExecuteDownloadTaskAsync(
        Guid sourceSessionId,
        UploadTransferItem item,
        string remoteSourcePath,
        bool isDirectory,
        string localBaseDir,
        string? preferredLocalName,
        CancellationTokenSource cts)
    {
        var progress = new Progress<UploadProgressReport>(report =>
        {
            PostToUi(() => item.ApplyProgress(report));
        });

        try
        {
            var result = await _sshSessionManager.DownloadRemotePathAsync(
                sourceSessionId,
                item.TaskId,
                remoteSourcePath,
                isDirectory,
                localBaseDir,
                progress,
                cts.Token,
                preferredLocalName).ConfigureAwait(false);

            PostToUi(() =>
            {
                if (result.Status == OperationStatus.Ok)
                {
                    item.MarkCompleted(result.Data);
                }
                else if (result.Status == OperationStatus.Cancelled)
                {
                    item.MarkCancelled();
                }
                else
                {
                    item.MarkFailed(result.Error ?? "下载失败");
                }

                OnPropertyChanged(nameof(ActiveTransferCount));
            });

            return result.Status == OperationStatus.Ok;
        }
        catch (Exception ex)
        {
            PostToUi(() =>
            {
                item.MarkFailed($"下载异常：{ex.Message}");
                OnPropertyChanged(nameof(ActiveTransferCount));
            });
            return false;
        }
        finally
        {
            if (_uploadCtsMap.TryRemove(item.TaskId, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    private static void RevealLocalPath(string localPath)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                if (File.Exists(localPath) || Directory.Exists(localPath))
                {
                    psi.ArgumentList.Add("-R");
                    psi.ArgumentList.Add(localPath);
                }
                else
                {
                    var parent = Path.GetDirectoryName(localPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    psi.ArgumentList.Add(parent);
                }

                Process.Start(psi);
            }
            else if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                if (File.Exists(localPath) || Directory.Exists(localPath))
                {
                    psi.ArgumentList.Add($"/select,{localPath}");
                }
                else
                {
                    psi.ArgumentList.Add(Path.GetDirectoryName(localPath) ?? localPath);
                }

                Process.Start(psi);
            }
        }
        catch
        {
        }
    }

    private async Task ExecuteUploadTaskAsync(
        WorkspaceTabViewModel targetTab,
        Guid targetSessionId,
        UploadTransferItem item,
        string localPath,
        string remoteDir,
        CancellationTokenSource cts)
    {
        var progress = new Progress<UploadProgressReport>(report =>
        {
            PostToUi(() => item.ApplyProgress(report));
        });

        try
        {
            var result = await _sshSessionManager.UploadLocalPathAsync(
                targetSessionId,
                item.TaskId,
                localPath,
                remoteDir,
                progress,
                cts.Token);

            PostToUi(() =>
            {
                if (result.Status == OperationStatus.Ok)
                {
                    item.MarkCompleted(result.Data);
                }
                else if (result.Status == OperationStatus.Cancelled)
                {
                    item.MarkCancelled();
                }
                else
                {
                    item.MarkFailed(result.Error ?? "上传失败");
                }

                OnPropertyChanged(nameof(ActiveTransferCount));
            });

            if (result.Status == OperationStatus.Ok &&
                targetTab.IsConnected &&
                targetTab.SessionId == targetSessionId &&
                string.Equals(targetTab.CurrentPath, remoteDir, StringComparison.Ordinal))
            {
                await LoadDirectoryInternalAsync(targetTab, targetTab.CurrentPath, pushHistory: false, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            PostToUi(() =>
            {
                item.MarkFailed($"上传异常：{ex.Message}");
                OnPropertyChanged(nameof(ActiveTransferCount));
            });
        }
        finally
        {
            if (_uploadCtsMap.TryRemove(item.TaskId, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    private static void PostToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    // ===== 真实服务管理器命令 =====
    [RelayCommand]
    public async Task RefreshServicesAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        await LoadServicesInternalAsync(ActiveWorkspace, CancellationToken.None);
    }

    [RelayCommand]
    public void RequestServiceAction(string actionName)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || SelectedService is null)
        {
            return;
        }

        _pendingActionUnit = SelectedService.UnitName;
        _pendingActionType = actionName;
        _pendingDeleteEntries = null;
        IsDialogInputConfirmMode = false;
        DialogConfirmInput = string.Empty;
        DialogConfirmButtonText = "确认执行";
        IsDialogConfirmMode = true;
        var isMacTarget = ActiveWorkspace.Metrics?.OsPrettyName?.Contains("macOS", StringComparison.OrdinalIgnoreCase) == true;
        var previewCmd = isMacTarget
            ? $"launchctl {actionName} {_pendingActionUnit}"
            : $"systemctl {actionName} -- {_pendingActionUnit}";
        DialogTitle = $"确认执行服务操作：{actionName}";
        DialogMessage =
            $"目标服务器：{ActiveWorkspace.Name}（{ActiveWorkspace.AddressDisplay}）\n" +
            $"服务单元：{_pendingActionUnit}\n" +
            $"预计命令：{previewCmd}\n\n" +
            "该操作将直接作用于远端服务器，请确认是否继续。";
        IsDialogOpen = true;
    }

    [RelayCommand]
    public async Task ConfirmDialogActionAsync(CancellationToken cancellationToken)
    {
        if (!CanConfirmDialogAction)
        {
            return;
        }

        IsDialogOpen = false;
        var wasInputConfirm = IsDialogInputConfirmMode;
        IsDialogConfirmMode = false;
        IsDialogInputConfirmMode = false;
        DialogConfirmInput = string.Empty;

        if (_pendingDeleteHost is { } hostTab)
        {
            _pendingDeleteHost = null;
            if (hostTab.State != ConnectionState.Disconnected) { ShowDialog("删除失败", "服务器仍在连接中，请先断开。"); return; }
            try
            {
                var stayInServerManager = IsServerManagerOpen;
                await _hostManagementService.DeleteHostAsync(hostTab.Host, cancellationToken);
                SavedHosts.Remove(hostTab.Host);
                OpenWorkspaceTabs.Remove(hostTab);
                Workspaces.Remove(hostTab);
                _windowsByWorkspace.Remove(hostTab.WorkspaceId);
                _sessionSecrets.TryRemove(hostTab.WorkspaceId, out _);
                if (ActiveWorkspace == hostTab)
                {
                    ActiveWorkspace = null;
                    if (OpenWorkspaceTabs.FirstOrDefault() is { } next) SelectWorkspace(next);
                }
                IsServerManagerOpen = stayInServerManager || OpenWorkspaceTabs.Count == 0;
                SaveOpenTabsState();
                OnPropertyChanged(nameof(SavedHostCount)); OnPropertyChanged(nameof(HasNoSavedHosts));
                RefreshServerManagerView();
            }
            catch (Exception ex) { ShowDialog("删除服务器失败", ex.Message); }
            return;
        }

        // 0. 清除单个或全部文件编辑任务确认分支（移除任务并清除本地工作副本与恢复快照缓存）
        if (_pendingClearEditSession is { } editSession)
        {
            _pendingClearEditSession = null;
            _externalEditorService.EndSession(editSession);
            return;
        }

        if (_pendingClearAllEditSessionsServerId is { } clearAllServerId)
        {
            _pendingClearAllEditSessionsServerId = null;
            _externalEditorService.EndAllSessionsForServer(clearAllServerId);
            return;
        }

        // 1. 永久删除单个或多个文件/目录确认分支
        if (wasInputConfirm && _pendingDeleteEntries is { Count: > 0 } entries && _pendingDeleteWorkspace is not null && _pendingDeleteDirectory is not null)
        {
            var tab = _pendingDeleteWorkspace;
            var window = _pendingDeleteWindow;
            var dir = _pendingDeleteDirectory;
            _pendingDeleteWorkspace = null;
            _pendingDeleteWindow = null;
            _pendingDeleteDirectory = null;
            _pendingDeleteEntries = null;

            var deletedCount = 0;
            var failures = new List<string>();
            foreach (var entry in entries)
            {
                var delResult = await _sshSessionManager.DeleteEntryAsync(tab.SessionId, dir, entry.Name, cancellationToken);
                if (delResult.Status == OperationStatus.Ok)
                {
                    deletedCount++;
                    var deletedRemotePath = dir == "/" ? "/" + entry.Name : dir.TrimEnd('/') + "/" + entry.Name;
                    _externalEditorService.NotifyRemotePathDeleted(tab.Host.HostId, deletedRemotePath);
                }
                else
                {
                    failures.Add($"{entry.Name}：{delResult.Error ?? "无法删除，请检查权限"}");
                }
            }

            if (deletedCount > 0 && tab.IsConnected && string.Equals(window?.CurrentPath ?? tab.CurrentPath, dir, StringComparison.Ordinal))
            {
                await LoadDirectoryForWindowAsync(tab, window, dir, pushHistory: false, cancellationToken);
            }

            if (failures.Count > 0)
            {
                var title = deletedCount > 0
                    ? $"部分删除失败（成功 {deletedCount} 项，失败 {failures.Count} 项）"
                    : "删除失败";
                ShowDialog(title, string.Join("\n", failures.Take(8)));
            }

            return;
        }

        // 1.5 活动监视器结束进程确认分支（含 PID + 启动时间身份复核，KILL 须输入 1 确认）
        if (_pendingTerminateProcess is { } targetProc && _pendingTerminateWorkspace is { } targetWs)
        {
            var forceKill = _pendingTerminateForceKill;
            _pendingTerminateProcess = null;
            _pendingTerminateWorkspace = null;
            _pendingTerminateForceKill = false;

            if (!targetWs.IsConnected || targetWs.SessionId == Guid.Empty)
            {
                MonitorActionFeedback = "服务器已断开连接，无法结束进程。";
                return;
            }

            var termResult = await _sshSessionManager.TerminateProcessAsync(
                targetWs.SessionId,
                targetProc.Pid,
                targetProc.StartTime,
                forceKill,
                cancellationToken);

            if (termResult.Status == OperationStatus.Ok)
            {
                MonitorActionFeedback = termResult.Data ?? $"已向 PID {targetProc.Pid} 发送结束信号。";
                await SampleMetricsOnceAsync(targetWs, cancellationToken);
            }
            else
            {
                MonitorActionFeedback = termResult.Error ?? "结束进程失败。";
                ShowDialog("结束进程失败", MonitorActionFeedback);
            }
            return;
        }

        // 2. 服务管理操作确认分支
        if (ActiveWorkspace is null || _pendingActionUnit is null || _pendingActionType is null)
        {
            return;
        }

        var unit = _pendingActionUnit;
        var action = _pendingActionType;
        _pendingActionUnit = null;
        _pendingActionType = null;

        var result = await _sshSessionManager.ExecuteServiceActionAsync(
            ActiveWorkspace.SessionId,
            unit,
            action,
            cancellationToken);

        if (result.Status == OperationStatus.Ok)
        {
            await LoadServicesInternalAsync(ActiveWorkspace, cancellationToken);
            ShowDialog("服务操作已执行", result.Data ?? $"已执行 {action} {unit}，并已刷新最新状态。");
        }
        else
        {
            ShowDialog("服务操作失败", result.Error ?? "执行失败。");
        }
    }

    // ===== 虚拟窗口管理 =====
    [RelayCommand]
    public void OpenOrFocusWindow(string windowKey)
    {
        if (string.Equals(windowKey, "terminal", StringComparison.OrdinalIgnoreCase))
        {
            _ = LaunchHostTerminalForActiveWorkspaceAsync();
            return;
        }

        var target = ActiveWindows.FirstOrDefault(w => w.WindowKey == windowKey);
        if (target is null) return;

        // 已经处于打开且置顶聚焦状态时，避免无意义递增 ZIndex 引发整窗重排闪烁
        if (target.IsOpen && !target.IsMinimized && target.IsFocused)
        {
            return;
        }

        foreach (var win in ActiveWindows)
        {
            win.IsFocused = false;
        }

        var wasVisible = target.IsVisibleOnDesktop;
        if (!target.IsOpen)
        {
            var (resolvedWidth, resolvedHeight) = ResolveVirtualWindowSize(target.CategoryKey, target.Width, target.Height);
            target.Width = resolvedWidth;
            target.Height = resolvedHeight;
            var (left, top) = ComputeNewWindowPosition(ActiveWindows, target.CategoryKey, target.Width, target.Height, excludeWindow: target);
            target.Left = left;
            target.Top = top;
        }

        target.IsOpen = true;
        target.IsMinimized = false;
        if (target.ApplicationInstance != null) _ = target.ApplicationInstance.SetVisualSuspendedAsync(false, CancellationToken.None);
        target.IsFocused = true;
        target.ZIndex = ++_topZIndex;
        NotifyDockRunningStates();

        // 活动监视器从关闭/最小化变为可见时，异步触发采样（首次无速率基线时 400ms 后自动补采第 2 次快速出曲线）
        if (!wasVisible &&
            string.Equals(target.WindowKey, "monitor", StringComparison.Ordinal) &&
            !IsMonitorPaused &&
            ActiveWorkspace is { IsConnected: true } activeTab)
        {
            _ = TriggerMonitorOpenSampleAsync(activeTab);
        }
    }

    private async Task TriggerMonitorOpenSampleAsync(WorkspaceTabViewModel tab)
    {
        try
        {
            await SampleMetricsOnceAsync(tab, CancellationToken.None).ConfigureAwait(false);
            if (tab.IsConnected &&
                !IsMonitorPaused &&
                IsMonitorWindowVisible(tab) &&
                tab.Metrics is { NetworkRxBytesPerSec: null })
            {
                await Task.Delay(400).ConfigureAwait(false);
                if (tab.IsConnected && !IsMonitorPaused && IsMonitorWindowVisible(tab))
                {
                    await SampleMetricsOnceAsync(tab, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch
        {
        }
    }

    private void OpenOrFocusWindowForWorkspace(WorkspaceTabViewModel tab, string windowKey)
    {
        if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows)) return;
        var target = windows.FirstOrDefault(w => w.WindowKey == windowKey);
        if (target is null) return;

        foreach (var win in windows)
        {
            win.IsFocused = false;
        }

        var wasVisible = target.IsVisibleOnDesktop;
        if (!target.IsOpen)
        {
            var (resolvedWidth, resolvedHeight) = ResolveVirtualWindowSize(target.CategoryKey, target.Width, target.Height);
            target.Width = resolvedWidth;
            target.Height = resolvedHeight;
            var (left, top) = ComputeNewWindowPosition(windows, target.CategoryKey, target.Width, target.Height, excludeWindow: target);
            target.Left = left;
            target.Top = top;
        }

        target.IsOpen = true;
        target.IsMinimized = false;
        if (target.ApplicationInstance != null) _ = target.ApplicationInstance.SetVisualSuspendedAsync(false, CancellationToken.None);
        target.IsFocused = true;
        target.ZIndex = ++_topZIndex;
        NotifyDockRunningStates();

        if (!wasVisible &&
            string.Equals(target.WindowKey, "monitor", StringComparison.Ordinal) &&
            !IsMonitorPaused &&
            tab.IsConnected)
        {
            _ = SampleMetricsOnceAsync(tab, CancellationToken.None);
        }
    }

    private double _desktopViewportWidth = 1280;
    private double _desktopViewportHeight = 760;
    private readonly HashSet<Guid> _initialFileWindowPositioned = [];

    public void UpdateDesktopViewportSize(double width, double height)
    {
        if (width > 100 && height > 100)
        {
            _desktopViewportWidth = width;
            _desktopViewportHeight = height;
            foreach (var tab in Workspaces.Where(t => !_initialFileWindowPositioned.Contains(t.WorkspaceId)))
                CenterInitialFileWindow(tab);
        }
    }

    private void CenterInitialFileWindow(WorkspaceTabViewModel tab)
    {
        if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows)) return;
        var fileWindow = windows.FirstOrDefault(w => w.WindowKey == "files" && w.IsOpen);
        if (fileWindow is null) return;
        var (left, top) = ComputeNewWindowPosition(windows, fileWindow.CategoryKey, fileWindow.Width, fileWindow.Height, fileWindow);
        fileWindow.Left = left;
        fileWindow.Top = top;
    }

    private (double Left, double Top) ComputeNewWindowPosition(
        IEnumerable<VirtualWindowViewModel> windows,
        string categoryKey,
        double windowWidth,
        double windowHeight,
        VirtualWindowViewModel? excludeWindow = null)
    {
        var openSameKind = windows
            .Where(w => w.IsOpen &&
                        !ReferenceEquals(w, excludeWindow) &&
                        string.Equals(w.CategoryKey, categoryKey, StringComparison.Ordinal))
            .OrderByDescending(w => w.ZIndex)
            .ToArray();

        (double Left, double Top)? lastActive = openSameKind.Length > 0
            ? (openSameKind[0].Left, openSameKind[0].Top)
            : null;

        var positions = openSameKind.Select(w => (w.Left, w.Top)).ToArray();

        return VirtualWindowCoordinator.ResolveNewWindowPosition(
            windowWidth,
            windowHeight,
            _desktopViewportWidth,
            _desktopViewportHeight,
            lastActive,
            positions);
    }

    private async Task LaunchHostTerminalForActiveWorkspaceAsync()
    {
        var tab = ActiveWorkspace;
        if (tab is null)
        {
            ShowDialog("无法打开终端", "请先选择一台服务器。");
            return;
        }

        var host = tab.Host;
        string? secret = null;
        if (_sessionSecrets.TryGetValue(tab.WorkspaceId, out var cachedSecret) && !string.IsNullOrEmpty(cachedSecret))
        {
            secret = cachedSecret;
        }
        else if (!string.IsNullOrWhiteSpace(host.CredentialRef))
        {
            secret = await _hostManagementService.GetHostSecretAsync(host, CancellationToken.None);
        }

        var result = _terminalLauncher.LaunchSshSession(host, secret, PreferredTerminalId, CustomTerminalPath);
        if (!result.Success)
        {
            ShowDialog("打开宿主机终端失败", result.Message);
        }
    }

    [RelayCommand]
    public void FocusWindow(VirtualWindowViewModel? window)
    {
        if (window is not null) OpenOrFocusWindow(window.WindowKey);
    }

    [RelayCommand]
    public void MinimizeWindow(VirtualWindowViewModel? window)
    {
        if (window is null) return;
        if (!window.IsMaximized)
        {
            SaveVirtualWindowSize(window);
        }
        window.IsMinimized = true;
        if (window.ApplicationInstance != null) _ = window.ApplicationInstance.SetVisualSuspendedAsync(true, CancellationToken.None);
        window.IsFocused = false;
    }

    [RelayCommand]
    public void ToggleMaximizeWindow(VirtualWindowViewModel? window)
    {
        if (window is null) return;
        if (!window.IsMaximized)
        {
            SaveVirtualWindowSize(window);
        }
        window.IsMaximized = !window.IsMaximized;
        OpenOrFocusWindow(window.WindowKey);
    }

    [RelayCommand]
    public void CloseVirtualWindow(VirtualWindowViewModel? window)
    {
        if (window is null) return;
        if (!window.IsMaximized)
        {
            SaveVirtualWindowSize(window);
        }

        if (window.ApplicationInstance is { } instance)
        {
            _ = CloseApplicationAsync(window, instance, ActiveWindows);
            return;
        }
        if (window.IsSecondaryFileManager)
        {
            ActiveWindows.Remove(window);
            var nextTop = ActiveWindows
                .Where(w => w.IsVisibleOnDesktop)
                .OrderByDescending(w => w.ZIndex)
                .FirstOrDefault();
            if (nextTop is not null)
            {
                nextTop.IsFocused = true;
            }

            NotifyDockRunningStates();
            return;
        }

        window.IsOpen = false;
        window.IsMinimized = false;
        window.IsMaximized = false;
        window.IsFocused = false;
        NotifyDockRunningStates();
    }

    // ===== Dock 应用运行态指示灯（仅内置窗口点亮；调用外部应用如宿主机终端不点亮） =====
    public bool IsFilesDockRunning => ActiveWindows.Any(w => w.IsOpen && w.IsFileManager);
    public bool IsServicesDockRunning => ActiveWindows.Any(w => w.IsOpen && string.Equals(w.WindowKey, "services", StringComparison.Ordinal));
    public bool IsMonitorDockRunning => ActiveWindows.Any(w => w.IsOpen && string.Equals(w.WindowKey, "monitor", StringComparison.Ordinal));
    public bool IsEditTasksDockRunning => ActiveWindows.Any(w => w.IsOpen && string.Equals(w.WindowKey, "edit-tasks", StringComparison.Ordinal));
    public bool IsPreferencesDockRunning => ActiveWindows.Any(w => w.IsOpen && string.Equals(w.WindowKey, "server-preferences", StringComparison.Ordinal));

    private void NotifyDockRunningStates()
    {
        OnPropertyChanged(nameof(IsFilesDockRunning));
        OnPropertyChanged(nameof(IsServicesDockRunning));
        OnPropertyChanged(nameof(IsMonitorDockRunning));
        OnPropertyChanged(nameof(IsEditTasksDockRunning));
        OnPropertyChanged(nameof(IsPreferencesDockRunning));
    }

    public void MoveVirtualWindow(
        VirtualWindowViewModel window,
        double desiredLeft,
        double desiredTop,
        double viewportWidth,
        double viewportHeight)
    {
        var (clampedLeft, clampedTop) = VirtualWindowCoordinator.ClampPosition(
            desiredLeft,
            desiredTop,
            viewportWidth,
            viewportHeight,
            window.Width);
        window.Left = clampedLeft;
        window.Top = clampedTop;
    }

    public void ResizeVirtualWindow(
        VirtualWindowViewModel window,
        double desiredLeft,
        double desiredTop,
        double desiredWidth,
        double desiredHeight,
        double viewportWidth,
        double viewportHeight)
    {
        var width = Math.Max(VirtualWindowCoordinator.MinWindowWidth, desiredWidth);
        var height = Math.Max(VirtualWindowCoordinator.MinWindowHeight, desiredHeight);
        var (clampedLeft, clampedTop) = VirtualWindowCoordinator.ClampPosition(
            desiredLeft,
            desiredTop,
            viewportWidth,
            viewportHeight,
            width);

        window.Left = clampedLeft;
        window.Top = clampedTop;
        window.Width = width;
        window.Height = height;
    }

    public void ApplyVirtualWindowMaximize(
        VirtualWindowViewModel window,
        double viewportWidth,
        double viewportHeight)
    {
        if (!window.IsMaximized)
        {
            window.RestoreLeft = window.Left;
            window.RestoreTop = window.Top;
            window.RestoreWidth = window.Width;
            window.RestoreHeight = window.Height;
            window.Left = 10;
            window.Top = 10;
            window.Width = Math.Max(VirtualWindowCoordinator.MinWindowWidth, viewportWidth - 20);
            window.Height = Math.Max(VirtualWindowCoordinator.MinWindowHeight, viewportHeight - 86);
            window.IsMaximized = true;
        }
        else
        {
            window.Left = window.RestoreLeft;
            window.Top = window.RestoreTop;
            window.Width = Math.Max(VirtualWindowCoordinator.MinWindowWidth, window.RestoreWidth);
            window.Height = Math.Max(VirtualWindowCoordinator.MinWindowHeight, window.RestoreHeight);
            window.IsMaximized = false;
        }

        OpenOrFocusWindow(window.WindowKey);
    }

    [RelayCommand]
    public void ToggleTaskCenter() => IsTaskCenterOpen = !IsTaskCenterOpen;

    [RelayCommand]
    public void ToggleServerManager()
    {
        IsServerManagerOpen = !IsServerManagerOpen;
        if (IsServerManagerOpen)
        {
            IsTaskCenterOpen = false;
            RefreshServerManagerView();
        }
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        SaveLocalPreferences();
        ThemeChanged?.Invoke(IsDarkTheme);
    }

    public void ShowDialog(string title, string message)
    {
        IsDialogConfirmMode = false;
        IsDialogInputConfirmMode = false;
        DialogConfirmInput = string.Empty;
        DialogConfirmButtonText = "确认执行";
        _pendingActionUnit = null;
        _pendingActionType = null;
        _pendingDeleteWorkspace = null;
        _pendingDeleteWindow = null;
        _pendingDeleteDirectory = null;
        _pendingDeleteEntries = null;
        _pendingClearEditSession = null;
        _pendingClearAllEditSessionsServerId = null;
        _pendingTerminateProcess = null;
        _pendingTerminateWorkspace = null;
        _pendingTerminateForceKill = false;
        DialogTitle = title;
        DialogMessage = message;
        IsDialogOpen = true;
    }

    [RelayCommand]
    public void CloseDialog()
    {
        _pendingDeleteHost = null;
        IsDialogConfirmMode = false;
        IsDialogInputConfirmMode = false;
        DialogConfirmInput = string.Empty;
        DialogConfirmButtonText = "确认执行";
        _pendingActionUnit = null;
        _pendingActionType = null;
        _pendingDeleteWorkspace = null;
        _pendingDeleteWindow = null;
        _pendingDeleteDirectory = null;
        _pendingDeleteEntries = null;
        _pendingClearEditSession = null;
        _pendingClearAllEditSessionsServerId = null;
        _pendingTerminateProcess = null;
        _pendingTerminateWorkspace = null;
        _pendingTerminateForceKill = false;
        IsDialogOpen = false;
    }

    public void Dispose()
    {
        foreach (var instance in _windowsByWorkspace.Values.SelectMany(w => w).Select(w => w.ApplicationInstance))
            if (instance != null) _ = instance.DisposeAsync();
        if (_editor != null) _ = _editor.DisposeAsync();
        CancelPendingTestConnection();
        StopMetricsPolling();
        _appUpdateService.StateChanged -= OnAppUpdateStateChanged;
        if (_ownsAppUpdateService) _appUpdateService.Dispose();
        _externalEditorService.Dispose();
        foreach (var kv in _uploadCtsMap)
        {
            if (_uploadCtsMap.TryRemove(kv.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }
        foreach (var kv in _heartbeatCtsMap)
        {
            if (_heartbeatCtsMap.TryRemove(kv.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }
    }

    private async Task ConnectWorkspaceInternalAsync(
        WorkspaceTabViewModel tab,
        string? runtimeSecret,
        bool trustHostKey,
        CancellationToken cancellationToken)
    {
        tab.IsUserDisconnected = false;
        tab.IsAutoReconnecting = false;
        if (!string.IsNullOrEmpty(runtimeSecret))
        {
            tab.RuntimeReconnectSecret = runtimeSecret;
        }

        tab.State = ConnectionState.Connecting;
        var result = await _sshSessionManager.ConnectHostAsync(tab.Host, runtimeSecret, trustHostKey, cancellationToken);

        if (result.Status == OperationStatus.Ok && result.Data is { Connected: true } data)
        {
            tab.SessionId = data.SessionId;
            tab.Generation = data.Generation;
            tab.LatencyMs = data.LatencyMs;
            tab.HomeDirectory = data.HomeDirectory ?? "/";
            if (!string.IsNullOrWhiteSpace(data.OsPrettyName))
            {
                tab.OsSummary = data.OsPrettyName;
            }

            if (!_initialFileWindowPositioned.Contains(tab.WorkspaceId))
            {
                CenterInitialFileWindow(tab);
                _initialFileWindowPositioned.Add(tab.WorkspaceId);
            }
            tab.State = ConnectionState.Ready;
            tab.IsAutoReconnecting = false;

            await Task.WhenAll(
                LoadRemoteSettingsInternalAsync(tab, cancellationToken),
                LoadDirectoryInternalAsync(tab, tab.HomeDirectory, pushHistory: true, cancellationToken),
                IsMonitorWindowVisible(tab) ? SampleMetricsOnceAsync(tab, cancellationToken) : Task.CompletedTask,
                LoadServicesInternalAsync(tab, cancellationToken));

            RestartMetricsPollingIfConnected(tab);
            StartWorkspaceHeartbeat(tab);
            await _externalEditorService.NotifyWorkspaceReconnectedAsync(tab.Host.HostId, tab.SessionId);
            RefreshActiveWorkspaceEditSessions();
            if (_externalEditorService.HasSessionsForServer(tab.Host.HostId))
            {
                OpenOrFocusWindowForWorkspace(tab, "edit-tasks");
            }
            return;
        }

        tab.State = ConnectionState.Disconnected;

        if (result.Data is { RequiresHostKeyTrust: true } hostKeyPending)
        {
            // 暂存运行期密码以便用户确认指纹后直接续连（确认或取消后会立即清空）
            RuntimePasswordInput = runtimeSecret ?? string.Empty;
            PendingHostKeySummary = $"首次连接服务器 {tab.Name}（{tab.AddressDisplay}），请核验以下主机指纹：";
            PendingHostKeyFingerprint = $"{hostKeyPending.HostKeyAlgorithm}  {hostKeyPending.HostKeySha256Fingerprint}";
            IsHostKeyDialogOpen = true;
            return;
        }

        if (result.Data is { HostKeyMismatch: true } mismatch)
        {
            ShowDialog(
                "主机指纹变化 — 已阻断连接",
                $"服务器 {tab.Name}（{tab.AddressDisplay}）的远端主机密钥与本地保存记录不一致，存在中间人攻击风险！\n\n" +
                $"本地已信任指纹：{mismatch.ExpectedFingerprintSha256}\n" +
                $"远端当前指纹：{mismatch.HostKeySha256Fingerprint}\n\n" +
                "请通过独立渠道核验服务器指纹后再处理。");
            return;
        }

        ShowDialog("连接失败", result.Error ?? "无法建立 SSH 连接。");
    }

    private async Task LoadRemoteSettingsInternalAsync(
        WorkspaceTabViewModel tab,
        CancellationToken cancellationToken)
    {
        var result = await _sshSessionManager.LoadRemoteSettingsAsync(tab.SessionId, cancellationToken);
        if (result.Status == OperationStatus.Ok && result.Data is not null)
        {
            EnsureLocalDesktopIconPositionsLoaded(tab);
            var prevIconCount = tab.DesktopIconPositions.Count;
            tab.ApplyRemoteSettings(result.Data);
            if (tab.DesktopIconPositions.Count > prevIconCount)
            {
                _desktopIconLayoutStore.Save(tab.Host.HostId, tab.DesktopIconPositions);
                if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
                {
                    PostToUi(() => DesktopIconLayoutChanged?.Invoke());
                }
            }
            if (!string.IsNullOrWhiteSpace(tab.RemoteWallpaperPath))
            {
                _ = LoadRemoteWallpaperForTabAsync(tab, tab.SessionId, tab.RemoteWallpaperPath, cancellationToken);
            }
            else
            {
                tab.RemoteWallpaperBitmap = null;
                if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
                {
                    NotifyEffectiveWallpaperChanged();
                }
            }
        }
    }

    private async Task LoadRemoteWallpaperForTabAsync(
        WorkspaceTabViewModel tab,
        Guid sessionId,
        string remotePath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await _sshSessionManager.ReadRegularFileAsync(sessionId, remotePath, 20L << 20, cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            var bitmap = HostWallpaperService.DecodeBitmapFromBytes(ms.ToArray());
            if (bitmap is not null && tab.SessionId == sessionId)
            {
                PostToUi(() =>
                {
                    if (tab.SessionId == sessionId)
                    {
                        tab.RemoteWallpaperBitmap = bitmap;
                        if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
                        {
                            NotifyEffectiveWallpaperChanged();
                        }
                    }
                });
            }
        }
        catch
        {
            // 远端壁纸不存在或读取失败时静默回退到全局桌面壁纸
        }
    }

    private VirtualWindowViewModel? GetActiveFileManagerWindow(WorkspaceTabViewModel tab)
    {
        if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows))
        {
            return null;
        }

        return windows.FirstOrDefault(w => w.IsFileManager && w.IsVisibleOnDesktop && w.IsFocused)
               ?? windows.Where(w => w.IsFileManager && w.IsVisibleOnDesktop).OrderByDescending(w => w.ZIndex).FirstOrDefault()
               ?? windows.FirstOrDefault(w => w.WindowKey == "files")
               ?? windows.FirstOrDefault(w => w.IsFileManager);
    }

    private Task LoadDirectoryInternalAsync(
        WorkspaceTabViewModel tab,
        string path,
        bool pushHistory,
        CancellationToken cancellationToken)
        => LoadDirectoryForWindowAsync(tab, GetActiveFileManagerWindow(tab), path, pushHistory, cancellationToken);

    private async Task LoadDirectoryForWindowAsync(
        WorkspaceTabViewModel tab,
        VirtualWindowViewModel? window,
        string path,
        bool pushHistory,
        CancellationToken cancellationToken)
    {
        var result = await _sshSessionManager.ListDirectoryAsync(tab.SessionId, path, cancellationToken);
        if (result.Status != OperationStatus.Ok || result.Data is null)
        {
            var rawError = string.IsNullOrWhiteSpace(result.Error) ? "无法访问该目录。" : result.Error.Trim();
            var reason = rawError.StartsWith("读取目录失败：", StringComparison.Ordinal)
                ? rawError["读取目录失败：".Length..].Trim()
                : rawError.StartsWith("读取目录失败:", StringComparison.Ordinal)
                    ? rawError["读取目录失败:".Length..].Trim()
                    : rawError;
            var targetPath = string.IsNullOrWhiteSpace(path) ? "/" : path;
            var err = $"读取目录 \"{targetPath}\" 失败：{reason}";
            if (reason.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("权限", StringComparison.Ordinal))
            {
                MarkEntryAccessDeniedInCurrentList(tab, window, targetPath);
            }
            if (window is not null) window.FileManagerMessage = err;
            tab.FileManagerMessage = err;
            return;
        }

        var entries = result.Data.Entries;
        var emptyMessage = entries.Count == 0 ? "当前目录为空。" : null;

        if (window is not null)
        {
            window.RecordPathVisit(result.Data.CurrentPath, tab.Name, pushHistory);
            window.Files = entries;
            window.FileManagerMessage = emptyMessage;
            window.SelectedFile = entries.FirstOrDefault();
        }

        if (window is null || ReferenceEquals(window, GetActiveFileManagerWindow(tab)))
        {
            tab.RecordPathVisit(result.Data.CurrentPath, pushHistory);
            tab.Files = entries;
            tab.FileManagerMessage = emptyMessage;
            if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
            {
                SelectedFile = entries.FirstOrDefault();
            }
        }

        var candidateDirs = entries
            .Where(e => e.IsDirectory && !e.IsAccessDenied)
            .Select(e => e.Name)
            .Take(100)
            .ToArray();
        if (candidateDirs.Length > 0)
        {
            _ = ProbeUnreadableDirectoriesInBackgroundAsync(
                tab,
                window,
                tab.SessionId,
                tab.Generation,
                result.Data.CurrentPath,
                candidateDirs);
        }
    }

    private async Task ProbeUnreadableDirectoriesInBackgroundAsync(
        WorkspaceTabViewModel tab,
        VirtualWindowViewModel? window,
        Guid sessionId,
        long generation,
        string directoryPath,
        IReadOnlyList<string> candidateDirs)
    {
        var scopeKey = $"{tab.WorkspaceId}:{window?.WindowKey ?? "main"}";
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (_dirProbeCtsMap.TryGetValue(scopeKey, out var previousCts))
        {
            try { previousCts.Cancel(); } catch { }
            previousCts.Dispose();
        }
        _dirProbeCtsMap[scopeKey] = cts;

        try
        {
            var deniedNames = await _sshSessionManager
                .ProbeUnreadableDirectoriesAsync(sessionId, directoryPath, candidateDirs, cts.Token)
                .ConfigureAwait(false);
            if (cts.IsCancellationRequested || deniedNames.Count == 0) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (tab.SessionId != sessionId || tab.Generation != generation) return;

                static IReadOnlyList<RemoteFileEntry> PatchDenied(IReadOnlyList<RemoteFileEntry> list, IReadOnlySet<string> denied)
                {
                    var changed = false;
                    var updated = new RemoteFileEntry[list.Count];
                    for (var i = 0; i < list.Count; i++)
                    {
                        var e = list[i];
                        if (e.IsDirectory && !e.IsAccessDenied && denied.Contains(e.Name))
                        {
                            updated[i] = e with { IsAccessDenied = true };
                            changed = true;
                        }
                        else
                        {
                            updated[i] = e;
                        }
                    }

                    return changed ? updated : list;
                }

                if (window is not null &&
                    string.Equals(window.CurrentPath, directoryPath, StringComparison.Ordinal) &&
                    window.Files.Count > 0)
                {
                    window.Files = PatchDenied(window.Files, deniedNames);
                }

                if (string.Equals(tab.CurrentPath, directoryPath, StringComparison.Ordinal) &&
                    tab.Files.Count > 0)
                {
                    tab.Files = PatchDenied(tab.Files, deniedNames);
                }
            });
        }
        catch
        {
            // 后台探测取消或失败静默忽略，不影响主界面
        }
        finally
        {
            if (_dirProbeCtsMap.TryGetValue(scopeKey, out var current) && ReferenceEquals(current, cts))
            {
                _dirProbeCtsMap.TryRemove(scopeKey, out _);
            }
            cts.Dispose();
        }
    }

    private static void MarkEntryAccessDeniedInCurrentList(
        WorkspaceTabViewModel tab,
        VirtualWindowViewModel? window,
        string failedPath)
    {
        var trimmed = failedPath.TrimEnd('/');
        var failedName = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrEmpty(failedName)) return;

        static IReadOnlyList<RemoteFileEntry> PatchList(IReadOnlyList<RemoteFileEntry> list, string name)
        {
            var changed = false;
            var updated = new RemoteFileEntry[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (!e.IsAccessDenied && string.Equals(e.Name, name, StringComparison.Ordinal))
                {
                    updated[i] = e with { IsAccessDenied = true };
                    changed = true;
                }
                else
                {
                    updated[i] = e;
                }
            }

            return changed ? updated : list;
        }

        if (window is not null && window.Files.Count > 0)
        {
            window.Files = PatchList(window.Files, failedName);
        }

        if (tab.Files.Count > 0)
        {
            tab.Files = PatchList(tab.Files, failedName);
        }
    }

    private async Task LoadServicesInternalAsync(WorkspaceTabViewModel tab, CancellationToken cancellationToken)
    {
        tab.ServicesMessage = "正在加载 systemd 服务…";
        var result = await _sshSessionManager.ListServicesAsync(tab.SessionId, cancellationToken);
        if (result.Status != OperationStatus.Ok || result.Data is null)
        {
            tab.Services.Clear();
            tab.ServicesMessage = result.Error ?? "无法获取服务列表。";
            return;
        }

        tab.Services.Clear();
        foreach (var svc in result.Data)
        {
            tab.Services.Add(svc);
        }

        tab.ServicesMessage = tab.Services.Count == 0 ? "未发现 systemd 服务。" : null;
        if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
        {
            SelectedService = tab.Services.FirstOrDefault();
        }
    }

    [RelayCommand]
    public async Task RefreshMetricsNowAsync(CancellationToken cancellationToken)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        MonitorActionFeedback = null;
        await SampleMetricsOnceAsync(ActiveWorkspace, cancellationToken);
    }

    [RelayCommand]
    public async Task ToggleMonitorPauseAsync(CancellationToken cancellationToken)
    {
        IsMonitorPaused = !IsMonitorPaused;
        if (!IsMonitorPaused && ActiveWorkspace is { IsConnected: true } tab)
        {
            await SampleMetricsOnceAsync(tab, cancellationToken);
        }
    }

    [RelayCommand]
    public void SetMonitorRefreshInterval(string? secondsText)
    {
        if (!int.TryParse(secondsText, out var sec)) return;
        MonitorRefreshIntervalSeconds = Math.Clamp(sec, 1, 30);
        if (ActiveWorkspace is { IsConnected: true } tab)
        {
            RestartMetricsPollingIfConnected(tab);
        }
    }

    [RelayCommand]
    public void RequestTerminateProcess(RemoteProcessEntry? process)
        => OpenTerminateProcessConfirm(process, forceKill: false);

    [RelayCommand]
    public void RequestForceKillProcess(RemoteProcessEntry? process)
        => OpenTerminateProcessConfirm(process, forceKill: true);

    private void OpenTerminateProcessConfirm(RemoteProcessEntry? process, bool forceKill)
    {
        if (process is null || ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        if (process.Pid <= 1)
        {
            ShowDialog("禁止操作", "不允许结束系统初始化核心进程（PID <= 1）。");
            return;
        }

        var actionTitle = forceKill ? "强制结束进程 (SIGKILL)" : "结束进程 (SIGTERM)";
        var riskHint = forceKill
            ? "SIGKILL 会立即强制杀死进程，可能导致未保存数据丢失。请在下方输入 1 以确认强制结束。"
            : "SIGTERM 会请求进程优雅退出，执行前会自动复核 PID 与启动时间防止误杀。";

        ShowDialog(
            actionTitle,
            $"目标服务器：{ActiveWorkspace.Name}（{ActiveWorkspace.AddressDisplay}）\n" +
            $"进程 PID：{process.Pid}（用户：{process.User}）\n" +
            $"启动时间：{process.StartTime}\n" +
            $"命令：{process.Command}\n\n{riskHint}");

        _pendingTerminateWorkspace = ActiveWorkspace;
        _pendingTerminateProcess = process;
        _pendingTerminateForceKill = forceKill;
        DialogConfirmInput = string.Empty;
        IsDialogConfirmMode = true;
        IsDialogInputConfirmMode = forceKill;
        DialogConfirmButtonText = forceKill ? "确认强制结束" : "确认结束";
    }

    private async Task SampleMetricsOnceAsync(WorkspaceTabViewModel tab, CancellationToken cancellationToken)
    {
        if (!tab.IsConnected || tab.SessionId == Guid.Empty) return;

        var result = await _sshSessionManager.SampleMetricsAsync(tab.SessionId, cancellationToken);
        if (result.Status == OperationStatus.Ok && result.Data is not null)
        {
            PostToUi(() => tab.ApplyMetrics(result.Data));
        }
    }

    /// <summary>
    /// 心跳检测与断线自动重连间隔（默认心跳 2 秒、非用户断开后重连间隔 1 秒）。
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan AutoReconnectInterval { get; set; } = TimeSpan.FromSeconds(1);

    private void StartWorkspaceHeartbeat(WorkspaceTabViewModel tab)
    {
        StopWorkspaceHeartbeat(tab.WorkspaceId);
        if (tab.IsUserDisconnected) return;

        var cts = new CancellationTokenSource();
        _heartbeatCtsMap[tab.WorkspaceId] = cts;
        _ = RunWorkspaceHeartbeatAndReconnectLoopAsync(tab, cts.Token);
    }

    private void StopWorkspaceHeartbeat(Guid workspaceId)
    {
        if (_heartbeatCtsMap.TryRemove(workspaceId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private async Task RunWorkspaceHeartbeatAndReconnectLoopAsync(WorkspaceTabViewModel tab, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && !tab.IsUserDisconnected)
            {
                var needsReconnect = !tab.IsConnected || tab.SessionId == Guid.Empty;
                if (!needsReconnect)
                {
                    await Task.Delay(HeartbeatInterval, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || tab.IsUserDisconnected) break;

                    var alive = await _sshSessionManager.CheckSessionAliveAsync(tab.SessionId, token).ConfigureAwait(false);
                    if (alive)
                    {
                        continue;
                    }

                    needsReconnect = true;
                    // 非用户主动断开：立即切入自动重连状态并每 1 秒重试
                    PostToUi(() =>
                    {
                        if (tab.IsUserDisconnected) return;
                        tab.SessionId = Guid.Empty;
                        tab.State = ConnectionState.Connecting;
                        tab.IsAutoReconnecting = true;
                        tab.LatencyMs = null;
                    });

                    _externalEditorService.NotifyWorkspaceDisconnected(tab.Host.HostId);
                }

                // 1 秒间隔自动重连循环（直到恢复连接或用户主动点击断开）
                while (!token.IsCancellationRequested && !tab.IsUserDisconnected && needsReconnect)
                {
                    var reconnectResult = await _sshSessionManager.ConnectHostAsync(
                        tab.Host,
                        tab.RuntimeReconnectSecret,
                        trustPresentedHostKey: false,
                        token).ConfigureAwait(false);

                    if (token.IsCancellationRequested || tab.IsUserDisconnected) break;

                    if (reconnectResult.Status == OperationStatus.Ok && reconnectResult.Data is { Connected: true } data)
                    {
                        needsReconnect = false;
                        PostToUi(() =>
                        {
                            if (tab.IsUserDisconnected) return;
                            tab.SessionId = data.SessionId;
                            tab.Generation = data.Generation;
                            tab.LatencyMs = data.LatencyMs;
                            tab.HomeDirectory = data.HomeDirectory ?? tab.HomeDirectory;
                            if (!string.IsNullOrWhiteSpace(data.OsPrettyName))
                            {
                                tab.OsSummary = data.OsPrettyName;
                            }

                            tab.IsAutoReconnecting = false;
                            tab.State = ConnectionState.Ready;
                            if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
                            {
                                RestartMetricsPollingIfConnected(tab);
                            }
                        });

                        var refreshDir = GetActiveFileManagerWindow(tab)?.CurrentPath ?? tab.CurrentPath;
                        await Task.WhenAll(
                            LoadDirectoryInternalAsync(tab, refreshDir, pushHistory: false, token),
                            IsMonitorWindowVisible(tab) ? SampleMetricsOnceAsync(tab, token) : Task.CompletedTask,
                            LoadServicesInternalAsync(tab, token)).ConfigureAwait(false);
                        await _externalEditorService.NotifyWorkspaceReconnectedAsync(tab.Host.HostId, data.SessionId).ConfigureAwait(false);
                        break;
                    }

                    if (reconnectResult.Data is { HostKeyMismatch: true } mismatch)
                    {
                        // 安全告警：主机指纹发生变化，立即中止自动重连并提示用户核验
                        PostToUi(() =>
                        {
                            tab.IsAutoReconnecting = false;
                            tab.State = ConnectionState.Disconnected;
                            ShowDialog(
                                "主机指纹变化 — 已阻断自动重连",
                                $"服务器 {tab.Name}（{tab.AddressDisplay}）的远端主机密钥发生变化，已停止自动重连。\n\n" +
                                $"本地已信任指纹：{mismatch.ExpectedFingerprintSha256}\n" +
                                $"远端当前指纹：{mismatch.HostKeySha256Fingerprint}");
                        });
                        return;
                    }

                    await Task.Delay(AutoReconnectInterval, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 心跳后台异常不得崩溃进程
        }
    }

    private void RestartMetricsPollingIfConnected(WorkspaceTabViewModel tab)
    {
        StopMetricsPolling();
        if (!tab.IsConnected || tab.SessionId == Guid.Empty) return;

        _metricsLoopCts = new CancellationTokenSource();
        var token = _metricsLoopCts.Token;
        _ = RunMetricsLoopAsync(tab, token);
        _ = RunDirectoryAutoRefreshLoopAsync(tab, token);
    }

    private bool IsMonitorWindowVisible(WorkspaceTabViewModel tab)
    {
        if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows)) return false;
        return windows.Any(w => string.Equals(w.WindowKey, "monitor", StringComparison.Ordinal) && w.IsVisibleOnDesktop);
    }

    private async Task RunMetricsLoopAsync(WorkspaceTabViewModel tab, CancellationToken token)
    {
        var intervalSec = Math.Clamp(MonitorRefreshIntervalSeconds, 1, 30);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSec));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!tab.IsConnected || ActiveWorkspace?.WorkspaceId != tab.WorkspaceId)
                {
                    break;
                }

                // 仅当活动监视器窗口处于打开且未最小化状态时才执行后台采样，避免无意义的远端开销
                if (IsMonitorPaused || !IsMonitorWindowVisible(tab))
                {
                    continue;
                }

                await SampleMetricsOnceAsync(tab, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 中心后台定时任务：每 5 秒静默刷新当前活跃工作区中可见的文件管理器目录（同路径去重、无变化零重绘、不打断重命名）。
    /// </summary>
    private async Task RunDirectoryAutoRefreshLoopAsync(WorkspaceTabViewModel tab, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!tab.IsConnected || ActiveWorkspace?.WorkspaceId != tab.WorkspaceId)
                {
                    break;
                }

                await SilentRefreshOpenDirectoriesOnceAsync(tab, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task SilentRefreshOpenDirectoriesOnceAsync(WorkspaceTabViewModel tab, CancellationToken cancellationToken)
    {
        if (!tab.IsConnected || tab.SessionId == Guid.Empty) return;
        if (ActiveWorkspace?.WorkspaceId != tab.WorkspaceId) return;
        if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId, out var windows)) return;

        var openFileWindows = windows
            .Where(w => w.IsFileManager && w.IsVisibleOnDesktop && !w.IsInlineRenaming)
            .ToArray();
        if (openFileWindows.Length == 0) return;

        // 同一轮定时刷新中，多个窗口打开相同路径仅发起一次 SFTP 查询
        var groups = openFileWindows.GroupBy(w => w.CurrentPath, StringComparer.Ordinal).ToArray();
        var activeFileWindow = GetActiveFileManagerWindow(tab);

        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!tab.IsConnected || ActiveWorkspace?.WorkspaceId != tab.WorkspaceId) return;

            var path = group.Key;
            OperationResult<RemoteDirectoryListing> result;
            try
            {
                result = await _sshSessionManager.ListDirectoryAsync(tab.SessionId, path, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 静默刷新遇到临时网络抖动时不弹窗、不清空现有列表
                continue;
            }

            if (result.Status != OperationStatus.Ok || result.Data is null)
            {
                continue;
            }

            var latestEntries = result.Data.Entries;
            var emptyMessage = latestEntries.Count == 0 ? "当前目录为空。" : null;

            foreach (var win in group)
            {
                // 若期间窗口已切换路径、关闭或正在内联重命名，跳过避免打断用户
                if (!win.IsVisibleOnDesktop || win.IsInlineRenaming ||
                    !string.Equals(win.CurrentPath, path, StringComparison.Ordinal))
                {
                    continue;
                }

                // 目录内容完全未变化时零更新、零闪烁
                if (AreFileListsEqual(win.Files, latestEntries))
                {
                    continue;
                }

                var previousSelectedName = win.SelectedFile?.Name;
                win.Files = latestEntries;
                win.FileManagerMessage = emptyMessage;
                win.SelectedFile = previousSelectedName is not null
                    ? latestEntries.FirstOrDefault(e => string.Equals(e.Name, previousSelectedName, StringComparison.Ordinal))
                    : null;

                if (ReferenceEquals(win, activeFileWindow))
                {
                    tab.Files = latestEntries;
                    tab.FileManagerMessage = emptyMessage;
                    if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
                    {
                        SelectedFile = win.SelectedFile;
                    }
                }
            }
        }
    }

    private static bool AreFileListsEqual(IReadOnlyList<RemoteFileEntry> current, IReadOnlyList<RemoteFileEntry> next)
    {
        if (ReferenceEquals(current, next)) return true;
        if (current.Count != next.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            if (current[i] != next[i]) return false;
        }

        return true;
    }

    private void StopMetricsPolling()
    {
        try { _metricsLoopCts?.Cancel(); } catch (ObjectDisposedException) { }
        _metricsLoopCts?.Dispose();
        _metricsLoopCts = null;
    }

    private WorkspaceTabViewModel EnsureWorkspaceForHost(HostProfile host)
    {
        var existing = Workspaces.FirstOrDefault(w => w.Host.HostId == host.HostId);
        if (existing is not null) return existing;

        var tabVm = new WorkspaceTabViewModel(host, WindowId);
        Workspaces.Add(tabVm);

        var windows = VirtualWindowFactory
            .CreateDefaultWindows(host)
            .Select(w => CreateWorkspaceWindow(tabVm, w));
        _windowsByWorkspace[tabVm.WorkspaceId] = new ObservableCollection<VirtualWindowViewModel>(windows);
        CenterInitialFileWindow(tabVm);
        return tabVm;
    }

    private void CancelPendingTestConnection()
    {
        try { _testConnectionCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void ResetTestConnectionState()
    {
        IsTestConnectionSuccess = false;
        TestConnectionFeedback = null;
        TestConnectionFingerprint = null;
    }

    private CreateHostRequest BuildCreateHostRequest(int port)
    {
        var env = SelectedEnvironmentIndex switch
        {
            0 => ServerEnvironment.Production,
            1 => ServerEnvironment.Staging,
            2 => ServerEnvironment.Development,
            _ => ServerEnvironment.Database
        };
        var auth = SelectedAuthTypeIndex == 1 ? AuthType.PrivateKey : AuthType.Password;

        return new CreateHostRequest(
            Name: string.IsNullOrWhiteSpace(NewHostName) ? NewHostAddress.Trim() : NewHostName,
            Address: NewHostAddress,
            Port: port,
            Username: NewHostUsername,
            AuthType: auth,
            Environment: env,
            GroupName: NewHostGroupName,
            IsFavorite: NewHostIsFavorite,
            PrivateKeyPath: IsPrivateKeyAuth ? NewHostPrivateKeyPath : null,
            Secret: NewHostSecret,
            SaveCredentialToKeychain: NewHostSaveCredential);
    }
}
