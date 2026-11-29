using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// 虚拟桌面 OverlayLayer 中的单一 Dock 提示框宿主。
/// 监听 DockControl 内所有 dock-item 的鼠标事件，复用同一个 DockTooltipControl 实例，
/// 并在点击、离开、切换服务器、窗口失焦或关闭时自动隐藏。
/// </summary>
public partial class DockTooltipPresenter : UserControl
{
    public static readonly StyledProperty<Bitmap?> WallpaperSourceProperty =
        AvaloniaProperty.Register<DockTooltipPresenter, Bitmap?>(nameof(WallpaperSource));

    public static readonly StyledProperty<Color> FallbackDesktopColorProperty =
        AvaloniaProperty.Register<DockTooltipPresenter, Color>(nameof(FallbackDesktopColor), Color.FromRgb(0x24, 0x24, 0x24));

    public static readonly StyledProperty<DockControl?> TargetDockProperty =
        AvaloniaProperty.Register<DockTooltipPresenter, DockControl?>(nameof(TargetDock));

    public static readonly StyledProperty<Visual?> BackdropHostProperty =
        AvaloniaProperty.Register<DockTooltipPresenter, Visual?>(nameof(BackdropHost));

    private readonly DockTooltipControl _tooltipControl = new();
    private readonly DockTooltipService _tooltipService;
    private readonly List<Button> _attachedButtons = new();
    private DockControl? _subscribedDock;
    private Window? _subscribedWindow;

    public DockTooltipPresenter()
    {
        InitializeComponent();

        TooltipOverlayCanvas.Children.Add(_tooltipControl);
        _tooltipService = new DockTooltipService(_tooltipControl, TooltipOverlayCanvas)
        {
            WallpaperProvider = () => WallpaperSource,
            FallbackColorProvider = () => FallbackDesktopColor,
            HostVisualProvider = () => BackdropHost ?? Parent as Visual
        };
    }

    public Bitmap? WallpaperSource
    {
        get => GetValue(WallpaperSourceProperty);
        set => SetValue(WallpaperSourceProperty, value);
    }

    public Color FallbackDesktopColor
    {
        get => GetValue(FallbackDesktopColorProperty);
        set => SetValue(FallbackDesktopColorProperty, value);
    }

    public DockControl? TargetDock
    {
        get => GetValue(TargetDockProperty);
        set => SetValue(TargetDockProperty, value);
    }

    public Visual? BackdropHost
    {
        get => GetValue(BackdropHostProperty);
        set => SetValue(BackdropHostProperty, value);
    }

    public DockTooltipService TooltipService => _tooltipService;

    public void HideImmediately() => _tooltipService.HideImmediate();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachWindowLifecycle();
        AttachDockListeners();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachDockListeners();
        DetachWindowLifecycle();
        _tooltipService.HideImmediate();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TargetDockProperty)
        {
            DetachDockListeners();
            AttachDockListeners();
        }
        else if (change.Property == WallpaperSourceProperty
                 || change.Property == FallbackDesktopColorProperty
                 || change.Property == BoundsProperty)
        {
            _tooltipService.NotifyEnvironmentChanged();
        }
    }

    private void AttachWindowLifecycle()
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (ReferenceEquals(_subscribedWindow, window)) return;
        DetachWindowLifecycle();

        _subscribedWindow = window;
        if (_subscribedWindow is not null)
        {
            _subscribedWindow.Deactivated += OnWindowDeactivated;
            _subscribedWindow.Closed += OnWindowClosed;
        }
    }

    private void DetachWindowLifecycle()
    {
        if (_subscribedWindow is not null)
        {
            _subscribedWindow.Deactivated -= OnWindowDeactivated;
            _subscribedWindow.Closed -= OnWindowClosed;
            _subscribedWindow = null;
        }
    }

    private void AttachDockListeners()
    {
        var dock = TargetDock;
        if (dock is null) return;

        _subscribedDock = dock;
        _tooltipService.AttachSharedBackdropService(dock.BackdropService);
        dock.PropertyChanged += OnDockPropertyChanged;
        dock.LayoutUpdated += OnDockLayoutUpdated;

        RefreshDockButtonSubscriptions(dock);
    }

    private void DetachDockListeners()
    {
        if (_subscribedDock is not null)
        {
            _subscribedDock.PropertyChanged -= OnDockPropertyChanged;
            _subscribedDock.LayoutUpdated -= OnDockLayoutUpdated;
            _subscribedDock = null;
        }

        foreach (var btn in _attachedButtons)
        {
            btn.PointerEntered -= OnDockButtonPointerEntered;
            btn.PointerExited -= OnDockButtonPointerExited;
            btn.PointerPressed -= OnDockButtonPointerPressed;
        }
        _attachedButtons.Clear();
    }

    private void RefreshDockButtonSubscriptions(DockControl dock)
    {
        foreach (var btn in dock.GetVisualDescendants().OfType<Button>())
        {
            if (!btn.Classes.Contains("dock-item") || _attachedButtons.Contains(btn))
            {
                continue;
            }

            btn.PointerEntered += OnDockButtonPointerEntered;
            btn.PointerExited += OnDockButtonPointerExited;
            btn.PointerPressed += OnDockButtonPointerPressed;
            _attachedButtons.Add(btn);
        }
    }

    private void OnDockLayoutUpdated(object? sender, EventArgs e)
    {
        if (_subscribedDock is not null && _attachedButtons.Count == 0)
        {
            RefreshDockButtonSubscriptions(_subscribedDock);
        }
    }

    private void OnDockPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if ((e.Property == IsHitTestVisibleProperty || e.Property == IsVisibleProperty)
            && _subscribedDock is not null
            && (!_subscribedDock.IsHitTestVisible || !_subscribedDock.IsVisible))
        {
            _tooltipService.HideImmediate();
        }
    }

    private void OnDockButtonPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string title && !string.IsNullOrWhiteSpace(title))
        {
            _tooltipService.OnIconPointerEntered(btn, title);
        }
    }

    private void OnDockButtonPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Button btn)
        {
            _tooltipService.OnIconPointerExited(btn);
        }
    }

    private void OnDockButtonPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _tooltipService.HideImmediate();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => _tooltipService.HideImmediate();
    private void OnWindowClosed(object? sender, EventArgs e) => _tooltipService.Dispose();
}
