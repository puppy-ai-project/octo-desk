using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace OctoDesk.Desktop.Controls;

/// <summary>
/// 共享无边框自定义顶层窗口基类（强制遵守 SKILL.md 6.1 与 UI 方案第 16 节）。
/// Avalonia Window 仅作系统承载容器，关闭系统默认装饰，统一支持拖动、双击最大化与八方向自由缩放。
/// </summary>
public class CustomWindow : Window
{
    private const double ResizeGripSize = 5;
    private const double CornerResizeGripSize = 14;

    private WindowEdge? _activeMacResizeEdge;
    private bool _isMacChromeDragging;
    private PixelPoint _dragStartScreenPos;
    private PixelPoint _dragStartWindowPos;
    private PixelPoint _resizeStartScreenPos;
    private PixelPoint _resizeStartWindowPos;
    private double _resizeStartWidth;
    private double _resizeStartHeight;

    public bool IsChromeDragging => _isMacChromeDragging;

    public CustomWindow()
    {
        SystemDecorations = SystemDecorations.None;
        ExtendClientAreaToDecorationsHint = false;
        CanResize = true;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        MinWidth = 900;
        MinHeight = 600;
        Width = 1440;
        Height = 900;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // 使用 Tunnel 路由确保窗口边缘热区不会被内部铺满的子控件吞掉
        AddHandler(PointerMovedEvent, OnWindowTunnelPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWindowTunnelPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnWindowTunnelPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, OnWindowPointerCaptureLost, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// 供自定义标题栏区域调用以开始系统级顶层窗口拖动。
    /// </summary>
    public void StartChromeDrag(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (HitTestResizeEdge(e.GetPosition(this)).HasValue)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }

        if (OperatingSystem.IsMacOS() && WindowState == WindowState.Normal)
        {
            // macOS 下绕过 performWindowDragWithEvent 的系统起始拖拽滞后，使用屏幕坐标 1px 零延迟跟手拖动
            _isMacChromeDragging = true;
            _dragStartScreenPos = this.PointToScreen(e.GetPosition(this));
            _dragStartWindowPos = Position;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
    }

    /// <summary>
    /// 在 PointerMoved 阶段无缝切入顶层窗口拖动（支持传入按下时的初始屏幕坐标，实现 1px 零延迟、零跳动跟手）。
    /// </summary>
    public void BeginChromeDragFromPointer(PointerEventArgs e, PixelPoint? initialScreenPos = null)
    {
        if (WindowState != WindowState.Normal || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var currentScreen = this.PointToScreen(e.GetPosition(this));
        var startScreen = initialScreenPos ?? currentScreen;

        // 先将指针捕获切换到主窗口，再标记拖动状态，防止前序子控件释放捕获触发 Tunnel CaptureLost 误清状态
        e.Pointer.Capture(this);
        _isMacChromeDragging = true;
        _dragStartScreenPos = startScreen;
        _dragStartWindowPos = Position;

        // 立即应用首帧位移，做到 1px 即动无停顿
        var dx = currentScreen.X - startScreen.X;
        var dy = currentScreen.Y - startScreen.Y;
        if (dx != 0 || dy != 0)
        {
            Position = new PixelPoint(_dragStartWindowPos.X + dx, _dragStartWindowPos.Y + dy);
        }

        e.Handled = true;
    }

    public void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    public void MinimizeWindow() => WindowState = WindowState.Minimized;

    private void OnWindowTunnelPointerMoved(object? sender, PointerEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            Cursor = Cursor.Default;
            return;
        }

        if (_isMacChromeDragging)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _isMacChromeDragging = false;
                e.Pointer.Capture(null);
                return;
            }

            var currentScreen = this.PointToScreen(e.GetPosition(this));
            var dx = currentScreen.X - _dragStartScreenPos.X;
            var dy = currentScreen.Y - _dragStartScreenPos.Y;
            Position = new PixelPoint(_dragStartWindowPos.X + dx, _dragStartWindowPos.Y + dy);
            e.Handled = true;
            return;
        }

        if (_activeMacResizeEdge.HasValue)
        {
            ApplyMacResize(e);
            e.Handled = true;
            return;
        }

        var edge = HitTestResizeEdge(e.GetPosition(this));
        Cursor = edge switch
        {
            WindowEdge.North or WindowEdge.South => new Cursor(StandardCursorType.SizeNorthSouth),
            WindowEdge.West or WindowEdge.East => new Cursor(StandardCursorType.SizeWestEast),
            WindowEdge.NorthWest or WindowEdge.SouthEast => new Cursor(StandardCursorType.TopLeftCorner),
            WindowEdge.NorthEast or WindowEdge.SouthWest => new Cursor(StandardCursorType.TopRightCorner),
            _ => Cursor.Default
        };
    }

    private void OnWindowTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState == WindowState.Maximized || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var edge = HitTestResizeEdge(e.GetPosition(this));
        if (!edge.HasValue)
        {
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            // macOS 下 SystemDecorations.None 会禁用原生边框拖拽，使用屏幕坐标实时计算八方向缩放
            _activeMacResizeEdge = edge.Value;
            _resizeStartScreenPos = this.PointToScreen(e.GetPosition(this));
            _resizeStartWindowPos = Position;
            _resizeStartWidth = Bounds.Width;
            _resizeStartHeight = Bounds.Height;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else
        {
            BeginResizeDrag(edge.Value, e);
            e.Handled = true;
        }
    }

    private void OnWindowTunnelPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isMacChromeDragging)
        {
            _isMacChromeDragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_activeMacResizeEdge.HasValue)
        {
            _activeMacResizeEdge = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void OnWindowPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // 仅当主窗口自身失去指针捕获时才重置状态；子控件（如 Tab/Button）释放捕获不得误杀主窗口拖动
        if (!ReferenceEquals(e.Source, this))
        {
            return;
        }

        _isMacChromeDragging = false;
        _activeMacResizeEdge = null;
    }

    private void ApplyMacResize(PointerEventArgs e)
    {
        var edge = _activeMacResizeEdge!.Value;
        var scale = DesktopScaling > 0 ? DesktopScaling : 1.0;
        var currentScreen = this.PointToScreen(e.GetPosition(this));
        var dxDip = (currentScreen.X - _resizeStartScreenPos.X) / scale;
        var dyDip = (currentScreen.Y - _resizeStartScreenPos.Y) / scale;

        var newWidth = _resizeStartWidth;
        var newHeight = _resizeStartHeight;
        var newX = _resizeStartWindowPos.X;
        var newY = _resizeStartWindowPos.Y;

        if (edge is WindowEdge.East or WindowEdge.NorthEast or WindowEdge.SouthEast)
        {
            newWidth = Math.Max(MinWidth, _resizeStartWidth + dxDip);
        }
        else if (edge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest)
        {
            var proposedWidth = Math.Max(MinWidth, _resizeStartWidth - dxDip);
            var actualDeltaDip = _resizeStartWidth - proposedWidth;
            newWidth = proposedWidth;
            newX = _resizeStartWindowPos.X + (int)Math.Round(actualDeltaDip * scale);
        }

        if (edge is WindowEdge.South or WindowEdge.SouthWest or WindowEdge.SouthEast)
        {
            newHeight = Math.Max(MinHeight, _resizeStartHeight + dyDip);
        }
        else if (edge is WindowEdge.North or WindowEdge.NorthWest or WindowEdge.NorthEast)
        {
            var proposedHeight = Math.Max(MinHeight, _resizeStartHeight - dyDip);
            var actualDeltaDip = _resizeStartHeight - proposedHeight;
            newHeight = proposedHeight;
            newY = _resizeStartWindowPos.Y + (int)Math.Round(actualDeltaDip * scale);
        }

        if (newX != Position.X || newY != Position.Y)
        {
            Position = new PixelPoint(newX, newY);
        }

        Width = newWidth;
        Height = newHeight;
    }

    private WindowEdge? HitTestResizeEdge(Point point)
    {
        var cornerLeft = point.X <= CornerResizeGripSize;
        var cornerRight = point.X >= Bounds.Width - CornerResizeGripSize;
        var cornerTop = point.Y <= CornerResizeGripSize;
        var cornerBottom = point.Y >= Bounds.Height - CornerResizeGripSize;

        if (cornerTop && cornerLeft) return WindowEdge.NorthWest;
        if (cornerTop && cornerRight) return WindowEdge.NorthEast;
        if (cornerBottom && cornerLeft) return WindowEdge.SouthWest;
        if (cornerBottom && cornerRight) return WindowEdge.SouthEast;

        var left = point.X <= ResizeGripSize;
        var right = point.X >= Bounds.Width - ResizeGripSize;
        var top = point.Y <= ResizeGripSize;
        var bottom = point.Y >= Bounds.Height - ResizeGripSize;

        if (top) return WindowEdge.North;
        if (bottom) return WindowEdge.South;
        if (left) return WindowEdge.West;
        if (right) return WindowEdge.East;
        return null;
    }
}
