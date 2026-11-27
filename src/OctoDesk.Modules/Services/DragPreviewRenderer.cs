using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Services;

/// <summary>
/// 双平台共享的拖拽预览胶囊渲染器：从统一矢量图标库（OctoDeskIcons.axaml）读取文件/目录图标，
/// 渲染高清半透明预览图，供 macOS NSImage 与 Windows IDragSourceHelper 共用。
/// </summary>
internal static class DragPreviewRenderer
{
    public sealed record RenderedPreview(
        byte[] PngBytes,
        byte[] Bgra32Pixels,
        int PixelWidth,
        int PixelHeight,
        double LogicalWidth,
        double LogicalHeight);

    public static RenderedPreview Render(RemoteFileEntry entry, double scale = 2.0)
    {
        var displayName = entry.Name.Length > 28 ? entry.Name[..25] + "…" : entry.Name;
        var logicalWidth = Math.Clamp(64 + (displayName.Length * 7.8), 118, 280);
        const double logicalHeight = 36.0;

        Geometry? iconGeometry = null;
        IBrush? iconBrush = null;
        IBrush? accentBrush = null;
        if (Avalonia.Application.Current is { } app)
        {
            if (app.TryFindResource(entry.IconResourceKey, app.ActualThemeVariant, out var res) && res is Geometry geom)
            {
                iconGeometry = geom;
            }

            if (app.TryFindResource(entry.IconBrushKey, app.ActualThemeVariant, out var brushRes) && brushRes is IBrush b)
            {
                iconBrush = b;
            }

            if (app.TryFindResource("AccentBrush", app.ActualThemeVariant, out var accentRes) && accentRes is IBrush ab)
            {
                accentBrush = ab;
            }
        }

        var pathControl = new Avalonia.Controls.Shapes.Path
        {
            Data = iconGeometry,
            Fill = entry.IsDirectory ? (iconBrush ?? new SolidColorBrush(Color.Parse("#3B9BFF"))) : null,
            Stroke = entry.IsDirectory ? null : (iconBrush ?? accentBrush ?? new SolidColorBrush(Color.Parse("#3478F6"))),
            StrokeThickness = 1.9,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };

        var badge = new Border
        {
            Width = logicalWidth,
            Height = logicalHeight,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse("#EBFFFFFF")),
            BorderBrush = accentBrush ?? new SolidColorBrush(Color.Parse("#3478F6")),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(10, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Viewbox
                    {
                        Width = 18,
                        Height = 18,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = pathControl
                    },
                    new TextBlock
                    {
                        Text = displayName,
                        FontSize = 12.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = new SolidColorBrush(Color.Parse("#111827")),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            }
        };

        badge.Measure(new Size(logicalWidth, logicalHeight));
        badge.Arrange(new Rect(0, 0, logicalWidth, logicalHeight));

        var pixelWidth = Math.Max(1, (int)Math.Ceiling(logicalWidth * scale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(logicalHeight * scale));

        using var bitmap = new RenderTargetBitmap(
            new PixelSize(pixelWidth, pixelHeight),
            new Vector(96 * scale, 96 * scale));
        bitmap.Render(badge);

        using var pngStream = new MemoryStream();
        bitmap.Save(pngStream);
        var pngBytes = pngStream.ToArray();

        // 同时导出 BGRA32 原始像素供 Windows GDI CreateDIBSection 使用
        var bgraPixels = ExtractBgra32Pixels(pngBytes, pixelWidth, pixelHeight);

        return new RenderedPreview(pngBytes, bgraPixels, pixelWidth, pixelHeight, logicalWidth, logicalHeight);
    }

    private static byte[] ExtractBgra32Pixels(byte[] pngBytes, int expectedWidth, int expectedHeight)
    {
        using var ms = new MemoryStream(pngBytes);
        using var wb = WriteableBitmap.Decode(ms);
        using var fb = wb.Lock();

        var byteCount = fb.RowBytes * fb.Size.Height;
        var buffer = new byte[byteCount];
        Marshal.Copy(fb.Address, buffer, 0, byteCount);

        // 若格式为 RGBA8888，交换 R/B 通道转为 Windows GDI 期望的 BGRA32
        if (fb.Format == PixelFormat.Rgba8888)
        {
            for (var i = 0; i + 3 < buffer.Length; i += 4)
            {
                (buffer[i], buffer[i + 2]) = (buffer[i + 2], buffer[i]);
            }
        }

        return buffer;
    }
}
