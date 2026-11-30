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
        var clampedTop = Math.Clamp(desiredTop, 0, maxTop);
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
