namespace OctoDesk.Desktop.Animation;

/// <summary>
/// 统一动效时长 Token（严格对齐技术方案 v2.1 第 16 节与 UI 方案第 17 节）。
/// </summary>
public static class MotionTokens
{
    public static readonly TimeSpan Hover = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan Menu = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan WindowOpen = TimeSpan.FromMilliseconds(220);
    public static readonly TimeSpan WindowClose = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan MinimizeToDock = TimeSpan.FromMilliseconds(280);
    public static readonly TimeSpan TabSwitch = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan Modal = TimeSpan.FromMilliseconds(200);
}
