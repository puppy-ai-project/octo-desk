using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock Tooltip 定位计算结果（OverlayLayer DIP 坐标系）。
/// </summary>
public readonly record struct DockTooltipPlacement(
    double TooltipX,
    double TooltipY,
    double BodyWidth,
    double BodyHeight,
    double TotalHeight,
    double ArrowOffset);

/// <summary>
/// Dock Tooltip 背景采样缓存键（按 0.5 DIP 量化）。
/// </summary>
public readonly record struct DockTooltipCacheKey(
    int WallpaperToken,
    uint FallbackColorArgb,
    int HostWidthHalfDip,
    int HostHeightHalfDip,
    int TooltipXHalfDip,
    int TooltipYHalfDip,
    int TooltipWidthHalfDip,
    int BodyHeightHalfDip,
    int ArrowOffsetHalfDip,
    int DpiMilli,
    DockTooltipOptions Options)
{
    public static DockTooltipCacheKey Create(
        Bitmap? wallpaper,
        SKColor fallbackColor,
        Size hostSizeDip,
        DockTooltipPlacement placement,
        double dpiScale,
        DockTooltipOptions options)
    {
        return new DockTooltipCacheKey(
            WallpaperToken: wallpaper is null ? 0 : RuntimeHelpers.GetHashCode(wallpaper),
            FallbackColorArgb: (uint)fallbackColor,
            HostWidthHalfDip: Quantize(hostSizeDip.Width),
            HostHeightHalfDip: Quantize(hostSizeDip.Height),
            TooltipXHalfDip: Quantize(placement.TooltipX),
            TooltipYHalfDip: Quantize(placement.TooltipY),
            TooltipWidthHalfDip: Quantize(placement.BodyWidth),
            BodyHeightHalfDip: Quantize(placement.BodyHeight),
            ArrowOffsetHalfDip: Quantize(placement.ArrowOffset),
            DpiMilli: (int)Math.Round(Math.Clamp(dpiScale, 1.0, 4.0) * 1000.0),
            Options: options);
    }

    private static int Quantize(double v) => (int)Math.Round(v * 2.0);
}

/// <summary>
/// Dock Tooltip 核心状态机与渲染调度服务（全局复用单一 DockTooltipControl 实例）：
/// - 负责 200ms 首次悬停延迟、0ms 相邻切换、100ms CubicEaseOut 淡入、80ms CubicEaseIn 淡出；
/// - 负责变换后图标精确坐标计算与动画期间同步跟随；
/// - 负责复用 DockBackdropService 壁纸缓存、后台线程模糊渲染与 30 FPS 采样节流。
/// </summary>
public sealed class DockTooltipService : IDisposable
{
    private readonly DockTooltipControl _tooltip;
    private readonly Canvas _overlayCanvas;
    private DockBackdropService? _sharedBackdropService;

    private Control? _activeIcon;
    private string _activeText = string.Empty;
    private bool _isShowing;
    private bool _isFadingOut;

    private CancellationTokenSource? _showDelayCts;
    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _fadeCts;

    private DispatcherTimer? _followTimer;
    private Rect _lastTrackedIconRect;
    private int _stableTickCount;
    private long _lastBackdropRefreshTicks;

    private DockTooltipCacheKey _lastKey;
    private bool _hasLastKey;

    private readonly CubicEaseOut _fadeInEasing = new();
    private readonly CubicEaseIn _fadeOutEasing = new();

    public Func<Bitmap?>? WallpaperProvider { get; set; }
    public Func<Color>? FallbackColorProvider { get; set; }
    public Func<Visual?>? HostVisualProvider { get; set; }

    public DockTooltipOptions Options
    {
        get => _tooltip.Options;
        set => _tooltip.Options = value ?? DockTooltipOptions.Default;
    }

    public long RenderCount { get; private set; }
    public long CacheHits { get; private set; }
    public double LastRenderElapsedMs { get; private set; }

    public DockTooltipService(DockTooltipControl tooltip, Canvas overlayCanvas, DockBackdropService? sharedBackdropService = null)
    {
        _tooltip = tooltip;
        _overlayCanvas = overlayCanvas;
        _sharedBackdropService = sharedBackdropService;
    }

    public void AttachSharedBackdropService(DockBackdropService? backdropService)
    {
        _sharedBackdropService = backdropService;
    }

    /// <summary>
    /// 计算提示框在 OverlayLayer 中的精确位置与尖角偏移（静态纯函数，便于单元测试验证）。
    /// </summary>
    public static DockTooltipPlacement ComputePlacement(
        Rect iconBoundsInOverlay,
        double bodyWidth,
        double bodyHeight,
        Size overlaySize,
        DockTooltipOptions options)
    {
        var totalHeight = bodyHeight + options.ArrowHeight;
        var iconCenterX = iconBoundsInOverlay.X + iconBoundsInOverlay.Width * 0.5;
        var edge = options.DesktopEdgeMargin;

        var rawX = iconCenterX - bodyWidth * 0.5;
        var maxX = Math.Max(edge, overlaySize.Width - bodyWidth - edge);
        var tooltipX = Math.Clamp(rawX, edge, maxX);
        var tooltipY = Math.Max(edge, iconBoundsInOverlay.Y - totalHeight - options.IconGap);

        var rawArrowOffset = iconCenterX - (tooltipX + bodyWidth * 0.5);
        var arrowOffset = DockTooltipGeometry.ClampArrowOffset(rawArrowOffset, bodyWidth, bodyHeight, options);

        return new DockTooltipPlacement(tooltipX, tooltipY, bodyWidth, bodyHeight, totalHeight, arrowOffset);
    }

    /// <summary>
    /// 获取控件经过 RenderTransform（缩放与位移）之后在目标视觉树坐标系中的真实外接矩形。
    /// </summary>
    public static Rect? GetTransformedBounds(Visual visual, Visual relativeTo)
    {
        var matrix = visual.TransformToVisual(relativeTo);
        if (matrix is null) return null;

        var m = matrix.Value;
        var w = visual.Bounds.Width;
        var h = visual.Bounds.Height;
        if (w <= 0 || h <= 0) return null;

        var p0 = m.Transform(new Point(0, 0));
        var p1 = m.Transform(new Point(w, 0));
        var p2 = m.Transform(new Point(0, h));
        var p3 = m.Transform(new Point(w, h));

        var minX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
        var minY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
        var maxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
        var maxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));
        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    public void OnIconPointerEntered(Control icon, string? title)
    {
        if (!Options.Enabled || string.IsNullOrWhiteSpace(title))
        {
            HideImmediate();
            return;
        }

        CancelShowDelay();
        CancelFadeAnimation();

        var alreadyVisible = _isShowing && !_isFadingOut;
        var wasFadingOut = _isFadingOut;
        _activeIcon = icon;
        _activeText = title.Trim();

        if (alreadyVisible || wasFadingOut)
        {
            // 相邻图标连续切换：0ms 延迟，直接更新名称与位置，不闪烁、不重复淡入
            _isFadingOut = false;
            _isShowing = true;
            _tooltip.IsVisible = true;
            _tooltip.Opacity = 1.0;
            UpdatePositionAndBackdrop(forceBackdrop: true);
            StartIconFollowTracking();
            return;
        }

        var delayMs = Math.Max(0, Options.InitialShowDelayMs);
        if (delayMs == 0)
        {
            ShowNow();
            return;
        }

        var cts = new CancellationTokenSource();
        _showDelayCts = cts;
        _ = WaitAndShowAsync(icon, _activeText, delayMs, cts.Token);
    }

    public void OnIconPointerExited(Control icon)
    {
        if (!ReferenceEquals(_activeIcon, icon))
        {
            return;
        }

        _activeIcon = null;
        CancelShowDelay();
        StopIconFollowTracking();

        if (!_isShowing)
        {
            return;
        }

        StartFadeOut();
    }

    /// <summary>
    /// 点击图标、拖拽、打开右键菜单、切换服务器 Tab、窗口失焦或关闭时立即隐藏。
    /// </summary>
    public void HideImmediate()
    {
        _activeIcon = null;
        _isShowing = false;
        _isFadingOut = false;
        CancelShowDelay();
        CancelFadeAnimation();
        CancelPendingRender();
        StopIconFollowTracking();

        _tooltip.Opacity = 0.0;
        _tooltip.IsVisible = false;
    }

    /// <summary>
    /// 当壁纸、主题色或窗口尺寸变化时，若当前提示框可见则同步刷新位置与背景模糊。
    /// </summary>
    public void NotifyEnvironmentChanged()
    {
        if (_isShowing && _activeIcon is not null)
        {
            UpdatePositionAndBackdrop(forceBackdrop: true);
        }
    }

    private async Task WaitAndShowAsync(Control expectedIcon, string expectedText, int delayMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(delayMs, token);
            if (token.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested) return;
                if (!ReferenceEquals(_activeIcon, expectedIcon) || !string.Equals(_activeText, expectedText, StringComparison.Ordinal))
                {
                    return;
                }
                ShowNow();
            }, DispatcherPriority.Render);
        }
        catch (OperationCanceledException)
        {
            // 鼠标快速移出，取消过期显示任务
        }
    }

    private void ShowNow()
    {
        if (_activeIcon is null || string.IsNullOrWhiteSpace(_activeText)) return;

        _isShowing = true;
        _isFadingOut = false;
        _tooltip.IsVisible = true;
        UpdatePositionAndBackdrop(forceBackdrop: true);
        StartIconFollowTracking();
        StartFadeIn();
    }

    private void StartFadeIn()
    {
        CancelFadeAnimation();
        var durationMs = Math.Max(0, Options.FadeInDurationMs);
        if (durationMs == 0)
        {
            _tooltip.Opacity = 1.0;
            return;
        }

        var cts = new CancellationTokenSource();
        _fadeCts = cts;
        _ = RunOpacityAnimationAsync(_tooltip.Opacity, 1.0, durationMs, _fadeInEasing, hideOnComplete: false, cts.Token);
    }

    private void StartFadeOut()
    {
        CancelFadeAnimation();
        var durationMs = Math.Max(0, Options.FadeOutDurationMs);
        if (durationMs == 0)
        {
            HideImmediate();
            return;
        }

        _isFadingOut = true;
        var cts = new CancellationTokenSource();
        _fadeCts = cts;
        _ = RunOpacityAnimationAsync(_tooltip.Opacity, 0.0, durationMs, _fadeOutEasing, hideOnComplete: true, cts.Token);
    }

    private async Task RunOpacityAnimationAsync(
        double fromOpacity,
        double toOpacity,
        int durationMs,
        Easing easing,
        bool hideOnComplete,
        CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var progress = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
                var eased = easing.Ease(progress);
                var value = fromOpacity + (toOpacity - fromOpacity) * eased;

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    _tooltip.Opacity = value;
                }, DispatcherPriority.Render);

                if (progress >= 1.0)
                {
                    break;
                }

                await Task.Delay(12, token);
            }

            if (!token.IsCancellationRequested && hideOnComplete)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    _isShowing = false;
                    _isFadingOut = false;
                    _tooltip.Opacity = 0.0;
                    _tooltip.IsVisible = false;
                }, DispatcherPriority.Render);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StartIconFollowTracking()
    {
        _stableTickCount = 0;
        _lastTrackedIconRect = default;

        if (_followTimer is null)
        {
            _followTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnFollowTick);
        }

        if (!_followTimer.IsEnabled)
        {
            _followTimer.Start();
        }
    }

    private void StopIconFollowTracking()
    {
        if (_followTimer is not null && _followTimer.IsEnabled)
        {
            _followTimer.Stop();
        }
    }

    private void OnFollowTick(object? sender, EventArgs e)
    {
        if (!_isShowing || _activeIcon is null)
        {
            StopIconFollowTracking();
            return;
        }

        var iconRect = GetTransformedBounds(_activeIcon, _overlayCanvas);
        if (iconRect is null)
        {
            StopIconFollowTracking();
            return;
        }

        if (RectNearlyEqual(iconRect.Value, _lastTrackedIconRect))
        {
            _stableTickCount++;
            // 图标动画静止超过 6 帧（~100ms）后立即停止追踪，静止状态零 CPU 消耗
            if (_stableTickCount >= 6)
            {
                StopIconFollowTracking();
            }
            return;
        }

        _stableTickCount = 0;
        _lastTrackedIconRect = iconRect.Value;
        UpdatePositionAndBackdrop(forceBackdrop: false);
    }

    private void UpdatePositionAndBackdrop(bool forceBackdrop)
    {
        if (_activeIcon is null) return;
        var host = HostVisualProvider?.Invoke() ?? _overlayCanvas;
        if (host.Bounds.Width < 16 || host.Bounds.Height < 16) return;

        var iconRect = GetTransformedBounds(_activeIcon, _overlayCanvas);
        if (iconRect is null) return;

        var (bodyW, bodyH, _) = _tooltip.SetTextAndMeasure(_activeText);
        var placement = ComputePlacement(iconRect.Value, bodyW, bodyH, _overlayCanvas.Bounds.Size, Options);

        // 位置立即更新（0ms 延迟，不受 30 FPS 背景采样节流限制）
        Canvas.SetLeft(_tooltip, placement.TooltipX);
        Canvas.SetTop(_tooltip, placement.TooltipY);

        // 节流背景模糊采样（默认上限 30 FPS，静止或缓存命中时零渲染）
        var minIntervalTicks = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(Options.MaxBackdropRefreshRate, 10, 60)).Ticks;
        var nowTicks = Stopwatch.GetTimestamp();
        if (!forceBackdrop && _lastBackdropRefreshTicks != 0)
        {
            var elapsedTicks = (long)((nowTicks - _lastBackdropRefreshTicks) * (10_000_000.0 / Stopwatch.Frequency));
            if (elapsedTicks < minIntervalTicks)
            {
                return;
            }
        }

        var dpi = TopLevel.GetTopLevel(_overlayCanvas)?.RenderScaling ?? 1.0;
        var wallpaper = WallpaperProvider?.Invoke();
        var fallbackAvalonia = FallbackColorProvider?.Invoke() ?? Color.FromRgb(0x24, 0x24, 0x24);
        var fallbackSk = new SKColor(fallbackAvalonia.R, fallbackAvalonia.G, fallbackAvalonia.B, fallbackAvalonia.A);

        var key = DockTooltipCacheKey.Create(wallpaper, fallbackSk, host.Bounds.Size, placement, dpi, Options);
        if (_hasLastKey && _lastKey.Equals(key))
        {
            CacheHits++;
            return;
        }

        _lastKey = key;
        _hasLastKey = true;
        _lastBackdropRefreshTicks = nowTicks;

        CancelPendingRender();
        var cts = new CancellationTokenSource();
        _renderCts = cts;
        var token = cts.Token;

        var hostSize = host.Bounds.Size;
        var tooltipRectInHost = new Rect(placement.TooltipX, placement.TooltipY, placement.BodyWidth, placement.TotalHeight);
        var optionsSnapshot = Options;

        _ = Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            var skWallpaper = wallpaper is null ? null : _sharedBackdropService?.GetOrDecodeWallpaperImage(wallpaper);
            token.ThrowIfCancellationRequested();

            var rendered = DockTooltipRenderer.RenderToPixels(
                skWallpaper,
                fallbackSk,
                hostSize,
                tooltipRectInHost,
                placement.BodyHeight,
                placement.ArrowOffset,
                dpi,
                optionsSnapshot);

            sw.Stop();
            if (token.IsCancellationRequested || rendered is null) return;

            LastRenderElapsedMs = sw.Elapsed.TotalMilliseconds;
            RenderCount++;

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || !_hasLastKey || !_lastKey.Equals(key)) return;
                var wb = DockGlassRenderer.CreateWriteableBitmap(rendered);
                _tooltip.UpdateBackdropBitmap(wb, rendered.ShadowPaddingDip);
            }, DispatcherPriority.Render);
        }, token);
    }

    private static bool RectNearlyEqual(Rect a, Rect b)
    {
        return Math.Abs(a.X - b.X) < 0.25
               && Math.Abs(a.Y - b.Y) < 0.25
               && Math.Abs(a.Width - b.Width) < 0.25
               && Math.Abs(a.Height - b.Height) < 0.25;
    }

    private void CancelShowDelay()
    {
        if (_showDelayCts is null) return;
        try { _showDelayCts.Cancel(); } catch { }
        _showDelayCts.Dispose();
        _showDelayCts = null;
    }

    private void CancelFadeAnimation()
    {
        if (_fadeCts is null) return;
        try { _fadeCts.Cancel(); } catch { }
        _fadeCts.Dispose();
        _fadeCts = null;
    }

    private void CancelPendingRender()
    {
        if (_renderCts is null) return;
        try { _renderCts.Cancel(); } catch { }
        _renderCts.Dispose();
        _renderCts = null;
    }

    public void Dispose()
    {
        HideImmediate();
        _tooltip.ClearBackdropBitmap();
    }
}
