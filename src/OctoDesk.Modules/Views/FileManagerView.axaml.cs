using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OctoDesk.Core.Models;
using OctoDesk.Modules.Services;

namespace OctoDesk.Modules.Views;

public partial class FileManagerView : UserControl
{
    public static readonly StyledProperty<IEnumerable<RemoteFileEntry>?> FilesProperty =
        AvaloniaProperty.Register<FileManagerView, IEnumerable<RemoteFileEntry>?>(nameof(Files));

    public static readonly StyledProperty<RemoteFileEntry?> SelectedFileProperty =
        AvaloniaProperty.Register<FileManagerView, RemoteFileEntry?>(nameof(SelectedFile));

    public static readonly StyledProperty<IEnumerable<PathBreadcrumbSegment>?> BreadcrumbsProperty =
        AvaloniaProperty.Register<FileManagerView, IEnumerable<PathBreadcrumbSegment>?>(nameof(Breadcrumbs));

    public static readonly StyledProperty<string> CurrentPathProperty =
        AvaloniaProperty.Register<FileManagerView, string>(nameof(CurrentPath), "/");

    public static readonly StyledProperty<string> CurrentDirectoryNameProperty =
        AvaloniaProperty.Register<FileManagerView, string>(nameof(CurrentDirectoryName), "/");

    public static readonly StyledProperty<string?> StatusMessageProperty =
        AvaloniaProperty.Register<FileManagerView, string?>(nameof(StatusMessage));

    public static readonly StyledProperty<ICommand?> NavigateCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(NavigateCommand));

    public static readonly StyledProperty<ICommand?> GoHomeCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(GoHomeCommand));

    public static readonly StyledProperty<ICommand?> GoBackCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(GoBackCommand));

    public static readonly StyledProperty<ICommand?> GoForwardCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(GoForwardCommand));

    public static readonly StyledProperty<bool> CanGoBackProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(CanGoBack), false);

    public static readonly StyledProperty<bool> CanGoForwardProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(CanGoForward), false);

    public static readonly StyledProperty<ICommand?> RefreshCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(RefreshCommand));

    public static readonly StyledProperty<ICommand?> NewWindowCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(NewWindowCommand));

    public static readonly StyledProperty<ICommand?> OpenEntryCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(OpenEntryCommand));

    public static readonly StyledProperty<bool> IsGridViewProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(IsGridView), false);

    public static readonly StyledProperty<bool> IsListViewProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(IsListView), true);

    public static readonly StyledProperty<bool> ShowHiddenFilesProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(ShowHiddenFiles), true);

    public static readonly StyledProperty<ICommand?> SettingsChangedCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(SettingsChangedCommand));

    public static readonly StyledProperty<ICommand?> UploadLocalPathsCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(UploadLocalPathsCommand));

    public static readonly StyledProperty<ICommand?> DownloadRemoteEntryCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(DownloadRemoteEntryCommand));

    public static readonly StyledProperty<Func<RemoteFileEntry, string, string?, Task<bool>>?> DownloadToDestinationHandlerProperty =
        AvaloniaProperty.Register<FileManagerView, Func<RemoteFileEntry, string, string?, Task<bool>>?>(nameof(DownloadToDestinationHandler));

    public static readonly StyledProperty<Func<RemoteFileEntry, string, Task<bool>>?> RenameEntryHandlerProperty =
        AvaloniaProperty.Register<FileManagerView, Func<RemoteFileEntry, string, Task<bool>>?>(nameof(RenameEntryHandler));

    public static readonly StyledProperty<Func<bool, Task<RemoteFileEntry?>>?> CreateEntryHandlerProperty =
        AvaloniaProperty.Register<FileManagerView, Func<bool, Task<RemoteFileEntry?>>?>(nameof(CreateEntryHandler));

    public static readonly StyledProperty<bool> IsRemoteDragActiveProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(IsRemoteDragActive), false);

    public static readonly StyledProperty<bool> IsInlineRenamingProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(IsInlineRenaming), false);

    public static readonly StyledProperty<double> NameColumnWidthProperty =
        AvaloniaProperty.Register<FileManagerView, double>(nameof(NameColumnWidth), 240);

    public static readonly StyledProperty<double> SizeColumnWidthProperty =
        AvaloniaProperty.Register<FileManagerView, double>(nameof(SizeColumnWidth), 86);

    public static readonly StyledProperty<double> ModifiedColumnWidthProperty =
        AvaloniaProperty.Register<FileManagerView, double>(nameof(ModifiedColumnWidth), 146);

    public static readonly StyledProperty<double> PermissionsColumnWidthProperty =
        AvaloniaProperty.Register<FileManagerView, double>(nameof(PermissionsColumnWidth), 104);

    public static readonly StyledProperty<double> UidColumnWidthProperty =
        AvaloniaProperty.Register<FileManagerView, double>(nameof(UidColumnWidth), 60);

    public static readonly DirectProperty<FileManagerView, IReadOnlyList<RemoteFileEntry>> DisplayFilesProperty =
        AvaloniaProperty.RegisterDirect<FileManagerView, IReadOnlyList<RemoteFileEntry>>(
            nameof(DisplayFiles),
            o => o.DisplayFiles);

    private IReadOnlyList<RemoteFileEntry> _displayFiles = [];
    private RemoteFileEntry? _dragCandidateEntry;
    private Point _dragStartPoint;
    private bool _isDraggingRemoteEntry;

    private string? _resizingColumnKey;
    private double _columnResizeStartX;
    private double _columnResizeStartWidth;
    private bool _hasManualNameColumnWidth;

    private RemoteFileEntry? _renamingEntry;
    private TextBlock? _renamingLabel;
    private TextBox? _renamingTextBox;
    private bool _isCommittingRename;
    private CancellationTokenSource? _pendingClickRenameCts;

    public FileManagerView()
    {
        InitializeComponent();
        if (NewWindowShortcutLabel is not null)
        {
            NewWindowShortcutLabel.Text = NewWindowShortcutText;
        }
        DropTargetGrid.AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        DropTargetGrid.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        DropTargetGrid.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        DropTargetGrid.AddHandler(DragDrop.DropEvent, OnDrop);

        DropTargetGrid.AddHandler(PointerPressedEvent, OnFileAreaPointerPressed, RoutingStrategies.Tunnel);
        DropTargetGrid.AddHandler(PointerMovedEvent, OnFileAreaPointerMoved, RoutingStrategies.Tunnel);
        DropTargetGrid.AddHandler(PointerReleasedEvent, OnFileAreaPointerReleased, RoutingStrategies.Tunnel);
        DropTargetGrid.AddHandler(PointerCaptureLostEvent, OnFileAreaPointerCaptureLost, RoutingStrategies.Tunnel);
        DropTargetGrid.SizeChanged += OnDropTargetGridSizeChanged;

        // 监听整个文件管理器视图的 Tunnel 点击：重命名时点击任意空白处或其他区域均自动提交
        AddHandler(PointerPressedEvent, OnViewTunnelPointerPressed, RoutingStrategies.Tunnel);
    }

    public IReadOnlyList<RemoteFileEntry> DisplayFiles
    {
        get => _displayFiles;
        private set => SetAndRaise(DisplayFilesProperty, ref _displayFiles, value);
    }

    public IEnumerable<RemoteFileEntry>? Files { get => GetValue(FilesProperty); set => SetValue(FilesProperty, value); }
    public RemoteFileEntry? SelectedFile { get => GetValue(SelectedFileProperty); set => SetValue(SelectedFileProperty, value); }
    public IEnumerable<PathBreadcrumbSegment>? Breadcrumbs { get => GetValue(BreadcrumbsProperty); set => SetValue(BreadcrumbsProperty, value); }
    public string CurrentPath { get => GetValue(CurrentPathProperty); set => SetValue(CurrentPathProperty, value); }
    public string CurrentDirectoryName { get => GetValue(CurrentDirectoryNameProperty); set => SetValue(CurrentDirectoryNameProperty, value); }
    public string? StatusMessage { get => GetValue(StatusMessageProperty); set => SetValue(StatusMessageProperty, value); }
    public ICommand? NavigateCommand { get => GetValue(NavigateCommandProperty); set => SetValue(NavigateCommandProperty, value); }
    public ICommand? GoHomeCommand { get => GetValue(GoHomeCommandProperty); set => SetValue(GoHomeCommandProperty, value); }
    public ICommand? GoBackCommand { get => GetValue(GoBackCommandProperty); set => SetValue(GoBackCommandProperty, value); }
    public ICommand? GoForwardCommand { get => GetValue(GoForwardCommandProperty); set => SetValue(GoForwardCommandProperty, value); }
    public bool CanGoBack { get => GetValue(CanGoBackProperty); set => SetValue(CanGoBackProperty, value); }
    public bool CanGoForward { get => GetValue(CanGoForwardProperty); set => SetValue(CanGoForwardProperty, value); }
    public ICommand? RefreshCommand { get => GetValue(RefreshCommandProperty); set => SetValue(RefreshCommandProperty, value); }
    public ICommand? NewWindowCommand { get => GetValue(NewWindowCommandProperty); set => SetValue(NewWindowCommandProperty, value); }
    public string NewWindowShortcutText => OperatingSystem.IsMacOS() ? "⌘N" : "Ctrl+N";
    public ICommand? OpenEntryCommand { get => GetValue(OpenEntryCommandProperty); set => SetValue(OpenEntryCommandProperty, value); }
    public ICommand? SettingsChangedCommand { get => GetValue(SettingsChangedCommandProperty); set => SetValue(SettingsChangedCommandProperty, value); }
    public ICommand? UploadLocalPathsCommand { get => GetValue(UploadLocalPathsCommandProperty); set => SetValue(UploadLocalPathsCommandProperty, value); }
    public ICommand? DownloadRemoteEntryCommand { get => GetValue(DownloadRemoteEntryCommandProperty); set => SetValue(DownloadRemoteEntryCommandProperty, value); }
    public Func<RemoteFileEntry, string, string?, Task<bool>>? DownloadToDestinationHandler { get => GetValue(DownloadToDestinationHandlerProperty); set => SetValue(DownloadToDestinationHandlerProperty, value); }
    public Func<RemoteFileEntry, string, Task<bool>>? RenameEntryHandler { get => GetValue(RenameEntryHandlerProperty); set => SetValue(RenameEntryHandlerProperty, value); }
    public Func<bool, Task<RemoteFileEntry?>>? CreateEntryHandler { get => GetValue(CreateEntryHandlerProperty); set => SetValue(CreateEntryHandlerProperty, value); }
    public bool IsRemoteDragActive { get => GetValue(IsRemoteDragActiveProperty); set => SetValue(IsRemoteDragActiveProperty, value); }
    public bool IsInlineRenaming { get => GetValue(IsInlineRenamingProperty); set => SetValue(IsInlineRenamingProperty, value); }
    public double NameColumnWidth { get => GetValue(NameColumnWidthProperty); set => SetValue(NameColumnWidthProperty, value); }
    public double SizeColumnWidth { get => GetValue(SizeColumnWidthProperty); set => SetValue(SizeColumnWidthProperty, value); }
    public double ModifiedColumnWidth { get => GetValue(ModifiedColumnWidthProperty); set => SetValue(ModifiedColumnWidthProperty, value); }
    public double PermissionsColumnWidth { get => GetValue(PermissionsColumnWidthProperty); set => SetValue(PermissionsColumnWidthProperty, value); }
    public double UidColumnWidth { get => GetValue(UidColumnWidthProperty); set => SetValue(UidColumnWidthProperty, value); }

    public bool ShowHiddenFiles
    {
        get => GetValue(ShowHiddenFilesProperty);
        set => SetValue(ShowHiddenFilesProperty, value);
    }

    public bool IsGridView
    {
        get => GetValue(IsGridViewProperty);
        set
        {
            SetValue(IsGridViewProperty, value);
            SetValue(IsListViewProperty, !value);
        }
    }

    public bool IsListView
    {
        get => GetValue(IsListViewProperty);
        set
        {
            SetValue(IsListViewProperty, value);
            SetValue(IsGridViewProperty, !value);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilesProperty || change.Property == ShowHiddenFilesProperty)
        {
            RebuildDisplayFiles();
            if (change.Property == ShowHiddenFilesProperty && ToggleHiddenBtn is not null)
            {
                ToggleHiddenBtn.Opacity = ShowHiddenFiles ? 1.0 : 0.45;
            }
        }
        else if (change.Property == IsGridViewProperty)
        {
            SetValue(IsListViewProperty, !IsGridView);
            SyncViewModeButtons();
        }
        else if (change.Property == SelectedFileProperty && SelectedFile is not null)
        {
            if (IsListView)
            {
                FileListBox?.ScrollIntoView(SelectedFile);
            }
            else
            {
                FileGridBox?.ScrollIntoView(SelectedFile);
            }
        }
    }

    private void SyncViewModeButtons()
    {
        if (ListViewBtn is null || GridViewBtn is null) return;
        ListViewBtn.Classes.Set("active", !IsGridView);
        GridViewBtn.Classes.Set("active", IsGridView);
    }

    private void RebuildDisplayFiles()
    {
        if (Files is null)
        {
            DisplayFiles = [];
            return;
        }

        DisplayFiles = ShowHiddenFiles
            ? Files as IReadOnlyList<RemoteFileEntry> ?? Files.ToArray()
            : Files.Where(item => !item.IsHidden).ToArray();
    }

    private void OnSelectListViewClick(object? sender, RoutedEventArgs e)
    {
        if (!IsGridView) return;
        IsGridView = false;
        NotifySettingsChanged();
    }

    private void OnSelectGridViewClick(object? sender, RoutedEventArgs e)
    {
        if (IsGridView) return;
        IsGridView = true;
        NotifySettingsChanged();
    }

    private void OnToggleHiddenFilesClick(object? sender, RoutedEventArgs e)
    {
        ShowHiddenFiles = !ShowHiddenFiles;
        NotifySettingsChanged();
    }

    private void OnNewWindowMenuItemClick(object? sender, RoutedEventArgs e)
    {
        MoreMenuButton?.Flyout?.Hide();
        if (NewWindowCommand?.CanExecute(CurrentPath) == true)
        {
            NewWindowCommand.Execute(CurrentPath);
        }
    }

    private void NotifySettingsChanged()
    {
        if (SettingsChangedCommand?.CanExecute(null) == true)
        {
            SettingsChangedCommand.Execute(null);
        }
    }

    private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        CancelPendingClickRename();
        if (_renamingEntry is not null) return;

        if (SelectedFile is not null && OpenEntryCommand?.CanExecute(SelectedFile) == true)
        {
            OpenEntryCommand.Execute(SelectedFile);
        }
    }

    private void OnFileListKeyDown(object? sender, KeyEventArgs e)
    {
        if (_renamingEntry is not null) return;
        if (e.Key is Key.Enter or Key.Return && SelectedFile is not null)
        {
            BeginInlineRename(SelectedFile);
            e.Handled = true;
        }
    }

    private void OnRenameSelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedFile is not null)
        {
            BeginInlineRename(SelectedFile);
        }
    }

    private void OnFileAreaContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control targetControl) return;

        var listBoxItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (listBoxItem?.DataContext is RemoteFileEntry entry)
        {
            SelectedFile = entry;
            if (Resources.TryGetValue("ItemContextMenu", out var itemMenuObj) && itemMenuObj is ContextMenu itemMenu)
            {
                itemMenu.Open(targetControl);
                e.Handled = true;
            }
        }
        else
        {
            if (Resources.TryGetValue("EmptyAreaContextMenu", out var emptyMenuObj) && emptyMenuObj is ContextMenu emptyMenu)
            {
                emptyMenu.Open(targetControl);
                e.Handled = true;
            }
        }
    }

    private async void OnCreateFolderContextClick(object? sender, RoutedEventArgs e)
    {
        await CreateAndBeginRenameAsync(isDirectory: true);
    }

    private async void OnCreateFileContextClick(object? sender, RoutedEventArgs e)
    {
        await CreateAndBeginRenameAsync(isDirectory: false);
    }

    private async Task CreateAndBeginRenameAsync(bool isDirectory)
    {
        if (CreateEntryHandler is null) return;
        try
        {
            var created = await CreateEntryHandler(isDirectory);
            if (created is not null)
            {
                Dispatcher.UIThread.Post(() => BeginInlineRename(created), DispatcherPriority.Loaded);
            }
        }
        catch
        {
        }
    }

    private void OnRenameTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            _ = CommitInlineRenameAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelInlineRename();
        }
    }

    private void OnRenameTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_renamingEntry is not null && !_isCommittingRename)
        {
            _ = CommitInlineRenameAsync();
        }
    }

    private void BeginInlineRename(RemoteFileEntry entry)
    {
        CancelPendingClickRename();
        CancelInlineRename();

        var activeListBox = IsListView ? FileListBox : FileGridBox;
        if (activeListBox is null) return;

        var container = activeListBox.ContainerFromItem(entry) as Visual;
        if (container is null) return;

        var label = container.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(tb => tb.Tag is string tag && tag == "FileNameLabel");
        var textBox = container.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(tb => tb.Name == "RenameTextBox");

        if (label is null || textBox is null) return;

        _renamingEntry = entry;
        _renamingLabel = label;
        _renamingTextBox = textBox;
        _isCommittingRename = false;
        IsInlineRenaming = true;

        label.IsVisible = false;
        textBox.Text = entry.Name;
        textBox.IsVisible = true;

        Dispatcher.UIThread.Post(() =>
        {
            if (_renamingTextBox != textBox) return;
            textBox.Focus();

            // 选中主文件名（不含扩展名），目录或无扩展名则全选
            if (!entry.IsDirectory)
            {
                var lastDot = entry.Name.LastIndexOf('.');
                if (lastDot > 0)
                {
                    textBox.SelectionStart = 0;
                    textBox.SelectionEnd = lastDot;
                    return;
                }
            }

            textBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private async Task CommitInlineRenameAsync()
    {
        if (_renamingEntry is null || _renamingTextBox is null || _isCommittingRename)
        {
            return;
        }

        _isCommittingRename = true;
        var entry = _renamingEntry;
        var newName = (_renamingTextBox.Text ?? string.Empty).Trim();

        RestoreRenameVisuals();

        try
        {
            if (!string.IsNullOrEmpty(newName) &&
                !string.Equals(newName, entry.Name, StringComparison.Ordinal) &&
                RenameEntryHandler is not null)
            {
                await RenameEntryHandler(entry, newName);
            }
        }
        finally
        {
            _isCommittingRename = false;
        }
    }

    private void CancelInlineRename()
    {
        if (_renamingEntry is null) return;
        RestoreRenameVisuals();
    }

    private void RestoreRenameVisuals()
    {
        if (_renamingTextBox is not null)
        {
            _renamingTextBox.IsVisible = false;
        }

        if (_renamingLabel is not null)
        {
            _renamingLabel.IsVisible = true;
        }

        _renamingEntry = null;
        _renamingLabel = null;
        _renamingTextBox = null;
        IsInlineRenaming = false;
    }

    private void ScheduleClickRename(RemoteFileEntry entry)
    {
        CancelPendingClickRename();
        var cts = new CancellationTokenSource();
        _pendingClickRenameCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(320, cts.Token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cts.IsCancellationRequested &&
                        ReferenceEquals(SelectedFile, entry) &&
                        !_isDraggingRemoteEntry &&
                        _renamingEntry is null)
                    {
                        BeginInlineRename(entry);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelPendingClickRename()
    {
        if (_pendingClickRenameCts is null) return;
        try { _pendingClickRenameCts.Cancel(); } catch (ObjectDisposedException) { }
        _pendingClickRenameCts.Dispose();
        _pendingClickRenameCts = null;
    }

    private void OnDownloadSelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedFile is not null && DownloadRemoteEntryCommand?.CanExecute(SelectedFile) == true)
        {
            DownloadRemoteEntryCommand.Execute(SelectedFile);
        }
    }

    private void OnDropTargetGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_hasManualNameColumnWidth || e.NewSize.Width <= 0) return;

        var remaining = e.NewSize.Width - SizeColumnWidth - ModifiedColumnWidth - PermissionsColumnWidth - UidColumnWidth - 36;
        NameColumnWidth = Math.Max(140, remaining);
    }

    private void OnColumnSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { Tag: string columnKey } splitter) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        _resizingColumnKey = columnKey;
        _columnResizeStartX = e.GetPosition(this).X;
        _columnResizeStartWidth = GetColumnWidth(columnKey);
        e.Pointer.Capture(splitter);
        e.Handled = true;
    }

    private void OnColumnSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_resizingColumnKey is null) return;

        var delta = e.GetPosition(this).X - _columnResizeStartX;
        var minWidth = _resizingColumnKey switch
        {
            "name" => 110.0,
            "size" => 60.0,
            "modified" => 104.0,
            "permissions" => 76.0,
            "uid" => 44.0,
            _ => 60.0
        };

        var nextWidth = Math.Clamp(_columnResizeStartWidth + delta, minWidth, 800.0);
        SetColumnWidth(_resizingColumnKey, nextWidth);
        if (_resizingColumnKey == "name")
        {
            _hasManualNameColumnWidth = true;
        }

        e.Handled = true;
    }

    private void OnColumnSplitterPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingColumnKey is null) return;

        _resizingColumnKey = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnColumnSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { Tag: string columnKey }) return;

        switch (columnKey)
        {
            case "name":
                _hasManualNameColumnWidth = false;
                var remaining = DropTargetGrid.Bounds.Width - SizeColumnWidth - ModifiedColumnWidth - PermissionsColumnWidth - UidColumnWidth - 36;
                NameColumnWidth = Math.Max(140, remaining);
                break;
            case "size":
                SizeColumnWidth = 86;
                break;
            case "modified":
                ModifiedColumnWidth = 146;
                break;
            case "permissions":
                PermissionsColumnWidth = 104;
                break;
            case "uid":
                UidColumnWidth = 60;
                break;
        }

        e.Handled = true;
    }

    private double GetColumnWidth(string key) => key switch
    {
        "name" => NameColumnWidth,
        "size" => SizeColumnWidth,
        "modified" => ModifiedColumnWidth,
        "permissions" => PermissionsColumnWidth,
        "uid" => UidColumnWidth,
        _ => 100
    };

    private void SetColumnWidth(string key, double width)
    {
        switch (key)
        {
            case "name":
                NameColumnWidth = width;
                break;
            case "size":
                SizeColumnWidth = width;
                break;
            case "modified":
                ModifiedColumnWidth = width;
                break;
            case "permissions":
                PermissionsColumnWidth = width;
                break;
            case "uid":
                UidColumnWidth = width;
                break;
        }
    }

    private void OnViewTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_renamingTextBox is null || _isCommittingRename) return;

        var clickedInsideRenameBox =
            e.Source is Visual src &&
            (ReferenceEquals(src, _renamingTextBox) || src.FindAncestorOfType<TextBox>() == _renamingTextBox);
        if (!clickedInsideRenameBox)
        {
            _ = CommitInlineRenameAsync();
        }
    }

    private void OnFileAreaPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        // 若正在内联重命名且点在输入框内，保持编辑态不触发拖拽
        if (_renamingTextBox is not null &&
            e.Source is Visual src &&
            (ReferenceEquals(src, _renamingTextBox) || src.FindAncestorOfType<TextBox>() == _renamingTextBox))
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            CancelPendingClickRename();
            return;
        }

        var listBoxItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (listBoxItem?.DataContext is RemoteFileEntry entry)
        {
            _dragCandidateEntry = entry;
            _dragStartPoint = e.GetPosition(this);
            _isDraggingRemoteEntry = false;

            // 当目标已被选中后，再次单击文件名标签则进入内联重命名（延迟 320ms 避开双击）
            var clickedFileNameLabel = e.Source is TextBlock { Tag: string tag } && tag == "FileNameLabel";
            if (clickedFileNameLabel && ReferenceEquals(SelectedFile, entry))
            {
                ScheduleClickRename(entry);
            }
            else
            {
                CancelPendingClickRename();
            }
        }
        else
        {
            CancelPendingClickRename();
            _dragCandidateEntry = null;
            _isDraggingRemoteEntry = false;
        }
    }

    private void OnFileAreaPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragCandidateEntry is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetRemoteDragState(e.Pointer);
            return;
        }

        if (!_isDraggingRemoteEntry)
        {
            var current = e.GetPosition(this);
            var dx = current.X - _dragStartPoint.X;
            var dy = current.Y - _dragStartPoint.Y;
            if ((dx * dx) + (dy * dy) >= 36)
            {
                CancelPendingClickRename();
                var entry = _dragCandidateEntry;

                // 双平台统一原生拖拽入口（macOS NSFilePromiseProvider / Windows OLE DoDragDrop + IDragSourceHelper）：
                // 鼠标旁实时跟随显示文件/目录图标与名称，松手直接落盘到宿主机目标目录
                if (DownloadToDestinationHandler is { } downloadHandler)
                {
                    ResetRemoteDragState(e.Pointer);
                    var started = NativeFileDragService.TryBeginRemoteFileDrag(
                        this,
                        entry,
                        (destDir, destName) => downloadHandler(entry, destDir, destName));
                    if (started)
                    {
                        e.Handled = true;
                        return;
                    }
                }

                _isDraggingRemoteEntry = true;
                IsRemoteDragActive = true;
                e.Pointer.Capture(DropTargetGrid);
                Cursor = new Cursor(StandardCursorType.DragCopy);
            }
        }
    }

    private void OnFileAreaPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragCandidateEntry is null) return;

        var entry = _dragCandidateEntry;
        var wasDragging = _isDraggingRemoteEntry;
        var releasePos = e.GetPosition(this);
        ResetRemoteDragState(e.Pointer);

        if (!wasDragging) return;

        // 拖出文件管理器边界（释放到桌面或宿主机区域）即触发下载到宿主机 ~/Downloads
        var droppedOutsideFileManager =
            releasePos.X < 0 ||
            releasePos.Y < 0 ||
            releasePos.X > Bounds.Width ||
            releasePos.Y > Bounds.Height;

        if (droppedOutsideFileManager && DownloadRemoteEntryCommand?.CanExecute(entry) == true)
        {
            DownloadRemoteEntryCommand.Execute(entry);
        }
    }

    private void OnFileAreaPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ResetRemoteDragState(null);
    }

    private void ResetRemoteDragState(IPointer? pointer)
    {
        _dragCandidateEntry = null;
        _isDraggingRemoteEntry = false;
        IsRemoteDragActive = false;
        Cursor = Cursor.Default;
        if (pointer is not null && ReferenceEquals(pointer.Captured, DropTargetGrid))
        {
            pointer.Capture(null);
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (HasDroppedFiles(e))
        {
            e.DragEffects = DragDropEffects.Copy;
            DropOverlay.IsVisible = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = HasDroppedFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        var items = e.Data.GetFiles();
        if (items is null) return;

        var paths = items
            .Select(item => item.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (paths.Length > 0 && UploadLocalPathsCommand?.CanExecute(paths) == true)
        {
            UploadLocalPathsCommand.Execute(paths);
        }
    }

    private static bool HasDroppedFiles(DragEventArgs e)
        => e.Data.Contains(DataFormats.Files);
}
