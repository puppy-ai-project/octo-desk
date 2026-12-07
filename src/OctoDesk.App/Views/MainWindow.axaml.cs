using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using OctoDesk.App.Controls;
using OctoDesk.Application.Services;
using OctoDesk.Desktop.Controls;
using OctoDesk.Desktop.ViewModels;

namespace OctoDesk.App.Views;

/// <summary>
/// 主窗口视图代码后置：仅处理纯视图交互（顶层拖动、虚拟窗口拖动与八方向缩放、Esc 取消弹层），不含业务逻辑。
/// </summary>
public partial class MainWindow : CustomWindow
{
    private const double VirtualResizeGripSize = 8;
    private const double VirtualCornerResizeGripSize = 16;

    private readonly DesktopShellViewModel _viewModel;
    private readonly VirtualWindowTransitionAnimator _windowTransitionAnimator;
    private VirtualWindowViewModel? _draggingWindow;
    private Point _dragStartPointer;
    private double _dragStartLeft;
    private double _dragStartTop;

    private VirtualWindowViewModel? _resizingWindow;
    private WindowEdge? _resizingEdge;
    private Point _resizeStartPointer;
    private double _resizeStartLeft;
    private double _resizeStartTop;
    private double _resizeStartWidth;
    private double _resizeStartHeight;

    // 桌面图标自由拖动与边界约束状态
    private Control? _selectedDesktopIcon;
    private Control? _draggingDesktopIcon;
    private Point _desktopIconDragStartPointer;
    private double _desktopIconDragStartLeft;
    private double _desktopIconDragStartTop;
    private bool _isDesktopIconDragging;
    private int _desktopIconTopZIndex = 1;
    private readonly Avalonia.Threading.DispatcherTimer _windowSizeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Size _normalWindowSize;

    // 顶部多服务器 Tab 拖动换序状态
    private WorkspaceTabViewModel? _draggingWorkspaceTab;
    private Border? _draggingWorkspaceTabBorder;
    private Point _workspaceTabDragStartPoint;
    private PixelPoint _workspaceTabDragStartScreen;
    private bool _isWorkspaceTabDragging;

    // 顶部工具栏按钮按住拖动转为拖动主窗口的起点（零阈值：按下抬起为点击，一移动即刻拖窗）
    private Point? _pendingChromeToolbarDragStart;
    private PixelPoint _pendingChromeToolbarDragStartScreen;

    public MainWindow(DesktopShellViewModel viewModel)
    {
        _viewModel = viewModel;
        _viewModel.PickHostApplicationHandler = PickHostApplicationAsync;
        _viewModel.PickHostDirectoryHandler = PickHostDirectoryAsync;
        _viewModel.PickSaveJsonFileHandler = PickSaveJsonFileAsync;
        _viewModel.PickOpenJsonFileHandler = PickOpenJsonFileAsync;
        _viewModel.PickImageFileHandler = PickImageFileAsync;
        DataContext = viewModel;
        InitializeComponent();
        var screen = Screens.Primary;
        var maxWidth = screen is null ? 1440 : Math.Max(MinWidth, screen.WorkingArea.Width / screen.Scaling);
        var maxHeight = screen is null ? 900 : Math.Max(MinHeight, screen.WorkingArea.Height / screen.Scaling);
        Width = double.IsFinite(viewModel.MainWindowWidth) ? Math.Clamp(viewModel.MainWindowWidth, MinWidth, maxWidth) : Math.Min(1440, maxWidth);
        Height = double.IsFinite(viewModel.MainWindowHeight) ? Math.Clamp(viewModel.MainWindowHeight, MinHeight, maxHeight) : Math.Min(900, maxHeight);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _normalWindowSize = new Size(Width, Height);
        _windowSizeSaveTimer.Tick += (_, _) =>
        {
            _windowSizeSaveTimer.Stop();
            _viewModel.SaveMainWindowSize(_normalWindowSize.Width, _normalWindowSize.Height);
        };
        SizeChanged += (_, e) =>
        {
            if (WindowState != WindowState.Normal || e.NewSize.Width < MinWidth || e.NewSize.Height < MinHeight) return;
            _normalWindowSize = e.NewSize;
            _windowSizeSaveTimer.Stop();
            _windowSizeSaveTimer.Start();
        };
        _windowTransitionAnimator = new VirtualWindowTransitionAnimator(VirtualWindowsHost, WorkspaceDockControl);
        _windowTransitionAnimator.BindWindows(_viewModel.ActiveWindows);
        if (WorkspaceTabsControl is not null)
        {
            WorkspaceTabsControl.PointerMoved += OnWorkspaceTabPointerMoved;
            WorkspaceTabsControl.PointerReleased += OnWorkspaceTabPointerReleased;
            WorkspaceTabsControl.PointerCaptureLost += OnWorkspaceTabPointerCaptureLost;
        }
        AddHandler(PointerPressedEvent, OnWindowTunnelPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnWindowTunnelPointerMovedForBorderless, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnWindowTunnelPointerReleasedForToolbarDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += OnWindowPointerExitedForBorderless;
        if (DesktopIconsCanvas is not null)
        {
            DesktopIconsCanvas.AddHandler(PointerPressedEvent, OnDesktopIconPointerPressed, RoutingStrategies.Tunnel);
            DesktopIconsCanvas.AddHandler(PointerMovedEvent, OnDesktopIconPointerMoved, RoutingStrategies.Tunnel);
            DesktopIconsCanvas.AddHandler(PointerReleasedEvent, OnDesktopIconPointerReleased, RoutingStrategies.Tunnel);
            DesktopIconsCanvas.AddHandler(PointerCaptureLostEvent, OnDesktopIconPointerCaptureLost, RoutingStrategies.Tunnel);
        }
        if (WorkspaceHostGrid is not null)
        {
            WorkspaceHostGrid.PointerMoved += OnWorkspaceHostPointerMoved;
            WorkspaceHostGrid.PointerReleased += OnWorkspaceHostPointerReleased;
            WorkspaceHostGrid.PointerCaptureLost += OnWorkspaceHostPointerCaptureLost;
            WorkspaceHostGrid.SizeChanged += (_, _) =>
            {
                _viewModel.UpdateDesktopViewportSize(WorkspaceHostGrid.Bounds.Width, WorkspaceHostGrid.Bounds.Height);
                LayoutAndClampDesktopIcons();
            };
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.DesktopIconLayoutChanged += LayoutAndClampDesktopIcons;
        Opened += OnMainWindowOpened;
        Closed += (_, _) =>
        {
            _windowSizeSaveTimer.Stop();
            _viewModel.SaveMainWindowSize(_normalWindowSize.Width, _normalWindowSize.Height);
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.DesktopIconLayoutChanged -= LayoutAndClampDesktopIcons;
            _windowTransitionAnimator.Dispose();
            WorkspaceDockTooltipPresenter?.HideImmediately();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(DesktopShellViewModel.ActiveWorkspace), StringComparison.Ordinal))
        {
            WorkspaceDockTooltipPresenter?.HideImmediately();
            _windowTransitionAnimator.BindWindows(_viewModel.ActiveWindows);
            Avalonia.Threading.Dispatcher.UIThread.Post(LayoutAndClampDesktopIcons, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        else if (string.Equals(e.PropertyName, nameof(DesktopShellViewModel.ActiveWindows), StringComparison.Ordinal))
        {
            _windowTransitionAnimator.BindWindows(_viewModel.ActiveWindows);
        }
        else if (string.Equals(e.PropertyName, nameof(DesktopShellViewModel.IsBorderlessMode), StringComparison.Ordinal))
        {
            // 刚点击切换为无边框模式时鼠标还在顶部，先保持半透明显示，鼠标移出顶部后自动平滑隐藏；退出时复位
            SetBorderlessTitleBarRevealed(_viewModel.IsBorderlessMode);
        }
    }

    private bool _isBorderlessTitleBarRevealed;

    private void SetBorderlessTitleBarRevealed(bool revealed)
    {
        if (TopChromeBar is null) return;
        var next = _viewModel.IsBorderlessMode && revealed;
        if (_isBorderlessTitleBarRevealed == next) return;
        _isBorderlessTitleBarRevealed = next;
        TopChromeBar.Classes.Set("revealed", next);
    }

    private void OnWindowTunnelPointerMovedForBorderless(object? sender, PointerEventArgs e)
    {
        // 工具栏按钮上按住移动即刻无缝转为拖动整个主窗口（零阈值；按下未移动直接抬起仍正常触发按钮点击）
        if (_pendingChromeToolbarDragStart.HasValue)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _pendingChromeToolbarDragStart = null;
            }
            else
            {
                var p = e.GetPosition(this);
                var dx = p.X - _pendingChromeToolbarDragStart.Value.X;
                var dy = p.Y - _pendingChromeToolbarDragStart.Value.Y;
                if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
                {
                    var startScreen = _pendingChromeToolbarDragStartScreen;
                    _pendingChromeToolbarDragStart = null;
                    BeginChromeDragFromPointer(e, startScreen);
                    return;
                }
            }
        }

        if (!_viewModel.IsBorderlessMode)
        {
            if (_isBorderlessTitleBarRevealed)
            {
                SetBorderlessTitleBarRevealed(false);
            }
            return;
        }

        // 正在拖动主窗口、拖动或缩放虚拟窗口时，保持当前状态不误呼出也不误隐藏
        if (IsChromeDragging || _draggingWindow is not null || _resizingWindow is not null || _isDesktopIconDragging)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (!_isBorderlessTitleBarRevealed)
        {
            if (pos.Y <= 12)
            {
                SetBorderlessTitleBarRevealed(true);
            }
        }
        else
        {
            if (pos.Y > 44 && _draggingWorkspaceTab is null)
            {
                SetBorderlessTitleBarRevealed(false);
            }
        }
    }

    private void OnWindowTunnelPointerReleasedForToolbarDrag(object? sender, PointerReleasedEventArgs e)
    {
        _pendingChromeToolbarDragStart = null;
    }

    private void OnWindowPointerExitedForBorderless(object? sender, PointerEventArgs e)
    {
        if (_viewModel.IsBorderlessMode && _isBorderlessTitleBarRevealed && _draggingWorkspaceTab is null && !IsChromeDragging)
        {
            SetBorderlessTitleBarRevealed(false);
        }
    }

    private async Task<string?> PickHostApplicationAsync(string title)
    {
        // macOS 上 .app 本质是目录，Avalonia OpenFilePickerAsync 会因 File.Exists==false 过滤掉返回值；
        // 直接通过系统原生 choose file 对话框返回 .app / 可执行文件的真实 POSIX 路径。
        if (OperatingSystem.IsMacOS())
        {
            return await PickMacOsApplicationAsync(title);
        }

        if (StorageProvider is null || !StorageProvider.CanOpen) return null;

        var startDir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        IStorageFolder? suggestedFolder = null;
        if (!string.IsNullOrWhiteSpace(startDir) && Directory.Exists(startDir))
        {
            suggestedFolder = await StorageProvider.TryGetFolderFromPathAsync(new Uri(startDir));
        }

        IReadOnlyList<FilePickerFileType>? filters = OperatingSystem.IsWindows()
            ?
            [
                new FilePickerFileType("可执行程序")
                {
                    Patterns = ["*.exe"]
                },
                FilePickerFileTypes.All
            ]
            : null;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggestedFolder,
            FileTypeFilter = filters
        });

        if (files.Count == 0) return null;
        var path = files[0].TryGetLocalPath()
                   ?? (files[0].Path is { IsAbsoluteUri: true } u ? Uri.UnescapeDataString(u.LocalPath) : null);
        return string.IsNullOrWhiteSpace(path) ? null : path.TrimEnd('/', '\\');
    }

    private static async Task<string?> PickMacOsApplicationAsync(string title)
    {
        var safeTitle = title.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var script = $"POSIX path of (choose file with prompt \"{safeTitle}\" default location (POSIX file \"/Applications\"))";
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/osascript",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);

        using var proc = Process.Start(psi);
        if (proc is null) return null;

        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0) return null;

        var picked = stdout.Trim();
        if (string.IsNullOrWhiteSpace(picked)) return null;
        return picked.Length > 1 ? picked.TrimEnd('/') : picked;
    }

    private async Task<string?> PickHostDirectoryAsync(string title, string? initialDirectory)
    {
        if (StorageProvider is null || !StorageProvider.CanPickFolder) return null;

        IStorageFolder? suggestedFolder = null;
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            suggestedFolder = await StorageProvider.TryGetFolderFromPathAsync(new Uri(initialDirectory));
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggestedFolder
        });

        if (folders.Count == 0) return null;
        var path = folders[0].TryGetLocalPath()
                   ?? (folders[0].Path is { IsAbsoluteUri: true } u ? Uri.UnescapeDataString(u.LocalPath) : null);
        if (string.IsNullOrWhiteSpace(path)) return null;
        return path.Length > 1 ? path.TrimEnd('/', '\\') : path;
    }

    private async Task<string?> PickSaveJsonFileAsync(string title, string suggestedFileName, string? initialDirectory)
    {
        if (StorageProvider is null || !StorageProvider.CanSave) return null;

        IStorageFolder? suggestedFolder = null;
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            suggestedFolder = await StorageProvider.TryGetFolderFromPathAsync(new Uri(initialDirectory));
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "json",
            SuggestedStartLocation = suggestedFolder,
            FileTypeChoices =
            [
                new FilePickerFileType("JSON 配置文件") { Patterns = ["*.json"] },
                FilePickerFileTypes.All
            ]
        });

        if (file is null) return null;
        var path = file.TryGetLocalPath()
                   ?? (file.Path is { IsAbsoluteUri: true } u ? Uri.UnescapeDataString(u.LocalPath) : null);
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private async Task<string?> PickOpenJsonFileAsync(string title, string? initialDirectory)
    {
        if (StorageProvider is null || !StorageProvider.CanOpen) return null;

        IStorageFolder? suggestedFolder = null;
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            suggestedFolder = await StorageProvider.TryGetFolderFromPathAsync(new Uri(initialDirectory));
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggestedFolder,
            FileTypeFilter =
            [
                new FilePickerFileType("JSON 配置文件") { Patterns = ["*.json"] },
                FilePickerFileTypes.All
            ]
        });

        if (files.Count == 0) return null;
        var path = files[0].TryGetLocalPath()
                   ?? (files[0].Path is { IsAbsoluteUri: true } u ? Uri.UnescapeDataString(u.LocalPath) : null);
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private async Task<string?> PickImageFileAsync(string title)
    {
        if (StorageProvider is null || !StorageProvider.CanOpen) return null;

        var picturesDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        IStorageFolder? suggestedFolder = null;
        if (!string.IsNullOrWhiteSpace(picturesDir) && Directory.Exists(picturesDir))
        {
            suggestedFolder = await StorageProvider.TryGetFolderFromPathAsync(new Uri(picturesDir));
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggestedFolder,
            FileTypeFilter =
            [
                new FilePickerFileType("图片文件") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"] },
                FilePickerFileTypes.All
            ]
        });

        if (files.Count == 0) return null;
        var path = files[0].TryGetLocalPath()
                   ?? (files[0].Path is { IsAbsoluteUri: true } u ? Uri.UnescapeDataString(u.LocalPath) : null);
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private void OnWindowTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pendingChromeToolbarDragStart = null;

        // 在顶层窗口栏或顶部工具栏的按钮上按下左键（排除红绿灯与 Tab 关闭按钮），记录起点以支持按住拖动整个主窗口
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Visual pressedVisual)
        {
            var inTopChrome = TopChromeBar is not null &&
                              (ReferenceEquals(pressedVisual, TopChromeBar) || pressedVisual.GetVisualAncestors().Any(a => ReferenceEquals(a, TopChromeBar)));
            var inStatusBar = WorkspaceStatusBar is not null &&
                              (ReferenceEquals(pressedVisual, WorkspaceStatusBar) || pressedVisual.GetVisualAncestors().Any(a => ReferenceEquals(a, WorkspaceStatusBar)));

            if (inTopChrome || inStatusBar)
            {
                var btn = pressedVisual as Button ?? pressedVisual.FindAncestorOfType<Button>();
                if (btn is not null &&
                    !btn.Classes.Contains("traffic-btn") &&
                    !btn.Classes.Contains("tab-close-btn"))
                {
                    var localPos = e.GetPosition(this);
                    _pendingChromeToolbarDragStart = localPos;
                    _pendingChromeToolbarDragStartScreen = this.PointToScreen(localPos);
                }
            }
        }

        // 点击桌面图标之外的区域时取消桌面图标选中态
        if (_selectedDesktopIcon is not null && FindDesktopIconFromSource(e.Source) is null)
        {
            SelectDesktopIcon(null);
        }

        // 点击任意虚拟窗口内部内容（包括列表项、按钮、输入框、滚动条等会吞掉 Bubble PointerPressed 的控件）时，
        // 在 Tunnel 阶段立即将该虚拟窗口置顶聚焦，并优先响应四角/四边缩放热区（防止子控件吞掉四角缩放）。
        if (e.Source is Visual sourceVisual && sourceVisual.GetVisualAncestors().Any(a => ReferenceEquals(a, VirtualWindowsHost)))
        {
            Border? windowFrame = null;
            VirtualWindowViewModel? targetVm = null;
            for (Visual? cur = sourceVisual; cur is not null && !ReferenceEquals(cur, VirtualWindowsHost); cur = cur.GetVisualParent())
            {
                if (cur is Border border && border.DataContext is VirtualWindowViewModel vm)
                {
                    // 持续向上取到最外层的虚拟窗口容器 Border（含 5px 外扩缩放热区）
                    windowFrame = border;
                    targetVm = vm;
                }
            }

            if (targetVm is not null)
            {
                if (!targetVm.IsFocused)
                {
                    _viewModel.FocusWindow(targetVm);
                }

                if (windowFrame is not null &&
                    !targetVm.IsMaximized &&
                    e.GetCurrentPoint(windowFrame).Properties.IsLeftButtonPressed)
                {
                    var edge = HitTestVirtualEdge(e.GetPosition(windowFrame), windowFrame.Bounds.Width, windowFrame.Bounds.Height);
                    var isCorner = edge is WindowEdge.NorthWest or WindowEdge.NorthEast or WindowEdge.SouthWest or WindowEdge.SouthEast;
                    if (edge.HasValue && (isCorner || !IsInsideControl<ScrollBar>(e.Source)))
                    {
                        _resizingWindow = targetVm;
                        _resizingEdge = edge.Value;
                        _resizeStartPointer = e.GetPosition(WorkspaceHostGrid);
                        _resizeStartLeft = targetVm.Left;
                        _resizeStartTop = targetVm.Top;
                        _resizeStartWidth = targetVm.Width;
                        _resizeStartHeight = targetVm.Height;
                        e.Pointer.Capture(WorkspaceHostGrid);
                        e.Handled = true;
                        return;
                    }
                }
            }
        }

        if (FocusManager?.GetFocusedElement() is not TextBox focusedTextBox)
        {
            return;
        }

        if (e.Source is Visual source &&
            (ReferenceEquals(source, focusedTextBox) || source.FindAncestorOfType<TextBox>() is not null))
        {
            return;
        }

        FocusManager.ClearFocus();
    }

    private async void OnMainWindowOpened(object? sender, EventArgs e)
    {
        Opened -= OnMainWindowOpened;
        CenterOnCurrentScreen();
        try
        {
            await _viewModel.LoadSavedHostsAsync();
        }
        catch (Exception ex)
        {
            _viewModel.ShowDialog("初始化本地数据失败", ex.Message);
        }
    }

    private void CenterOnCurrentScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1;
        var maxWidth = Math.Max(MinWidth, area.Width / scale);
        var maxHeight = Math.Max(MinHeight, area.Height / scale);
        Width = Math.Min(Width, maxWidth);
        Height = Math.Min(Height, maxHeight);
        var pixelWidth = (int)Math.Round(Width * scale);
        var pixelHeight = (int)Math.Round(Height * scale);
        Position = new PixelPoint(area.X + (area.Width - pixelWidth) / 2, area.Y + (area.Height - pixelHeight) / 2);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        // 双平台新建文件管理器窗口快捷键：macOS 为 Cmd+N，Windows/Linux 为 Ctrl+N
        var isNewWindowModifier = OperatingSystem.IsMacOS()
            ? e.KeyModifiers.HasFlag(KeyModifiers.Meta)
            : e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (e.Key == Key.N && isNewWindowModifier &&
            !_viewModel.IsPreferencesOpen &&
            !_viewModel.IsDialogOpen &&
            !_viewModel.IsAddHostDialogOpen &&
            !_viewModel.IsPasswordPromptOpen &&
            !_viewModel.IsHostKeyDialogOpen &&
            !_viewModel.IsServerManagerOpen &&
            _viewModel.ActiveWorkspace?.IsConnected == true)
        {
            _ = _viewModel.NewFileManagerWindowAsync();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsLocalFilePickerOpen)
            {
                _viewModel.CloseLocalFilePicker();
                e.Handled = true;
            }
            else if (_viewModel.IsPreferencesOpen)
            {
                _viewModel.ClosePreferences();
                e.Handled = true;
            }
            else if (_viewModel.IsDialogOpen)
            {
                _viewModel.CloseDialog();
                e.Handled = true;
            }
            else if (_viewModel.IsHostKeyDialogOpen)
            {
                _viewModel.CancelHostKeyDialog();
                e.Handled = true;
            }
            else if (_viewModel.IsPasswordPromptOpen)
            {
                _viewModel.CancelRuntimePassword();
                e.Handled = true;
            }
            else if (_viewModel.IsAddHostDialogOpen)
            {
                _viewModel.CancelAddHostDialog();
                e.Handled = true;
            }
            else if (_viewModel.IsTaskCenterOpen)
            {
                _viewModel.IsTaskCenterOpen = false;
                e.Handled = true;
            }
            else if (_viewModel.IsServerManagerOpen && _viewModel.HasActiveWorkspace)
            {
                _viewModel.IsServerManagerOpen = false;
                e.Handled = true;
            }
        }
    }

    private void OnChromePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control source && (source is Button || source.FindAncestorOfType<Button>() is not null))
        {
            return;
        }

        StartChromeDrag(e);
    }

    private bool _closeApproved;
    private bool _checkingClose;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeApproved || e.Cancel) return;
        if (_checkingClose) { e.Cancel = true; return; }
        var check = _viewModel.CanCloseApplicationsAsync();
        if (check.IsCompletedSuccessfully) { e.Cancel = !check.Result; return; }
        e.Cancel = true;
        _checkingClose = true;
        _ = CompleteCloseAsync(check);
    }

    private async Task CompleteCloseAsync(Task<bool> check)
    {
        try
        {
            if (!await check) return;
            _closeApproved = true; Close();
        }
        catch (Exception ex) { _viewModel.ShowDialog("无法关闭文档",ex.Message); }
        finally { _checkingClose = false; }
    }

    private void OnCloseTopWindowClick(object? sender, RoutedEventArgs e) => Close();
    private void OnMinimizeTopWindowClick(object? sender, RoutedEventArgs e) => MinimizeWindow();
    private void OnMaximizeTopWindowClick(object? sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void OnLocalFilePickerEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel.SelectedLocalFilePickerEntry is { } entry)
        {
            _viewModel.ActivateLocalFilePickerEntry(entry);
            e.Handled = true;
        }
    }

    private void OnVirtualWindowMaximizeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: VirtualWindowViewModel vm })
        {
            _viewModel.ApplyVirtualWindowMaximize(vm, WorkspaceHostGrid.Bounds.Width, WorkspaceHostGrid.Bounds.Height);
        }
    }

    private void OnVirtualWindowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: VirtualWindowViewModel vm } frame)
        {
            return;
        }

        _viewModel.FocusWindow(vm);

        if (vm.IsMaximized || !e.GetCurrentPoint(frame).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 1. 最高优先级：四边与四角缩放热区（四角 16px，直边 8px；非四角区域不拦截滚动条）
        var edge = HitTestVirtualEdge(e.GetPosition(frame), frame.Bounds.Width, frame.Bounds.Height);
        var isCorner = edge is WindowEdge.NorthWest or WindowEdge.NorthEast or WindowEdge.SouthWest or WindowEdge.SouthEast;
        if (edge.HasValue && (isCorner || !IsInsideControl<ScrollBar>(e.Source)))
        {
            _resizingWindow = vm;
            _resizingEdge = edge.Value;
            _resizeStartPointer = e.GetPosition(WorkspaceHostGrid);
            _resizeStartLeft = vm.Left;
            _resizeStartTop = vm.Top;
            _resizeStartWidth = vm.Width;
            _resizeStartHeight = vm.Height;
            e.Pointer.Capture(WorkspaceHostGrid);
            e.Handled = true;
            return;
        }

        // 2. 侧边栏空白处、底部路径栏空白处、一体化窗口工具栏空白处支持双击最大化与拖拽移动虚拟窗口
        if (IsInWindowDragArea(e.Source) && !IsInteractiveControl(e.Source))
        {
            if (e.ClickCount == 2)
            {
                _viewModel.ApplyVirtualWindowMaximize(vm, WorkspaceHostGrid.Bounds.Width, WorkspaceHostGrid.Bounds.Height);
                e.Handled = true;
                return;
            }

            _draggingWindow = vm;
            _dragStartPointer = e.GetPosition(WorkspaceHostGrid);
            _dragStartLeft = vm.Left;
            _dragStartTop = vm.Top;
            // 将指针捕获固定在静止的 WorkspaceHostGrid 上，避免捕获移动中的窗口子控件导致起始帧滑移延迟
            e.Pointer.Capture(WorkspaceHostGrid);
            e.Handled = true;
        }
    }

    private void OnVirtualWindowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Control { DataContext: VirtualWindowViewModel vm } frame)
        {
            return;
        }

        if (_draggingWindow is not null && ReferenceEquals(_draggingWindow, vm))
        {
            var current = e.GetPosition(WorkspaceHostGrid);
            var desiredLeft = _dragStartLeft + (current.X - _dragStartPointer.X);
            var desiredTop = _dragStartTop + (current.Y - _dragStartPointer.Y);

            _viewModel.MoveVirtualWindow(
                _draggingWindow,
                desiredLeft,
                desiredTop,
                WorkspaceHostGrid.Bounds.Width,
                WorkspaceHostGrid.Bounds.Height);
            e.Handled = true;
            return;
        }

        if (_resizingWindow is not null && _resizingEdge.HasValue)
        {
            var current = e.GetPosition(WorkspaceHostGrid);
            var dx = current.X - _resizeStartPointer.X;
            var dy = current.Y - _resizeStartPointer.Y;
            var edge = _resizingEdge.Value;

            var newLeft = _resizeStartLeft;
            var newTop = _resizeStartTop;
            var newWidth = _resizeStartWidth;
            var newHeight = _resizeStartHeight;

            if (edge is WindowEdge.East or WindowEdge.NorthEast or WindowEdge.SouthEast)
            {
                newWidth = Math.Max(VirtualWindowCoordinator.MinWindowWidth, _resizeStartWidth + dx);
            }
            else if (edge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest)
            {
                var proposed = Math.Max(VirtualWindowCoordinator.MinWindowWidth, _resizeStartWidth - dx);
                newLeft = _resizeStartLeft + (_resizeStartWidth - proposed);
                newWidth = proposed;
            }

            if (edge is WindowEdge.South or WindowEdge.SouthWest or WindowEdge.SouthEast)
            {
                newHeight = Math.Max(VirtualWindowCoordinator.MinWindowHeight, _resizeStartHeight + dy);
            }
            else if (edge is WindowEdge.North or WindowEdge.NorthWest or WindowEdge.NorthEast)
            {
                var proposed = Math.Max(VirtualWindowCoordinator.MinWindowHeight, _resizeStartHeight - dy);
                newTop = _resizeStartTop + (_resizeStartHeight - proposed);
                newHeight = proposed;
            }

            _viewModel.ResizeVirtualWindow(
                _resizingWindow,
                newLeft,
                newTop,
                newWidth,
                newHeight,
                WorkspaceHostGrid.Bounds.Width,
                WorkspaceHostGrid.Bounds.Height);
            e.Handled = true;
            return;
        }

        if (vm.IsMaximized)
        {
            frame.Cursor = Cursor.Default;
            return;
        }

        var hoverEdge = HitTestVirtualEdge(e.GetPosition(frame), frame.Bounds.Width, frame.Bounds.Height);
        var hoverIsCorner = hoverEdge is WindowEdge.NorthWest or WindowEdge.NorthEast or WindowEdge.SouthWest or WindowEdge.SouthEast;
        if (!hoverIsCorner && IsInsideControl<ScrollBar>(e.Source))
        {
            frame.Cursor = Cursor.Default;
            return;
        }

        frame.Cursor = hoverEdge switch
        {
            WindowEdge.North or WindowEdge.South => new Cursor(StandardCursorType.SizeNorthSouth),
            WindowEdge.West or WindowEdge.East => new Cursor(StandardCursorType.SizeWestEast),
            WindowEdge.NorthWest or WindowEdge.SouthEast => new Cursor(StandardCursorType.TopLeftCorner),
            WindowEdge.NorthEast or WindowEdge.SouthWest => new Cursor(StandardCursorType.TopRightCorner),
            _ => Cursor.Default
        };
    }

    private void OnVirtualWindowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingWindow is not null)
        {
            var finishedWindow = _resizingWindow;
            _resizingWindow = null;
            _resizingEdge = null;
            e.Pointer.Capture(null);
            _viewModel.SaveVirtualWindowSize(finishedWindow);
            e.Handled = true;
            return;
        }

        if (_draggingWindow is not null)
        {
            _draggingWindow = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void OnVirtualWindowHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: VirtualWindowViewModel vm } header)
        {
            return;
        }

        if (e.Source is Control source && source.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        // 若点在顶部边或左右上角缩放热区，交由外层虚拟窗口缩放逻辑处理
        var posInHeader = e.GetPosition(header);
        if (posInHeader.Y <= VirtualResizeGripSize ||
            (posInHeader.Y <= VirtualCornerResizeGripSize &&
             (posInHeader.X <= VirtualCornerResizeGripSize || posInHeader.X >= header.Bounds.Width - VirtualCornerResizeGripSize)))
        {
            return;
        }

        _viewModel.FocusWindow(vm);

        if (e.ClickCount == 2)
        {
            _viewModel.ApplyVirtualWindowMaximize(vm, WorkspaceHostGrid.Bounds.Width, WorkspaceHostGrid.Bounds.Height);
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || vm.IsMaximized)
        {
            return;
        }

        _draggingWindow = vm;
        _dragStartPointer = e.GetPosition(WorkspaceHostGrid);
        _dragStartLeft = vm.Left;
        _dragStartTop = vm.Top;
        // 将指针捕获固定在静止的 WorkspaceHostGrid 上，实现 1px 零延迟即时跟手拖动
        e.Pointer.Capture(WorkspaceHostGrid);
        e.Handled = true;
    }

    private void OnVirtualWindowHeaderPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingWindow is null)
        {
            return;
        }

        var current = e.GetPosition(WorkspaceHostGrid);
        var desiredLeft = _dragStartLeft + (current.X - _dragStartPointer.X);
        var desiredTop = _dragStartTop + (current.Y - _dragStartPointer.Y);

        _viewModel.MoveVirtualWindow(
            _draggingWindow,
            desiredLeft,
            desiredTop,
            WorkspaceHostGrid.Bounds.Width,
            WorkspaceHostGrid.Bounds.Height);
    }

    private void OnVirtualWindowHeaderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingWindow is not null)
        {
            _draggingWindow = null;
            e.Pointer.Capture(null);
        }
    }

    private void OnWorkspaceHostPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingWindow is not null)
        {
            if (!e.GetCurrentPoint(WorkspaceHostGrid).Properties.IsLeftButtonPressed)
            {
                _draggingWindow = null;
                e.Pointer.Capture(null);
                return;
            }

            var current = e.GetPosition(WorkspaceHostGrid);
            var desiredLeft = _dragStartLeft + (current.X - _dragStartPointer.X);
            var desiredTop = _dragStartTop + (current.Y - _dragStartPointer.Y);

            _viewModel.MoveVirtualWindow(
                _draggingWindow,
                desiredLeft,
                desiredTop,
                WorkspaceHostGrid.Bounds.Width,
                WorkspaceHostGrid.Bounds.Height);
            e.Handled = true;
            return;
        }

        if (_resizingWindow is not null && _resizingEdge.HasValue)
        {
            if (!e.GetCurrentPoint(WorkspaceHostGrid).Properties.IsLeftButtonPressed)
            {
                _resizingWindow = null;
                _resizingEdge = null;
                e.Pointer.Capture(null);
                return;
            }

            var current = e.GetPosition(WorkspaceHostGrid);
            var dx = current.X - _resizeStartPointer.X;
            var dy = current.Y - _resizeStartPointer.Y;
            var edge = _resizingEdge.Value;

            var newLeft = _resizeStartLeft;
            var newTop = _resizeStartTop;
            var newWidth = _resizeStartWidth;
            var newHeight = _resizeStartHeight;

            if (edge is WindowEdge.East or WindowEdge.NorthEast or WindowEdge.SouthEast)
            {
                newWidth = Math.Max(VirtualWindowCoordinator.MinWindowWidth, _resizeStartWidth + dx);
            }
            else if (edge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest)
            {
                var proposed = Math.Max(VirtualWindowCoordinator.MinWindowWidth, _resizeStartWidth - dx);
                newLeft = _resizeStartLeft + (_resizeStartWidth - proposed);
                newWidth = proposed;
            }

            if (edge is WindowEdge.South or WindowEdge.SouthWest or WindowEdge.SouthEast)
            {
                newHeight = Math.Max(VirtualWindowCoordinator.MinWindowHeight, _resizeStartHeight + dy);
            }
            else if (edge is WindowEdge.North or WindowEdge.NorthWest or WindowEdge.NorthEast)
            {
                var proposed = Math.Max(VirtualWindowCoordinator.MinWindowHeight, _resizeStartHeight - dy);
                newTop = _resizeStartTop + (_resizeStartHeight - proposed);
                newHeight = proposed;
            }

            _viewModel.ResizeVirtualWindow(
                _resizingWindow,
                newLeft,
                newTop,
                newWidth,
                newHeight,
                WorkspaceHostGrid.Bounds.Width,
                WorkspaceHostGrid.Bounds.Height);
            e.Handled = true;
        }
    }

    private void OnWorkspaceHostPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingWindow is not null)
        {
            var finishedWindow = _resizingWindow;
            _resizingWindow = null;
            _resizingEdge = null;
            e.Pointer.Capture(null);
            _viewModel.SaveVirtualWindowSize(finishedWindow);
            e.Handled = true;
            return;
        }

        if (_draggingWindow is not null)
        {
            _draggingWindow = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void OnWorkspaceHostPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _draggingWindow = null;
        _resizingWindow = null;
        _resizingEdge = null;
    }

    private static WindowEdge? HitTestVirtualEdge(Point point, double width, double height)
    {
        var cornerLeft = point.X <= VirtualCornerResizeGripSize;
        var cornerRight = point.X >= width - VirtualCornerResizeGripSize;
        var cornerTop = point.Y <= VirtualCornerResizeGripSize;
        var cornerBottom = point.Y >= height - VirtualCornerResizeGripSize;

        if (cornerTop && cornerLeft) return WindowEdge.NorthWest;
        if (cornerTop && cornerRight) return WindowEdge.NorthEast;
        if (cornerBottom && cornerLeft) return WindowEdge.SouthWest;
        if (cornerBottom && cornerRight) return WindowEdge.SouthEast;

        var left = point.X <= VirtualResizeGripSize;
        var right = point.X >= width - VirtualResizeGripSize;
        var top = point.Y <= VirtualResizeGripSize;
        var bottom = point.Y >= height - VirtualResizeGripSize;

        if (top) return WindowEdge.North;
        if (bottom) return WindowEdge.South;
        if (left) return WindowEdge.West;
        if (right) return WindowEdge.East;
        return null;
    }

    private static bool IsInsideControl<T>(object? source) where T : Visual
        => source is Visual v && (v is T || v.FindAncestorOfType<T>() is not null);

    private static bool IsInteractiveControl(object? source)
    {
        if (source is not Visual visual) return false;
        return visual is Button or TextBox or CheckBox or ComboBox or ListBoxItem or ScrollBar or Thumb or MenuItem
               || visual.FindAncestorOfType<Button>() is not null
               || visual.FindAncestorOfType<TextBox>() is not null
               || visual.FindAncestorOfType<CheckBox>() is not null
               || visual.FindAncestorOfType<ComboBox>() is not null
               || visual.FindAncestorOfType<ListBoxItem>() is not null
               || visual.FindAncestorOfType<ScrollBar>() is not null
               || visual.FindAncestorOfType<Thumb>() is not null
               || visual.FindAncestorOfType<MenuItem>() is not null;
    }

    private static bool IsInWindowDragArea(object? source)
    {
        var current = source as Visual;
        while (current is not null)
        {
            if (current is Control { Tag: string tag } && string.Equals(tag, "WindowDragArea", StringComparison.Ordinal))
            {
                return true;
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    // ===== 桌面图标自由拖动与边界约束（严格限制在虚拟桌面范围内） =====

    private static string? GetDesktopIconKey(Control icon)
    {
        if (icon is Button { CommandParameter: string param } && !string.IsNullOrWhiteSpace(param))
        {
            return param;
        }

        if (icon.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
        {
            return tag;
        }

        return string.IsNullOrWhiteSpace(icon.Name) ? null : icon.Name;
    }

    private void LayoutAndClampDesktopIcons()
    {
        if (DesktopIconsCanvas is null || WorkspaceHostGrid is null) return;
        var hostWidth = WorkspaceHostGrid.Bounds.Width;
        var hostHeight = WorkspaceHostGrid.Bounds.Height;
        if (hostWidth < 40 || hostHeight < 40) return;

        var savedPositions = _viewModel.GetActiveDesktopIconPositions();

        const double defaultIconWidth = 96;
        const double defaultIconHeight = 82;
        const double rightMargin = 20;
        const double topMargin = 20;
        const double spacingY = 12;
        const double spacingX = 12;
        // 初始排布时预留底部 Dock 区域高度，避免默认叠在 Dock 下方
        var autoLayoutMaxBottom = Math.Max(topMargin + defaultIconHeight, hostHeight - 104);

        var col = 0;
        var rowTop = topMargin;

        foreach (var child in DesktopIconsCanvas.Children)
        {
            if (child is not Control icon) continue;
            var iconW = icon.Bounds.Width > 1 ? icon.Bounds.Width : (double.IsNaN(icon.Width) ? defaultIconWidth : icon.Width);
            var iconH = icon.Bounds.Height > 1 ? icon.Bounds.Height : defaultIconHeight;
            var iconKey = GetDesktopIconKey(icon);

            if (iconKey is not null && savedPositions.TryGetValue(iconKey, out var savedPos))
            {
                var (clampedLeft, clampedTop) = VirtualWindowCoordinator.ClampDesktopIconPosition(
                    savedPos.Left, savedPos.Top, iconW, iconH, hostWidth, hostHeight);
                Canvas.SetLeft(icon, clampedLeft);
                Canvas.SetTop(icon, clampedTop);
                continue;
            }

            if (rowTop + iconH > autoLayoutMaxBottom && rowTop > topMargin)
            {
                col++;
                rowTop = topMargin;
            }

            var desiredLeft = hostWidth - rightMargin - iconW - (col * (defaultIconWidth + spacingX));
            var (left, top) = VirtualWindowCoordinator.ClampDesktopIconPosition(
                desiredLeft, rowTop, iconW, iconH, hostWidth, hostHeight);
            Canvas.SetLeft(icon, left);
            Canvas.SetTop(icon, top);
            rowTop += iconH + spacingY;
        }
    }

    private Control? FindDesktopIconFromSource(object? source)
    {
        if (DesktopIconsCanvas is null || source is not Visual visual) return null;
        var current = visual;
        while (current is not null && !ReferenceEquals(current, DesktopIconsCanvas))
        {
            if (current is Control ctrl && DesktopIconsCanvas.Children.Contains(ctrl))
            {
                return ctrl;
            }

            current = current.GetVisualParent();
        }

        return null;
    }

    private void SelectDesktopIcon(Control? target)
    {
        if (ReferenceEquals(_selectedDesktopIcon, target)) return;

        if (_selectedDesktopIcon is not null)
        {
            _selectedDesktopIcon.Classes.Set("selected", false);
        }

        _selectedDesktopIcon = target;
        if (_selectedDesktopIcon is not null)
        {
            _selectedDesktopIcon.Classes.Set("selected", true);
        }
    }

    private void OnDesktopIconPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (WorkspaceHostGrid is null) return;

        var icon = FindDesktopIconFromSource(e.Source);
        if (icon is null) return;

        // 单击选中当前图标
        SelectDesktopIcon(icon);

        // 双击打开对应应用窗口
        if (e.ClickCount >= 2)
        {
            ResetDesktopIconDragState(null);
            var key = GetDesktopIconKey(icon);
            if (!string.IsNullOrWhiteSpace(key))
            {
                _viewModel.OpenOrFocusWindow(key);
            }

            e.Handled = true;
            return;
        }

        var currentLeft = Canvas.GetLeft(icon);
        var currentTop = Canvas.GetTop(icon);
        if (double.IsNaN(currentLeft) || double.IsNaN(currentTop))
        {
            LayoutAndClampDesktopIcons();
            currentLeft = Canvas.GetLeft(icon);
            currentTop = Canvas.GetTop(icon);
        }

        _draggingDesktopIcon = icon;
        _desktopIconDragStartPointer = e.GetPosition(WorkspaceHostGrid);
        _desktopIconDragStartLeft = double.IsNaN(currentLeft) ? 0 : currentLeft;
        _desktopIconDragStartTop = double.IsNaN(currentTop) ? 0 : currentTop;
        _isDesktopIconDragging = false;
    }

    private void OnDesktopIconPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingDesktopIcon is null || WorkspaceHostGrid is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetDesktopIconDragState(e.Pointer);
            return;
        }

        var currentPointer = e.GetPosition(WorkspaceHostGrid);
        var dx = currentPointer.X - _desktopIconDragStartPointer.X;
        var dy = currentPointer.Y - _desktopIconDragStartPointer.Y;

        if (!_isDesktopIconDragging)
        {
            if ((dx * dx) + (dy * dy) < 25)
            {
                return;
            }

            _isDesktopIconDragging = true;
            _draggingDesktopIcon.ZIndex = ++_desktopIconTopZIndex;
            _draggingDesktopIcon.Opacity = 0.86;
            e.Pointer.Capture(_draggingDesktopIcon);
        }

        var iconW = _draggingDesktopIcon.Bounds.Width > 1 ? _draggingDesktopIcon.Bounds.Width : 96;
        var iconH = _draggingDesktopIcon.Bounds.Height > 1 ? _draggingDesktopIcon.Bounds.Height : 82;
        var (clampedLeft, clampedTop) = VirtualWindowCoordinator.ClampDesktopIconPosition(
            _desktopIconDragStartLeft + dx,
            _desktopIconDragStartTop + dy,
            iconW,
            iconH,
            WorkspaceHostGrid.Bounds.Width,
            WorkspaceHostGrid.Bounds.Height);

        Canvas.SetLeft(_draggingDesktopIcon, clampedLeft);
        Canvas.SetTop(_draggingDesktopIcon, clampedTop);
        e.Handled = true;
    }

    private void OnDesktopIconPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingDesktopIcon is null) return;

        var draggedIcon = _draggingDesktopIcon;
        var wasDragging = _isDesktopIconDragging;
        var finalLeft = Canvas.GetLeft(draggedIcon);
        var finalTop = Canvas.GetTop(draggedIcon);
        ResetDesktopIconDragState(e.Pointer);

        if (wasDragging)
        {
            var iconKey = GetDesktopIconKey(draggedIcon);
            if (iconKey is not null && !double.IsNaN(finalLeft) && !double.IsNaN(finalTop))
            {
                _viewModel.SaveDesktopIconPosition(iconKey, finalLeft, finalTop);
            }

            e.Handled = true;
        }
    }

    private void OnDesktopIconPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ResetDesktopIconDragState(null);
    }

    private void ResetDesktopIconDragState(IPointer? pointer)
    {
        if (_draggingDesktopIcon is not null)
        {
            _draggingDesktopIcon.Opacity = 1.0;
            if (pointer is not null && ReferenceEquals(pointer.Captured, _draggingDesktopIcon))
            {
                pointer.Capture(null);
            }
        }

        _draggingDesktopIcon = null;
        _isDesktopIconDragging = false;
    }

    private async void OnServerMenuActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;

        // 必须在关闭 Popup 之前先取出 DataContext 与动作标识（关闭 Popup 后会卸载子视觉树并清空 DataContext）
        var popup = control.FindAncestorOfType<Popup>()
            ?? (control.GetVisualRoot() as PopupRoot)?.Parent as Popup;
        var tab = control.DataContext as WorkspaceTabViewModel
            ?? (popup?.PlacementTarget as Control)?.DataContext as WorkspaceTabViewModel;
        var action = control.Tag as string;

        popup?.Close();

        if (tab is null || string.IsNullOrEmpty(action)) return;

        switch (action)
        {
            case "connect":
                await _viewModel.ConnectOrEnterWorkspaceAsync(tab, CancellationToken.None);
                break;
            case "disconnect":
                await _viewModel.DisconnectWorkspaceAsync(tab, CancellationToken.None);
                break;
            case "favorite":
                await _viewModel.ToggleHostFavoriteAsync(tab, CancellationToken.None);
                break;
            case "duplicate":
                _viewModel.DuplicateHost(tab);
                break;
            case "edit":
                _viewModel.EditHost(tab);
                break;
            case "delete":
                _viewModel.RequestDeleteHost(tab);
                break;
        }
    }

    // ==================== 顶部多服务器 Tab 点击切换与拖动换序 ====================
    private void OnWorkspaceTabsWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (WorkspaceTabsScrollViewer is null) return;
        var maxOffset = Math.Max(0, WorkspaceTabsScrollViewer.Extent.Width - WorkspaceTabsScrollViewer.Viewport.Width);
        if (maxOffset <= 0) return;

        // 兼容触控板水平滑动 (Delta.X) 与鼠标纵向滚轮 (Delta.Y)
        var delta = Math.Abs(e.Delta.X) > 0.01 ? e.Delta.X : e.Delta.Y;
        var nextX = Math.Clamp(WorkspaceTabsScrollViewer.Offset.X - delta * 48, 0, maxOffset);
        WorkspaceTabsScrollViewer.Offset = new Vector(nextX, 0);
        e.Handled = true;
    }

    private void OnWorkspaceTabPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: WorkspaceTabViewModel tab } tabBorder)
        {
            return;
        }

        // 点击关闭按钮时不触发选中或拖动，交由按钮命令处理
        if (e.Source is Control source && source.FindAncestorOfType<Button>() is not null)
        {
            e.Handled = false;
            return;
        }

        if (!e.GetCurrentPoint(tabBorder).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 双击唯一 Tab 时支持最大化 / 还原
        if (e.ClickCount == 2 && _viewModel.OpenWorkspaceTabs.Count <= 1)
        {
            StartChromeDrag(e);
            e.Handled = true;
            return;
        }

        // 按下时先不切换 Tab，等松手确认未发生拖拽（换序或拖动窗口）再切换，避免拖动误触发 Tab 切换
        _draggingWorkspaceTab = tab;
        _draggingWorkspaceTabBorder = tabBorder;
        _workspaceTabDragStartPoint = WorkspaceTabsControl is not null
            ? e.GetPosition(WorkspaceTabsControl)
            : e.GetPosition(this);
        _workspaceTabDragStartScreen = this.PointToScreen(e.GetPosition(this));
        _isWorkspaceTabDragging = false;

        // 捕获到静止的 WorkspaceTabsControl，避免 Move 重排容器时丢失指针捕获
        if (WorkspaceTabsControl is not null)
        {
            e.Pointer.Capture(WorkspaceTabsControl);
        }

        e.Handled = true;
    }

    private void OnWorkspaceTabPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingWorkspaceTab is null || WorkspaceTabsControl is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(WorkspaceTabsControl).Properties.IsLeftButtonPressed)
        {
            EndWorkspaceTabDrag(e.Pointer);
            return;
        }

        var current = e.GetPosition(WorkspaceTabsControl);
        var posInWindow = e.GetPosition(this);
        var dx = Math.Abs(current.X - _workspaceTabDragStartPoint.X);
        var dy = Math.Abs(current.Y - _workspaceTabDragStartPoint.Y);

        if (dx <= 0.5 && dy <= 0.5)
        {
            return;
        }

        // 仅打开 1 个 Tab 时无需换序：零阈值，任意方向一移动即刻 1px 跟手拖动主窗口，且不触发 Tab 切换
        if (_viewModel.OpenWorkspaceTabs.Count <= 1)
        {
            var startScreen = _workspaceTabDragStartScreen;
            EndWorkspaceTabDrag(null);
            BeginChromeDragFromPointer(e, startScreen);
            return;
        }

        // 多个 Tab 时：零阈值，纵向移动（dy > dx）或移出顶部 Tab 栏上下边界立即切入主窗口拖动；
        // 纯横向在 Tab 栏内平移则立刻执行 Tab 换序。
        if ((!_isWorkspaceTabDragging && dy > dx) || posInWindow.Y > 38 || posInWindow.Y < 0)
        {
            var startScreen = _workspaceTabDragStartScreen;
            EndWorkspaceTabDrag(null);
            BeginChromeDragFromPointer(e, startScreen);
            return;
        }

        if (!_isWorkspaceTabDragging)
        {
            _isWorkspaceTabDragging = true;
            _draggingWorkspaceTabBorder?.Classes.Add("dragging");
        }

        var currentIndex = _viewModel.OpenWorkspaceTabs.IndexOf(_draggingWorkspaceTab);
        if (currentIndex < 0)
        {
            EndWorkspaceTabDrag(e.Pointer);
            return;
        }

        // 计算当前所有 Tab 在 WorkspaceTabsControl 中的水平范围，越过相邻 Tab 中点即刻实时换位
        var tabBorders = WorkspaceTabsControl
            .GetVisualDescendants()
            .OfType<Border>()
            .Where(b => b.Classes.Contains("workspace-tab") && b.DataContext is WorkspaceTabViewModel)
            .Select(b =>
            {
                var origin = b.TranslatePoint(new Point(0, 0), WorkspaceTabsControl);
                var left = origin?.X ?? 0;
                var width = b.Bounds.Width;
                return (Border: b, Tab: (WorkspaceTabViewModel)b.DataContext!, Left: left, CenterX: left + width * 0.5);
            })
            .OrderBy(x => x.Left)
            .ToList();

        var targetIndex = currentIndex;
        for (var i = 0; i < tabBorders.Count; i++)
        {
            var item = tabBorders[i];
            if (ReferenceEquals(item.Tab, _draggingWorkspaceTab)) continue;

            var itemIndex = _viewModel.OpenWorkspaceTabs.IndexOf(item.Tab);
            if (itemIndex < 0) continue;

            if (itemIndex < currentIndex && current.X < item.CenterX)
            {
                targetIndex = Math.Min(targetIndex, itemIndex);
            }
            else if (itemIndex > currentIndex && current.X > item.CenterX)
            {
                targetIndex = Math.Max(targetIndex, itemIndex);
            }
        }

        if (targetIndex != currentIndex)
        {
            _viewModel.MoveOpenWorkspaceTab(currentIndex, targetIndex);
            // 重排后重新定位被拖 Tab 边框以保持 .dragging 视觉高亮
            var updatedBorder = WorkspaceTabsControl
                .GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("workspace-tab") && ReferenceEquals(b.DataContext, _draggingWorkspaceTab));
            if (updatedBorder is not null && !ReferenceEquals(updatedBorder, _draggingWorkspaceTabBorder))
            {
                _draggingWorkspaceTabBorder?.Classes.Remove("dragging");
                _draggingWorkspaceTabBorder = updatedBorder;
                _draggingWorkspaceTabBorder.Classes.Add("dragging");
            }
        }

        e.Handled = true;
    }

    private void OnWorkspaceTabPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingWorkspaceTab is null) return;
        var clickedTab = _draggingWorkspaceTab;
        var wasDragging = _isWorkspaceTabDragging;
        EndWorkspaceTabDrag(e.Pointer);

        // 仅在纯点击松手（未发生换序或拖动窗口）时触发 Tab 切换
        if (!wasDragging)
        {
            _viewModel.SelectWorkspace(clickedTab);
        }

        e.Handled = true;
    }

    private void OnWorkspaceTabPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndWorkspaceTabDrag(null);
    }

    private void EndWorkspaceTabDrag(IPointer? pointer)
    {
        _draggingWorkspaceTabBorder?.Classes.Remove("dragging");
        if (WorkspaceTabsControl is not null)
        {
            foreach (var b in WorkspaceTabsControl.GetVisualDescendants().OfType<Border>())
            {
                if (b.Classes.Contains("dragging")) b.Classes.Remove("dragging");
            }
        }

        if (pointer is not null && ReferenceEquals(pointer.Captured, WorkspaceTabsControl))
        {
            pointer.Capture(null);
        }

        _draggingWorkspaceTab = null;
        _draggingWorkspaceTabBorder = null;
        _isWorkspaceTabDragging = false;
    }
}
