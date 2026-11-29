using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock Tooltip 统一轮廓几何构建器：
/// 使用单一连续 SKPath 绘制胶囊形圆角主体与平滑三次贝塞尔底部尖角，
/// 供阴影、背景模糊裁剪、色调层、光照渐变层与连续边框层共用，彻底消除拼接缝与重叠色差。
/// </summary>
public static class DockTooltipGeometry
{
    /// <summary>
    /// 计算满足圆角与尖角最小空间要求的有效主体宽度，避免短名称导致尖角变形或 Geometry 异常。
    /// </summary>
    public static double ComputeClampedBodyWidth(double desiredWidthDip, double bodyHeightDip, DockTooltipOptions options)
    {
        var cornerRadius = Math.Max(1.0, bodyHeightDip * options.CornerRadiusRatio);
        var minSafeWidth = Math.Max(options.BodyMinWidth, cornerRadius * 2.0 + options.ArrowWidth + 4.0);
        return Math.Clamp(desiredWidthDip, minSafeWidth, Math.Max(minSafeWidth, options.BodyMaxWidth));
    }

    /// <summary>
    /// 将尖角相对主体中心的偏移量限制在安全直边范围内，确保尖角永不侵入左右半圆角区域。
    /// </summary>
    public static double ClampArrowOffset(double requestedOffsetDip, double bodyWidthDip, double bodyHeightDip, DockTooltipOptions options)
    {
        var cornerRadius = Math.Min(bodyHeightDip * options.CornerRadiusRatio, bodyWidthDip * 0.5);
        var halfArrow = options.ArrowWidth * 0.5;
        var minCenterX = cornerRadius + halfArrow + 1.0;
        var maxCenterX = bodyWidthDip - cornerRadius - halfArrow - 1.0;

        if (minCenterX >= maxCenterX)
        {
            return 0.0;
        }

        var rawCenterX = bodyWidthDip * 0.5 + requestedOffsetDip;
        var clampedCenterX = Math.Clamp(rawCenterX, minCenterX, maxCenterX);
        return clampedCenterX - bodyWidthDip * 0.5;
    }

    /// <summary>
    /// 构建像素坐标系下的单一连续提示框轮廓路径（胶囊主体 + 平滑贝塞尔底部尖角）。
    /// </summary>
    public static SKPath BuildUnifiedPath(
        float originX,
        float originY,
        float bodyWidthPx,
        float bodyHeightPx,
        float arrowWidthPx,
        float arrowHeightPx,
        float arrowOffsetPx,
        double cornerRadiusRatio,
        float insetPx = 0f)
    {
        var left = originX + insetPx;
        var top = originY + insetPx;
        var right = originX + bodyWidthPx - insetPx;
        var bottom = originY + bodyHeightPx - insetPx;

        var effW = Math.Max(2f, right - left);
        var effH = Math.Max(2f, bottom - top);
        var r = Math.Min((float)(effH * cornerRadiusRatio), effW * 0.5f);
        var halfArrow = arrowWidthPx * 0.5f;

        var minCx = left + r + halfArrow + 0.5f;
        var maxCx = right - r - halfArrow - 0.5f;
        var cx = minCx <= maxCx
            ? Math.Clamp(originX + bodyWidthPx * 0.5f + arrowOffsetPx, minCx, maxCx)
            : originX + bodyWidthPx * 0.5f;

        var tipY = bottom + Math.Max(0f, arrowHeightPx - insetPx * 0.5f);
        // 与规范完全一致的平滑贝塞尔控制点比例：5/9 与 3/9
        var cp1Dx = halfArrow * (5f / 9f);
        var cp2Dx = halfArrow * (3f / 9f);

        var path = new SKPath();
        // 1. 顶部直边
        path.MoveTo(left + r, top);
        path.LineTo(right - r, top);

        // 2. 右上圆角
        path.ArcTo(SKRect.Create(right - 2f * r, top, 2f * r, 2f * r), -90f, 90f, false);

        // 3. 右侧直边 + 右下圆角
        if (effH > 2f * r + 0.1f)
        {
            path.LineTo(right, bottom - r);
        }
        path.ArcTo(SKRect.Create(right - 2f * r, bottom - 2f * r, 2f * r, 2f * r), 0f, 90f, false);

        // 4. 底部右侧直边 -> 平滑三次贝塞尔曲线尖角（右半段 + 左半段）
        if (arrowHeightPx > 0.5f && halfArrow > 0.5f && cx + halfArrow <= right - r + 0.25f && cx - halfArrow >= left + r - 0.25f)
        {
            path.LineTo(cx + halfArrow, bottom);
            path.CubicTo(
                cx + cp1Dx, bottom,
                cx + cp2Dx, tipY,
                cx, tipY);
            path.CubicTo(
                cx - cp2Dx, tipY,
                cx - cp1Dx, bottom,
                cx - halfArrow, bottom);
        }

        // 5. 底部左侧直边 + 左下圆角
        path.LineTo(left + r, bottom);
        path.ArcTo(SKRect.Create(left, bottom - 2f * r, 2f * r, 2f * r), 90f, 90f, false);

        // 6. 左侧直边 + 左上圆角并闭合
        if (effH > 2f * r + 0.1f)
        {
            path.LineTo(left, top + r);
        }
        path.ArcTo(SKRect.Create(left, top, 2f * r, 2f * r), 180f, 90f, false);
        path.Close();

        return path;
    }
}
