using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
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

    public static readonly StyledProperty<Func<RemoteFileEntry, string, CancellationToken, Task<Bitmap?>>?> ThumbnailLoaderProperty =
        AvaloniaProperty.Register<FileManagerView, Func<RemoteFileEntry, string, CancellationToken, Task<Bitmap?>>?>(nameof(ThumbnailLoader));

    public static readonly StyledProperty<Func<RemoteFileEntry, string, Task<bool>>?> RenameEntryHandlerProperty =
        AvaloniaProperty.Register<FileManagerView, Func<RemoteFileEntry, string, Task<bool>>?>(nameof(RenameEntryHandler));

    public static readonly StyledProperty<Func<IReadOnlyList<RemoteFileEntry>, RemoteFileEntry, Task<bool>>?> MoveEntriesToDirectoryHandlerProperty =
        AvaloniaProperty.Register<FileManagerView, Func<IReadOnlyList<RemoteFileEntry>, RemoteFileEntry, Task<bool>>?>(nameof(MoveEntriesToDirectoryHandler));

    public static readonly StyledProperty<Func<bool, Task<RemoteFileEntry?>>?> CreateEntryHandlerProperty =
        AvaloniaProperty.Register<FileManagerView, Func<bool, Task<RemoteFileEntry?>>?>(nameof(CreateEntryHandler));

    public static readonly StyledProperty<ICommand?> DeleteEntryCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(DeleteEntryCommand));

    public static readonly StyledProperty<ICommand?> CopyEntriesCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(CopyEntriesCommand));

    public static readonly StyledProperty<ICommand?> CutEntriesCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(CutEntriesCommand));

    public static readonly StyledProperty<ICommand?> PasteEntriesCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(PasteEntriesCommand));

    public static readonly StyledProperty<bool> CanPasteEntriesProperty =
        AvaloniaProperty.Register<FileManagerView, bool>(nameof(CanPasteEntries));

    public static readonly StyledProperty<string> PasteMenuHeaderProperty =
        AvaloniaProperty.Register<FileManagerView, string>(nameof(PasteMenuHeader), "粘贴");

    public static readonly StyledProperty<string> ExternalEditorShortNameProperty =
        AvaloniaProperty.Register<FileManagerView, string>(nameof(ExternalEditorShortName), "系统默认");

    public static readonly StyledProperty<ICommand?> CompressTargetCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(CompressTargetCommand));

    public static readonly StyledProperty<ICommand?> ExtractArchiveCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(ExtractArchiveCommand));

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
    private IReadOnlyList<RemoteFileEntry> _draggedEntries = [];
    private RemoteFileEntry? _hoveredDropFolder;
    private Dictionary<string, Bitmap> _draggedThumbnails = [];
    private bool _dragGhostInitialized;
    private string? _dragGhostRenderedFolder;
    private double _dragGhostEstimatedWidth = 180;
    private double _dragGhostEstimatedHeight = 36;

    private string? _resizingColumnKey;
    private double _columnResizeStartX;
    private double _columnResizeStartWidth;
    private bool _hasManualNameColumnWidth;

    private RemoteFileEntry? _renamingEntry;
    private TextBlock? _renamingLabel;
    private TextBox? _renamingTextBox;
    private bool _isCommittingRename;
    private CancellationTokenSource? _pendingClickRenameCts;

    // 多选与鼠标范围框选状态
    private readonly List<RemoteFileEntry> _selectedEntries = [];
    private bool _isSyncingSelection;
    private int _selectionAnchorIndex = -1;
    private int? _pendingSingleSelectOnRelease;
    private bool _isMarqueeCandidate;
    private bool _isMarqueeSelecting;
    private Point _marqueeStartPoint;
    private bool _marqueeToggleModifier;
    private bool _marqueeAdditiveModifier;
    private int[] _marqueeBaseSelection = [];

    private readonly Dictionary<Control, (CancellationTokenSource Cts, string EntryKey)> _activeThumbLoads = [];
    private readonly DispatcherTimer _thumbScanDebounce;
    private bool _thumbRetryScheduled;
    private CancellationTokenSource? _toastHideCts;

    public Func<RemoteFileEntry, string, CancellationToken, Task<Bitmap?>>? ThumbnailLoader
    {
        get => GetValue(ThumbnailLoaderProperty);
        set => SetValue(ThumbnailLoaderProperty, value);
    }

    public FileManagerView()
    {
        InitializeComponent();
        _thumbScanDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(70), DispatcherPriority.Background, (_, _) =>
        {
            _thumbScanDebounce.Stop();
            RefreshVisibleThumbnails();
        });

        FileListBox.ContainerPrepared += OnFileContainerPrepared;
        FileListBox.ContainerClearing += OnFileContainerClearing;
        FileGridBox.ContainerPrepared += OnFileContainerPrepared;
        FileGridBox.ContainerClearing += OnFileContainerClearing;
        FileListBox.SizeChanged += (_, _) => ScheduleThumbnailScan();
        FileGridBox.SizeChanged += (_, _) => ScheduleThumbnailScan();
        FileListBox.AddHandler(ScrollViewer.ScrollChangedEvent, OnFileAreaScrollChanged);
        FileGridBox.AddHandler(ScrollViewer.ScrollChangedEvent, OnFileAreaScrollChanged);
        AddHandler(KeyDownEvent, OnFileListArrowKeyTunnel, RoutingStrategies.Tunnel);
        AttachedToVisualTree += OnViewAttachedToVisualTree;
        DetachedFromVisualTree += OnViewDetachedFromVisualTree;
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
    public static readonly StyledProperty<ICommand?> TextIntentCommandProperty =
        AvaloniaProperty.Register<FileManagerView, ICommand?>(nameof(TextIntentCommand));
    public ICommand? TextIntentCommand { get => GetValue(TextIntentCommandProperty); set => SetValue(TextIntentCommandProperty,value); }
    private void OnTextIntentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string intent } && SelectedFile is { IsDirectory: false } entry)
            TextIntentCommand?.Execute((entry,intent));
    }
    public ICommand? OpenEntryCommand { get => GetValue(OpenEntryCommandProperty); set => SetValue(OpenEntryCommandProperty, value); }
    public ICommand? SettingsChangedCommand { get => GetValue(SettingsChangedCommandProperty); set => SetValue(SettingsChangedCommandProperty, value); }
    public ICommand? UploadLocalPathsCommand { get => GetValue(UploadLocalPathsCommandProperty); set => SetValue(UploadLocalPathsCommandProperty, value); }
    public ICommand? DownloadRemoteEntryCommand { get => GetValue(DownloadRemoteEntryCommandProperty); set => SetValue(DownloadRemoteEntryCommandProperty, value); }
    public Func<RemoteFileEntry, string, string?, Task<bool>>? DownloadToDestinationHandler { get => GetValue(DownloadToDestinationHandlerProperty); set => SetValue(DownloadToDestinationHandlerProperty, value); }
    public Func<RemoteFileEntry, string, Task<bool>>? RenameEntryHandler { get => GetValue(RenameEntryHandlerProperty); set => SetValue(RenameEntryHandlerProperty, value); }
    public Func<IReadOnlyList<RemoteFileEntry>, RemoteFileEntry, Task<bool>>? MoveEntriesToDirectoryHandler { get => GetValue(MoveEntriesToDirectoryHandlerProperty); set => SetValue(MoveEntriesToDirectoryHandlerProperty, value); }
    public Func<bool, Task<RemoteFileEntry?>>? CreateEntryHandler { get => GetValue(CreateEntryHandlerProperty); set => SetValue(CreateEntryHandlerProperty, value); }
    public ICommand? DeleteEntryCommand { get => GetValue(DeleteEntryCommandProperty); set => SetValue(DeleteEntryCommandProperty, value); }
    public ICommand? CopyEntriesCommand { get => GetValue(CopyEntriesCommandProperty); set => SetValue(CopyEntriesCommandProperty, value); }
    public ICommand? CutEntriesCommand { get => GetValue(CutEntriesCommandProperty); set => SetValue(CutEntriesCommandProperty, value); }
    public ICommand? PasteEntriesCommand { get => GetValue(PasteEntriesCommandProperty); set => SetValue(PasteEntriesCommandProperty, value); }
    public bool CanPasteEntries { get => GetValue(CanPasteEntriesProperty); set => SetValue(CanPasteEntriesProperty, value); }
    public string PasteMenuHeader { get => GetValue(PasteMenuHeaderProperty); set => SetValue(PasteMenuHeaderProperty, value); }
    public string ExternalEditorShortName { get => GetValue(ExternalEditorShortNameProperty); set => SetValue(ExternalEditorShortNameProperty, value); }
    public ICommand? CompressTargetCommand { get => GetValue(CompressTargetCommandProperty); set => SetValue(CompressTargetCommandProperty, value); }
    public ICommand? ExtractArchiveCommand { get => GetValue(ExtractArchiveCommandProperty); set => SetValue(ExtractArchiveCommandProperty, value); }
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
        if (change.Property == IsGridViewProperty || change.Property == ThumbnailLoaderProperty || change.Property == CurrentPathProperty)
        {
            ScheduleThumbnailScan();
        }
        if (change.Property == FilesProperty || change.Property == ShowHiddenFilesProperty)
        {
            CancelAllThumbLoads();
            ScheduleThumbnailScan();
            RebuildDisplayFiles();
        }
        else if (change.Property == IsGridViewProperty)
        {
            SetValue(IsListViewProperty, !IsGridView);
            SyncViewModeButtons();
            SyncSelectionToBothListBoxes();
        }
        else if (change.Property == SelectedFileProperty && !_isSyncingSelection)
        {
            if (SelectedFile is not null)
            {
                var idx = IndexOfDisplayEntry(SelectedFile);
                if (idx >= 0)
                {
                    if (!_selectedEntries.Contains(SelectedFile))
                    {
                        ApplySelectedIndices([idx], idx, scrollIntoView: true);
                    }
                    else
                    {
                        GetActiveListBox()?.ScrollIntoView(SelectedFile);
                    }
                }
            }
            else if (_selectedEntries.Count > 0)
            {
                ApplySelectedIndices([], null);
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
            ApplySelectedIndices([], null);
            _selectionAnchorIndex = -1;
            return;
        }

        DisplayFiles = ShowHiddenFiles
            ? Files as IReadOnlyList<RemoteFileEntry> ?? Files.ToArray()
            : Files.Where(item => !item.IsHidden).ToArray();

        // 保留刷新后仍存在的选中项（按名称匹配）
        if (_selectedEntries.Count > 0)
        {
            var prevNames = new HashSet<string>(_selectedEntries.Select(x => x.Name), StringComparer.Ordinal);
            var keptIndices = new List<int>();
            for (var i = 0; i < DisplayFiles.Count; i++)
            {
                if (prevNames.Contains(DisplayFiles[i].Name))
                {
                    keptIndices.Add(i);
                }
            }

            ApplySelectedIndices(keptIndices, keptIndices.Count > 0 ? keptIndices[^1] : null);
            if (_selectionAnchorIndex >= DisplayFiles.Count)
            {
                _selectionAnchorIndex = keptIndices.Count > 0 ? keptIndices[^1] : -1;
            }
        }
        else if (SelectedFile is not null)
        {
            var idx = IndexOfDisplayEntry(SelectedFile);
            if (idx >= 0)
            {
                ApplySelectedIndices([idx], idx);
                _selectionAnchorIndex = idx;
            }
        }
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

    private TopLevel? _hookedTopLevel;

    private void OnViewAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null && !ReferenceEquals(_hookedTopLevel, topLevel))
        {
            _hookedTopLevel?.RemoveHandler(KeyDownEvent, OnTopLevelArrowKeyTunnel);
            _hookedTopLevel = topLevel;
            _hookedTopLevel.AddHandler(KeyDownEvent, OnTopLevelArrowKeyTunnel, RoutingStrategies.Tunnel);
        }
    }

    private void OnViewDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_hookedTopLevel is not null)
        {
            _hookedTopLevel.RemoveHandler(KeyDownEvent, OnTopLevelArrowKeyTunnel);
            _hookedTopLevel = null;
        }
    }

    private void OnTopLevelArrowKeyTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !IsEffectivelyVisible) return;
        if (_renamingEntry is not null || e.Source is TextBox) return;
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;

        // 仅当本文件管理器所在虚拟窗口处于焦点状态，或焦点位于本视图内部时才响应方向键
        var isFocusedWindow = DataContext?.GetType().GetProperty("IsFocused")?.GetValue(DataContext) as bool? ?? false;
        var focusInsideSelf = e.Source is Visual v && (ReferenceEquals(v, this) || v.FindAncestorOfType<FileManagerView>() == this);
        if (!isFocusedWindow && !focusInsideSelf) return;

        OnFileListArrowKeyTunnel(sender, e);
    }

    private void OnFileListArrowKeyTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _renamingEntry is not null || e.Source is TextBox) return;
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        if (DisplayFiles.Count == 0) return;

        var activeList = GetActiveListBox();
        if (activeList is null) return;

        var currentIndex = SelectedFile is not null
            ? IndexOfDisplayEntry(SelectedFile)
            : -1;

        int nextIndex;
        if (currentIndex < 0)
        {
            nextIndex = 0;
        }
        else if (IsGridView)
        {
            var cols = EstimateGridColumns(activeList);
            nextIndex = e.Key switch
            {
                Key.Left => Math.Max(0, currentIndex - 1),
                Key.Right => Math.Min(DisplayFiles.Count - 1, currentIndex + 1),
                Key.Up => Math.Max(0, currentIndex - cols),
                Key.Down => Math.Min(DisplayFiles.Count - 1, currentIndex + cols),
                _ => currentIndex
            };
        }
        else
        {
            nextIndex = e.Key switch
            {
                Key.Left or Key.Up => Math.Max(0, currentIndex - 1),
                Key.Right or Key.Down => Math.Min(DisplayFiles.Count - 1, currentIndex + 1),
                _ => currentIndex
            };
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            var anchor = _selectionAnchorIndex >= 0 && _selectionAnchorIndex < DisplayFiles.Count
                ? _selectionAnchorIndex
                : Math.Max(0, currentIndex);
            _selectionAnchorIndex = anchor;
            var start = Math.Min(anchor, nextIndex);
            var end = Math.Max(anchor, nextIndex);
            var range = Enumerable.Range(start, end - start + 1).ToArray();
            ApplySelectedIndices(range, nextIndex, scrollIntoView: true);
        }
        else
        {
            _selectionAnchorIndex = nextIndex;
            ApplySelectedIndices([nextIndex], nextIndex, scrollIntoView: true);
        }

        activeList.Focus();
        e.Handled = true;
    }

    private int EstimateGridColumns(ListBox gridBox)
    {
        // 优先从已渲染的前两项实际几何位置精确推断列数
        var first = gridBox.ContainerFromIndex(0);
        if (first is not null && first.Bounds.Width > 10)
        {
            var cols = 1;
            var firstPos = first.TranslatePoint(default, gridBox);
            if (firstPos.HasValue)
            {
                for (var i = 1; i < Math.Min(DisplayFiles.Count, 32); i++)
                {
                    var item = gridBox.ContainerFromIndex(i);
                    var pos = item?.TranslatePoint(default, gridBox);
                    if (pos.HasValue && Math.Abs(pos.Value.Y - firstPos.Value.Y) < 6)
                    {
                        cols++;
                    }
                    else
                    {
                        break;
                    }
                }

                return Math.Max(1, cols);
            }
        }

        return Math.Max(1, (int)Math.Floor(Math.Max(1, gridBox.Bounds.Width - 20) / 106.0));
    }

    private void OnFileListKeyDown(object? sender, KeyEventArgs e)
    {
        if (_renamingEntry is not null) return;

        // ⌘A (macOS) / Ctrl+A (Windows) 全选当前目录
        if (e.Key == Key.A && IsPrimaryMultiSelectModifier(e.KeyModifiers))
        {
            if (DisplayFiles.Count > 0)
            {
                var allIndices = Enumerable.Range(0, DisplayFiles.Count).ToArray();
                ApplySelectedIndices(allIndices, DisplayFiles.Count - 1);
                _selectionAnchorIndex = 0;
            }

            e.Handled = true;
            return;
        }

        // Esc 清空选区
        if (e.Key == Key.Escape && _selectedEntries.Count > 0)
        {
            ApplySelectedIndices([], null);
            _selectionAnchorIndex = -1;
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Enter or Key.Return && _selectedEntries.Count == 1 && SelectedFile is not null)
        {
            BeginInlineRename(SelectedFile);
            e.Handled = true;
        }
    }

    private void OnListBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection) return;
        if (sender is not ListBox listBox || listBox != GetActiveListBox()) return;

        var selected = listBox.SelectedItems?
            .OfType<RemoteFileEntry>()
            .ToList() ?? [];

        _isSyncingSelection = true;
        try
        {
            _selectedEntries.Clear();
            _selectedEntries.AddRange(selected);

            var primary = selected.Count > 0 ? selected[^1] : null;
            if (!ReferenceEquals(SelectedFile, primary))
            {
                SelectedFile = primary;
            }

            if (primary is not null)
            {
                _selectionAnchorIndex = IndexOfDisplayEntry(primary);
            }

            SyncSelectionToListBox(IsListView ? FileGridBox : FileListBox);
            UpdateSelectionCountBadge();
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    private static bool IsPrimaryMultiSelectModifier(KeyModifiers modifiers)
        => OperatingSystem.IsMacOS()
            ? modifiers.HasFlag(KeyModifiers.Meta)
            : modifiers.HasFlag(KeyModifiers.Control);

    private ListBox? GetActiveListBox() => IsListView ? FileListBox : FileGridBox;

    private int IndexOfDisplayEntry(RemoteFileEntry entry)
    {
        for (var i = 0; i < DisplayFiles.Count; i++)
        {
            if (ReferenceEquals(DisplayFiles[i], entry) ||
                string.Equals(DisplayFiles[i].Name, entry.Name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private int[] GetSelectedIndices()
    {
        if (_selectedEntries.Count == 0 || DisplayFiles.Count == 0) return [];
        var selectedSet = new HashSet<RemoteFileEntry>(_selectedEntries);
        var result = new List<int>(_selectedEntries.Count);
        for (var i = 0; i < DisplayFiles.Count; i++)
        {
            if (selectedSet.Contains(DisplayFiles[i]))
            {
                result.Add(i);
            }
        }

        return result.ToArray();
    }

    private void ApplySelectedIndices(IReadOnlyList<int> indices, int? primaryIndex, bool scrollIntoView = false)
    {
        _isSyncingSelection = true;
        try
        {
            _selectedEntries.Clear();
            foreach (var index in indices)
            {
                if (index >= 0 && index < DisplayFiles.Count)
                {
                    _selectedEntries.Add(DisplayFiles[index]);
                }
            }

            SyncSelectionToBothListBoxes();

            RemoteFileEntry? primary = null;
            if (primaryIndex is int pIdx && pIdx >= 0 && pIdx < DisplayFiles.Count)
            {
                var candidate = DisplayFiles[pIdx];
                if (_selectedEntries.Contains(candidate))
                {
                    primary = candidate;
                }
            }

            primary ??= _selectedEntries.Count > 0 ? _selectedEntries[^1] : null;
            if (!ReferenceEquals(SelectedFile, primary))
            {
                SelectedFile = primary;
            }

            if (scrollIntoView && primary is not null)
            {
                GetActiveListBox()?.ScrollIntoView(primary);
            }

            UpdateSelectionCountBadge();
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    private void SyncSelectionToBothListBoxes()
    {
        SyncSelectionToListBox(FileListBox);
        SyncSelectionToListBox(FileGridBox);
    }

    private void SyncSelectionToListBox(ListBox? listBox)
    {
        if (listBox?.SelectedItems is null) return;

        var desiredSet = new HashSet<RemoteFileEntry>(_selectedEntries);
        var currentList = listBox.SelectedItems.OfType<RemoteFileEntry>().ToList();

        foreach (var item in currentList)
        {
            if (!desiredSet.Contains(item))
            {
                listBox.SelectedItems.Remove(item);
            }
        }

        var currentSet = new HashSet<RemoteFileEntry>(listBox.SelectedItems.OfType<RemoteFileEntry>());
        foreach (var item in _selectedEntries)
        {
            if (!currentSet.Contains(item))
            {
                listBox.SelectedItems.Add(item);
            }
        }
    }

    private void UpdateSelectionCountBadge()
    {
        if (SelectionCountText is null) return;
        if (_selectedEntries.Count > 1)
        {
            SelectionCountText.Text = $"已选 {_selectedEntries.Count} 项";
            SelectionCountText.IsVisible = true;
        }
        else
        {
            SelectionCountText.Text = string.Empty;
            SelectionCountText.IsVisible = false;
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
            // 若右键项已在多选集合中，保留多选，仅将主项指向它；否则切换为单选该项
            if (!_selectedEntries.Contains(entry))
            {
                var idx = IndexOfDisplayEntry(entry);
                if (idx >= 0)
                {
                    ApplySelectedIndices([idx], idx);
                    _selectionAnchorIndex = idx;
                }
            }
            else
            {
                _isSyncingSelection = true;
                try { SelectedFile = entry; }
                finally { _isSyncingSelection = false; }
            }

            if (Resources.TryGetValue("ItemContextMenu", out var itemMenuObj) && itemMenuObj is ContextMenu itemMenu)
            {
                var selectedCount = _selectedEntries.Count;
                var isMultiSelect = selectedCount > 1;

                if (TextToolsMenuItem != null)
                    TextToolsMenuItem.IsVisible = !isMultiSelect && !entry.IsDirectory && IsTextToolSupported(entry);
                if (ExternalEditorNameText is not null)
                {
                    var shortName = string.IsNullOrWhiteSpace(ExternalEditorShortName) ? "系统默认" : ExternalEditorShortName;
                    ExternalEditorNameText.Text = $"({shortName})";
                }
                if (OpenAssociatedMenuItem is not null)
                    OpenAssociatedMenuItem.IsVisible = !isMultiSelect && !entry.IsDirectory && OpenEntryCommand?.CanExecute(entry) == true;

                if (RenameItemMenuItem is not null)
                {
                    RenameItemMenuItem.IsVisible = !isMultiSelect;
                }

                if (CompressItemMenuItem is not null)
                {
                    if (isMultiSelect)
                    {
                        var dirLabel = string.IsNullOrWhiteSpace(CurrentDirectoryName) || CurrentDirectoryName == "/"
                            ? "root"
                            : CurrentDirectoryName;
                        CompressItemMenuItem.Header = $"压缩 \"{dirLabel}-{selectedCount}\"";
                    }
                    else
                    {
                        CompressItemMenuItem.Header = $"压缩 \"{entry.Name}\"";
                    }
                }

                if (ExtractItemMenuItem is not null)
                {
                    ExtractItemMenuItem.IsVisible = !isMultiSelect && !entry.IsDirectory && entry.IsArchive;
                }

                if (CopyItemMenuItem is not null)
                {
                    CopyItemMenuItem.Header = isMultiSelect ? $"复制所选 {selectedCount} 项" : "复制";
                }

                if (CutItemMenuItem is not null)
                {
                    CutItemMenuItem.Header = isMultiSelect ? $"剪切所选 {selectedCount} 项" : "剪切";
                }

                if (DeleteItemMenuItem is not null)
                {
                    DeleteItemMenuItem.Header = isMultiSelect ? $"删除所选 {selectedCount} 项" : "删除";
                }

                itemMenu.Open(targetControl);
                e.Handled = true;
            }
        }
        else
        {
            if (Resources.TryGetValue("EmptyAreaContextMenu", out var emptyMenuObj) && emptyMenuObj is ContextMenu emptyMenu)
            {
                if (CompressCurrentDirMenuItem is not null)
                {
                    var dirLabel = string.IsNullOrWhiteSpace(CurrentDirectoryName) ? "/" : CurrentDirectoryName;
                    CompressCurrentDirMenuItem.Header = $"压缩 \"{dirLabel}\"";
                }

                if (PasteEmptyAreaMenuItem is not null)
                {
                    PasteEmptyAreaMenuItem.IsEnabled = CanPasteEntries;
                    PasteEmptyAreaMenuItem.Header = string.IsNullOrWhiteSpace(PasteMenuHeader) ? "粘贴" : PasteMenuHeader;
                }

                emptyMenu.Open(targetControl);
                e.Handled = true;
            }
        }
    }

    private static bool IsTextToolSupported(RemoteFileEntry entry) => entry.FileKind is
        RemoteFileKind.Code or RemoteFileKind.Config or RemoteFileKind.Text;

    private void OnCopySelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedEntries.Count > 1)
        {
            var payload = _selectedEntries.ToArray();
            if (CopyEntriesCommand?.CanExecute(payload) == true) CopyEntriesCommand.Execute(payload);
            return;
        }

        if (SelectedFile is not null && CopyEntriesCommand?.CanExecute(SelectedFile) == true)
        {
            CopyEntriesCommand.Execute(SelectedFile);
        }
    }

    private void OnCutSelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedEntries.Count > 1)
        {
            var payload = _selectedEntries.ToArray();
            if (CutEntriesCommand?.CanExecute(payload) == true) CutEntriesCommand.Execute(payload);
            return;
        }

        if (SelectedFile is not null && CutEntriesCommand?.CanExecute(SelectedFile) == true)
        {
            CutEntriesCommand.Execute(SelectedFile);
        }
    }

    private void OnPasteContextClick(object? sender, RoutedEventArgs e)
    {
        if (CanPasteEntries && PasteEntriesCommand?.CanExecute(null) == true)
        {
            PasteEntriesCommand.Execute(null);
        }
    }

    private void OnDeleteSelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedEntries.Count > 1)
        {
            var payload = _selectedEntries.ToArray();
            if (DeleteEntryCommand?.CanExecute(payload) == true)
            {
                DeleteEntryCommand.Execute(payload);
            }

            return;
        }

        if (SelectedFile is not null && DeleteEntryCommand?.CanExecute(SelectedFile) == true)
        {
            DeleteEntryCommand.Execute(SelectedFile);
        }
    }

    private void OnOpenAssociatedClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedFile is { } file && OpenEntryCommand?.CanExecute(file) == true)
            OpenEntryCommand.Execute(file);
    }

    private void OnCompressSelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedEntries.Count > 1)
        {
            var payload = _selectedEntries.ToArray();
            if (CompressTargetCommand?.CanExecute(payload) == true)
            {
                CompressTargetCommand.Execute(payload);
            }

            return;
        }

        if (SelectedFile is not null && CompressTargetCommand?.CanExecute(SelectedFile) == true)
        {
            CompressTargetCommand.Execute(SelectedFile);
        }
    }

    private void OnCompressCurrentDirContextClick(object? sender, RoutedEventArgs e)
    {
        if (CompressTargetCommand?.CanExecute(null) == true)
        {
            CompressTargetCommand.Execute(null);
        }
    }

    private void OnExtractSelectedContextClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedFile is not null && ExtractArchiveCommand?.CanExecute(SelectedFile) == true)
        {
            ExtractArchiveCommand.Execute(SelectedFile);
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

    private async void OnCopySelectedPathContextClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var basePath = string.IsNullOrWhiteSpace(CurrentPath) ? "/" : CurrentPath.TrimEnd('/');
            IReadOnlyList<RemoteFileEntry> targets = _selectedEntries.Count > 0
                ? _selectedEntries
                : SelectedFile is not null
                    ? [SelectedFile]
                    : Array.Empty<RemoteFileEntry>();

            if (targets.Count == 0) return;

            var paths = targets.Select(item =>
                basePath.Length == 0 ? "/" + item.Name : $"{basePath}/{item.Name}");
            var text = string.Join(Environment.NewLine, paths);

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch
        {
            // 剪贴板不可用时静默忽略，不中断界面
        }
    }

    private async void OnCopyCurrentPathContextClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(CurrentPath) ? "/" : CurrentPath;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(path);
            }
        }
        catch
        {
            // 剪贴板不可用时静默忽略，不中断界面
        }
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

        // 若正在内联重命名且点在输入框内，保持编辑态不触发选择或拖拽
        if (_renamingTextBox is not null &&
            e.Source is Visual src &&
            (ReferenceEquals(src, _renamingTextBox) || src.FindAncestorOfType<TextBox>() == _renamingTextBox))
        {
            return;
        }

        // 忽略滚动条、表头分割线与按钮点击（不误触发框选）
        if (e.Source is Visual sourceVisual)
        {
            if (sourceVisual.FindAncestorOfType<ScrollBar>() is not null ||
                sourceVisual.FindAncestorOfType<Button>() is not null)
            {
                return;
            }
        }

        var posInGrid = e.GetPosition(DropTargetGrid);
        // 列表视图顶部 30px 为表头，不触发框选
        if (IsListView && posInGrid.Y < 30)
        {
            return;
        }

        var listBoxItem = e.Source as ListBoxItem ?? (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (e.ClickCount >= 2)
        {
            CancelPendingClickRename();
            ResetMarqueeState(null);
            _dragCandidateEntry = null;
            _pendingSingleSelectOnRelease = null;
            if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None &&
                listBoxItem?.DataContext is RemoteFileEntry hit && OpenEntryCommand?.CanExecute(hit) == true)
            {
                e.Handled = true;
                OpenEntryCommand.Execute(hit);
            }
            return;
        }

        var isToggle = IsPrimaryMultiSelectModifier(e.KeyModifiers);
        var isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var activeListBox = GetActiveListBox();

        if (listBoxItem?.DataContext is RemoteFileEntry entry)
        {
            ResetMarqueeState(null);
            _pendingSingleSelectOnRelease = null;

            var clickedIndex = IndexOfDisplayEntry(entry);
            var wasAlreadySingleSelected = _selectedEntries.Count == 1 && ReferenceEquals(_selectedEntries[0], entry);

            if (isShift && clickedIndex >= 0)
            {
                CancelPendingClickRename();
                var anchor = _selectionAnchorIndex >= 0
                    ? _selectionAnchorIndex
                    : (SelectedFile is not null ? IndexOfDisplayEntry(SelectedFile) : clickedIndex);
                if (_selectionAnchorIndex < 0)
                {
                    _selectionAnchorIndex = anchor;
                }

                var nextIndices = FileSelectionHelper.SelectRange(
                    GetSelectedIndices(),
                    anchor,
                    clickedIndex,
                    DisplayFiles.Count,
                    additive: isToggle);
                ApplySelectedIndices(nextIndices, clickedIndex);
                activeListBox?.Focus();
                e.Handled = true;
                return;
            }

            if (isToggle && clickedIndex >= 0)
            {
                CancelPendingClickRename();
                var nextIndices = FileSelectionHelper.ToggleIndex(GetSelectedIndices(), clickedIndex);
                ApplySelectedIndices(nextIndices, clickedIndex);
                _selectionAnchorIndex = clickedIndex;
                activeListBox?.Focus();
                e.Handled = true;
                return;
            }

            // 普通左键点击
            _dragCandidateEntry = entry;
            _dragStartPoint = e.GetPosition(this);
            _isDraggingRemoteEntry = false;

            if (clickedIndex >= 0)
            {
                if (_selectedEntries.Count > 1 && _selectedEntries.Contains(entry))
                {
                    // 已在多选中：保留多选以允许后续拖拽，若只是单击则在释放时收敛为单选
                    _pendingSingleSelectOnRelease = clickedIndex;
                    e.Handled = true;
                    CancelPendingClickRename();
                    return;
                }

                if (!wasAlreadySingleSelected)
                {
                    ApplySelectedIndices([clickedIndex], clickedIndex);
                    _selectionAnchorIndex = clickedIndex;
                    activeListBox?.Focus();
                    e.Handled = true;
                    CancelPendingClickRename();
                    return;
                }

                _selectionAnchorIndex = clickedIndex;
            }

            // 当目标已被单选后，再次单击文件名标签则进入内联重命名（延迟 320ms 避开双击）
            var clickedFileNameLabel = e.Source is TextBlock { Tag: string tag } && tag == "FileNameLabel";
            if (clickedFileNameLabel && wasAlreadySingleSelected)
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
            // 点击空白区域：准备启动鼠标拖动范围框选（Marquee）
            CancelPendingClickRename();
            _dragCandidateEntry = null;
            _isDraggingRemoteEntry = false;
            _pendingSingleSelectOnRelease = null;

            _isMarqueeCandidate = true;
            _isMarqueeSelecting = false;
            _marqueeStartPoint = posInGrid;
            _marqueeToggleModifier = isToggle;
            _marqueeAdditiveModifier = isShift;
            _marqueeBaseSelection = GetSelectedIndices();

            if (!isToggle && !isShift)
            {
                ApplySelectedIndices([], null);
                _selectionAnchorIndex = -1;
            }

            activeListBox?.Focus();
            e.Handled = true;
        }
    }

    private void OnFileAreaPointerMoved(object? sender, PointerEventArgs e)
    {
        // 1. 鼠标拖动范围框选
        if (_isMarqueeCandidate)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                ResetMarqueeState(e.Pointer);
                return;
            }

            var current = e.GetPosition(DropTargetGrid);
            if (!_isMarqueeSelecting)
            {
                var dx = current.X - _marqueeStartPoint.X;
                var dy = current.Y - _marqueeStartPoint.Y;
                if ((dx * dx) + (dy * dy) < 16)
                {
                    return;
                }

                _isMarqueeSelecting = true;
                e.Pointer.Capture(DropTargetGrid);
            }

            UpdateMarqueeSelection(current);
            e.Handled = true;
            return;
        }

        // 2. 远端文件/目录拖拽：窗口内拖到子目录移动，拖出窗口边界无缝移交宿主机原生拖出下载
        if (_dragCandidateEntry is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetRemoteDragState(e.Pointer);
            return;
        }

        var currentInView = e.GetPosition(this);
        if (!_isDraggingRemoteEntry)
        {
            var dx = currentInView.X - _dragStartPoint.X;
            var dy = currentInView.Y - _dragStartPoint.Y;
            if ((dx * dx) + (dy * dy) >= 36)
            {
                _pendingSingleSelectOnRelease = null;
                CancelPendingClickRename();

                var selected = GetActiveListBox()?.SelectedItems?.OfType<RemoteFileEntry>().ToList() ?? [];
                _draggedEntries = selected.Any(x => string.Equals(x.Name, _dragCandidateEntry.Name, StringComparison.Ordinal))
                    ? selected
                    : [_dragCandidateEntry];
                _hoveredDropFolder = null;
                _draggedThumbnails = CollectLoadedThumbnailsForDraggedEntries(_draggedEntries);
                _dragGhostInitialized = false;
                _dragGhostRenderedFolder = null;

                _isDraggingRemoteEntry = true;
                IsRemoteDragActive = true;
                e.Pointer.Capture(DropTargetGrid);
                Cursor = Cursor.Default;
            }
            else
            {
                return;
            }
        }

        // 若鼠标拖出文件管理器边界，无缝移交给双平台原生拖出下载（macOS NSFilePromiseProvider / Windows OLE）
        var outsideView = currentInView.X < 0 || currentInView.Y < 0
                          || currentInView.X > Bounds.Width || currentInView.Y > Bounds.Height;
        if (outsideView && DownloadToDestinationHandler is { } downloadHandler)
        {
            var primaryEntry = _dragCandidateEntry;
            var previewEntries = _draggedEntries;
            var previewThumbs = _draggedThumbnails;
            ResetRemoteDragState(e.Pointer);
            var started = NativeFileDragService.TryBeginRemoteFileDrag(
                this,
                primaryEntry,
                (destDir, destName) => downloadHandler(primaryEntry, destDir, destName),
                previewEntries,
                previewThumbs);
            if (started)
            {
                e.Handled = true;
                return;
            }
        }

        UpdateInWindowDragFeedback(e.GetPosition(DropTargetGrid));
        e.Handled = true;
    }

    private Dictionary<string, Bitmap> CollectLoadedThumbnailsForDraggedEntries(IReadOnlyList<RemoteFileEntry> draggedEntries)
    {
        var result = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
        var activeListBox = GetActiveListBox();
        if (activeListBox is null || draggedEntries.Count == 0) return result;

        var targetNames = new HashSet<string>(
            draggedEntries.Where(e => e.IsImage && !e.IsDirectory).Select(e => e.Name),
            StringComparer.Ordinal);
        if (targetNames.Count == 0) return result;

        foreach (var container in activeListBox.GetRealizedContainers())
        {
            if (container.DataContext is not RemoteFileEntry entry || !targetNames.Contains(entry.Name))
            {
                continue;
            }

            var (frame, image) = FindThumbnailControls(container);
            if (frame is { IsVisible: true } && image?.Source is Bitmap bmp)
            {
                result[entry.Name] = bmp;
            }
        }

        return result;
    }

    private void UpdateInWindowDragFeedback(Point posInGrid)
    {
        RemoteFileEntry? hitFolder = null;
        Rect hitRect = default;

        var activeListBox = GetActiveListBox();
        if (activeListBox is not null)
        {
            foreach (var itemContainer in activeListBox.GetVisualDescendants().OfType<ListBoxItem>())
            {
                if (!itemContainer.IsVisible || itemContainer.DataContext is not RemoteFileEntry candidate)
                {
                    continue;
                }

                if (!candidate.IsDirectory) continue;
                if (_draggedEntries.Any(d => string.Equals(d.Name, candidate.Name, StringComparison.Ordinal)))
                {
                    continue;
                }

                var topLeft = itemContainer.TranslatePoint(new Point(0, 0), DropTargetGrid);
                if (topLeft is null) continue;

                var rect = new Rect(topLeft.Value, itemContainer.Bounds.Size);
                if (rect.Contains(posInGrid))
                {
                    hitFolder = candidate;
                    hitRect = rect;
                    break;
                }
            }
        }

        _hoveredDropFolder = hitFolder;

        if (FolderDropHighlightBox is not null)
        {
            if (hitFolder is not null)
            {
                Canvas.SetLeft(FolderDropHighlightBox, hitRect.X);
                Canvas.SetTop(FolderDropHighlightBox, hitRect.Y);
                FolderDropHighlightBox.Width = Math.Max(0, hitRect.Width);
                FolderDropHighlightBox.Height = Math.Max(0, hitRect.Height);
                FolderDropHighlightBox.IsVisible = true;
            }
            else
            {
                FolderDropHighlightBox.IsVisible = false;
            }
        }

        if (DragMoveGhostBadge is not null && DragMoveGhostContent is not null && _draggedEntries.Count > 0)
        {
            var folderKey = hitFolder?.Name;
            if (!_dragGhostInitialized || !string.Equals(_dragGhostRenderedFolder, folderKey, StringComparison.Ordinal))
            {
                var (content, estWidth, estHeight) = DragPreviewRenderer.BuildPreviewContent(
                    _draggedEntries,
                    hitFolder,
                    _draggedThumbnails);
                DragMoveGhostContent.Content = content;
                _dragGhostEstimatedWidth = estWidth;
                _dragGhostEstimatedHeight = estHeight;
                _dragGhostRenderedFolder = folderKey;
                _dragGhostInitialized = true;
            }

            var maxLeft = Math.Max(4, DropTargetGrid.Bounds.Width - _dragGhostEstimatedWidth - 8);
            var maxTop = Math.Max(4, DropTargetGrid.Bounds.Height - _dragGhostEstimatedHeight - 8);
            var ghostX = Math.Clamp(posInGrid.X - 28, 4, maxLeft);
            var ghostY = Math.Clamp(posInGrid.Y - 14, 4, maxTop);
            Canvas.SetLeft(DragMoveGhostBadge, ghostX);
            Canvas.SetTop(DragMoveGhostBadge, ghostY);
            DragMoveGhostBadge.IsVisible = true;
        }

        // 保持干净的箭头指针，由跟随鼠标的列表卡片直接展示图标与文件名，不再显示绿色 + 号光标
        Cursor = Cursor.Default;
    }

    private void UpdateMarqueeSelection(Point currentPoint)
    {
        var minY = IsListView ? 30.0 : 0.0;
        var maxX = Math.Max(0, DropTargetGrid.Bounds.Width);
        var maxY = Math.Max(minY, DropTargetGrid.Bounds.Height);

        var startX = Math.Clamp(_marqueeStartPoint.X, 0, maxX);
        var startY = Math.Clamp(_marqueeStartPoint.Y, minY, maxY);
        var endX = Math.Clamp(currentPoint.X, 0, maxX);
        var endY = Math.Clamp(currentPoint.Y, minY, maxY);

        var left = Math.Min(startX, endX);
        var top = Math.Min(startY, endY);
        var width = Math.Abs(endX - startX);
        var height = Math.Abs(endY - startY);

        if (SelectionMarqueeBox is not null)
        {
            Canvas.SetLeft(SelectionMarqueeBox, left);
            Canvas.SetTop(SelectionMarqueeBox, top);
            SelectionMarqueeBox.Width = width;
            SelectionMarqueeBox.Height = height;
            SelectionMarqueeBox.IsVisible = true;
        }

        var marqueeRect = new Rect(left, top, width, height);
        var activeListBox = GetActiveListBox();
        if (activeListBox is null) return;

        var hitIndices = new List<int>();
        foreach (var itemContainer in activeListBox.GetVisualDescendants().OfType<ListBoxItem>())
        {
            if (!itemContainer.IsVisible || itemContainer.DataContext is not RemoteFileEntry entry)
            {
                continue;
            }

            var topLeft = itemContainer.TranslatePoint(new Point(0, 0), DropTargetGrid);
            if (topLeft is null) continue;

            var itemRect = new Rect(topLeft.Value, itemContainer.Bounds.Size);
            if (itemRect.Intersects(marqueeRect))
            {
                var idx = IndexOfDisplayEntry(entry);
                if (idx >= 0)
                {
                    hitIndices.Add(idx);
                }
            }
        }

        var nextIndices = FileSelectionHelper.ApplyMarqueeSelection(
            _marqueeBaseSelection,
            hitIndices,
            _marqueeToggleModifier,
            _marqueeAdditiveModifier);

        var primaryIdx = nextIndices.Count > 0 ? nextIndices[^1] : (int?)null;
        ApplySelectedIndices(nextIndices, primaryIdx);
        if (nextIndices.Count > 0)
        {
            _selectionAnchorIndex = nextIndices[0];
        }
    }

    private void ResetMarqueeState(IPointer? pointer)
    {
        _isMarqueeCandidate = false;
        _isMarqueeSelecting = false;
        _marqueeBaseSelection = [];
        if (SelectionMarqueeBox is not null)
        {
            SelectionMarqueeBox.IsVisible = false;
            SelectionMarqueeBox.Width = 0;
            SelectionMarqueeBox.Height = 0;
        }

        if (pointer is not null && ReferenceEquals(pointer.Captured, DropTargetGrid))
        {
            pointer.Capture(null);
        }
    }

    private void OnFileAreaPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isMarqueeCandidate || _isMarqueeSelecting)
        {
            var wasMarquee = _isMarqueeSelecting;
            ResetMarqueeState(e.Pointer);
            if (wasMarquee)
            {
                e.Handled = true;
            }

            return;
        }

        if (_pendingSingleSelectOnRelease is int pendingIndex && !_isDraggingRemoteEntry)
        {
            _pendingSingleSelectOnRelease = null;
            ApplySelectedIndices([pendingIndex], pendingIndex);
            _selectionAnchorIndex = pendingIndex;
            GetActiveListBox()?.Focus();
        }
        else
        {
            _pendingSingleSelectOnRelease = null;
        }

        if (_dragCandidateEntry is null) return;

        var entry = _dragCandidateEntry;
        var draggedEntries = _draggedEntries;
        var targetFolder = _hoveredDropFolder;
        var wasDragging = _isDraggingRemoteEntry;
        var releasePos = e.GetPosition(this);
        ResetRemoteDragState(e.Pointer);

        if (!wasDragging) return;

        // 1. 若松手位置落在当前目录的某个子目录上，执行移动到该目录
        if (targetFolder is not null && draggedEntries.Count > 0 && MoveEntriesToDirectoryHandler is { } moveHandler)
        {
            e.Handled = true;
            _ = ExecuteMoveWithToastAsync(moveHandler, draggedEntries, targetFolder);
            return;
        }

        // 2. 拖出文件管理器边界（释放到桌面或宿主机区域）即触发下载到宿主机 ~/Downloads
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

    private async Task ExecuteMoveWithToastAsync(
        Func<IReadOnlyList<RemoteFileEntry>, RemoteFileEntry, Task<bool>> moveHandler,
        IReadOnlyList<RemoteFileEntry> draggedEntries,
        RemoteFileEntry targetFolder)
    {
        var moved = await moveHandler(draggedEntries, targetFolder);
        if (!moved) return;

        var message = draggedEntries.Count == 1
            ? $"已移动「{draggedEntries[0].Name}」到「{targetFolder.Name}」"
            : $"已移动 {draggedEntries.Count} 个项目到「{targetFolder.Name}」";
        ShowTransientToast(message);
    }

    private void ShowTransientToast(string message, int durationMs = 2600)
    {
        if (ToastNotificationBadge is null || ToastNotificationText is null) return;

        try { _toastHideCts?.Cancel(); } catch (ObjectDisposedException) { }
        _toastHideCts?.Dispose();
        var cts = new CancellationTokenSource();
        _toastHideCts = cts;

        ToastNotificationText.Text = message;
        ToastNotificationBadge.IsVisible = true;
        ToastNotificationBadge.Opacity = 1;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(durationMs, cts.Token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (cts.IsCancellationRequested || ToastNotificationBadge is null) return;
                    ToastNotificationBadge.Opacity = 0;
                });

                await Task.Delay(240, cts.Token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (cts.IsCancellationRequested || ToastNotificationBadge is null) return;
                    ToastNotificationBadge.IsVisible = false;
                });
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void OnFileAreaPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ResetMarqueeState(null);
        ResetRemoteDragState(null);
    }

    private void ResetRemoteDragState(IPointer? pointer)
    {
        _dragCandidateEntry = null;
        _draggedEntries = [];
        _hoveredDropFolder = null;
        _draggedThumbnails = [];
        _dragGhostInitialized = false;
        _dragGhostRenderedFolder = null;
        _isDraggingRemoteEntry = false;
        IsRemoteDragActive = false;
        if (FolderDropHighlightBox is not null)
        {
            FolderDropHighlightBox.IsVisible = false;
        }
        if (DragMoveGhostBadge is not null)
        {
            DragMoveGhostBadge.IsVisible = false;
        }
        if (DragMoveGhostContent is not null)
        {
            DragMoveGhostContent.Content = null;
        }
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

    // ===== 列表 / 网格可视区图片缩略图懒加载（滚动与切目录自动取消） =====

    private void OnFileContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not Control container) return;
        CancelThumbLoad(container);
        ResetContainerThumbnail(container);
        ScheduleThumbnailScan();
    }

    private void OnFileContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is not Control container) return;
        CancelThumbLoad(container);
        ResetContainerThumbnail(container);
    }

    private void OnFileAreaScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // 快速滚动时立刻取消已滚出可视区的旧下载，第一时间释放并发槽位给新可视区
        CancelOutOfViewportThumbLoads();
        ScheduleThumbnailScan();
    }

    private void ScheduleThumbnailScan()
    {
        if (ThumbnailLoader is null) return;
        _thumbScanDebounce.Stop();
        _thumbScanDebounce.Start();
    }

    private static bool IsContainerInViewport(Control container, ListBox activeListBox, double bufferPx)
    {
        if (container.Bounds.Height <= 0) return false;
        var pos = container.TranslatePoint(default, activeListBox);
        if (!pos.HasValue) return false;
        var viewportHeight = activeListBox.Bounds.Height;
        return pos.Value.Y + container.Bounds.Height >= -bufferPx &&
               pos.Value.Y <= viewportHeight + bufferPx;
    }

    private void CancelOutOfViewportThumbLoads()
    {
        if (_activeThumbLoads.Count == 0) return;
        var activeListBox = IsGridView ? FileGridBox : FileListBox;
        if (activeListBox is null || !activeListBox.IsVisible || activeListBox.Bounds.Height <= 1)
        {
            CancelAllThumbLoads();
            return;
        }

        const double bufferPx = 120;
        foreach (var container in _activeThumbLoads.Keys.ToArray())
        {
            if (container.FindAncestorOfType<ListBox>() != activeListBox ||
                !IsContainerInViewport(container, activeListBox, bufferPx))
            {
                CancelThumbLoad(container);
            }
        }
    }

    private void RefreshVisibleThumbnails()
    {
        var loader = ThumbnailLoader;
        if (loader is null) return;

        var activeListBox = IsGridView ? FileGridBox : FileListBox;
        if (activeListBox is null || !activeListBox.IsVisible || activeListBox.Bounds.Height <= 1) return;

        var currentPath = CurrentPath;
        const double bufferPx = 120;
        var realizedSet = new HashSet<Control>();
        var needsLayoutRetry = false;

        foreach (var container in activeListBox.GetRealizedContainers())
        {
            realizedSet.Add(container);

            if (container.DataContext is not RemoteFileEntry entry || !entry.IsImage || entry.IsDirectory || entry.IsAccessDenied)
            {
                CancelThumbLoad(container);
                ResetContainerThumbnail(container);
                continue;
            }

            if (container.Bounds.Height <= 0)
            {
                needsLayoutRetry = true;
                continue;
            }

            if (!IsContainerInViewport(container, activeListBox, bufferPx))
            {
                CancelThumbLoad(container);
                continue;
            }

            var entryKey = $"{currentPath}|{entry.Name}|{entry.ModifiedDisplay}|{entry.SizeDisplay}";
            var (frame, image) = FindThumbnailControls(container);
            if (frame is null || image is null)
            {
                // 容器模板尚未完成挂载时安排一次 Loaded 重试，避免快速滚动后永久漏加载
                needsLayoutRetry = true;
                continue;
            }

            if (frame.IsVisible && string.Equals(frame.Tag as string, entryKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (_activeThumbLoads.TryGetValue(container, out var existing))
            {
                if (string.Equals(existing.EntryKey, entryKey, StringComparison.Ordinal))
                {
                    continue;
                }

                CancelThumbLoad(container);
            }

            var cts = new CancellationTokenSource();
            _activeThumbLoads[container] = (cts, entryKey);
            _ = LoadContainerThumbnailAsync(container, frame, image, entry, currentPath, entryKey, loader, cts);
        }

        // 清理已脱离当前 realized 集合的悬空任务
        foreach (var staleContainer in _activeThumbLoads.Keys.ToArray())
        {
            if (!realizedSet.Contains(staleContainer))
            {
                CancelThumbLoad(staleContainer);
            }
        }

        if (needsLayoutRetry && !_thumbRetryScheduled)
        {
            _thumbRetryScheduled = true;
            Dispatcher.UIThread.Post(() =>
            {
                _thumbRetryScheduled = false;
                ScheduleThumbnailScan();
            }, DispatcherPriority.Loaded);
        }
    }

    private async Task LoadContainerThumbnailAsync(
        Control container,
        Border frame,
        Image image,
        RemoteFileEntry entry,
        string directoryPath,
        string entryKey,
        Func<RemoteFileEntry, string, CancellationToken, Task<Bitmap?>> loader,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var bitmap = await loader(entry, directoryPath, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || bitmap is null) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested) return;
                if (container.DataContext is not RemoteFileEntry current ||
                    !string.Equals(current.Name, entry.Name, StringComparison.Ordinal) ||
                    !string.Equals(CurrentPath, directoryPath, StringComparison.Ordinal))
                {
                    return;
                }

                image.Source = bitmap;
                frame.Tag = entryKey;
                frame.IsVisible = true;
            });
        }
        catch (OperationCanceledException)
        {
            // 滚出可视区或切目录触发取消
        }
        catch
        {
            // 失败静默保持默认图片图标
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_activeThumbLoads.TryGetValue(container, out var cur) && ReferenceEquals(cur.Cts, cts))
                {
                    _activeThumbLoads.Remove(container);
                }

                cts.Dispose();
            });
        }
    }

    private void CancelThumbLoad(Control container)
    {
        if (_activeThumbLoads.Remove(container, out var item))
        {
            // 仅取消，不在此处 Dispose；由 LoadContainerThumbnailAsync 的 finally 统一释放，避免跨线程 ObjectDisposedException
            try { item.Cts.Cancel(); } catch { }
        }
    }

    private void CancelAllThumbLoads()
    {
        _thumbScanDebounce.Stop();
        foreach (var (_, item) in _activeThumbLoads)
        {
            try { item.Cts.Cancel(); } catch { }
        }

        _activeThumbLoads.Clear();
    }

    private static void ResetContainerThumbnail(Control container)
    {
        var (frame, image) = FindThumbnailControls(container);
        if (frame is not null)
        {
            frame.IsVisible = false;
            frame.Tag = null;
        }

        if (image is not null)
        {
            image.Source = null;
        }
    }

    private static (Border? Frame, Image? Image) FindThumbnailControls(Control container)
    {
        Border? frame = null;
        Image? image = null;
        foreach (var visual in container.GetVisualDescendants())
        {
            if (visual is Border { Name: "ListThumbFrame" or "GridThumbFrame" } b)
            {
                frame = b;
            }
            else if (visual is Image { Name: "ListThumbImage" or "GridThumbImage" } img)
            {
                image = img;
            }

            if (frame is not null && image is not null) break;
        }

        return (frame, image);
    }
}
