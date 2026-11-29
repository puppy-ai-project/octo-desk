using System.Runtime.InteropServices;
using Avalonia;
using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock Tooltip 跨平台 SkiaSharp 渲染器。
/// 复用 DockGlassRenderer 的壁纸采样与防黑边高斯模糊管线，
/// 并使用 DockTooltipGeometry 生成的单一连续轮廓依次绘制 7 个视觉层（Layer 8 文字层由 UI 清晰渲染）。
/// </summary>
public static class DockTooltipRenderer
{
    public static RenderedGlassSurface? RenderToPixels(
        SKImage? wallpaperImage,
        SKColor fallbackDesktopColor,
        Size hostSizeDip,
        Rect tooltipRectInHostDip,
        double bodyHeightDip,
        double arrowOffsetDip,
        double dpiScale,
        DockTooltipOptions options)
    {
        if (tooltipRectInHostDip.Width < 8 || tooltipRectInHostDip.Height < 8 || bodyHeightDip < 8)
        {
            return null;
        }

        var safeDpi = Math.Clamp(dpiScale, 1.0, 4.0);
        var shadowPadDip = options.ShadowPaddingDip;
        var totalDipW = tooltipRectInHostDip.Width + shadowPadDip * 2.0;
        var totalDipH = tooltipRectInHostDip.Height + shadowPadDip * 2.0;

        var outPxW = Math.Max(1, (int)Math.Ceiling(totalDipW * safeDpi));
        var outPxH = Math.Max(1, (int)Math.Ceiling(totalDipH * safeDpi));

        var info = new SKImageInfo(outPxW, outPxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null) return null;

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var originX = (float)(shadowPadDip * safeDpi);
        var originY = (float)(shadowPadDip * safeDpi);
        var bodyWPx = (float)(tooltipRectInHostDip.Width * safeDpi);
        var bodyHPx = (float)(bodyHeightDip * safeDpi);
        var arrowWPx = (float)(options.ArrowWidth * safeDpi);
        var arrowHPx = (float)(options.ArrowHeight * safeDpi);
        var arrowOffsetPx = (float)(arrowOffsetDip * safeDpi);
        var totalRectPx = SKRect.Create(originX, originY, bodyWPx, (float)(tooltipRectInHostDip.Height * safeDpi));

        using var unifiedPath = DockTooltipGeometry.BuildUnifiedPath(
            originX, originY, bodyWPx, bodyHPx, arrowWPx, arrowHPx, arrowOffsetPx, options.CornerRadiusRatio);

        // Layer 1：沿完整轮廓（含底部尖角）绘制柔和投影
        DrawShadow(canvas, unifiedPath, safeDpi, options);

        // Layer 2 ~ Layer 6：裁剪至完整统一轮廓内部绘制
        canvas.Save();
        canvas.ClipPath(unifiedPath, SKClipOperation.Intersect, antialias: true);

        var canSampleBackdrop = options.EnableBackdropBlur
                                && wallpaperImage is not null
                                && hostSizeDip.Width > 0
                                && hostSizeDip.Height > 0;

        if (canSampleBackdrop)
        {
            // Layer 2–4：复用 DockGlassRenderer 执行壁纸采样 + 高斯模糊 + 饱和度处理
            using var blurred = DockGlassRenderer.RenderBlurredBackdropImage(
                wallpaperImage,
                fallbackDesktopColor,
                hostSizeDip,
                tooltipRectInHostDip,
                safeDpi,
                options.BlurSigma,
                options.Saturation,
                options.RenderScale,
                options.BackdropSamplePaddingMultiplier);

            if (blurred is not null)
            {
                using var blitPaint = new SKPaint
                {
                    IsAntialias = true,
                    FilterQuality = SKFilterQuality.High
                };
                canvas.DrawImage(blurred, totalRectPx, blitPaint);
            }

            // Layer 5：深色半透明色调覆盖（#242424 @ 0.78）
            var tintAlpha = (byte)Math.Round(Math.Clamp(options.TintOpacity, 0.0, 1.0) * 255.0);
            using var tintPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = options.TintColor.WithAlpha(tintAlpha)
            };
            canvas.DrawRect(totalRectPx, tintPaint);
        }
        else
        {
            // 仅在无法采样壁纸背景时使用 3.3 降级渐变材质
            using var fallbackShader = SKShader.CreateLinearGradient(
                new SKPoint(totalRectPx.Left, totalRectPx.Top),
                new SKPoint(totalRectPx.Left, totalRectPx.Bottom),
                [options.FallbackStop0, options.FallbackStop45, options.FallbackStop100],
                [0.0f, 0.45f, 1.0f],
                SKShaderTileMode.Clamp);
            using var fallbackPaint = new SKPaint
            {
                IsAntialias = true,
                Shader = fallbackShader
            };
            canvas.DrawRect(totalRectPx, fallbackPaint);
        }

        // Layer 6：玻璃表面垂直光照渐变（0% #24FFFFFF -> 25% #0CFFFFFF -> 50% #00FFFFFF -> 100% #10000000）
        using (var highlightShader = SKShader.CreateLinearGradient(
                   new SKPoint(totalRectPx.Left, totalRectPx.Top),
                   new SKPoint(totalRectPx.Left, totalRectPx.Bottom),
                   [options.HighlightStop0, options.HighlightStop25, options.HighlightStop50, options.HighlightStop100],
                   [0.0f, 0.25f, 0.50f, 1.0f],
                   SKShaderTileMode.Clamp))
        using (var highlightPaint = new SKPaint
               {
                   IsAntialias = true,
                   Shader = highlightShader
               })
        {
            canvas.DrawRect(totalRectPx, highlightPaint);
        }

        canvas.Restore();

        // Layer 7：沿完整统一轮廓绘制单条连续 0.75 DIP 渐变边框（无双层描边、无尖角拼接线）
        DrawContinuousGradientBorder(
            canvas, originX, originY, bodyWPx, bodyHPx, arrowWPx, arrowHPx, arrowOffsetPx, totalRectPx, safeDpi, options);

        canvas.Flush();

        var pixels = new byte[info.BytesSize];
        var gcHandle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            if (!surface.ReadPixels(info, gcHandle.AddrOfPinnedObject(), info.RowBytes, 0, 0))
            {
                return null;
            }
        }
        finally
        {
            gcHandle.Free();
        }

        return new RenderedGlassSurface(pixels, outPxW, outPxH, info.RowBytes, safeDpi, shadowPadDip);
    }

    private static void DrawShadow(SKCanvas canvas, SKPath unifiedPath, double dpiScale, DockTooltipOptions options)
    {
        var opacity = Math.Clamp(options.ShadowOpacity, 0.0, 1.0);
        if (opacity <= 0.001 || options.ShadowBlurRadius <= 0.05) return;

        var shadowColor = options.ShadowColor.WithAlpha((byte)Math.Round(opacity * 255.0));
        var sigma = (float)(options.ShadowBlurRadius * 0.5 * dpiScale);
        var dx = (float)(options.ShadowOffsetX * dpiScale);
        var dy = (float)(options.ShadowOffsetY * dpiScale);

        using var shadowFilter = SKImageFilter.CreateDropShadowOnly(dx, dy, sigma, sigma, shadowColor);
        using var shadowPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.Black,
            ImageFilter = shadowFilter
        };
        canvas.DrawPath(unifiedPath, shadowPaint);
    }

    private static void DrawContinuousGradientBorder(
        SKCanvas canvas,
        float originX,
        float originY,
        float bodyWPx,
        float bodyHPx,
        float arrowWPx,
        float arrowHPx,
        float arrowOffsetPx,
        SKRect totalRectPx,
        double dpiScale,
        DockTooltipOptions options)
    {
        if (options.BorderWidth <= 0.01) return;

        var strokePx = (float)(options.BorderWidth * dpiScale);
        using var borderPath = DockTooltipGeometry.BuildUnifiedPath(
            originX, originY, bodyWPx, bodyHPx, arrowWPx, arrowHPx, arrowOffsetPx,
            options.CornerRadiusRatio, insetPx: strokePx * 0.5f);

        using var borderShader = SKShader.CreateLinearGradient(
            new SKPoint(totalRectPx.Left, totalRectPx.Top),
            new SKPoint(totalRectPx.Left, totalRectPx.Bottom),
            [options.BorderTopColor, options.BorderMiddleColor, options.BorderBottomColor],
            [0.0f, options.BorderMiddleOffset, 1.0f],
            SKShaderTileMode.Clamp);

        using var borderPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokePx,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            Shader = borderShader
        };
        canvas.DrawPath(borderPath, borderPaint);
    }
}
