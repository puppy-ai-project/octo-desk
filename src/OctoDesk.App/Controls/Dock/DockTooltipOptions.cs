using Avalonia.Media;
using SkiaSharp;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock 应用名称提示框集中配置（所有材质、尺寸、文字、动画及性能参数均在此统一管理）。
/// </summary>
public sealed record DockTooltipOptions
{
    public static DockTooltipOptions Default { get; } = new();

    public bool Enabled { get; init; } = true;

    // ===== 3.1 背景玻璃材质 =====
    public string MaterialName { get; init; } = "DockTooltipGlass";
    public bool EnableBackdropBlur { get; init; } = true;
    public double BlurSigma { get; init; } = 16.0;
    public double Saturation { get; init; } = 1.0;
    public SKColor TintColor { get; init; } = new SKColor(0x24, 0x24, 0x24);
    public double TintOpacity { get; init; } = 0.78;
    public double RenderScale { get; init; } = 0.5;
    public double BackdropSamplePaddingMultiplier { get; init; } = 3.0;
    public double BackgroundOpacity { get; init; } = 1.0;
    public double NoiseOpacity { get; init; } = 0.0;
    public bool RefractionEnabled { get; init; } = false;

    // ===== 3.2 背景光照渐变（从上到下）=====
    public SKColor HighlightStop0 { get; init; } = new SKColor(0xFF, 0xFF, 0xFF, 0x24); // #24FFFFFF
    public SKColor HighlightStop25 { get; init; } = new SKColor(0xFF, 0xFF, 0xFF, 0x0C); // #0CFFFFFF
    public SKColor HighlightStop50 { get; init; } = new SKColor(0xFF, 0xFF, 0xFF, 0x00); // #00FFFFFF
    public SKColor HighlightStop100 { get; init; } = new SKColor(0x00, 0x00, 0x00, 0x10); // #10000000

    // ===== 3.3 无法采样背景时的降级渐变 =====
    public SKColor FallbackStop0 { get; init; } = new SKColor(0x36, 0x36, 0x36, 0xE0); // #E0363636
    public SKColor FallbackStop45 { get; init; } = new SKColor(0x29, 0x29, 0x29, 0xDE); // #DE292929
    public SKColor FallbackStop100 { get; init; } = new SKColor(0x24, 0x24, 0x24, 0xDE); // #DE242424

    // ===== 3.4 边框及边缘高光 =====
    public double BorderWidth { get; init; } = 0.75;
    public SKColor BorderTopColor { get; init; } = new SKColor(0xFF, 0xFF, 0xFF, 0x38); // #38FFFFFF
    public SKColor BorderMiddleColor { get; init; } = new SKColor(0xFF, 0xFF, 0xFF, 0x12); // #12FFFFFF
    public SKColor BorderBottomColor { get; init; } = new SKColor(0xFF, 0xFF, 0xFF, 0x28); // #28FFFFFF
    public float BorderMiddleOffset { get; init; } = 0.5f;

    // ===== 3.5 轮廓阴影 =====
    public SKColor ShadowColor { get; init; } = new SKColor(0x00, 0x00, 0x00);
    public double ShadowOpacity { get; init; } = 0.22;
    public double ShadowBlurRadius { get; init; } = 8.0;
    public double ShadowOffsetX { get; init; } = 0.0;
    public double ShadowOffsetY { get; init; } = 2.0;

    // ===== 4. 尺寸与布局 =====
    public double BodyMinHeight { get; init; } = 26.0;
    public double BodyMinWidth { get; init; } = 48.0;
    public double BodyMaxWidth { get; init; } = 320.0;
    public double HorizontalPadding { get; init; } = 13.0;
    public double VerticalPadding { get; init; } = 5.0;
    public double CornerRadiusRatio { get; init; } = 0.5;
    public double ArrowWidth { get; init; } = 18.0;
    public double ArrowHeight { get; init; } = 7.0;
    public double ArrowTipRadius { get; init; } = 2.0;
    public double IconGap { get; init; } = 6.0;
    public double DesktopEdgeMargin { get; init; } = 8.0;

    // ===== 5. 文字样式 =====
    public double FontSize { get; init; } = 14.0;
    public FontWeight FontWeight { get; init; } = FontWeight.Normal;
    public Color TextForeground { get; init; } = Color.FromArgb(0xFF, 0xF5, 0xF5, 0xF5);
    public double LetterSpacing { get; init; } = 0.0;

    // ===== 9. 动画参数 =====
    public int InitialShowDelayMs { get; init; } = 200;
    public int SwitchItemDelayMs { get; init; } = 0;
    public int FadeInDurationMs { get; init; } = 100;
    public int FadeOutDurationMs { get; init; } = 80;

    // ===== 13. 性能参数 =====
    public int MaxBackdropRefreshRate { get; init; } = 30;

    /// <summary>外阴影所需的四边留白（DIP）。</summary>
    public double ShadowPaddingDip => Math.Ceiling(
        Math.Max(0, ShadowBlurRadius) * 1.6 + Math.Max(Math.Abs(ShadowOffsetX), Math.Abs(ShadowOffsetY)) + 2.0);
}
