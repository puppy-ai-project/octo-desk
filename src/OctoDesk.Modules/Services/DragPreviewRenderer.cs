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
/// 双平台共享的拖拽预览渲染器：像文件列表一样逐行展示被拖动项的图标（或已加载图片缩略图）与名称，
/// 供窗口内拖拽跟随卡片、macOS NSImage 与 Windows IDragSourceHelper 共用。
/// </summary>
internal static class DragPreviewRenderer
{
    private const int MaxVisibleRows = 5;

    public sealed record RenderedPreview(
        byte[] PngBytes,
        byte[] Bgra32Pixels,
        int PixelWidth,
        int PixelHeight,
        double LogicalWidth,
        double LogicalHeight);

    /// <summary>
    /// 构建列表风格的拖拽预览内容控件（用于窗口内拖拽浮层与离屏位图渲染共用）。
    /// </summary>
    public static (Control Content, double EstimatedWidth, double EstimatedHeight) BuildPreviewContent(
        IReadOnlyList<RemoteFileEntry> entries,
        RemoteFileEntry? targetFolder = null,
        IReadOnlyDictionary<string, Bitmap>? thumbnails = null)
    {
        var visibleEntries = entries.Take(MaxVisibleRows).ToArray();
        var overflowCount = Math.Max(0, entries.Count - visibleEntries.Length);

        var app = Avalonia.Application.Current;
        var theme = app?.ActualThemeVariant;
        IBrush ResolveBrush(string key, string fallbackHex)
            => app is not null && app.TryFindResource(key, theme, out var res) && res is IBrush b
                ? b
                : new SolidColorBrush(Color.Parse(fallbackHex));

        var textBrush = ResolveBrush("TextBrush", "#111827");
        var mutedBrush = ResolveBrush("MutedBrush", "#64748B");
        var accentBrush = ResolveBrush("AccentBrush", "#3478F6");
        var accentSoftBrush = ResolveBrush("AccentSoftBrush", "#EDF4FF");
        var borderBrush = ResolveBrush("BorderBrushToken", "#D1D9E6");

        var rowsPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2
        };

        if (targetFolder is not null)
        {
            var moveHeader = new Border
            {
                Background = accentSoftBrush,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(0, 0, 0, 3),
                Child = new TextBlock
                {
                    Text = entries.Count == 1
                        ? $"移动到「{targetFolder.Name}」"
                        : $"移动 {entries.Count} 项到「{targetFolder.Name}」",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = accentBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            rowsPanel.Children.Add(moveHeader);
        }

        foreach (var entry in visibleEntries)
        {
            var row = new Grid
            {
                Height = 22,
                ColumnDefinitions = new ColumnDefinitions("Auto,*")
            };

            Control iconVisual;
            if (entry.IsImage &&
                !entry.IsDirectory &&
                thumbnails is not null &&
                thumbnails.TryGetValue(entry.Name, out var thumbBitmap))
            {
                iconVisual = new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(3),
                    ClipToBounds = true,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0.6),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new Image
                    {
                        Source = thumbBitmap,
                        Stretch = Stretch.UniformToFill
                    }
                };
            }
            else
            {
                Geometry? iconGeometry = null;
                if (app is not null && app.TryFindResource(entry.IconResourceKey, theme, out var gRes) && gRes is Geometry geom)
                {
                    iconGeometry = geom;
                }

                var iconBrush = ResolveBrush(entry.IconBrushKey, entry.IsDirectory ? "#3B9BFF" : "#3478F6");
                var pathControl = new Avalonia.Controls.Shapes.Path
                {
                    Data = iconGeometry,
                    Fill = entry.IsDirectory ? iconBrush : null,
                    Stroke = entry.IsDirectory ? null : iconBrush,
                    StrokeThickness = 1.8,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round
                };

                iconVisual = new Viewbox
                {
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = pathControl
                };
            }

            Grid.SetColumn(iconVisual, 0);

            var displayName = entry.Name.Length > 28 ? entry.Name[..25] + "…" : entry.Name;
            var nameText = new TextBlock
            {
                Text = displayName,
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(nameText, 1);

            row.Children.Add(iconVisual);
            row.Children.Add(nameText);
            rowsPanel.Children.Add(row);
        }

        if (overflowCount > 0)
        {
            rowsPanel.Children.Add(new TextBlock
            {
                Text = $"还有 {overflowCount} 项（共 {entries.Count} 项）",
                FontSize = 11,
                Foreground = mutedBrush,
                Margin = new Thickness(24, 1, 0, 0)
            });
        }

        var longestLen = visibleEntries.Length > 0
            ? visibleEntries.Max(e => Math.Min(e.Name.Length, 28))
            : 8;
        if (targetFolder is not null)
        {
            longestLen = Math.Max(longestLen, Math.Min(targetFolder.Name.Length + 8, 28));
        }

        var estimatedWidth = Math.Clamp(56 + (longestLen * 7.6), 144, 268);
        var estimatedHeight = 14.0
                              + (visibleEntries.Length * 24.0)
                              + (overflowCount > 0 ? 18.0 : 0.0)
                              + (targetFolder is not null ? 24.0 : 0.0);

        return (rowsPanel, estimatedWidth, estimatedHeight);
    }

    public static RenderedPreview Render(RemoteFileEntry entry, double scale = 2.0)
        => Render([entry], scale);

    public static RenderedPreview Render(
        IReadOnlyList<RemoteFileEntry> entries,
        double scale = 2.0,
        IReadOnlyDictionary<string, Bitmap>? thumbnails = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            throw new ArgumentException("至少需要一个待预览的条目。", nameof(entries));
        }

        var app = Avalonia.Application.Current;
        var theme = app?.ActualThemeVariant;
        IBrush ResolveBrush(string key, string fallbackHex)
            => app is not null && app.TryFindResource(key, theme, out var res) && res is IBrush b
                ? b
                : new SolidColorBrush(Color.Parse(fallbackHex));

        var bgBrush = ResolveBrush("ContextMenuBgBrush", "#F5FFFFFF");
        var borderBrush = ResolveBrush("BorderBrushToken", "#D1D9E6");

        var (content, logicalWidth, logicalHeight) = BuildPreviewContent(entries, targetFolder: null, thumbnails);

        var card = new Border
        {
            Width = logicalWidth,
            Height = logicalHeight,
            CornerRadius = new CornerRadius(8),
            Background = bgBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5),
            Opacity = 0.96,
            Child = content
        };

        card.Measure(new Size(logicalWidth, logicalHeight));
        card.Arrange(new Rect(0, 0, logicalWidth, logicalHeight));

        var pixelWidth = Math.Max(1, (int)Math.Ceiling(logicalWidth * scale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(logicalHeight * scale));

        using var bitmap = new RenderTargetBitmap(
            new PixelSize(pixelWidth, pixelHeight),
            new Vector(96 * scale, 96 * scale));
        bitmap.Render(card);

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
