using Avalonia;
using OctoDesk.App.Controls.Dock;
using SkiaSharp;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class DockGlassRendererTests
{
    [Fact]
    public void DockGlassOptions_Default_ShouldMatchUserTunedParameters()
    {
        var opt = DockGlassOptions.Default;
        Assert.Equal(7.5, opt.BlurSigma);
        Assert.Equal(0.08, opt.TintOpacity);
        Assert.Equal(1.25, opt.Saturation);
        Assert.Equal(24.0, opt.CornerRadius);
        Assert.Equal(0.56, opt.BorderOpacity);
        Assert.Equal(0.30, opt.HighlightOpacity);
        Assert.Equal(0.72, opt.BackdropOpacity);
        Assert.True(opt.IsDarkMode);
    }

    [Fact]
    public void UniformToFillTransform_ShouldMapDockRectAccuratelyForWideAndTallWallpapers()
    {
        // 1920x1080 wallpaper on 1280x800 host -> scale = max(1280/1920=0.6667, 800/1080=0.74074) = 0.74074
        // renderedW = 1422.22, offsetX = (1280 - 1422.22)/2 = -71.11, offsetY = 0
        var dockRect = new Rect(390, 728, 500, 60);
        var mapped = DockGlassRenderer.MapHostRectToImageRect(dockRect, 1920, 1080, 1280, 800);

        Assert.InRange(mapped.Left, 622f, 623f);
        Assert.InRange(mapped.Top, 982f, 984f);
        Assert.InRange(mapped.Width, 674f, 676f);
        Assert.InRange(mapped.Height, 80f, 82f);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void RenderToPixels_ShouldPreserveWallpaperColorAndAvoidBlackEdgesAtAllDpis(double dpi)
    {
        // 创建左右分色高饱和彩色壁纸（左半红、右半蓝），验证采样位置精确且无黑边
        using var surface = SKSurface.Create(new SKImageInfo(1200, 800, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        using (var red = new SKPaint { Color = new SKColor(220, 50, 40) })
            canvas.DrawRect(0, 0, 600, 800, red);
        using (var blue = new SKPaint { Color = new SKColor(35, 110, 235) })
            canvas.DrawRect(600, 0, 600, 800, blue);
        using var wallpaper = surface.Snapshot();

        var hostSize = new Size(1200, 800);
        var dockRect = new Rect(350, 728, 500, 60);
        var options = DockGlassOptions.Default;

        var rendered = DockGlassRenderer.RenderToPixels(
            wallpaper,
            new SKColor(20, 24, 32),
            hostSize,
            dockRect,
            dpi,
            options);

        Assert.NotNull(rendered);
        Assert.Equal((int)Math.Ceiling((500 + options.ShadowPaddingDip * 2) * dpi), rendered.PixelWidth);
        Assert.Equal((int)Math.Ceiling((60 + options.ShadowPaddingDip * 2) * dpi), rendered.PixelHeight);

        // 读取 Dock 左侧（红色区域）与右侧（蓝色区域）中心像素，验证色彩保留且左右对应
        var sampleY = (int)Math.Round((options.ShadowPaddingDip + 30) * dpi);
        var leftX = (int)Math.Round((options.ShadowPaddingDip + 80) * dpi);
        var rightX = (int)Math.Round((options.ShadowPaddingDip + 420) * dpi);

        var leftPixel = ReadBgra(rendered, leftX, sampleY);
        var rightPixel = ReadBgra(rendered, rightX, sampleY);

        Assert.True(leftPixel.Red > leftPixel.Blue + 80, $"左侧应保留红色壁纸层次，实际 R={leftPixel.Red}, B={leftPixel.Blue}");
        Assert.True(rightPixel.Blue > rightPixel.Red + 80, $"右侧应保留蓝色壁纸层次，实际 R={rightPixel.Red}, B={rightPixel.Blue}");

        // 检查贴近底边处像素（距离 Dock 底边 4 DIP），验证扩大采样后无黑边暗角
        var bottomEdgeY = (int)Math.Round((options.ShadowPaddingDip + 56) * dpi);
        var bottomLeftPixel = ReadBgra(rendered, leftX, bottomEdgeY);
        Assert.True(bottomLeftPixel.Red > 140, $"底部边缘不应出现模糊黑边，实际 R={bottomLeftPixel.Red}");
    }

    [Fact]
    public async Task DockBackdropService_ShouldCacheIdenticalKeysWithoutReRendering()
    {
        var service = new DockBackdropService();
        var hostSize = new Size(1280, 800);
        var dockRect = new Rect(390, 728, 500, 60);
        var fallback = new SKColor(0x1E, 0x25, 0x33);

        var key1 = DockBackdropCacheKey.Create(null, fallback, hostSize, dockRect, 2.0, DockGlassOptions.Default);
        var key2 = DockBackdropCacheKey.Create(null, fallback, hostSize, dockRect, 2.0, DockGlassOptions.Default);
        Assert.Equal(key1, key2);

        // 异步调用两次相同条件，第二次应 100% 命中缓存
        var first = await service.GetOrRenderAsync(null, fallback, hostSize, dockRect, 2.0, DockGlassOptions.Default, CancellationToken.None);
        var second = await service.GetOrRenderAsync(null, fallback, hostSize, dockRect, 2.0, DockGlassOptions.Default, CancellationToken.None);

        Assert.False(first.FromCache);
        Assert.True(second.FromCache);
        Assert.Equal(1, service.RenderCount);
        Assert.Equal(1, service.CacheHits);
    }

    [Fact]
    public void DockGlassRenderer_BenchmarkAndPreviewAcrossDarkLightColorfulWallpapers()
    {
        var outDir = Environment.GetEnvironmentVariable("OCTODESK_DUMP_DOCK_PREVIEWS");
        var hostSize = new Size(1000, 260);
        var dockRect = new Rect(220, 180, 560, 60);
        const double dpi = 2.0;

        var cases = new (string Name, Action<SKCanvas, int, int> DrawWallpaper, DockGlassOptions Options)[]
        {
            ("dark", DrawDarkOceanWallpaper, DockGlassOptions.Default),
            ("light", DrawLightSkyWallpaper, DockGlassOptions.Default),
            ("colorful", DrawColorfulSunsetWallpaper, DockGlassOptions.Default)
        };

        var service = new DockBackdropService();
        foreach (var (name, drawWallpaper, options) in cases)
        {
            using var wpSurface = SKSurface.Create(new SKImageInfo(2000, 520, SKColorType.Bgra8888, SKAlphaType.Premul));
            drawWallpaper(wpSurface.Canvas, 2000, 520);
            wpSurface.Canvas.Flush();
            using var wallpaper = wpSurface.Snapshot();

            var rendered = service.RenderFromSkImageDirect(wallpaper, new SKColor(0x18, 0x1E, 0x29), hostSize, dockRect, dpi, options);
            Assert.NotNull(rendered);
            Assert.True(service.LastRenderElapsedMs < 250.0, $"单次 2x Retina 渲染耗时异常过高：{service.LastRenderElapsedMs:F2} ms");

            if (!string.IsNullOrWhiteSpace(outDir))
            {
                Directory.CreateDirectory(outDir);
                SaveCompositePreview(Path.Combine(outDir, $"dock-glass-{name}.png"), wallpaper, rendered, hostSize, dockRect, dpi);
            }
        }
    }

    private static void DrawDarkOceanWallpaper(SKCanvas canvas, int w, int h)
    {
        using var bg = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(15, 23, 42), new SKColor(30, 58, 95), new SKColor(28, 37, 56), new SKColor(92, 46, 30)],
                [0f, 0.38f, 0.7f, 1f], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, bg);
        using var glow = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(new SKPoint(w * 0.42f, h * 0.72f), w * 0.35f,
                [new SKColor(215, 130, 75, 190), SKColors.Transparent], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, glow);
        using var wave = new SKPaint { Color = new SKColor(200, 225, 255, 55), IsAntialias = true, StrokeWidth = 28, Style = SKPaintStyle.Stroke };
        canvas.DrawLine(w * 0.1f, h * 0.82f, w * 0.9f, h * 0.68f, wave);
    }

    private static void DrawLightSkyWallpaper(SKCanvas canvas, int w, int h)
    {
        using var bg = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(224, 242, 254), new SKColor(248, 250, 252), new SKColor(254, 243, 199), new SKColor(219, 234, 254)],
                [0f, 0.35f, 0.72f, 1f], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, bg);
        using var sun = new SKPaint
        {
            Shader = SKShader.CreateRadialGradient(new SKPoint(w * 0.62f, h * 0.74f), w * 0.28f,
                [new SKColor(251, 191, 36, 150), SKColors.Transparent], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, sun);
    }

    private static void DrawColorfulSunsetWallpaper(SKCanvas canvas, int w, int h)
    {
        using var bg = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(37, 99, 235), new SKColor(147, 51, 234), new SKColor(236, 72, 153), new SKColor(249, 115, 22), new SKColor(16, 185, 129)],
                [0f, 0.28f, 0.52f, 0.78f, 1f], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, bg);
        using var stripe = new SKPaint { Color = new SKColor(255, 255, 255, 65), IsAntialias = true };
        canvas.DrawOval(w * 0.32f, h * 0.78f, 260, 90, stripe);
        canvas.DrawOval(w * 0.68f, h * 0.72f, 220, 80, stripe);
    }

    private static void SaveCompositePreview(string path, SKImage wallpaper, RenderedGlassSurface glass, Size hostSize, Rect dockRect, double dpi)
    {
        var pxW = (int)(hostSize.Width * dpi);
        var pxH = (int)(hostSize.Height * dpi);
        using var outSurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = outSurface.Canvas;
        canvas.DrawImage(wallpaper, SKRect.Create(0, 0, pxW, pxH));

        var glassInfo = new SKImageInfo(glass.PixelWidth, glass.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var glassBmp = new SKBitmap(glassInfo);
        System.Runtime.InteropServices.Marshal.Copy(glass.Pixels, 0, glassBmp.GetPixels(), glass.Pixels.Length);
        using var glassImg = SKImage.FromBitmap(glassBmp);

        var destX = (float)((dockRect.X - glass.ShadowPaddingDip) * dpi);
        var destY = (float)((dockRect.Y - glass.ShadowPaddingDip) * dpi);
        canvas.DrawImage(glassImg, destX, destY);

        // 绘制清晰前景图标占位以验证“图标独立清晰不参与模糊”
        SKColor[] iconColors =
        [
            new(92, 107, 128), new(28, 152, 255), new(29, 39, 54), new(12, 148, 222),
            new(16, 178, 118), new(139, 92, 246), new(14, 165, 233), new(148, 163, 184)
        ];
        var iconSize = (float)(42 * dpi);
        var gap = (float)(14 * dpi);
        var startX = (float)(dockRect.X * dpi) + (float)(dockRect.Width * dpi - (iconColors.Length * iconSize + (iconColors.Length - 1) * gap)) * 0.5f;
        var iconY = (float)(dockRect.Y * dpi) + ((float)(dockRect.Height * dpi) - iconSize) * 0.5f;
        for (var i = 0; i < iconColors.Length; i++)
        {
            var r = SKRect.Create(startX + i * (iconSize + gap), iconY, iconSize, iconSize);
            using var p = new SKPaint { Color = iconColors[i], IsAntialias = true };
            canvas.DrawRoundRect(r, (float)(11 * dpi), (float)(11 * dpi), p);
            using var rim = new SKPaint { Color = new SKColor(255, 255, 255, 72), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)dpi };
            canvas.DrawRoundRect(r, (float)(11 * dpi), (float)(11 * dpi), rim);
        }

        using var snapshot = outSurface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 95);
        using var fs = File.Create(path);
        encoded.SaveTo(fs);
    }

    private static SKColor ReadBgra(RenderedGlassSurface surface, int x, int y)
    {
        var offset = y * surface.RowBytes + x * 4;
        var b = surface.Pixels[offset];
        var g = surface.Pixels[offset + 1];
        var r = surface.Pixels[offset + 2];
        var a = surface.Pixels[offset + 3];
        return new SKColor(r, g, b, a);
    }
}
