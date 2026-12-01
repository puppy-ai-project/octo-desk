using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OctoDesk.Modules.Controls;

/// <summary>
/// 高性能本地矢量实时趋势折线面积图控件（支持单曲线与双曲线、固定百分比或自适应吞吐量程）。
/// </summary>
public sealed class MetricSparklineChart : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> PrimaryValuesProperty =
        AvaloniaProperty.Register<MetricSparklineChart, IReadOnlyList<double>?>(nameof(PrimaryValues));

    public static readonly StyledProperty<IReadOnlyList<double>?> SecondaryValuesProperty =
        AvaloniaProperty.Register<MetricSparklineChart, IReadOnlyList<double>?>(nameof(SecondaryValues));

    public static readonly StyledProperty<IBrush?> PrimaryBrushProperty =
        AvaloniaProperty.Register<MetricSparklineChart, IBrush?>(nameof(PrimaryBrush));

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<MetricSparklineChart, IBrush?>(nameof(SecondaryBrush));

    public static readonly StyledProperty<IBrush?> GridLineBrushProperty =
        AvaloniaProperty.Register<MetricSparklineChart, IBrush?>(nameof(GridLineBrush));

    public static readonly StyledProperty<double?> FixedMaxValueProperty =
        AvaloniaProperty.Register<MetricSparklineChart, double?>(nameof(FixedMaxValue));

    public static readonly StyledProperty<int> MaxPointsProperty =
        AvaloniaProperty.Register<MetricSparklineChart, int>(nameof(MaxPoints), 60);

    static MetricSparklineChart()
    {
        AffectsRender<MetricSparklineChart>(
            PrimaryValuesProperty,
            SecondaryValuesProperty,
            PrimaryBrushProperty,
            SecondaryBrushProperty,
            GridLineBrushProperty,
            FixedMaxValueProperty,
            MaxPointsProperty);
    }

    public IReadOnlyList<double>? PrimaryValues { get => GetValue(PrimaryValuesProperty); set => SetValue(PrimaryValuesProperty, value); }
    public IReadOnlyList<double>? SecondaryValues { get => GetValue(SecondaryValuesProperty); set => SetValue(SecondaryValuesProperty, value); }
    public IBrush? PrimaryBrush { get => GetValue(PrimaryBrushProperty); set => SetValue(PrimaryBrushProperty, value); }
    public IBrush? SecondaryBrush { get => GetValue(SecondaryBrushProperty); set => SetValue(SecondaryBrushProperty, value); }
    public IBrush? GridLineBrush { get => GetValue(GridLineBrushProperty); set => SetValue(GridLineBrushProperty, value); }
    public double? FixedMaxValue { get => GetValue(FixedMaxValueProperty); set => SetValue(FixedMaxValueProperty, value); }
    public int MaxPoints { get => GetValue(MaxPointsProperty); set => SetValue(MaxPointsProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 4 || h <= 4) return;

        const double padTop = 4;
        const double padBottom = 3;
        var plotH = Math.Max(1, h - padTop - padBottom);

        // 1. 柔和水平参考网格线（25% / 50% / 75%）
        var gridColor = GridLineBrush is ISolidColorBrush gsb
            ? Color.FromArgb(42, gsb.Color.R, gsb.Color.G, gsb.Color.B)
            : Color.FromArgb(36, 128, 140, 160);
        var gridPen = new Pen(new SolidColorBrush(gridColor), 0.75);
        for (var i = 1; i <= 3; i++)
        {
            var y = padTop + plotH * (i / 4.0);
            context.DrawLine(gridPen, new Point(0, y), new Point(w, y));
        }

        // 2. 计算统一量程
        var maxVal = FixedMaxValue ?? 0;
        if (!FixedMaxValue.HasValue)
        {
            if (PrimaryValues is { Count: > 0 })
            {
                for (var i = 0; i < PrimaryValues.Count; i++)
                {
                    if (PrimaryValues[i] > maxVal) maxVal = PrimaryValues[i];
                }
            }

            if (SecondaryValues is { Count: > 0 })
            {
                for (var i = 0; i < SecondaryValues.Count; i++)
                {
                    if (SecondaryValues[i] > maxVal) maxVal = SecondaryValues[i];
                }
            }

            maxVal = maxVal <= 0 ? 1024 : maxVal * 1.18;
        }

        var capacity = Math.Max(2, MaxPoints);

        // 3. 先绘次曲线（例如上传 / 写磁盘），再绘主曲线（例如下载 / 读磁盘 / CPU）
        if (SecondaryValues is { Count: > 0 })
        {
            var secColor = SecondaryBrush is ISolidColorBrush ssb
                ? ssb.Color
                : Color.Parse("#22A06B");
            DrawSeries(context, SecondaryValues, w, padTop, plotH, maxVal, capacity, secColor, fillAlpha: 38);
        }

        if (PrimaryValues is { Count: > 0 })
        {
            var priColor = PrimaryBrush is ISolidColorBrush psb
                ? psb.Color
                : Color.Parse("#3478F6");
            DrawSeries(context, PrimaryValues, w, padTop, plotH, maxVal, capacity, priColor, fillAlpha: 56);
        }
    }

    private static void DrawSeries(
        DrawingContext context,
        IReadOnlyList<double> values,
        double width,
        double padTop,
        double plotH,
        double maxVal,
        int capacity,
        Color strokeColor,
        byte fillAlpha)
    {
        var count = values.Count;
        if (count == 0) return;

        var stepX = width / (capacity - 1);
        var startSlot = Math.Max(0, capacity - count);
        var bottomY = padTop + plotH;

        var points = new Point[count];
        for (var i = 0; i < count; i++)
        {
            var x = (startSlot + i) * stepX;
            var norm = Math.Clamp(values[i] / maxVal, 0.0, 1.0);
            var y = bottomY - norm * plotH;
            points[i] = new Point(x, y);
        }

        if (count == 1)
        {
            context.DrawEllipse(new SolidColorBrush(strokeColor), null, points[0], 2.5, 2.5);
            return;
        }

        // 面积渐变填充
        var areaGeo = new StreamGeometry();
        using (var ctx = areaGeo.Open())
        {
            ctx.BeginFigure(new Point(points[0].X, bottomY), isFilled: true);
            ctx.LineTo(points[0]);
            for (var i = 1; i < count; i++)
            {
                ctx.LineTo(points[i]);
            }

            ctx.LineTo(new Point(points[^1].X, bottomY));
            ctx.EndFigure(isClosed: true);
        }

        var fillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(fillAlpha, strokeColor.R, strokeColor.G, strokeColor.B), 0.0),
                new GradientStop(Color.FromArgb(4, strokeColor.R, strokeColor.G, strokeColor.B), 1.0)
            ]
        };
        context.DrawGeometry(fillBrush, null, areaGeo);

        // 平滑折线
        var lineGeo = new StreamGeometry();
        using (var ctx = lineGeo.Open())
        {
            ctx.BeginFigure(points[0], isFilled: false);
            for (var i = 1; i < count; i++)
            {
                ctx.LineTo(points[i]);
            }

            ctx.EndFigure(isClosed: false);
        }

        var pen = new Pen(new SolidColorBrush(strokeColor), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, pen, lineGeo);

        // 最新数据点高亮点
        var last = points[^1];
        context.DrawEllipse(new SolidColorBrush(strokeColor), null, last, 2.6, 2.6);
    }
}
