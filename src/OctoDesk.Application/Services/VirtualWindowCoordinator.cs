using OctoDesk.Core.Models;

namespace OctoDesk.Application.Services;

/// <summary>
/// 应用级工作区与窗口布局协调器，保证窗口坐标约束、焦点层级和工作区归属一致。
/// </summary>
public sealed class VirtualWindowCoordinator
{
    public const double MinWindowWidth = 420;
    public const double MinWindowHeight = 300;
    public const double VisibleHandleMargin = 96;
    // 与虚拟窗口外层的透明缩放热区一致，使可见边框能贴齐工作区顶部。
    public const double WindowResizeOutset = 5;

    /// <summary>
    /// 约束虚拟窗口位置，允许窗口左右自由拖出桌面边缘（双侧均至少保留 VisibleHandleMargin 可拖回把手），
    /// 同时防止标题栏超出顶部或底部不可恢复区域。
    /// </summary>
    public static (double Left, double Top) ClampPosition(
        double desiredLeft,
        double desiredTop,
        double viewportWidth,
        double viewportHeight,
        double windowWidth = 0)
    {
        var minLeft = windowWidth > VisibleHandleMargin
            ? -(windowWidth - VisibleHandleMargin)
            : 0;
        var maxLeft = Math.Max(0, viewportWidth - VisibleHandleMargin);
        var maxTop = Math.Max(0, viewportHeight - 48);
        var clampedLeft = Math.Clamp(desiredLeft, minLeft, maxLeft);
        var clampedTop = Math.Clamp(desiredTop, -WindowResizeOutset, maxTop);
        return (clampedLeft, clampedTop);
    }

    /// <summary>
    /// 约束桌面图标位置，确保图标完整停留在虚拟桌面可视范围内，绝不超出四边边界。
    /// </summary>
    public static (double Left, double Top) ClampDesktopIconPosition(
        double desiredLeft,
        double desiredTop,
        double iconWidth,
        double iconHeight,
        double desktopWidth,
        double desktopHeight,
        double edgeMargin = 8)
    {
        var safeMargin = Math.Max(0, edgeMargin);
        var safeIconW = Math.Max(0, iconWidth);
        var safeIconH = Math.Max(0, iconHeight);

        var minLeft = desktopWidth >= safeIconW + safeMargin * 2 ? safeMargin : 0;
        var maxLeft = Math.Max(minLeft, desktopWidth - safeIconW - minLeft);
        var minTop = desktopHeight >= safeIconH + safeMargin * 2 ? safeMargin : 0;
        var maxTop = Math.Max(minTop, desktopHeight - safeIconH - minTop);

        return (
            Math.Clamp(desiredLeft, minLeft, maxLeft),
            Math.Clamp(desiredTop, minTop, maxTop));
    }

    /// <summary>
    /// 按 macOS 原生窗口定位规则计算新打开窗口的初始位置：
    /// 1. 默认居中于虚拟桌面可用区域；
    /// 2. 若同类未关闭且最近活动的窗口位于中心（或处于由中心开始的自动级联阶梯上且中心仍被占用），
    ///    则新窗口相对该最近活动窗口向右、向下偏移 cascadeStep；
    /// 3. 若同类最近活动窗口已被移离中心，则新窗口重新打开在中心；
    /// 4. 若继续向右下偏移将超出桌面范围，则自动回绕至中心。
    /// </summary>
    public static (double Left, double Top) ResolveNewWindowPosition(
        double windowWidth,
        double windowHeight,
        double viewportWidth,
        double viewportHeight,
        (double Left, double Top)? lastActiveSameKind,
        IReadOnlyList<(double Left, double Top)> openSameKindPositions,
        double cascadeStep = 26,
        double dockReserveHeight = 86)
    {
        var safeViewportW = viewportWidth > 100 ? viewportWidth : 1280;
        var safeViewportH = viewportHeight > 100 ? viewportHeight : 760;
        var usableHeight = Math.Max(windowHeight + 16, safeViewportH - dockReserveHeight);

        var centerLeft = Math.Max(12, Math.Round((safeViewportW - windowWidth) * 0.5));
        var centerTop = Math.Max(12, Math.Round((usableHeight - windowHeight) * 0.5));

        if (lastActiveSameKind is null)
        {
            return (centerLeft, centerTop);
        }

        const double tolerance = 14.0;
        var (lastLeft, lastTop) = lastActiveSameKind.Value;

        var isLastAtCenter =
            Math.Abs(lastLeft - centerLeft) <= tolerance &&
            Math.Abs(lastTop - centerTop) <= tolerance;

        var hasAnyAtCenter = openSameKindPositions.Any(p =>
            Math.Abs(p.Left - centerLeft) <= tolerance &&
            Math.Abs(p.Top - centerTop) <= tolerance);

        var dxFromCenter = lastLeft - centerLeft;
        var dyFromCenter = lastTop - centerTop;
        var isLastOnCascadeChain =
            hasAnyAtCenter &&
            dxFromCenter >= -tolerance &&
            dyFromCenter >= -tolerance &&
            Math.Abs(dxFromCenter - dyFromCenter) <= tolerance;

        if (!isLastAtCenter && !isLastOnCascadeChain)
        {
            return (centerLeft, centerTop);
        }

        var nextLeft = Math.Round(lastLeft + cascadeStep);
        var nextTop = Math.Round(lastTop + cascadeStep);

        if (nextLeft + windowWidth > safeViewportW - 12 ||
            nextTop + windowHeight > usableHeight - 8)
        {
            return (centerLeft, centerTop);
        }

        return (nextLeft, nextTop);
    }

    /// <summary>
    /// 将目标窗口置顶聚焦，并自动取消其余窗口的焦点状态。
    /// </summary>
    public static IReadOnlyList<VirtualWindowModel> FocusWindow(
        IReadOnlyList<VirtualWindowModel> windows,
        string windowKey)
    {
        var nextZ = windows.Count == 0 ? 10 : windows.Max(w => w.ZIndex) + 1;
        return windows
            .Select(w => w.WindowKey == windowKey
                ? w with { IsOpen = true, IsMinimized = false, IsFocused = true, ZIndex = nextZ }
                : w with { IsFocused = false })
            .ToArray();
    }
}
