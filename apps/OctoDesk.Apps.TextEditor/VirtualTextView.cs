using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace OctoDesk.Apps.TextEditor;

/// <summary>
/// 自主虚拟化只读文本与十六进制视图（仅按可视区绘制文本行，零 AvaloniaEdit 依赖）。
/// 支持行号/偏移栏、拖拽行选与复制（单次限制 2 MiB）、横向滚动、Ctrl/Cmd+滚轮缩放与按需翻页。
/// </summary>
internal sealed class VirtualTextView : TemplatedControl
{
    private const int MaxCopyChars = 2 * 1024 * 1024;

    private string[] _rows = [];
    private int _top, _left, _anchor = -1, _selection = -1;
    private double _size = 13;
    private bool _showLineNumbers = true;
    private long _baseLineNumber = 1;
    private IBrush? _gutterBrush;
    private IBrush? _gutterBorderBrush;

    public event Action<int>? PageRequested;

    public VirtualTextView()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    public bool ShowLineNumbers
    {
        get => _showLineNumbers;
        set { _showLineNumbers = value; InvalidateVisual(); }
    }

    public int RowCount => _rows.Length;
    public int SelectedRow => _selection >= 0 ? _selection : _top;

    private double HeightPerRow => Math.Ceiling(_size * 1.52);
    private int VisibleRows => Math.Max(1, (int)((Bounds.Height - 10) / HeightPerRow));
    private double GutterWidth => _showLineNumbers ? Math.Max(46, (_baseLineNumber + _rows.Length).ToString().Length * (_size * 0.65) + 18) : 0;

    public void Display(string text, bool showLineNumbers = true, long baseLineNumber = 1, bool scrollToEnd = false)
    {
        _showLineNumbers = showLineNumbers;
        _baseLineNumber = Math.Max(1, baseLineNumber);

        var rows = new List<string>();
        foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (line.Length == 0)
            {
                rows.Add(string.Empty);
                continue;
            }

            for (int i = 0; i < line.Length; i += 1024)
            {
                rows.Add((i == 0 ? "" : "↪ ") + line.Substring(i, Math.Min(1024, line.Length - i)));
            }
        }

        _rows = rows.ToArray();
        _left = 0;
        _selection = _anchor = -1;
        _top = scrollToEnd ? Math.Max(0, _rows.Length - VisibleRows) : 0;
        InvalidateVisual();
    }

    public void ScrollToRow(int rowIndex, bool highlight = true)
    {
        if (_rows.Length == 0) return;
        var clamped = Math.Clamp(rowIndex, 0, _rows.Length - 1);
        _top = Math.Clamp(clamped - VisibleRows / 3, 0, Math.Max(0, _rows.Length - VisibleRows));
        if (highlight)
        {
            _anchor = _selection = clamped;
        }
        InvalidateVisual();
    }

    public int FindNextRow(string needle, int startRow)
    {
        if (string.IsNullOrEmpty(needle) || _rows.Length == 0) return -1;
        var start = Math.Clamp(startRow, 0, _rows.Length - 1);
        for (int i = start; i < _rows.Length; i++)
        {
            if (_rows[i].Contains(needle, StringComparison.Ordinal)) return i;
        }
        for (int i = 0; i < start; i++)
        {
            if (_rows[i].Contains(needle, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Background ?? Brushes.Transparent, new Rect(Bounds.Size));

        var gutterW = GutterWidth;
        if (_showLineNumbers && gutterW > 0)
        {
            _gutterBrush ??= this.FindResource("SurfaceSecondaryBrush") as IBrush ?? new SolidColorBrush(Color.FromArgb(20, 128, 128, 128));
            _gutterBorderBrush ??= this.FindResource("BorderBrushToken") as IBrush ?? new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
            context.FillRectangle(_gutterBrush, new Rect(0, 0, gutterW, Bounds.Height));
            context.FillRectangle(_gutterBorderBrush, new Rect(gutterW - 1, 0, 1, Bounds.Height));
        }

        var face = new Typeface("SF Mono, Menlo, Consolas, monospace");
        var mutedBrush = this.FindResource("MutedBrush") as IBrush ?? Brushes.Gray;
        const double padY = 6;
        var textX = gutterW + 10;

        for (int i = _top; i < Math.Min(_rows.Length, _top + VisibleRows + 1); i++)
        {
            var y = padY + (i - _top) * HeightPerRow;
            if (_selection >= 0 && i >= Math.Min(_anchor, _selection) && i <= Math.Max(_anchor, _selection))
            {
                context.FillRectangle(
                    new SolidColorBrush(Color.FromArgb(56, 52, 120, 246)),
                    new Rect(gutterW, y, Math.Max(0, Bounds.Width - gutterW), HeightPerRow));
            }

            if (_showLineNumbers && gutterW > 0)
            {
                var lineLabel = (_baseLineNumber + i).ToString(CultureInfo.InvariantCulture);
                var numFt = new FormattedText(lineLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, Math.Max(10, _size - 1.5), mutedBrush);
                context.DrawText(numFt, new Point(Math.Max(4, gutterW - numFt.Width - 10), y + 2));
            }

            var row = _rows[i];
            if (row.Length <= _left) continue;
            var text = new FormattedText(row[_left..], CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, _size, Foreground ?? Brushes.White);
            context.DrawText(text, new Point(textX, y + 1));
        }
    }

    private void Scroll(int lines)
    {
        int last = Math.Max(0, _rows.Length - VisibleRows);
        if ((lines > 0 && _top == last) || (lines < 0 && _top == 0))
            PageRequested?.Invoke(Math.Sign(lines));
        else
            _top = Math.Clamp(_top + lines, 0, last);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            _size = Math.Clamp(_size + Math.Sign(e.Delta.Y), 9, 28);
        else if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
            _left = Math.Clamp(_left - 4 * Math.Sign(e.Delta.Y), 0, 1024);
        else
            Scroll(-3 * Math.Sign(e.Delta.Y));
        e.Handled = true;
        InvalidateVisual();
    }

    private int Row(PointerEventArgs e)
        => Math.Clamp(_top + (int)((e.GetPosition(this).Y - 6) / HeightPerRow), 0, Math.Max(0, _rows.Length - 1));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        _selection = _anchor = Row(e);
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer.Captured != this) return;
        _selection = Row(e);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) => e.Pointer.Capture(null);

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        var mod = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        switch (e.Key)
        {
            case Key.Down: Scroll(1); break;
            case Key.Up: Scroll(-1); break;
            case Key.PageDown: Scroll(VisibleRows); break;
            case Key.PageUp: Scroll(-VisibleRows); break;
            case Key.Home: _top = 0; break;
            case Key.End: _top = Math.Max(0, _rows.Length - VisibleRows); break;
            case Key.Left: _left = Math.Max(0, _left - 4); break;
            case Key.Right: _left = Math.Min(1024, _left + 4); break;
            case Key.A when mod && _rows.Length > 0:
                _anchor = 0;
                _selection = _rows.Length - 1;
                break;
            case Key.C when mod && _selection >= 0:
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    var text = string.Join("\n", _rows.Skip(Math.Min(_anchor, _selection)).Take(Math.Abs(_anchor - _selection) + 1));
                    if (text.Length > MaxCopyChars) text = text[..MaxCopyChars];
                    await clipboard.SetTextAsync(text);
                }
                break;
            default: return;
        }

        e.Handled = true;
        InvalidateVisual();
    }
}
