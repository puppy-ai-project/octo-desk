using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock 背景采样缓存键（按 0.5 DIP 量化坐标，避免亚像素抖动导致重复重绘）。
/// </summary>
public readonly record struct DockBackdropCacheKey(
    int WallpaperToken,
    int WallpaperWidth,
    int WallpaperHeight,
    uint FallbackColorArgb,
    int HostWidthHalfDip,
    int HostHeightHalfDip,
    int DockXHalfDip,
    int DockYHalfDip,
    int DockWidthHalfDip,
    int DockHeightHalfDip,
    int DpiMilli,
    DockGlassOptions Options)
{
    public static DockBackdropCacheKey Create(
        Bitmap? wallpaper,
        SKColor fallbackColor,
        Size hostSizeDip,
        Rect dockRectInHostDip,
        double dpiScale,
        DockGlassOptions options)
    {
        return new DockBackdropCacheKey(
            WallpaperToken: wallpaper is null ? 0 : RuntimeHelpers.GetHashCode(wallpaper),
            WallpaperWidth: wallpaper?.PixelSize.Width ?? 0,
            WallpaperHeight: wallpaper?.PixelSize.Height ?? 0,
            FallbackColorArgb: (uint)fallbackColor,
            HostWidthHalfDip: QuantizeHalfDip(hostSizeDip.Width),
            HostHeightHalfDip: QuantizeHalfDip(hostSizeDip.Height),
            DockXHalfDip: QuantizeHalfDip(dockRectInHostDip.X),
            DockYHalfDip: QuantizeHalfDip(dockRectInHostDip.Y),
            DockWidthHalfDip: QuantizeHalfDip(dockRectInHostDip.Width),
            DockHeightHalfDip: QuantizeHalfDip(dockRectInHostDip.Height),
            DpiMilli: (int)Math.Round(Math.Clamp(dpiScale, 1.0, 4.0) * 1000.0),
            Options: options);
    }

    private static int QuantizeHalfDip(double value) => (int)Math.Round(value * 2.0);
}

/// <summary>
/// Dock 壁纸采样、坐标转换、SKImage 复用缓存与后台线程模糊调度服务。
/// 仅在壁纸、主题、Dock 尺寸/位置、桌面尺寸或 DPI 发生变化时重新生成；
/// 鼠标悬停、图标动画与通知角标变化完全命中缓存，零重复渲染。
/// </summary>
public sealed class DockBackdropService
{
    private sealed class CachedWallpaperImage : IDisposable
    {
        public SKImage? Image { get; }
        public CachedWallpaperImage(SKImage? image) => Image = image;
        public void Dispose() => Image?.Dispose();
    }

    private readonly object _cacheGate = new();
    private readonly ConditionalWeakTable<Bitmap, CachedWallpaperImage> _wallpaperImageCache = new();

    private DockBackdropCacheKey _lastKey;
    private bool _hasLastKey;
    private RenderedGlassSurface? _lastRendered;

    public long RenderCount { get; private set; }
    public long CacheHits { get; private set; }
    public double LastRenderElapsedMs { get; private set; }

    /// <summary>
    /// 异步获取或渲染当前状态对应的 Dock 玻璃材质表面（耗时计算全部在后台线程执行）。
    /// </summary>
    public async Task<(DockBackdropCacheKey Key, RenderedGlassSurface? Surface, bool FromCache)> GetOrRenderAsync(
        Bitmap? wallpaper,
        SKColor fallbackDesktopColor,
        Size hostSizeDip,
        Rect dockRectInHostDip,
        double dpiScale,
        DockGlassOptions options,
        CancellationToken cancellationToken)
    {
        var key = DockBackdropCacheKey.Create(
            wallpaper,
            fallbackDesktopColor,
            hostSizeDip,
            dockRectInHostDip,
            dpiScale,
            options);

        lock (_cacheGate)
        {
            if (_hasLastKey && _lastKey.Equals(key) && _lastRendered is not null)
            {
                CacheHits++;
                return (key, _lastRendered, true);
            }
        }

        var rendered = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            var skWallpaper = wallpaper is null ? null : GetOrDecodeWallpaperImage(wallpaper);
            cancellationToken.ThrowIfCancellationRequested();

            var result = DockGlassRenderer.RenderToPixels(
                skWallpaper,
                fallbackDesktopColor,
                hostSizeDip,
                dockRectInHostDip,
                dpiScale,
                options);

            sw.Stop();
            LastRenderElapsedMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }, cancellationToken).ConfigureAwait(false);

        if (rendered is not null && !cancellationToken.IsCancellationRequested)
        {
            lock (_cacheGate)
            {
                _lastKey = key;
                _hasLastKey = true;
                _lastRendered = rendered;
                RenderCount++;
            }
        }

        return (key, rendered, false);
    }

    /// <summary>
    /// 将 Avalonia Bitmap 转为可复用的 SKImage（同一壁纸实例仅解码一次并缓存，供 Dock 与 DockTooltip 共用）。
    /// </summary>
    internal SKImage? GetOrDecodeWallpaperImage(Bitmap wallpaper)
    {
        if (_wallpaperImageCache.TryGetValue(wallpaper, out var existing))
        {
            return existing.Image;
        }

        SKImage? decoded = null;
        try
        {
            using var ms = new MemoryStream();
            wallpaper.Save(ms);
            ms.Position = 0;
            decoded = SKImage.FromEncodedData(ms);
        }
        catch
        {
            decoded = null;
        }

        var entry = new CachedWallpaperImage(decoded);
        try
        {
            _wallpaperImageCache.Add(wallpaper, entry);
        }
        catch (ArgumentException)
        {
            // 并发线程已添加同一壁纸，释放本次副本并返回已有缓存
            entry.Dispose();
            return _wallpaperImageCache.TryGetValue(wallpaper, out var concurrent) ? concurrent.Image : null;
        }

        return decoded;
    }

    /// <summary>
    /// 同步直接用 SKImage 渲染（供单元测试与离线基准对比使用）。
    /// </summary>
    public RenderedGlassSurface? RenderFromSkImageDirect(
        SKImage? wallpaperImage,
        SKColor fallbackDesktopColor,
        Size hostSizeDip,
        Rect dockRectInHostDip,
        double dpiScale,
        DockGlassOptions options)
    {
        var sw = Stopwatch.StartNew();
        var result = DockGlassRenderer.RenderToPixels(
            wallpaperImage,
            fallbackDesktopColor,
            hostSizeDip,
            dockRectInHostDip,
            dpiScale,
            options);
        sw.Stop();
        LastRenderElapsedMs = sw.Elapsed.TotalMilliseconds;
        RenderCount++;
        return result;
    }
}
