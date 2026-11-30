using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock 组合控件：将独立的 SkiaSharp 玻璃背景层（IsHitTestVisible=false）与图标前景层完全分离，
/// 确保图标不参与背景模糊且不通过容器 Opacity 模拟玻璃效果。
/// </summary>
public sealed class DockControl : ContentControl
{
    public static readonly StyledProperty<Bitmap?> WallpaperSourceProperty =
        AvaloniaProperty.Register<DockControl, Bitmap?>(nameof(WallpaperSource));

    public static readonly StyledProperty<Visual?> BackdropHostProperty =
        AvaloniaProperty.Register<DockControl, Visual?>(nameof(BackdropHost));

    public static readonly StyledProperty<Color> FallbackDesktopColorProperty =
        AvaloniaProperty.Register<DockControl, Color>(nameof(FallbackDesktopColor), Color.FromRgb(0xE4, 0xE9, 0xF0));

    public static readonly StyledProperty<DockGlassOptions> GlassOptionsProperty =
        AvaloniaProperty.Register<DockControl, DockGlassOptions>(nameof(GlassOptions), DockGlassOptions.Default);

    private readonly DockBackdropService _backdropService = new();
    private DockGlassBackdropLayer? _backdropLayer;
    private Visual? _subscribedHost;
    private TopLevel? _subscribedTopLevel;
    private CancellationTokenSource? _renderCts;
    private DockBackdropCacheKey _lastRequestedKey;
    private bool _hasLastRequestedKey;
    private bool _updateQueued;

    static DockControl()
    {
        TemplateProperty.OverrideDefaultValue<DockControl>(CreateDefaultTemplate());
    }

    public DockControl()
    {
        ClipToBounds = false;
    }

    public Bitmap? WallpaperSource
    {
        get => GetValue(WallpaperSourceProperty);
        set => SetValue(WallpaperSourceProperty, value);
    }

    public Visual? BackdropHost
    {
        get => GetValue(BackdropHostProperty);
        set => SetValue(BackdropHostProperty, value);
    }

    public Color FallbackDesktopColor
    {
        get => GetValue(FallbackDesktopColorProperty);
        set => SetValue(FallbackDesktopColorProperty, value);
    }

    public DockGlassOptions GlassOptions
    {
        get => GetValue(GlassOptionsProperty);
        set => SetValue(GlassOptionsProperty, value);
    }

    public DockBackdropService BackdropService => _backdropService;

    private static IControlTemplate CreateDefaultTemplate()
    {
        return new FuncControlTemplate<DockControl>((owner, scope) =>
        {
            var root = new Grid
            {
                ClipToBounds = false
            };

            var backdropLayer = new DockGlassBackdropLayer
            {
                Name = "PART_BackdropLayer",
                IsHitTestVisible = false,
                ClipToBounds = false
            };
            scope.Register("PART_BackdropLayer", backdropLayer);

            var presenter = new ContentPresenter
            {
                Name = "PART_ContentPresenter",
                [~ContentPresenter.ContentProperty] = owner[~ContentProperty],
                [~ContentPresenter.ContentTemplateProperty] = owner[~ContentTemplateProperty],
                [~ContentPresenter.PaddingProperty] = owner[~PaddingProperty],
                [~ContentPresenter.HorizontalContentAlignmentProperty] = owner[~HorizontalContentAlignmentProperty],
                [~ContentPresenter.VerticalContentAlignmentProperty] = owner[~VerticalContentAlignmentProperty]
            };
            scope.Register("PART_ContentPresenter", presenter);

            root.Children.Add(backdropLayer);
            root.Children.Add(presenter);
            return root;
        });
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _backdropLayer = e.NameScope.Find<DockGlassBackdropLayer>("PART_BackdropLayer");
        ScheduleBackdropUpdate();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachHostSubscriptions();
        AttachTopLevelSubscriptions();
        ScheduleBackdropUpdate();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachHostSubscriptions();
        DetachTopLevelSubscriptions();
        CancelPendingRender();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BackdropHostProperty)
        {
            DetachHostSubscriptions();
            AttachHostSubscriptions();
            ScheduleBackdropUpdate();
        }
        else if (change.Property == WallpaperSourceProperty
                 || change.Property == FallbackDesktopColorProperty
                 || change.Property == GlassOptionsProperty
                 || change.Property == BoundsProperty)
        {
            ScheduleBackdropUpdate();
        }
    }

    private void AttachHostSubscriptions()
    {
        var host = ResolveHostVisual();
        if (ReferenceEquals(_subscribedHost, host)) return;
        DetachHostSubscriptions();

        _subscribedHost = host;
        if (_subscribedHost is Control hostControl)
        {
            hostControl.SizeChanged += OnHostSizeChanged;
        }
    }

    private void DetachHostSubscriptions()
    {
        if (_subscribedHost is Control hostControl)
        {
            hostControl.SizeChanged -= OnHostSizeChanged;
        }
        _subscribedHost = null;
    }

    private void AttachTopLevelSubscriptions()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (ReferenceEquals(_subscribedTopLevel, topLevel)) return;
        DetachTopLevelSubscriptions();

        _subscribedTopLevel = topLevel;
        if (_subscribedTopLevel is not null)
        {
            _subscribedTopLevel.ScalingChanged += OnTopLevelScalingChanged;
        }
    }

    private void DetachTopLevelSubscriptions()
    {
        if (_subscribedTopLevel is not null)
        {
            _subscribedTopLevel.ScalingChanged -= OnTopLevelScalingChanged;
        }
        _subscribedTopLevel = null;
    }

    private void OnHostSizeChanged(object? sender, SizeChangedEventArgs e) => ScheduleBackdropUpdate();
    private void OnTopLevelScalingChanged(object? sender, EventArgs e) => ScheduleBackdropUpdate();

    private Visual? ResolveHostVisual() => BackdropHost ?? Parent as Visual;

    private void ScheduleBackdropUpdate()
    {
        if (_updateQueued) return;
        _updateQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _updateQueued = false;
            TriggerBackdropUpdateIfNeeded();
        }, DispatcherPriority.Render);
    }

    private void TriggerBackdropUpdateIfNeeded()
    {
        if (_backdropLayer is null || !IsVisible) return;

        var host = ResolveHostVisual();
        if (host is null || host.Bounds.Width < 4 || host.Bounds.Height < 4) return;
        if (Bounds.Width < 4 || Bounds.Height < 4) return;

        var originInHost = this.TranslatePoint(new Point(0, 0), host);
        if (originInHost is null) return;

        var dockRectInHost = new Rect(originInHost.Value, Bounds.Size);
        var hostSize = host.Bounds.Size;
        var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var options = GlassOptions ?? DockGlassOptions.Default;
        var fallback = new SKColor(FallbackDesktopColor.R, FallbackDesktopColor.G, FallbackDesktopColor.B, FallbackDesktopColor.A);
        var wallpaper = WallpaperSource;

        var requestedKey = DockBackdropCacheKey.Create(
            wallpaper,
            fallback,
            hostSize,
            dockRectInHost,
            dpi,
            options);

        // 严格防重绘：若采样条件未变（例如鼠标悬停、图标动画、角标更新），直接跳过
        if (_hasLastRequestedKey && _lastRequestedKey.Equals(requestedKey))
        {
            return;
        }

        _lastRequestedKey = requestedKey;
        _hasLastRequestedKey = true;

        CancelPendingRender();
        var cts = new CancellationTokenSource();
        _renderCts = cts;
        var token = cts.Token;

        _ = RenderBackdropAsync(wallpaper, fallback, hostSize, dockRectInHost, dpi, options, requestedKey, token);
    }

    private async Task RenderBackdropAsync(
        Bitmap? wallpaper,
        SKColor fallback,
        Size hostSize,
        Rect dockRectInHost,
        double dpi,
        DockGlassOptions options,
        DockBackdropCacheKey requestedKey,
        CancellationToken token)
    {
        try
        {
            var (_, surface, _) = await _backdropService.GetOrRenderAsync(
                wallpaper,
                fallback,
                hostSize,
                dockRectInHost,
                dpi,
                options,
                token).ConfigureAwait(false);

            if (token.IsCancellationRequested || surface is null) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || _backdropLayer is null) return;
                if (!_hasLastRequestedKey || !_lastRequestedKey.Equals(requestedKey)) return;

                var bitmap = DockGlassRenderer.CreateWriteableBitmap(surface);
                _backdropLayer.UpdateRenderedBitmap(bitmap, surface.ShadowPaddingDip);
            }, DispatcherPriority.Render);
        }
        catch (OperationCanceledException)
        {
            // 最新请求优先，静默取消过时任务
        }
        catch
        {
            // 渲染异常不得崩溃 UI 线程
        }
    }

    private void CancelPendingRender()
    {
        if (_renderCts is null) return;
        try { _renderCts.Cancel(); } catch { }
        _renderCts.Dispose();
        _renderCts = null;
    }

    /// <summary>
    /// 独立玻璃背景绘制层：仅负责将后台渲染好的 WriteableBitmap 按精确坐标绘制出来。
    /// </summary>
    private sealed class DockGlassBackdropLayer : Control
    {
        private WriteableBitmap? _renderedBitmap;

        public void UpdateRenderedBitmap(WriteableBitmap bitmap, double shadowPaddingDip)
        {
            var previous = _renderedBitmap;
            _renderedBitmap = bitmap;
            // 用负 Margin 让背景层自身的真实布局 Bounds 覆盖完整外阴影，彻底避免 Compositor 按控件矩形 Bounds 裁出四个方角
            var targetMargin = new Thickness(-shadowPaddingDip);
            if (Margin != targetMargin)
            {
                Margin = targetMargin;
            }
            InvalidateVisual();
            previous?.Dispose();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _renderedBitmap?.Dispose();
            _renderedBitmap = null;
        }

        public override void Render(DrawingContext context)
        {
            if (_renderedBitmap is null || Bounds.Width < 1 || Bounds.Height < 1) return;

            var sourceRect = new Rect(0, 0, _renderedBitmap.PixelSize.Width, _renderedBitmap.PixelSize.Height);
            var destRect = new Rect(0, 0, Bounds.Width, Bounds.Height);

            context.DrawImage(_renderedBitmap, sourceRect, destRect);
        }
    }
}
