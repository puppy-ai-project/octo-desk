using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock 玻璃材质集中参数配置（所有渲染参数统一由此处管理，禁止分散硬编码）。
/// </summary>
public sealed record DockGlassOptions
{
    /// <summary>
    /// 默认参数（对齐用户实测调优值）。
    /// </summary>
    public static DockGlassOptions Default { get; } = new();

    /// <summary>高斯模糊半径（DIP，保留柔滑液态质感与壁纸层次穿透感）。</summary>
    public double BlurSigma { get; init; } = 7.5;

    /// <summary>背景采样饱和度倍率（>1 保留壁纸色彩层次）。</summary>
    public double Saturation { get; init; } = 1.25;

    /// <summary>深色玻璃色调基色（#141A20）。</summary>
    public SKColor DarkTintColor { get; init; } = new SKColor(0x14, 0x1A, 0x20);

    /// <summary>浅色玻璃色调基色（#FFFFFF）。</summary>
    public SKColor LightTintColor { get; init; } = new SKColor(0xFF, 0xFF, 0xFF);

    /// <summary>玻璃色调覆盖不透明度（低透明清透玻璃，默认 0.08）。</summary>
    public double TintOpacity { get; init; } = 0.08;

    /// <summary>浅色模式下的色调覆盖不透明度。</summary>
    public double LightTintOpacity { get; init; } = 0.12;

    /// <summary>背景采样层透明度（< 1.0 使 Dock 后方窗口与壁纸具备真实半透明穿透感）。</summary>
    public double BackdropOpacity { get; init; } = 0.72;

    /// <summary>是否使用深色玻璃色调。</summary>
    public bool IsDarkMode { get; init; } = true;

    /// <summary>Dock 胶囊圆角半径（DIP）。</summary>
    public double CornerRadius { get; init; } = 24.0;

    /// <summary>外框渐变描边宽度（DIP）。</summary>
    public double BorderWidth { get; init; } = 1.0;

    /// <summary>外框镜面渐变描边最高不透明度。</summary>
    public double BorderOpacity { get; init; } = 0.56;

    /// <summary>内弯液态玻璃高光与倒角反光不透明度。</summary>
    public double HighlightOpacity { get; init; } = 0.30;

    /// <summary>外投影模糊半径（DIP）。</summary>
    public double ShadowBlur { get; init; } = 18.0;

    /// <summary>外投影不透明度。</summary>
    public double ShadowOpacity { get; init; } = 0.24;

    /// <summary>外投影垂直偏移（DIP）。</summary>
    public double ShadowOffsetY { get; init; } = 6.0;

    /// <summary>背景模糊采样的缩放系数（0.5 表示半分辨率执行高斯模糊以提升性能）。</summary>
    public double RenderScale { get; init; } = 0.5;

    /// <summary>
    /// 计算有效色调颜色与不透明度。
    /// </summary>
    public (SKColor Color, double Opacity) ResolveEffectiveTint()
    {
        return IsDarkMode
            ? (DarkTintColor, Math.Clamp(TintOpacity, 0.0, 1.0))
            : (LightTintColor, Math.Clamp(LightTintOpacity, 0.0, 1.0));
    }

    /// <summary>
    /// 外投影在四边需要的额外绘制留白（DIP）。
    /// </summary>
    public double ShadowPaddingDip => Math.Ceiling(Math.Max(0, ShadowBlur) * 1.5 + Math.Abs(ShadowOffsetY));
}
