using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// 纯 SkiaSharp 跨平台 Dock 玻璃材质渲染器。
/// 负责：壁纸坐标精确采样（含 UniformToFill 缩放/裁剪与 DPI）、边缘防黑边扩展模糊、
/// 饱和度增强、低透明色调、顶部玻璃高光、渐变边框与柔和阴影，直接写入 WriteableBitmap（零 PNG 编解码）。
/// </summary>
public static class DockGlassRenderer
{
    /// <summary>
    /// 计算壁纸在 UniformToFill 模式下的实际缩放与偏移参数。
    /// </summary>
    public static (double Scale, double OffsetX, double OffsetY) ComputeUniformToFillTransform(
        double imageWidth,
        double imageHeight,
        double hostWidth,
        double hostHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || hostWidth <= 0 || hostHeight <= 0)
        {
            return (1.0, 0.0, 0.0);
        }

        var scale = Math.Max(hostWidth / imageWidth, hostHeight / imageHeight);
        var renderedW = imageWidth * scale;
        var renderedH = imageHeight * scale;
        var offsetX = (hostWidth - renderedW) * 0.5;
        var offsetY = (hostHeight - renderedH) * 0.5;
        return (scale, offsetX, offsetY);
    }

    /// <summary>
    /// 将 Dock 在桌面宿主中的 DIP 矩形映射为壁纸源图中的像素矩形（可超出边界，由 Clamp 采样无缝延展）。
    /// </summary>
    public static SKRect MapHostRectToImageRect(
        Rect hostDipRect,
        double imageWidth,
        double imageHeight,
        double hostWidth,
        double hostHeight)
    {
        var (scale, offsetX, offsetY) = ComputeUniformToFillTransform(imageWidth, imageHeight, hostWidth, hostHeight);
        var left = (float)((hostDipRect.X - offsetX) / scale);
        var top = (float)((hostDipRect.Y - offsetY) / scale);
        var width = (float)(hostDipRect.Width / scale);
        var height = (float)(hostDipRect.Height / scale);
        return SKRect.Create(left, top, width, height);
    }

    /// <summary>
    /// 在后台线程使用 SkiaSharp 渲染完整的 Dock 玻璃材质（含外阴影留白），返回原始 BGRA8888 像素缓冲区。
    /// </summary>
    public static RenderedGlassSurface? RenderToPixels(
        SKImage? wallpaperImage,
        SKColor fallbackDesktopColor,
        Size hostSizeDip,
        Rect dockRectInHostDip,
        double dpiScale,
        DockGlassOptions options)
    {
        if (dockRectInHostDip.Width < 4 || dockRectInHostDip.Height < 4)
        {
            return null;
        }

        var safeDpi = Math.Clamp(dpiScale, 1.0, 4.0);
        var shadowPadDip = options.ShadowPaddingDip;
        var totalDipW = dockRectInHostDip.Width + shadowPadDip * 2.0;
        var totalDipH = dockRectInHostDip.Height + shadowPadDip * 2.0;

        var outPxW = Math.Max(1, (int)Math.Ceiling(totalDipW * safeDpi));
        var outPxH = Math.Max(1, (int)Math.Ceiling(totalDipH * safeDpi));

        var info = new SKImageInfo(outPxW, outPxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null) return null;

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var dockPxRect = SKRect.Create(
            (float)(shadowPadDip * safeDpi),
            (float)(shadowPadDip * safeDpi),
            (float)(dockRectInHostDip.Width * safeDpi),
            (float)(dockRectInHostDip.Height * safeDpi));
        var radiusPx = (float)(Math.Min(options.CornerRadius, Math.Min(dockRectInHostDip.Width, dockRectInHostDip.Height) * 0.5) * safeDpi);
        using var dockRRect = new SKRoundRect(dockPxRect, radiusPx, radiusPx);

        // 1. 外层柔和阴影（位于玻璃胶囊外部，不污染内部透光）
        DrawDropShadow(canvas, dockRRect, safeDpi, options);

        // 2. 裁剪至胶囊内部，绘制真实壁纸采样 + 高斯模糊 + 饱和度增强 + 色调 + 高光
        canvas.Save();
        canvas.ClipRoundRect(dockRRect, SKClipOperation.Intersect, antialias: true);

        using (var blurredBackdrop = RenderBlurredBackdropImage(
            wallpaperImage,
            fallbackDesktopColor,
            hostSizeDip,
            dockRectInHostDip,
            safeDpi,
            options.BlurSigma,
            options.Saturation,
            options.RenderScale,
            3.0))
        {
            if (blurredBackdrop is not null)
            {
                var backdropAlpha = (byte)Math.Round(Math.Clamp(options.BackdropOpacity, 0.1, 1.0) * 255);
                using var blitPaint = new SKPaint
                {
                    IsAntialias = true,
                    FilterQuality = SKFilterQuality.High,
                    Color = new SKColor(255, 255, 255, backdropAlpha)
                };
                canvas.DrawImage(blurredBackdrop, dockPxRect, blitPaint);
            }
        }

        // 3. 液态玻璃半透明色调与立体景深梯度
        DrawTintOverlay(canvas, dockPxRect, options);

        // 4. Liquid Glass 内弯折射高光、顶部玻璃厚度暗影与底部柔光反射
        DrawGlassHighlights(canvas, dockPxRect, radiusPx, safeDpi, options);

        canvas.Restore();

        // 5. 外围极细暗色轮廓 + 内侧镜面渐变玻璃边框
        DrawGradientBorder(canvas, dockPxRect, radiusPx, safeDpi, options);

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

    /// <summary>
    /// 将渲染好的 BGRA8888 像素缓冲区零拷贝写入 Avalonia WriteableBitmap（无 PNG 编解码）。
    /// 须在 UI 线程或无并发访问时调用。
    /// </summary>
    public static WriteableBitmap CreateWriteableBitmap(RenderedGlassSurface rendered)
    {
        // 统一使用 96 DPI，绘制时显式传入完整 PixelSize sourceRect -> DIP destRect，
        // 避免 Avalonia 高 DPI 下 DrawImage(IImage, Rect) 仅截取左上 1/4 区域导致错位与裁切
        var wb = new WriteableBitmap(
            new PixelSize(rendered.PixelWidth, rendered.PixelHeight),
            new Vector(96.0, 96.0),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using var fb = wb.Lock();
        var copyBytesPerRow = Math.Min(rendered.RowBytes, fb.RowBytes);
        for (var y = 0; y < rendered.PixelHeight; y++)
        {
            Marshal.Copy(
                rendered.Pixels,
                y * rendered.RowBytes,
                IntPtr.Add(fb.Address, y * fb.RowBytes),
                copyBytesPerRow);
        }

        return wb;
    }

    /// <summary>
    /// 按 RenderScale 在扩展采样的离屏画布中执行防黑边高斯模糊与饱和度增强，返回与目标区域精确对齐的 SKImage。
    /// 供 Dock 本体与 DockTooltip 共用，避免重复建设背景采样引擎。
    /// </summary>
    internal static SKImage? RenderBlurredBackdropImage(
        SKImage? wallpaperImage,
        SKColor fallbackDesktopColor,
        Size hostSizeDip,
        Rect targetRectInHostDip,
        double dpiScale,
        double blurSigmaDip,
        double saturation,
        double renderScale,
        double samplePaddingMultiplier = 3.0)
    {
        var blurScale = Math.Clamp(dpiScale * Math.Clamp(renderScale, 0.25, 1.0), 0.5, 2.0);
        var sigmaDip = Math.Max(0.0, blurSigmaDip);
        // 扩展采样区域（>= 3 * sigma），配合 Clamp 平铺杜绝模糊边缘黑边
        var padDip = Math.Ceiling(sigmaDip * Math.Max(1.0, samplePaddingMultiplier)) + 4.0;

        var expandedDipW = targetRectInHostDip.Width + padDip * 2.0;
        var expandedDipH = targetRectInHostDip.Height + padDip * 2.0;
        var expandedPxW = Math.Max(2, (int)Math.Ceiling(expandedDipW * blurScale));
        var expandedPxH = Math.Max(2, (int)Math.Ceiling(expandedDipH * blurScale));

        var blurInfo = new SKImageInfo(expandedPxW, expandedPxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var sampleSurface = SKSurface.Create(blurInfo);
        if (sampleSurface is null) return null;

        var sampleCanvas = sampleSurface.Canvas;
        sampleCanvas.Clear(fallbackDesktopColor);

        if (wallpaperImage is not null && hostSizeDip.Width > 0 && hostSizeDip.Height > 0)
        {
            var (scale, offsetX, offsetY) = ComputeUniformToFillTransform(
                wallpaperImage.Width,
                wallpaperImage.Height,
                hostSizeDip.Width,
                hostSizeDip.Height);

            // 将壁纸像素坐标系映射到扩展采样画布像素坐标系：
            // hostDip = imgPx * scale + offset
            // samplePx = (hostDip - (targetRect.Origin - padDip)) * blurScale
            var totalScale = (float)(scale * blurScale);
            var tx = (float)((offsetX - (targetRectInHostDip.X - padDip)) * blurScale);
            var ty = (float)((offsetY - (targetRectInHostDip.Y - padDip)) * blurScale);
            var shaderMatrix = SKMatrix.CreateScaleTranslation(totalScale, totalScale, tx, ty);

            using var shader = SKShader.CreateImage(
                wallpaperImage,
                SKShaderTileMode.Clamp,
                SKShaderTileMode.Clamp,
                shaderMatrix);
            using var samplePaint = new SKPaint
            {
                Shader = shader,
                IsAntialias = true,
                FilterQuality = SKFilterQuality.Medium
            };
            sampleCanvas.DrawRect(0, 0, expandedPxW, expandedPxH, samplePaint);
        }

        sampleCanvas.Flush();
        using var sampledSnapshot = sampleSurface.Snapshot();

        // 在最终模糊输出画布上执行高斯模糊 + 饱和度增强，并精准裁剪回目标内部区域
        var cropPxW = Math.Max(1, (int)Math.Ceiling(targetRectInHostDip.Width * blurScale));
        var cropPxH = Math.Max(1, (int)Math.Ceiling(targetRectInHostDip.Height * blurScale));
        var outInfo = new SKImageInfo(cropPxW, cropPxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var filteredSurface = SKSurface.Create(outInfo);
        if (filteredSurface is null) return null;

        var filteredCanvas = filteredSurface.Canvas;
        filteredCanvas.Clear(SKColors.Transparent);

        var sigmaPx = (float)(sigmaDip * blurScale);
        using var blurFilter = sigmaPx > 0.05f
            ? SKImageFilter.CreateBlur(sigmaPx, sigmaPx, SKShaderTileMode.Clamp)
            : null;
        using var saturationFilter = CreateSaturationColorFilter(saturation);
        using var filterPaint = new SKPaint
        {
            IsAntialias = true,
            FilterQuality = SKFilterQuality.High,
            ImageFilter = blurFilter,
            ColorFilter = saturationFilter
        };

        var padPx = (float)(padDip * blurScale);
        filteredCanvas.DrawImage(sampledSnapshot, -padPx, -padPx, filterPaint);
        filteredCanvas.Flush();
        return filteredSurface.Snapshot();
    }

    private static SKColorFilter? CreateSaturationColorFilter(double saturation)
    {
        var s = (float)Math.Clamp(saturation, 0.0, 2.5);
        if (Math.Abs(s - 1.0f) < 0.001f) return null;

        var inv = 1.0f - s;
        var r = 0.2126f * inv;
        var g = 0.7152f * inv;
        var b = 0.0722f * inv;

        float[] matrix =
        [
            r + s, g,     b,     0f, 0f,
            r,     g + s, b,     0f, 0f,
            r,     g,     b + s, 0f, 0f,
            0f,    0f,    0f,    1f, 0f
        ];

        return SKColorFilter.CreateColorMatrix(matrix);
    }

    private static void DrawDropShadow(SKCanvas canvas, SKRoundRect dockRRect, double dpiScale, DockGlassOptions options)
    {
        var opacity = Math.Clamp(options.ShadowOpacity, 0.0, 1.0);
        if (opacity <= 0.001 || options.ShadowBlur <= 0.05) return;

        var shadowColor = new SKColor(0, 0, 0, (byte)Math.Round(opacity * 255));
        var sigma = (float)(options.ShadowBlur * 0.5 * dpiScale);
        var dy = (float)(options.ShadowOffsetY * dpiScale);

        using var shadowFilter = SKImageFilter.CreateDropShadowOnly(0, dy, sigma, sigma, shadowColor);
        using var shadowPaint = new SKPaint
        {
            IsAntialias = true,
            Color = SKColors.Black,
            ImageFilter = shadowFilter
        };
        canvas.DrawRoundRect(dockRRect, shadowPaint);
    }

    private static void DrawTintOverlay(SKCanvas canvas, SKRect dockRect, DockGlassOptions options)
    {
        var (tintColor, opacity) = options.ResolveEffectiveTint();
        if (opacity <= 0.001) return;

        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = tintColor.WithAlpha((byte)Math.Round(opacity * 255))
        };
        canvas.DrawRect(dockRect, paint);
    }

    private static void DrawGlassHighlights(
        SKCanvas canvas,
        SKRect dockRect,
        float radiusPx,
        double dpiScale,
        DockGlassOptions options)
    {
        var highlightOpacity = Math.Clamp(options.HighlightOpacity, 0.0, 1.0);
        if (highlightOpacity <= 0.001) return;

        // 4.1 玻璃体纵深折射渐变：顶部高光下方极轻暗带（保留通透感），底部微亮承托图标与指示点
        var topDepthAlpha = (byte)Math.Round(highlightOpacity * 0.24 * 255);
        var midClearAlpha = (byte)Math.Round(highlightOpacity * 0.03 * 255);
        var bottomBounceAlpha = (byte)Math.Round(highlightOpacity * 0.30 * 255);

        using (var bodyShader = SKShader.CreateLinearGradient(
            new SKPoint(dockRect.Left, dockRect.Top),
            new SKPoint(dockRect.Left, dockRect.Bottom),
            [
                new SKColor(0, 0, 0, topDepthAlpha),
                new SKColor(0, 0, 0, midClearAlpha),
                new SKColor(255, 255, 255, 0),
                new SKColor(255, 255, 255, bottomBounceAlpha)
            ],
            [0.0f, 0.22f, 0.65f, 1.0f],
            SKShaderTileMode.Clamp))
        using (var bodyPaint = new SKPaint { IsAntialias = true, Shader = bodyShader })
        {
            canvas.DrawRect(dockRect, bodyPaint);
        }

        // 4.2 Liquid Glass 柔焦内发光倒角（Inner Specular Rim）：贴合胶囊内壁的晶莹折射亮带
        var rimWidthPx = (float)(2.4 * dpiScale);
        var rimBlurPx = (float)(1.8 * dpiScale);
        var rimInset = rimWidthPx * 0.45f;
        var rimRect = new SKRect(
            dockRect.Left + rimInset,
            dockRect.Top + rimInset,
            dockRect.Right - rimInset,
            dockRect.Bottom - rimInset);
        var rimRadius = Math.Max(0, radiusPx - rimInset);

        var rimTopAlpha = (byte)Math.Round(Math.Min(1.0, highlightOpacity * 1.95) * 255);
        var rimMidAlpha = (byte)Math.Round(highlightOpacity * 0.32 * 255);
        var rimBottomAlpha = (byte)Math.Round(Math.Min(1.0, highlightOpacity * 1.15) * 255);

        using var rimShader = SKShader.CreateLinearGradient(
            new SKPoint(rimRect.Left, rimRect.Top),
            new SKPoint(rimRect.Left, rimRect.Bottom),
            [
                new SKColor(255, 255, 255, rimTopAlpha),
                new SKColor(255, 255, 255, rimMidAlpha),
                new SKColor(255, 255, 255, rimBottomAlpha)
            ],
            [0.0f, 0.46f, 1.0f],
            SKShaderTileMode.Clamp);
        using var rimBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, rimBlurPx);
        using var rimPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = rimWidthPx,
            Shader = rimShader,
            MaskFilter = rimBlur
        };
        using var rimRRect = new SKRoundRect(rimRect, rimRadius, rimRadius);
        canvas.DrawRoundRect(rimRRect, rimPaint);
    }

    private static void DrawGradientBorder(
        SKCanvas canvas,
        SKRect dockRect,
        float radiusPx,
        double dpiScale,
        DockGlassOptions options)
    {
        var borderOpacity = Math.Clamp(options.BorderOpacity, 0.0, 1.0);
        if (borderOpacity <= 0.001 || options.BorderWidth <= 0.05) return;

        // 5.1 外围极细暗色轮廓线，保证在浅色壁纸上依然轮廓分明
        var outerHairlinePx = (float)(0.75 * dpiScale);
        var outerHalf = outerHairlinePx * 0.5f;
        var outerRect = new SKRect(
            dockRect.Left - outerHalf,
            dockRect.Top - outerHalf,
            dockRect.Right + outerHalf,
            dockRect.Bottom + outerHalf);
        using (var outerPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = outerHairlinePx,
            Color = new SKColor(0, 0, 0, 56)
        })
        using (var outerRRect = new SKRoundRect(outerRect, radiusPx + outerHalf, radiusPx + outerHalf))
        {
            canvas.DrawRoundRect(outerRRect, outerPaint);
        }

        // 5.2 内侧镜面渐变玻璃亮边（顶部最亮、中段柔和、底部微亮）
        var strokePx = (float)(options.BorderWidth * dpiScale);
        var inset = strokePx * 0.5f;
        var strokeRect = new SKRect(
            dockRect.Left + inset,
            dockRect.Top + inset,
            dockRect.Right - inset,
            dockRect.Bottom - inset);
        var strokeRadius = Math.Max(0, radiusPx - inset);

        var topAlpha = (byte)Math.Round(borderOpacity * 255);
        var midAlpha = (byte)Math.Round(borderOpacity * 0.34 * 255);
        var bottomAlpha = (byte)Math.Round(borderOpacity * 0.68 * 255);

        using var borderShader = SKShader.CreateLinearGradient(
            new SKPoint(strokeRect.Left, strokeRect.Top),
            new SKPoint(strokeRect.Left, strokeRect.Bottom),
            [
                new SKColor(255, 255, 255, topAlpha),
                new SKColor(255, 255, 255, midAlpha),
                new SKColor(255, 255, 255, bottomAlpha)
            ],
            [0.0f, 0.48f, 1.0f],
            SKShaderTileMode.Clamp);

        using var borderPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokePx,
            Shader = borderShader
        };

        using var borderRRect = new SKRoundRect(strokeRect, strokeRadius, strokeRadius);
        canvas.DrawRoundRect(borderRRect, borderPaint);
    }
}

/// <summary>
/// 后台线程渲染完成的原始像素结果。
/// </summary>
public sealed record RenderedGlassSurface(
    byte[] Pixels,
    int PixelWidth,
    int PixelHeight,
    int RowBytes,
    double DpiScale,
    double ShadowPaddingDip);
