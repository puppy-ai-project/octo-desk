using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace OctoDesk.App.Controls.Dock;

/// <summary>
/// Dock 提示框自定义控件（全局共用单一实例）。
/// 负责承载 SkiaSharp 渲染的玻璃背景层（Layer 1–7）与独立清晰文字层（Layer 8），
/// 严格保证 IsHitTestVisible=False、Focusable=False，文字不参与背景模糊且仅在主体高度内垂直居中。
/// </summary>
public sealed class DockTooltipControl : Panel
{
    private readonly TooltipBackdropLayer _backdropLayer;
    private readonly TextBlock _label;
    private readonly Border _labelHost;
    private DockTooltipOptions _options = DockTooltipOptions.Default;

    public DockTooltipControl()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = false;
        Opacity = 0.0;
        IsVisible = false;

        _backdropLayer = new TooltipBackdropLayer
        {
            IsHitTestVisible = false,
            ClipToBounds = false
        };

        _label = new TextBlock
        {
            IsHitTestVisible = false,
            FontSize = _options.FontSize,
            FontWeight = _options.FontWeight,
            Foreground = new SolidColorBrush(_options.TextForeground),
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            LetterSpacing = _options.LetterSpacing
        };

        _labelHost = new Border
        {
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(_options.HorizontalPadding, _options.VerticalPadding),
            Child = _label
        };

        Children.Add(_backdropLayer);
        Children.Add(_labelHost);
    }

    public DockTooltipOptions Options
    {
        get => _options;
        set
        {
            _options = value ?? DockTooltipOptions.Default;
            ApplyTextStyle(_options);
        }
    }

    public double BodyWidth { get; private set; }
    public double BodyHeight { get; private set; }
    public double TotalHeight => BodyHeight + _options.ArrowHeight;

    private void ApplyTextStyle(DockTooltipOptions opt)
    {
        _label.FontSize = opt.FontSize;
        _label.FontWeight = opt.FontWeight;
        _label.Foreground = new SolidColorBrush(opt.TextForeground);
        _label.LetterSpacing = opt.LetterSpacing;
        _labelHost.Padding = new Thickness(opt.HorizontalPadding, opt.VerticalPadding);
    }

    /// <summary>
    /// 设置应用名称并根据实际文字测量结果计算提示框主体尺寸（自动适配中英文/Unicode，短名防变形、长名省略）。
    /// </summary>
    public (double BodyWidth, double BodyHeight, double TotalHeight) SetTextAndMeasure(string text)
    {
        _label.Text = text;
        var opt = _options;

        var maxTextWidth = Math.Max(16.0, opt.BodyMaxWidth - opt.HorizontalPadding * 2.0);
        _label.Measure(new Size(maxTextWidth, double.PositiveInfinity));
        var measured = _label.DesiredSize;

        var bodyHeight = Math.Max(opt.BodyMinHeight, Math.Ceiling(measured.Height + opt.VerticalPadding * 2.0));
        var rawWidth = Math.Ceiling(measured.Width + opt.HorizontalPadding * 2.0);
        var bodyWidth = DockTooltipGeometry.ComputeClampedBodyWidth(rawWidth, bodyHeight, opt);
        var totalHeight = bodyHeight + opt.ArrowHeight;

        BodyWidth = bodyWidth;
        BodyHeight = bodyHeight;
        Width = bodyWidth;
        Height = totalHeight;

        // 文字宿主高度严格等于 BodyHeight，绝不将 ArrowHeight 计入文字垂直居中计算
        _labelHost.Height = bodyHeight;
        _labelHost.Width = bodyWidth;

        return (bodyWidth, bodyHeight, totalHeight);
    }

    /// <summary>
    /// 在 UI 线程更新已渲染好的玻璃材质位图并释放旧资源。
    /// </summary>
    public void UpdateBackdropBitmap(WriteableBitmap bitmap, double shadowPaddingDip)
    {
        _backdropLayer.UpdateBitmap(bitmap, shadowPaddingDip);
    }

    public void ClearBackdropBitmap()
    {
        _backdropLayer.ClearBitmap();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ClearBackdropBitmap();
    }

    private sealed class TooltipBackdropLayer : Control
    {
        private WriteableBitmap? _renderedBitmap;
        private double _shadowPaddingDip;

        public void UpdateBitmap(WriteableBitmap bitmap, double shadowPaddingDip)
        {
            var previous = _renderedBitmap;
            _renderedBitmap = bitmap;
            _shadowPaddingDip = shadowPaddingDip;
            InvalidateVisual();
            previous?.Dispose();
        }

        public void ClearBitmap()
        {
            var previous = _renderedBitmap;
            _renderedBitmap = null;
            InvalidateVisual();
            previous?.Dispose();
        }

        public override void Render(DrawingContext context)
        {
            if (_renderedBitmap is null || Bounds.Width < 1 || Bounds.Height < 1) return;

            var sourceRect = new Rect(0, 0, _renderedBitmap.PixelSize.Width, _renderedBitmap.PixelSize.Height);
            var destRect = new Rect(
                -_shadowPaddingDip,
                -_shadowPaddingDip,
                Bounds.Width + _shadowPaddingDip * 2.0,
                Bounds.Height + _shadowPaddingDip * 2.0);

            context.DrawImage(_renderedBitmap, sourceRect, destRect);
        }
    }
}
