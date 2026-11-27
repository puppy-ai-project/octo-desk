namespace OctoDesk.Core.Models;

/// <summary>
/// 文件管理器多选、Shift 连续选中及拖动框选的纯逻辑计算辅助类（macOS / Windows 双平台共用）。
/// </summary>
public static class FileSelectionHelper
{
    /// <summary>
    /// 计算 Command (macOS) / Ctrl (Windows) 点击后的新选区。
    /// </summary>
    public static IReadOnlyList<int> ToggleIndex(IReadOnlyCollection<int> currentIndices, int targetIndex)
    {
        if (targetIndex < 0) return currentIndices.OrderBy(i => i).ToArray();

        var set = new HashSet<int>(currentIndices);
        if (!set.Add(targetIndex))
        {
            set.Remove(targetIndex);
        }

        return set.OrderBy(i => i).ToArray();
    }

    /// <summary>
    /// 计算 Shift 连续选中后的新选区。
    /// </summary>
    public static IReadOnlyList<int> SelectRange(
        IReadOnlyCollection<int> currentIndices,
        int anchorIndex,
        int targetIndex,
        int itemCount,
        bool additive)
    {
        if (itemCount <= 0 || targetIndex < 0 || targetIndex >= itemCount)
        {
            return currentIndices.OrderBy(i => i).ToArray();
        }

        var safeAnchor = anchorIndex >= 0 && anchorIndex < itemCount ? anchorIndex : targetIndex;
        var start = Math.Min(safeAnchor, targetIndex);
        var end = Math.Max(safeAnchor, targetIndex);

        var set = additive ? new HashSet<int>(currentIndices) : new HashSet<int>();
        for (var i = start; i <= end; i++)
        {
            set.Add(i);
        }

        return set.OrderBy(i => i).ToArray();
    }

    /// <summary>
    /// 根据框选命中索引与按下修饰键计算最新选区。
    /// </summary>
    public static IReadOnlyList<int> ApplyMarqueeSelection(
        IReadOnlyCollection<int> baseSelection,
        IReadOnlyCollection<int> hitIndices,
        bool isToggleModifier,
        bool isAdditiveModifier)
    {
        if (isToggleModifier)
        {
            var set = new HashSet<int>(baseSelection);
            foreach (var index in hitIndices)
            {
                if (!set.Add(index))
                {
                    set.Remove(index);
                }
            }

            return set.OrderBy(i => i).ToArray();
        }

        if (isAdditiveModifier)
        {
            var set = new HashSet<int>(baseSelection);
            foreach (var index in hitIndices)
            {
                set.Add(index);
            }

            return set.OrderBy(i => i).ToArray();
        }

        return hitIndices.Distinct().OrderBy(i => i).ToArray();
    }
}
