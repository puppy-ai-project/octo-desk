using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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

    public MainWindow(DesktopShellViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnWindowTunnelPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Opened += OnMainWindowOpened;
    }

    private void OnWindowTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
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
        try
        {
            await _viewModel.LoadSavedHostsAsync();
        }
        catch (Exception ex)
        {
            _viewModel.ShowDialog("初始化本地数据失败", ex.Message);
        }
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
        if (e.Source is Control source && source.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        StartChromeDrag(e);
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
            e.Pointer.Capture(frame);
            e.Handled = true;
            return;
        }

        // 2. 侧边栏空白处、底部路径栏空白处、工具栏空白处支持拖拽移动虚拟窗口
        if (IsInWindowDragArea(e.Source) && !IsInteractiveControl(e.Source))
        {
            _draggingWindow = vm;
            _dragStartPointer = e.GetPosition(WorkspaceHostGrid);
            _dragStartLeft = vm.Left;
            _dragStartTop = vm.Top;
            e.Pointer.Capture(frame);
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
            _resizingWindow = null;
            _resizingEdge = null;
            e.Pointer.Capture(null);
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
        e.Pointer.Capture(sender as IInputElement);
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
}
