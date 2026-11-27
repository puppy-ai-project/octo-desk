using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OctoDesk.Application.Services;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.ViewModels;

/// <summary>
/// 主桌面外壳 ViewModel（纯真实数据模式：从本地 SQLite 加载服务器，所有目录/监控/服务均来自真实 SSH/SFTP 会话）。
/// </summary>
public sealed partial class DesktopShellViewModel : ObservableObject, IDisposable
{
    private readonly ISshSessionManager _sshSessionManager;
    private readonly HostManagementService _hostManagementService;
    private readonly Dictionary<Guid, ObservableCollection<VirtualWindowViewModel>> _windowsByWorkspace = [];
    private CancellationTokenSource? _testConnectionCts;
    private CancellationTokenSource? _metricsLoopCts;
    private int _topZIndex = 30;
    private string? _pendingActionUnit;
    private string? _pendingActionType;

    public DesktopShellViewModel(
        ISshSessionManager sshSessionManager,
        HostManagementService hostManagementService)
    {
        _sshSessionManager = sshSessionManager;
        _hostManagementService = hostManagementService;

        WindowId = Guid.NewGuid();
        Workspaces = [];
        SavedHosts = [];
        ActiveWindows = [];
        Transfers = [];
    }

    public Guid WindowId { get; }
    public string CredentialProviderHint => $"将密码/口令安全保存到系统凭据库（{_hostManagementService.CredentialProviderName}），不在本地数据库存明文";

    public ObservableCollection<WorkspaceTabViewModel> Workspaces { get; }
    public ObservableCollection<HostProfile> SavedHosts { get; }
    public ObservableCollection<VirtualWindowViewModel> ActiveWindows { get; private set; }
    public ObservableCollection<TransferTaskItem> Transfers { get; }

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
    private bool _isServerManagerOpen;

    [ObservableProperty]
    private bool _isDarkTheme;

    // ===== 通用消息弹窗（DialogHost） =====
    [ObservableProperty]
    private bool _isDialogOpen;

    [ObservableProperty]
    private string _dialogTitle = string.Empty;

    [ObservableProperty]
    private string _dialogMessage = string.Empty;

    [ObservableProperty]
    private bool _isDialogConfirmMode;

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
    public int ActiveTransferCount => Transfers.Count;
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

            if (Workspaces.Count > 0)
            {
                SelectWorkspace(Workspaces[0]);
                IsServerManagerOpen = false;
            }
            else
            {
                ActiveWorkspace = null;
                IsServerManagerOpen = true;
            }
        }
        catch (Exception ex)
        {
            ShowDialog("读取本地服务器列表失败", ex.Message);
        }
    }

    [RelayCommand]
    public void OpenAddHostDialog()
    {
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
        var validationError = HostManagementService.ValidateHostRequest(request);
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
            var result = await _hostManagementService.AddHostAsync(request, cancellationToken);
            if (result.Status != OperationStatus.Ok || result.Data is null)
            {
                AddHostError = result.Error ?? "保存失败，请检查输入信息。";
                return;
            }

            var savedHost = result.Data;
            var transientSecret = NewHostSecret;
            NewHostSecret = string.Empty;
            IsAddHostDialogOpen = false;

            SavedHosts.Insert(0, savedHost);
            OnPropertyChanged(nameof(SavedHostCount));
            OnPropertyChanged(nameof(HasNoSavedHosts));

            var tab = EnsureWorkspaceForHost(savedHost);
            SelectWorkspace(tab);

            // 保存后若用户已提供密码/凭据，立即发起真实连接（首次主机将弹出指纹确认）
            if (!string.IsNullOrEmpty(transientSecret) || savedHost.CredentialRef is not null || savedHost.AuthType == AuthType.PrivateKey)
            {
                await ConnectWorkspaceInternalAsync(tab, transientSecret, trustHostKey: false, cancellationToken);
            }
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
    public void SelectWorkspace(WorkspaceTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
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
        }

        SelectedFile = tab.Files.FirstOrDefault();
        SelectedService = tab.Services.FirstOrDefault();

        RestartMetricsPollingIfConnected(tab);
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
        if (ActiveWorkspace is null)
        {
            return;
        }

        StopMetricsPolling();
        if (ActiveWorkspace.SessionId != Guid.Empty)
        {
            await _sshSessionManager.DisconnectAsync(ActiveWorkspace.SessionId, cancellationToken);
        }

        ActiveWorkspace.SessionId = Guid.Empty;
        ActiveWorkspace.State = ConnectionState.Disconnected;
        ActiveWorkspace.LatencyMs = null;
        ActiveWorkspace.CpuSummary = "未知";
        ActiveWorkspace.MemorySummary = "未知";
        ActiveWorkspace.DiskSummary = "未知";
    }

    // ===== 真实文件管理器导航命令 =====
    [RelayCommand]
    public async Task NavigateToPathAsync(string? path)
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await LoadDirectoryInternalAsync(ActiveWorkspace, path, pushHistory: true, CancellationToken.None);
    }

    [RelayCommand]
    public async Task NavigateHomeAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        await LoadDirectoryInternalAsync(ActiveWorkspace, ActiveWorkspace.HomeDirectory, pushHistory: true, CancellationToken.None);
    }

    [RelayCommand]
    public async Task NavigateBackAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        var prev = ActiveWorkspace.TryMoveBack();
        if (prev is not null)
        {
            await LoadDirectoryInternalAsync(ActiveWorkspace, prev, pushHistory: false, CancellationToken.None);
        }
    }

    [RelayCommand]
    public async Task NavigateForwardAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        var next = ActiveWorkspace.TryMoveForward();
        if (next is not null)
        {
            await LoadDirectoryInternalAsync(ActiveWorkspace, next, pushHistory: false, CancellationToken.None);
        }
    }

    [RelayCommand]
    public async Task RefreshCurrentDirectoryAsync()
    {
        if (ActiveWorkspace is null || !ActiveWorkspace.IsConnected) return;
        await LoadDirectoryInternalAsync(ActiveWorkspace, ActiveWorkspace.CurrentPath, pushHistory: false, CancellationToken.None);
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

        var nextPath = ActiveWorkspace.CurrentPath == "/"
            ? "/" + entry.Name
            : $"{ActiveWorkspace.CurrentPath}/{entry.Name}";
        await LoadDirectoryInternalAsync(ActiveWorkspace, nextPath, pushHistory: true, CancellationToken.None);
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
        IsDialogConfirmMode = true;
        DialogTitle = $"确认执行服务操作：{actionName}";
        DialogMessage =
            $"目标服务器：{ActiveWorkspace.Name}（{ActiveWorkspace.AddressDisplay}）\n" +
            $"服务单元：{_pendingActionUnit}\n" +
            $"预计命令：systemctl {actionName} -- {_pendingActionUnit}\n\n" +
            "该操作将直接作用于远端服务器，请确认是否继续。";
        IsDialogOpen = true;
    }

    [RelayCommand]
    public async Task ConfirmDialogActionAsync(CancellationToken cancellationToken)
    {
        IsDialogOpen = false;
        if (!IsDialogConfirmMode || ActiveWorkspace is null || _pendingActionUnit is null || _pendingActionType is null)
        {
            IsDialogConfirmMode = false;
            return;
        }

        var unit = _pendingActionUnit;
        var action = _pendingActionType;
        _pendingActionUnit = null;
        _pendingActionType = null;
        IsDialogConfirmMode = false;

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

        target.IsOpen = true;
        target.IsMinimized = false;
        target.IsFocused = true;
        target.ZIndex = ++_topZIndex;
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
        window.IsMinimized = true;
        window.IsFocused = false;
    }

    [RelayCommand]
    public void ToggleMaximizeWindow(VirtualWindowViewModel? window)
    {
        if (window is null) return;
        window.IsMaximized = !window.IsMaximized;
        OpenOrFocusWindow(window.WindowKey);
    }

    [RelayCommand]
    public void CloseVirtualWindow(VirtualWindowViewModel? window)
    {
        if (window is null) return;
        window.IsOpen = false;
        window.IsMinimized = false;
        window.IsMaximized = false;
        window.IsFocused = false;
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
            viewportHeight);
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
            viewportHeight);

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
        if (IsServerManagerOpen) IsTaskCenterOpen = false;
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        ThemeChanged?.Invoke(IsDarkTheme);
    }

    public void ShowDialog(string title, string message)
    {
        IsDialogConfirmMode = false;
        DialogTitle = title;
        DialogMessage = message;
        IsDialogOpen = true;
    }

    [RelayCommand]
    public void CloseDialog()
    {
        IsDialogConfirmMode = false;
        _pendingActionUnit = null;
        _pendingActionType = null;
        IsDialogOpen = false;
    }

    public void Dispose()
    {
        CancelPendingTestConnection();
        StopMetricsPolling();
    }

    private async Task ConnectWorkspaceInternalAsync(
        WorkspaceTabViewModel tab,
        string? runtimeSecret,
        bool trustHostKey,
        CancellationToken cancellationToken)
    {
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

            tab.State = ConnectionState.Ready;

            await Task.WhenAll(
                LoadRemoteSettingsInternalAsync(tab, cancellationToken),
                LoadDirectoryInternalAsync(tab, tab.HomeDirectory, pushHistory: true, cancellationToken),
                SampleMetricsOnceAsync(tab, cancellationToken),
                LoadServicesInternalAsync(tab, cancellationToken));

            RestartMetricsPollingIfConnected(tab);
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
            tab.ApplyRemoteSettings(result.Data);
        }
    }

    private async Task LoadDirectoryInternalAsync(
        WorkspaceTabViewModel tab,
        string path,
        bool pushHistory,
        CancellationToken cancellationToken)
    {
        var result = await _sshSessionManager.ListDirectoryAsync(tab.SessionId, path, cancellationToken);
        if (result.Status != OperationStatus.Ok || result.Data is null)
        {
            tab.FileManagerMessage = result.Error ?? "读取目录失败。";
            return;
        }

        tab.RecordPathVisit(result.Data.CurrentPath, pushHistory);
        // 原子整体替换文件列表，避免逐条 Add 触发多次重绘导致列表闪烁
        tab.Files = result.Data.Entries;

        tab.FileManagerMessage = tab.Files.Count == 0 ? "当前目录为空。" : null;
        if (ActiveWorkspace?.WorkspaceId == tab.WorkspaceId)
        {
            SelectedFile = tab.Files.FirstOrDefault();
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

    private async Task SampleMetricsOnceAsync(WorkspaceTabViewModel tab, CancellationToken cancellationToken)
    {
        if (!tab.IsConnected || tab.SessionId == Guid.Empty) return;

        var result = await _sshSessionManager.SampleMetricsAsync(tab.SessionId, cancellationToken);
        if (result.Status == OperationStatus.Ok && result.Data is not null)
        {
            tab.ApplyMetrics(result.Data);
        }
    }

    private void RestartMetricsPollingIfConnected(WorkspaceTabViewModel tab)
    {
        StopMetricsPolling();
        if (!tab.IsConnected || tab.SessionId == Guid.Empty) return;

        _metricsLoopCts = new CancellationTokenSource();
        var token = _metricsLoopCts.Token;
        _ = RunMetricsLoopAsync(tab, token);
    }

    private async Task RunMetricsLoopAsync(WorkspaceTabViewModel tab, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!tab.IsConnected || ActiveWorkspace?.WorkspaceId != tab.WorkspaceId)
                {
                    break;
                }

                await SampleMetricsOnceAsync(tab, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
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
            .Select(w => new VirtualWindowViewModel(w));
        _windowsByWorkspace[tabVm.WorkspaceId] = new ObservableCollection<VirtualWindowViewModel>(windows);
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
