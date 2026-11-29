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

    /// <summary>高斯模糊半径（DIP）。</summary>
    public double BlurSigma { get; init; } = 3.0;

    /// <summary>背景采样饱和度倍率（>1 保留壁纸色彩层次）。</summary>
    public double Saturation { get; init; } = 1.23;

    /// <summary>深色玻璃色调基色（#0C121C）。</summary>
    public SKColor DarkTintColor { get; init; } = new SKColor(0x0C, 0x12, 0x1C);

    /// <summary>浅色玻璃色调基色（#FFFFFF）。</summary>
    public SKColor LightTintColor { get; init; } = new SKColor(0xFF, 0xFF, 0xFF);

    /// <summary>玻璃色调覆盖不透明度（深色模式默认 0.07）。</summary>
    public double TintOpacity { get; init; } = 0.07;

    /// <summary>浅色模式下的色调覆盖不透明度。</summary>
    public double LightTintOpacity { get; init; } = 0.12;

    /// <summary>是否使用深色玻璃色调。</summary>
    public bool IsDarkMode { get; init; } = true;

    /// <summary>Dock 胶囊圆角半径（DIP）。</summary>
    public double CornerRadius { get; init; } = 23.0;

    /// <summary>外框渐变描边宽度（DIP）。</summary>
    public double BorderWidth { get; init; } = 1.0;

    /// <summary>外框渐变描边最高不透明度。</summary>
    public double BorderOpacity { get; init; } = 0.23;

    /// <summary>顶部玻璃高光不透明度。</summary>
    public double HighlightOpacity { get; init; } = 0.19;

    /// <summary>外投影模糊半径（DIP）。</summary>
    public double ShadowBlur { get; init; } = 16.0;

    /// <summary>外投影不透明度。</summary>
    public double ShadowOpacity { get; init; } = 0.18;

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
