using System.Diagnostics;
using Avalonia;
using OctoDesk.App.Controls.Dock;
using SkiaSharp;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class DockTooltipTests
{
    [Fact]
    public void DockTooltipOptions_Default_ShouldMatchSpecification()
    {
        var opt = DockTooltipOptions.Default;
        Assert.Equal("DockTooltipGlass", opt.MaterialName);
        Assert.True(opt.EnableBackdropBlur);
        Assert.Equal(16.0, opt.BlurSigma);
        Assert.Equal(1.0, opt.Saturation);
        Assert.Equal(new SKColor(0x24, 0x24, 0x24), opt.TintColor);
        Assert.Equal(0.78, opt.TintOpacity);
        Assert.Equal(0.5, opt.RenderScale);
        Assert.Equal(3.0, opt.BackdropSamplePaddingMultiplier);
        Assert.Equal(0.75, opt.BorderWidth);
        Assert.Equal(0.22, opt.ShadowOpacity);
        Assert.Equal(8.0, opt.ShadowBlurRadius);
        Assert.Equal(2.0, opt.ShadowOffsetY);
        Assert.Equal(26.0, opt.BodyMinHeight);
        Assert.Equal(48.0, opt.BodyMinWidth);
        Assert.Equal(320.0, opt.BodyMaxWidth);
        Assert.Equal(18.0, opt.ArrowWidth);
        Assert.Equal(7.0, opt.ArrowHeight);
        Assert.Equal(6.0, opt.IconGap);
        Assert.Equal(8.0, opt.DesktopEdgeMargin);
        Assert.Equal(14.0, opt.FontSize);
        Assert.Equal(200, opt.InitialShowDelayMs);
        Assert.Equal(0, opt.SwitchItemDelayMs);
        Assert.Equal(100, opt.FadeInDurationMs);
        Assert.Equal(80, opt.FadeOutDurationMs);
    }

    [Fact]
    public void DockTooltipGeometry_ShouldPreventCaretCollisionOnShortNamesAndEdges()
    {
        var opt = DockTooltipOptions.Default;

        // 极短名称（如 "A"）宽度不得小于圆角+尖角最小安全空间
        var shortWidth = DockTooltipGeometry.ComputeClampedBodyWidth(20.0, 26.0, opt);
        Assert.True(shortWidth >= 48.0);

        // 超长名称应限制在 BodyMaxWidth (320)
        var longWidth = DockTooltipGeometry.ComputeClampedBodyWidth(600.0, 26.0, opt);
        Assert.Equal(320.0, longWidth);

        // 边缘偏移不得让尖角侵入左右半圆角区域
        var clampedLeft = DockTooltipGeometry.ClampArrowOffset(-200.0, 140.0, 28.0, opt);
        var clampedRight = DockTooltipGeometry.ClampArrowOffset(200.0, 140.0, 28.0, opt);
        Assert.InRange(clampedLeft, -47.0, -45.0);
        Assert.InRange(clampedRight, 45.0, 47.0);

        // 统一路径应同时包含主体中心与尖角末端内部
        using var path = DockTooltipGeometry.BuildUnifiedPath(0, 0, 140, 28, 18, 7, 0, 0.5);
        Assert.True(path.Contains(70f, 14f));
        Assert.True(path.Contains(70f, 33.5f)); // 位于 28 + 7 = 35 的平滑尖角内部
        Assert.False(path.Contains(4f, 4f));    // 胶囊左上圆角外侧
    }

    [Fact]
    public void DockTooltipService_ComputePlacement_ShouldCenterAndClampAtScreenEdges()
    {
        var opt = DockTooltipOptions.Default;
        var overlaySize = new Size(1280, 800);

        // 1. 屏幕居中图标：提示框水平居中，ArrowOffset = 0，位于图标上方 6 DIP
        var centerIcon = new Rect(614, 720, 52, 52);
        var centerPlace = DockTooltipService.ComputePlacement(centerIcon, 120, 28, overlaySize, opt);
        Assert.Equal(580.0, centerPlace.TooltipX, 3);
        Assert.Equal(720.0 - (28.0 + 7.0) - 6.0, centerPlace.TooltipY, 3);
        Assert.Equal(0.0, centerPlace.ArrowOffset, 3);

        // 2. 紧贴左边缘图标：提示框右移至 DesktopEdgeMargin (8)，尖角向左偏移指向图标中心
        var leftIcon = new Rect(10, 720, 52, 52);
        var leftPlace = DockTooltipService.ComputePlacement(leftIcon, 160, 28, overlaySize, opt);
        Assert.Equal(8.0, leftPlace.TooltipX, 3);
        Assert.True(leftPlace.ArrowOffset < -20.0);

        // 3. 紧贴右边缘图标：提示框左移不超界，尖角向右偏移指向图标中心
        var rightIcon = new Rect(1218, 720, 52, 52);
        var rightPlace = DockTooltipService.ComputePlacement(rightIcon, 160, 28, overlaySize, opt);
        Assert.Equal(1280.0 - 160.0 - 8.0, rightPlace.TooltipX, 3);
        Assert.True(rightPlace.ArrowOffset > 20.0);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void DockTooltipRenderer_ShouldRenderGlassAndFallbackCleanlyAcrossDpis(double dpi)
    {
        var opt = DockTooltipOptions.Default;
        var hostSize = new Size(1000, 300);
        var tooltipRect = new Rect(420, 170, 160, 28 + opt.ArrowHeight);

        using var wpSurface = SKSurface.Create(new SKImageInfo(1000, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var paint = new SKPaint { Color = new SKColor(235, 95, 45) })
            wpSurface.Canvas.DrawRect(0, 0, 1000, 300, paint);
        using var wallpaper = wpSurface.Snapshot();

        var sw = Stopwatch.StartNew();
        var glass = DockTooltipRenderer.RenderToPixels(wallpaper, new SKColor(30, 30, 30), hostSize, tooltipRect, 28, 0, dpi, opt);
        sw.Stop();

        Assert.NotNull(glass);
        Assert.True(sw.Elapsed.TotalMilliseconds < 250.0, $"Tooltip 渲染过慢：{sw.Elapsed.TotalMilliseconds:F2} ms");

        // 降级路径（无壁纸）也应正常渲染
        var fallback = DockTooltipRenderer.RenderToPixels(null, new SKColor(30, 30, 30), hostSize, tooltipRect, 28, 0, dpi, opt);
        Assert.NotNull(fallback);
    }

    [Fact]
    public void DockTooltipRenderer_PreviewAcrossDarkLightColorfulWallpapers()
    {
        var outDir = Environment.GetEnvironmentVariable("OCTODESK_DUMP_TOOLTIP_PREVIEWS");
        var opt = DockTooltipOptions.Default;
        var hostSize = new Size(800, 240);
        const double dpi = 2.0;

        var cases = new (string Name, string Label, Action<SKCanvas, int, int> DrawWp)[]
        {
            ("dark", "文件管理器", DrawDarkBg),
            ("light", "Chu Launchpad", DrawLightBg),
            ("colorful", "全局传输任务中心", DrawColorfulBg)
        };

        foreach (var (name, label, drawWp) in cases)
        {
            using var wpSurface = SKSurface.Create(new SKImageInfo(1600, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
            drawWp(wpSurface.Canvas, 1600, 480);
            wpSurface.Canvas.Flush();
            using var wallpaper = wpSurface.Snapshot();

            var bodyW = name == "colorful" ? 148.0 : (name == "light" ? 132.0 : 104.0);
            var bodyH = 28.0;
            var totalH = bodyH + opt.ArrowHeight;
            var tooltipRect = new Rect((hostSize.Width - bodyW) * 0.5, 96, bodyW, totalH);

            var rendered = DockTooltipRenderer.RenderToPixels(wallpaper, new SKColor(0x24, 0x24, 0x24), hostSize, tooltipRect, bodyH, 0, dpi, opt);
            Assert.NotNull(rendered);

            if (!string.IsNullOrWhiteSpace(outDir))
            {
                Directory.CreateDirectory(outDir);
                SaveTooltipPreview(Path.Combine(outDir, $"dock-tooltip-{name}.png"), wallpaper, rendered, hostSize, tooltipRect, bodyH, label, dpi);
            }
        }
    }

    private static void DrawDarkBg(SKCanvas canvas, int w, int h)
    {
        using var p = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(16, 22, 34), new SKColor(32, 54, 88), new SKColor(95, 52, 34)], [0f, 0.5f, 1f], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, p);
    }

    private static void DrawLightBg(SKCanvas canvas, int w, int h)
    {
        using var p = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(224, 242, 254), new SKColor(248, 250, 252), new SKColor(253, 230, 138)], [0f, 0.5f, 1f], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, p);
    }

    private static void DrawColorfulBg(SKCanvas canvas, int w, int h)
    {
        using var p = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(59, 130, 246), new SKColor(168, 85, 247), new SKColor(236, 72, 153), new SKColor(249, 115, 22)],
                [0f, 0.35f, 0.68f, 1f], SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, w, h, p);
    }

    private static void SaveTooltipPreview(string path, SKImage wallpaper, RenderedGlassSurface tooltip, Size hostSize, Rect tooltipRect, double bodyH, string label, double dpi)
    {
        var pxW = (int)(hostSize.Width * dpi);
        var pxH = (int)(hostSize.Height * dpi);
        using var outSurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = outSurface.Canvas;
        canvas.DrawImage(wallpaper, SKRect.Create(0, 0, pxW, pxH));

        var info = new SKImageInfo(tooltip.PixelWidth, tooltip.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(tooltip.Pixels, 0, bmp.GetPixels(), tooltip.Pixels.Length);
        using var img = SKImage.FromBitmap(bmp);

        var destX = (float)((tooltipRect.X - tooltip.ShadowPaddingDip) * dpi);
        var destY = (float)((tooltipRect.Y - tooltip.ShadowPaddingDip) * dpi);
        canvas.DrawImage(img, destX, destY);

        // 模拟清晰文字（居中于主体高度内）
        using var typeface = SKTypeface.FromFamilyName("PingFang SC") ?? SKTypeface.Default;
        using var textPaint = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(0xF5, 0xF5, 0xF5, 0xFF),
            TextSize = (float)(14 * dpi),
            Typeface = typeface,
            TextAlign = SKTextAlign.Center
        };
        var fm = textPaint.FontMetrics;
        var textCenterY = (float)((tooltipRect.Y + bodyH * 0.5) * dpi) - (fm.Ascent + fm.Descent) * 0.5f;
        canvas.DrawText(label, (float)((tooltipRect.X + tooltipRect.Width * 0.5) * dpi), textCenterY, textPaint);

        // 下方示意对应 Dock 图标
        var iconSize = (float)(52 * dpi);
        var iconX = (float)((tooltipRect.X + tooltipRect.Width * 0.5) * dpi - iconSize * 0.5f);
        var iconY = (float)((tooltipRect.Bottom + 6) * dpi);
        using var iconPaint = new SKPaint { Color = new SKColor(34, 150, 243), IsAntialias = true };
        canvas.DrawRoundRect(SKRect.Create(iconX, iconY, iconSize, iconSize), (float)(13 * dpi), (float)(13 * dpi), iconPaint);

        using var snap = outSurface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Png, 95);
        using var fs = File.Create(path);
        encoded.SaveTo(fs);
    }
}
