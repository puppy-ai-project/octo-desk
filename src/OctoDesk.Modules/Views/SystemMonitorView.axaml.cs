using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Views;

/// <summary>
/// 活动监视器视图：提供「概览（4 大实时曲线 + Top 5 进程）」「进程（虚拟化列表 + 搜索排序 + TERM/KILL）」「磁盘与网络（全挂载点 + 吞吐趋势）」。
/// </summary>
public partial class SystemMonitorView : UserControl
{
    public static readonly StyledProperty<SystemMetricsSnapshot?> MetricsProperty =
        AvaloniaProperty.Register<SystemMonitorView, SystemMetricsSnapshot?>(nameof(Metrics));

    public static readonly StyledProperty<string> CpuSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(CpuSummary), "未知");

    public static readonly StyledProperty<string> MemorySummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(MemorySummary), "未知");

    public static readonly StyledProperty<string> DiskSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(DiskSummary), "未知");

    public static readonly StyledProperty<string> NetworkRxSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(NetworkRxSummary), "未知");

    public static readonly StyledProperty<string> NetworkTxSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(NetworkTxSummary), "未知");

    public static readonly StyledProperty<string> DiskReadSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(DiskReadSummary), "未知");

    public static readonly StyledProperty<string> DiskWriteSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(DiskWriteSummary), "未知");

    public static readonly StyledProperty<IReadOnlyList<double>?> CpuHistoryProperty =
        AvaloniaProperty.Register<SystemMonitorView, IReadOnlyList<double>?>(nameof(CpuHistory));

    public static readonly StyledProperty<IReadOnlyList<double>?> MemoryHistoryProperty =
        AvaloniaProperty.Register<SystemMonitorView, IReadOnlyList<double>?>(nameof(MemoryHistory));

    public static readonly StyledProperty<IReadOnlyList<double>?> NetworkRxHistoryProperty =
        AvaloniaProperty.Register<SystemMonitorView, IReadOnlyList<double>?>(nameof(NetworkRxHistory));

    public static readonly StyledProperty<IReadOnlyList<double>?> NetworkTxHistoryProperty =
        AvaloniaProperty.Register<SystemMonitorView, IReadOnlyList<double>?>(nameof(NetworkTxHistory));

    public static readonly StyledProperty<IReadOnlyList<double>?> DiskReadHistoryProperty =
        AvaloniaProperty.Register<SystemMonitorView, IReadOnlyList<double>?>(nameof(DiskReadHistory));

    public static readonly StyledProperty<IReadOnlyList<double>?> DiskWriteHistoryProperty =
        AvaloniaProperty.Register<SystemMonitorView, IReadOnlyList<double>?>(nameof(DiskWriteHistory));

    public static readonly StyledProperty<bool> IsStaleProperty =
        AvaloniaProperty.Register<SystemMonitorView, bool>(nameof(IsStale));

    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<SystemMonitorView, bool>(nameof(IsPaused));

    public static readonly StyledProperty<int> RefreshIntervalSecondsProperty =
        AvaloniaProperty.Register<SystemMonitorView, int>(nameof(RefreshIntervalSeconds), 3);

    public static readonly StyledProperty<string?> ActionFeedbackProperty =
        AvaloniaProperty.Register<SystemMonitorView, string?>(nameof(ActionFeedback));

    public static readonly StyledProperty<ICommand?> RefreshCommandProperty =
        AvaloniaProperty.Register<SystemMonitorView, ICommand?>(nameof(RefreshCommand));

    public static readonly StyledProperty<ICommand?> TogglePauseCommandProperty =
        AvaloniaProperty.Register<SystemMonitorView, ICommand?>(nameof(TogglePauseCommand));

    public static readonly StyledProperty<ICommand?> SetIntervalCommandProperty =
        AvaloniaProperty.Register<SystemMonitorView, ICommand?>(nameof(SetIntervalCommand));

    public static readonly StyledProperty<ICommand?> TerminateProcessCommandProperty =
        AvaloniaProperty.Register<SystemMonitorView, ICommand?>(nameof(TerminateProcessCommand));

    public static readonly StyledProperty<ICommand?> ForceKillProcessCommandProperty =
        AvaloniaProperty.Register<SystemMonitorView, ICommand?>(nameof(ForceKillProcessCommand));

    // 视图内部交互状态属性
    public static readonly DirectProperty<SystemMonitorView, int> SelectedTabIndexProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, int>(
            nameof(SelectedTabIndex),
            o => o._selectedTabIndex,
            (o, v) => o.SetSelectedTabIndex(v));

    public static readonly DirectProperty<SystemMonitorView, bool> IsOverviewTabProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(IsOverviewTab), o => o._selectedTabIndex == 0);

    public static readonly DirectProperty<SystemMonitorView, bool> IsProcessesTabProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(IsProcessesTab), o => o._selectedTabIndex == 1);

    public static readonly DirectProperty<SystemMonitorView, bool> IsDiskNetworkTabProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(IsDiskNetworkTab), o => o._selectedTabIndex == 2);

    public static readonly DirectProperty<SystemMonitorView, string> ProcessSearchQueryProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, string>(
            nameof(ProcessSearchQuery),
            o => o._processSearchQuery,
            (o, v) => o.SetProcessSearchQuery(v));

    public static readonly DirectProperty<SystemMonitorView, string> ProcessSortModeProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, string>(
            nameof(ProcessSortMode),
            o => o._processSortMode,
            (o, v) => o.SetProcessSortMode(v));

    public static readonly DirectProperty<SystemMonitorView, bool> IsSortByCpuProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(IsSortByCpu), o => o._processSortMode == "cpu");

    public static readonly DirectProperty<SystemMonitorView, bool> IsSortByMemoryProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(IsSortByMemory), o => o._processSortMode == "memory");

    public static readonly DirectProperty<SystemMonitorView, bool> IsSortByPidProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(IsSortByPid), o => o._processSortMode == "pid");

    public static readonly DirectProperty<SystemMonitorView, RemoteProcessEntry?> SelectedProcessProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, RemoteProcessEntry?>(
            nameof(SelectedProcess),
            o => o._selectedProcess,
            (o, v) => o.SetSelectedProcess(v));

    public static readonly DirectProperty<SystemMonitorView, bool> HasSelectedProcessProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, bool>(nameof(HasSelectedProcess), o => o._selectedProcess is not null);

    public static readonly DirectProperty<SystemMonitorView, string> ProcessCountSummaryProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, string>(nameof(ProcessCountSummary), o => o._processCountSummary);

    public static readonly DirectProperty<SystemMonitorView, string> PauseButtonTextProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, string>(nameof(PauseButtonText), o => o.IsPaused ? "继续" : "暂停");

    public static readonly DirectProperty<SystemMonitorView, string> RefreshIntervalDisplayProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, string>(nameof(RefreshIntervalDisplay), o => $"{o.RefreshIntervalSeconds} 秒");

    public static readonly DirectProperty<SystemMonitorView, IReadOnlyList<RemoteProcessEntry>> FilteredProcessesProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, IReadOnlyList<RemoteProcessEntry>>(nameof(FilteredProcesses), o => o._filteredProcesses);

    public static readonly DirectProperty<SystemMonitorView, IReadOnlyList<RemoteProcessEntry>> TopProcessesProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, IReadOnlyList<RemoteProcessEntry>>(nameof(TopProcesses), o => o._topProcesses);

    public static readonly DirectProperty<SystemMonitorView, IReadOnlyList<DiskMountInfo>> DiskMountsProperty =
        AvaloniaProperty.RegisterDirect<SystemMonitorView, IReadOnlyList<DiskMountInfo>>(nameof(DiskMounts), o => o._diskMounts);

    private int _selectedTabIndex;
    private string _processSearchQuery = string.Empty;
    private string _processSortMode = "cpu";
    private RemoteProcessEntry? _selectedProcess;
    private string? _selectedProcessKey;
    private string _processCountSummary = "0 个进程";
    private IReadOnlyList<RemoteProcessEntry> _filteredProcesses = [];
    private IReadOnlyList<RemoteProcessEntry> _topProcesses = [];
    private IReadOnlyList<DiskMountInfo> _diskMounts = [];
    private bool _topDirty;
    private bool _processesDirty;
    private bool _mountsDirty;

    public IReadOnlyList<RemoteProcessEntry> FilteredProcesses => _filteredProcesses;
    public IReadOnlyList<RemoteProcessEntry> TopProcesses => _topProcesses;
    public IReadOnlyList<DiskMountInfo> DiskMounts => _diskMounts;

    public SystemMonitorView()
    {
        InitializeComponent();
    }

    public SystemMetricsSnapshot? Metrics { get => GetValue(MetricsProperty); set => SetValue(MetricsProperty, value); }
    public string CpuSummary { get => GetValue(CpuSummaryProperty); set => SetValue(CpuSummaryProperty, value); }
    public string MemorySummary { get => GetValue(MemorySummaryProperty); set => SetValue(MemorySummaryProperty, value); }
    public string DiskSummary { get => GetValue(DiskSummaryProperty); set => SetValue(DiskSummaryProperty, value); }
    public string NetworkRxSummary { get => GetValue(NetworkRxSummaryProperty); set => SetValue(NetworkRxSummaryProperty, value); }
    public string NetworkTxSummary { get => GetValue(NetworkTxSummaryProperty); set => SetValue(NetworkTxSummaryProperty, value); }
    public string DiskReadSummary { get => GetValue(DiskReadSummaryProperty); set => SetValue(DiskReadSummaryProperty, value); }
    public string DiskWriteSummary { get => GetValue(DiskWriteSummaryProperty); set => SetValue(DiskWriteSummaryProperty, value); }
    public IReadOnlyList<double>? CpuHistory { get => GetValue(CpuHistoryProperty); set => SetValue(CpuHistoryProperty, value); }
    public IReadOnlyList<double>? MemoryHistory { get => GetValue(MemoryHistoryProperty); set => SetValue(MemoryHistoryProperty, value); }
    public IReadOnlyList<double>? NetworkRxHistory { get => GetValue(NetworkRxHistoryProperty); set => SetValue(NetworkRxHistoryProperty, value); }
    public IReadOnlyList<double>? NetworkTxHistory { get => GetValue(NetworkTxHistoryProperty); set => SetValue(NetworkTxHistoryProperty, value); }
    public IReadOnlyList<double>? DiskReadHistory { get => GetValue(DiskReadHistoryProperty); set => SetValue(DiskReadHistoryProperty, value); }
    public IReadOnlyList<double>? DiskWriteHistory { get => GetValue(DiskWriteHistoryProperty); set => SetValue(DiskWriteHistoryProperty, value); }
    public bool IsStale { get => GetValue(IsStaleProperty); set => SetValue(IsStaleProperty, value); }
    public bool IsPaused { get => GetValue(IsPausedProperty); set => SetValue(IsPausedProperty, value); }
    public int RefreshIntervalSeconds { get => GetValue(RefreshIntervalSecondsProperty); set => SetValue(RefreshIntervalSecondsProperty, value); }
    public string? ActionFeedback { get => GetValue(ActionFeedbackProperty); set => SetValue(ActionFeedbackProperty, value); }
    public ICommand? RefreshCommand { get => GetValue(RefreshCommandProperty); set => SetValue(RefreshCommandProperty, value); }
    public ICommand? TogglePauseCommand { get => GetValue(TogglePauseCommandProperty); set => SetValue(TogglePauseCommandProperty, value); }
    public ICommand? SetIntervalCommand { get => GetValue(SetIntervalCommandProperty); set => SetValue(SetIntervalCommandProperty, value); }
    public ICommand? TerminateProcessCommand { get => GetValue(TerminateProcessCommandProperty); set => SetValue(TerminateProcessCommandProperty, value); }
    public ICommand? ForceKillProcessCommand { get => GetValue(ForceKillProcessCommandProperty); set => SetValue(ForceKillProcessCommandProperty, value); }

    public int SelectedTabIndex { get => _selectedTabIndex; set => SetSelectedTabIndex(value); }
    public bool IsOverviewTab => _selectedTabIndex == 0;
    public bool IsProcessesTab => _selectedTabIndex == 1;
    public bool IsDiskNetworkTab => _selectedTabIndex == 2;
    public string ProcessSearchQuery { get => _processSearchQuery; set => SetProcessSearchQuery(value); }
    public string ProcessSortMode { get => _processSortMode; set => SetProcessSortMode(value); }
    public bool IsSortByCpu => _processSortMode == "cpu";
    public bool IsSortByMemory => _processSortMode == "memory";
    public bool IsSortByPid => _processSortMode == "pid";
    public RemoteProcessEntry? SelectedProcess { get => _selectedProcess; set => SetSelectedProcess(value); }
    public bool HasSelectedProcess => _selectedProcess is not null;
    public string ProcessCountSummary => _processCountSummary;
    public string PauseButtonText => IsPaused ? "继续" : "暂停";
    public string RefreshIntervalDisplay => $"{RefreshIntervalSeconds} 秒";

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == MetricsProperty)
        {
            _topDirty = true;
            _processesDirty = true;
            _mountsDirty = true;
            if (IsVisible)
            {
                SyncActiveTabCollections();
            }
        }
        else if (change.Property == IsVisibleProperty && IsVisible)
        {
            SyncActiveTabCollections();
        }
        else if (change.Property == IsPausedProperty)
        {
            RaisePropertyChanged(PauseButtonTextProperty, !IsPaused ? "继续" : "暂停", PauseButtonText);
        }
        else if (change.Property == RefreshIntervalSecondsProperty)
        {
            RaisePropertyChanged(RefreshIntervalDisplayProperty, string.Empty, RefreshIntervalDisplay);
        }
    }

    private void SetSelectedTabIndex(int value)
    {
        var clamped = Math.Clamp(value, 0, 2);
        if (_selectedTabIndex == clamped) return;
        var oldOverview = IsOverviewTab;
        var oldProcesses = IsProcessesTab;
        var oldDiskNet = IsDiskNetworkTab;
        SetAndRaise(SelectedTabIndexProperty, ref _selectedTabIndex, clamped);
        RaisePropertyChanged(IsOverviewTabProperty, oldOverview, IsOverviewTab);
        RaisePropertyChanged(IsProcessesTabProperty, oldProcesses, IsProcessesTab);
        RaisePropertyChanged(IsDiskNetworkTabProperty, oldDiskNet, IsDiskNetworkTab);
        if (IsVisible)
        {
            SyncActiveTabCollections();
        }
    }

    private void SetProcessSearchQuery(string value)
    {
        var next = value ?? string.Empty;
        if (string.Equals(_processSearchQuery, next, StringComparison.Ordinal)) return;
        SetAndRaise(ProcessSearchQueryProperty, ref _processSearchQuery, next);
        RebuildFilteredProcesses(preserveScrollPosition: false);
    }

    private void SetProcessSortMode(string value)
    {
        var next = string.IsNullOrWhiteSpace(value) ? "cpu" : value;
        if (string.Equals(_processSortMode, next, StringComparison.Ordinal)) return;
        var oldCpu = IsSortByCpu;
        var oldMem = IsSortByMemory;
        var oldPid = IsSortByPid;
        SetAndRaise(ProcessSortModeProperty, ref _processSortMode, next);
        RaisePropertyChanged(IsSortByCpuProperty, oldCpu, IsSortByCpu);
        RaisePropertyChanged(IsSortByMemoryProperty, oldMem, IsSortByMemory);
        RaisePropertyChanged(IsSortByPidProperty, oldPid, IsSortByPid);
        RebuildFilteredProcesses(preserveScrollPosition: false);
    }

    private void SetSelectedProcess(RemoteProcessEntry? value)
    {
        var oldHas = HasSelectedProcess;
        SetAndRaise(SelectedProcessProperty, ref _selectedProcess, value);
        _selectedProcessKey = value?.UniqueKey;
        RaisePropertyChanged(HasSelectedProcessProperty, oldHas, HasSelectedProcess);
    }

    private void SyncActiveTabCollections()
    {
        var snapshot = Metrics;

        if (_selectedTabIndex == 0 && _topDirty)
        {
            _topDirty = false;
            var nextTop = snapshot?.Processes is { Count: > 0 } allProcs
                ? (IReadOnlyList<RemoteProcessEntry>)allProcs
                    .OrderByDescending(p => p.CpuPercent)
                    .ThenByDescending(p => p.MemoryPercent)
                    .Take(5)
                    .ToList()
                : [];
            SetAndRaise(TopProcessesProperty, ref _topProcesses, nextTop);
        }
        else if (_selectedTabIndex == 1 && _processesDirty)
        {
            _processesDirty = false;
            RebuildFilteredProcesses();
        }
        else if (_selectedTabIndex == 2 && _mountsDirty)
        {
            _mountsDirty = false;
            var nextMounts = snapshot?.DiskMounts is { Count: > 0 } mounts
                ? (IReadOnlyList<DiskMountInfo>)mounts.ToList()
                : [];
            SetAndRaise(DiskMountsProperty, ref _diskMounts, nextMounts);
        }
    }

    private void RebuildFilteredProcesses(bool preserveScrollPosition = true)
    {
        var scrollViewer = preserveScrollPosition
            ? ProcessListBox?.Scroll as ScrollViewer ?? ProcessListBox?.FindDescendantOfType<ScrollViewer>()
            : null;
        var savedOffset = scrollViewer?.Offset;

        var allProcs = Metrics?.Processes ?? [];
        IEnumerable<RemoteProcessEntry> query = allProcs;

        var keyword = _processSearchQuery.Trim();
        if (!string.IsNullOrEmpty(keyword))
        {
            query = query.Where(p =>
                p.Pid.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                p.User.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                p.Command.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        query = _processSortMode switch
        {
            "memory" => query.OrderByDescending(p => p.MemoryPercent).ThenByDescending(p => p.RssBytes),
            "pid" => query.OrderBy(p => p.Pid),
            _ => query.OrderByDescending(p => p.CpuPercent).ThenByDescending(p => p.MemoryPercent)
        };

        var list = query.ToList();
        var previousKey = _selectedProcessKey;

        // 单次原子替换列表引用，避免逐条 Add 触发上百次 UI 集合重排
        SetAndRaise(FilteredProcessesProperty, ref _filteredProcesses, list);

        // 保持 PID + StartTime 稳定选中，避免刷新时选中错位
        if (!string.IsNullOrEmpty(previousKey))
        {
            var matched = list.FirstOrDefault(p => string.Equals(p.UniqueKey, previousKey, StringComparison.Ordinal));
            SetSelectedProcess(matched);
        }

        var nextSummary = string.IsNullOrEmpty(keyword)
            ? $"共 {allProcs.Count} 个活跃进程"
            : $"匹配 {list.Count} / {allProcs.Count} 个进程";
        SetAndRaise(ProcessCountSummaryProperty, ref _processCountSummary, nextSummary);

        // 刷新后恢复滚动条位置（按最新内容高度钳制，避免跳回顶部）
        if (scrollViewer is not null && savedOffset is { } offset && (offset.X > 0 || offset.Y > 0))
        {
            Dispatcher.UIThread.Post(() =>
            {
                var maxX = Math.Max(0, scrollViewer.Extent.Width - scrollViewer.Viewport.Width);
                var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                scrollViewer.Offset = new Vector(
                    Math.Clamp(offset.X, 0, maxX),
                    Math.Clamp(offset.Y, 0, maxY));
            }, DispatcherPriority.Loaded);
        }
    }

    private void OnSelectOverviewTabClick(object? sender, RoutedEventArgs e) => SelectedTabIndex = 0;
    private void OnSelectProcessesTabClick(object? sender, RoutedEventArgs e) => SelectedTabIndex = 1;
    private void OnSelectDiskNetworkTabClick(object? sender, RoutedEventArgs e) => SelectedTabIndex = 2;

    private void OnSortByCpuClick(object? sender, RoutedEventArgs e) => ProcessSortMode = "cpu";
    private void OnSortByMemoryClick(object? sender, RoutedEventArgs e) => ProcessSortMode = "memory";
    private void OnSortByPidClick(object? sender, RoutedEventArgs e) => ProcessSortMode = "pid";

    private void OnTopProcessRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RemoteProcessEntry proc })
        {
            SelectedTabIndex = 1;
            SetSelectedProcess(proc);
        }
    }

    private void OnIntervalOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        var secText = control.Tag as string;
        var popup = control.FindAncestorOfType<Popup>()
            ?? (control.GetVisualRoot() as PopupRoot)?.Parent as Popup;
        popup?.Close();

        if (!string.IsNullOrWhiteSpace(secText) && SetIntervalCommand?.CanExecute(secText) == true)
        {
            SetIntervalCommand.Execute(secText);
        }
    }

    private CancellationTokenSource? _copyFeedbackCts;

    private async void OnCopySelectedProcessCommandClick(object? sender, RoutedEventArgs e)
    {
        var command = SelectedProcess?.Command;
        if (string.IsNullOrWhiteSpace(command)) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            await clipboard.SetTextAsync(command);
            if (CopyCommandFeedbackText is null) return;

            _copyFeedbackCts?.Cancel();
            _copyFeedbackCts?.Dispose();
            var cts = new CancellationTokenSource();
            _copyFeedbackCts = cts;

            CopyCommandFeedbackText.IsVisible = true;
            await Task.Delay(1500, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                CopyCommandFeedbackText.IsVisible = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 剪贴板不可用时静默忽略
        }
    }
}
