using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace OctoDesk.Apps.TextEditor;

/// <summary>
/// 自主虚拟化只读文本与十六进制视图（仅按可视区绘制文本行，零 AvaloniaEdit 依赖）。
/// 支持行号/偏移栏、可选自动换行、字符级自由拖选与右键复制（单次限制 2 MiB）、横向滚动、Ctrl/Cmd+滚轮缩放与按需翻页。
/// </summary>
internal sealed class VirtualTextView : TemplatedControl
{
    private const int MaxCopyChars = 2 * 1024 * 1024;
    private const double PadY = 6;
    private const double TextPadX = 10;

    private readonly record struct VisualRow(string Text, long? LineNumber, bool IsContinuation);

    private string[] _rawLines = [];
    private VisualRow[] _rows = [];
    private int _top, _left;
    private int _anchorRow = -1, _anchorCol = -1;
    private int _caretRow = -1, _caretCol = -1;
    private int _contextRow = -1;
    private double _size = 13;
    private bool _showLineNumbers = true;
    private bool _wordWrap;
    private long _baseLineNumber = 1;
    private double _lastWrapWidth;
    private IBrush? _gutterBrush;
    private IBrush? _gutterBorderBrush;
    private readonly MenuItem _copyMenuItem;
    private readonly MenuItem _copyLineMenuItem;

    public event Action<int>? PageRequested;

    public VirtualTextView()
    {
        Focusable = true;
        ClipToBounds = true;
        Background = Brushes.Transparent;
        Cursor = new Cursor(StandardCursorType.Ibeam);

        _copyMenuItem = new MenuItem { Header = "复制" };
        _copyMenuItem.Click += async (_, _) => await CopySelectionAsync();

        _copyLineMenuItem = new MenuItem { Header = "复制当前行" };
        _copyLineMenuItem.Click += async (_, _) => await CopyRowAsync(_contextRow);

        var selectAllMenuItem = new MenuItem { Header = "全选" };
        selectAllMenuItem.Click += (_, _) => SelectAll();

        var menu = new ContextMenu
        {
            Items = { _copyMenuItem, _copyLineMenuItem, new Separator(), selectAllMenuItem }
        };
        menu.Opening += (_, _) =>
        {
            _copyMenuItem.IsEnabled = HasSelection;
            _copyLineMenuItem.IsVisible = _contextRow >= 0 && _contextRow < _rows.Length;
        };
        ContextMenu = menu;
    }

    public bool ShowLineNumbers
    {
        get => _showLineNumbers;
        set { _showLineNumbers = value; RebuildVisualRows(keepScrollPosition: true); }
    }

    public bool WordWrap
    {
        get => _wordWrap;
        set
        {
            if (_wordWrap == value) return;
            _wordWrap = value;
            if (_wordWrap) _left = 0;
            RebuildVisualRows(keepScrollPosition: true);
        }
    }

    public int RowCount => _rows.Length;
    public int SelectedRow => _caretRow >= 0 ? _caretRow : _top;
    public bool HasSelection => _anchorRow >= 0 && _caretRow >= 0 && (_anchorRow != _caretRow || _anchorCol != _caretCol);

    private double HeightPerRow => Math.Ceiling(_size * 1.52);
    private int VisibleRows => Math.Max(1, (int)((Bounds.Height - 10) / HeightPerRow));
    private double GutterWidth => _showLineNumbers ? Math.Max(46, (_baseLineNumber + Math.Max(1, _rawLines.Length)).ToString().Length * (_size * 0.65) + 18) : 0;
    private double TextViewportWidth => Math.Max(80, Bounds.Width - GutterWidth - TextPadX * 2);

    private Typeface MonoFace => new("SF Mono, Menlo, Consolas, monospace");

    public void Display(string text, bool showLineNumbers = true, long baseLineNumber = 1, bool scrollToEnd = false)
    {
        _showLineNumbers = showLineNumbers;
        _baseLineNumber = Math.Max(1, baseLineNumber);
        _rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        RebuildVisualRows(keepScrollPosition: false, scrollToEnd: scrollToEnd);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_wordWrap && Math.Abs(e.NewSize.Width - _lastWrapWidth) > 4)
        {
            RebuildVisualRows(keepScrollPosition: true);
        }
    }

    private void RebuildVisualRows(bool keepScrollPosition, bool scrollToEnd = false)
    {
        var previousRatio = keepScrollPosition && _rows.Length > 0 ? (double)_top / _rows.Length : 0;
        var rows = new List<VisualRow>(_rawLines.Length);
        var wrapWidth = TextViewportWidth;
        _lastWrapWidth = Bounds.Width;

        // 精确测量当前等宽字体的单字符宽度，避免自动换行时行尾字符贴边裁剪
        var measuredCharWidth = new FormattedText("MMMMMMMMMM", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoFace, _size, Brushes.Black).Width / 10.0;
        var approxCharWidth = Math.Max(6.5, measuredCharWidth > 0 ? measuredCharWidth : _size * 0.64);
        var maxCols = _wordWrap ? Math.Max(16, (int)((wrapWidth - 8) / approxCharWidth)) : 1024;

        for (int lineIndex = 0; lineIndex < _rawLines.Length; lineIndex++)
        {
            var line = _rawLines[lineIndex];
            var lineNum = _baseLineNumber + lineIndex;
            if (line.Length == 0)
            {
                rows.Add(new VisualRow(string.Empty, lineNum, false));
                continue;
            }

            if (!_wordWrap)
            {
                for (int i = 0; i < line.Length; i += 1024)
                {
                    var slice = line.Substring(i, Math.Min(1024, line.Length - i));
                    rows.Add(new VisualRow(i == 0 ? slice : "↪ " + slice, i == 0 ? lineNum : null, i > 0));
                }
            }
            else
            {
                int pos = 0;
                bool first = true;
                while (pos < line.Length)
                {
                    int cols = 0;
                    int end = pos;
                    while (end < line.Length)
                    {
                        var ch = line[end];
                        int w = IsWideChar(ch) ? 2 : 1;
                        if (cols + w > maxCols && end > pos) break;
                        cols += w;
                        end++;
                    }
                    if (end == pos) end = pos + 1;
                    rows.Add(new VisualRow(line[pos..end], first ? lineNum : null, !first));
                    pos = end;
                    first = false;
                }
            }
        }

        _rows = rows.ToArray();
        _left = 0;
        ClearSelection();

        if (scrollToEnd)
        {
            _top = Math.Max(0, _rows.Length - VisibleRows);
        }
        else if (keepScrollPosition)
        {
            _top = Math.Clamp((int)(previousRatio * _rows.Length), 0, Math.Max(0, _rows.Length - VisibleRows));
        }
        else
        {
            _top = 0;
        }

        InvalidateVisual();
    }

    private static bool IsWideChar(char c)
        => c >= 0x1100 && (c <= 0x115F || c == 0x2329 || c == 0x232A
            || (c >= 0x2E80 && c <= 0xA4CF && c != 0x303F)
            || (c >= 0xAC00 && c <= 0xD7A3)
            || (c >= 0xF900 && c <= 0xFAFF)
            || (c >= 0xFE10 && c <= 0xFE19)
            || (c >= 0xFE30 && c <= 0xFE6F)
            || (c >= 0xFF00 && c <= 0xFF60)
            || (c >= 0xFFE0 && c <= 0xFFE6));

    public void ScrollToRow(int rowIndex, bool highlight = true)
    {
        if (_rows.Length == 0) return;
        var clamped = Math.Clamp(rowIndex, 0, _rows.Length - 1);
        _top = Math.Clamp(clamped - VisibleRows / 3, 0, Math.Max(0, _rows.Length - VisibleRows));
        if (highlight)
        {
            _anchorRow = clamped;
            _anchorCol = 0;
            _caretRow = clamped;
            _caretCol = _rows[clamped].Text.Length;
        }
        InvalidateVisual();
    }

    public int FindNextRow(string needle, int startRow)
    {
        if (string.IsNullOrEmpty(needle) || _rows.Length == 0) return -1;
        var start = Math.Clamp(startRow, 0, _rows.Length - 1);
        for (int i = start; i < _rows.Length; i++)
        {
            if (_rows[i].Text.Contains(needle, StringComparison.Ordinal)) return i;
        }
        for (int i = 0; i < start; i++)
        {
            if (_rows[i].Text.Contains(needle, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    public void SelectAll()
    {
        if (_rows.Length == 0) return;
        _anchorRow = 0;
        _anchorCol = 0;
        _caretRow = _rows.Length - 1;
        _caretCol = _rows[^1].Text.Length;
        InvalidateVisual();
    }

    private void ClearSelection()
    {
        _anchorRow = _anchorCol = _caretRow = _caretCol = -1;
    }

    private (int startRow, int startCol, int endRow, int endCol) GetNormalizedSelection()
    {
        if (_anchorRow < _caretRow || (_anchorRow == _caretRow && _anchorCol <= _caretCol))
        {
            return (_anchorRow, _anchorCol, _caretRow, _caretCol);
        }
        return (_caretRow, _caretCol, _anchorRow, _anchorCol);
    }

    private string GetSelectedText()
    {
        if (!HasSelection || _rows.Length == 0) return string.Empty;
        var (sRow, sCol, eRow, eCol) = GetNormalizedSelection();
        sRow = Math.Clamp(sRow, 0, _rows.Length - 1);
        eRow = Math.Clamp(eRow, 0, _rows.Length - 1);

        var sb = new StringBuilder();
        for (int r = sRow; r <= eRow; r++)
        {
            var row = _rows[r];
            var from = r == sRow ? Math.Clamp(sCol, 0, row.Text.Length) : 0;
            var to = r == eRow ? Math.Clamp(eCol, 0, row.Text.Length) : row.Text.Length;
            if (to > from)
            {
                sb.Append(row.Text, from, to - from);
            }

            if (r < eRow && !_rows[r + 1].IsContinuation)
            {
                sb.Append('\n');
            }

            if (sb.Length >= MaxCopyChars)
            {
                return sb.ToString(0, MaxCopyChars);
            }
        }

        return sb.ToString();
    }

    public async Task CopySelectionAsync()
    {
        var text = GetSelectedText();
        if (string.IsNullOrEmpty(text)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private async Task CopyRowAsync(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _rows.Length) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(_rows[rowIndex].Text);
        }
    }

    private TextLayout CreateRowLayout(string visibleText, IBrush foreground)
        => new(visibleText, MonoFace, _size, foreground, TextAlignment.Left, TextWrapping.NoWrap);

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

        var face = MonoFace;
        var fg = Foreground ?? Brushes.White;
        var mutedBrush = this.FindResource("MutedBrush") as IBrush ?? Brushes.Gray;
        var selectionBrush = new SolidColorBrush(Color.FromArgb(72, 52, 120, 246));
        var textX = gutterW + TextPadX;

        var hasSel = HasSelection;
        var (sRow, sCol, eRow, eCol) = hasSel ? GetNormalizedSelection() : (-1, -1, -1, -1);

        for (int i = _top; i < Math.Min(_rows.Length, _top + VisibleRows + 1); i++)
        {
            var y = PadY + (i - _top) * HeightPerRow;
            var row = _rows[i];

            if (_showLineNumbers && gutterW > 0 && row.LineNumber is { } num)
            {
                var lineLabel = num.ToString(CultureInfo.InvariantCulture);
                var numFt = new FormattedText(lineLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, Math.Max(10, _size - 1.5), mutedBrush);
                context.DrawText(numFt, new Point(Math.Max(4, gutterW - numFt.Width - 10), y + 2));
            }

            var visibleText = row.Text.Length > _left ? row.Text[_left..] : string.Empty;
            using var layout = CreateRowLayout(visibleText, fg);

            if (hasSel && i >= sRow && i <= eRow)
            {
                var rowSelStart = i == sRow ? Math.Clamp(sCol, 0, row.Text.Length) : 0;
                var rowSelEnd = i == eRow ? Math.Clamp(eCol, 0, row.Text.Length) : row.Text.Length;

                var visStart = Math.Clamp(rowSelStart - _left, 0, visibleText.Length);
                var visEnd = Math.Clamp(rowSelEnd - _left, 0, visibleText.Length);

                if (visEnd > visStart)
                {
                    foreach (var rect in layout.HitTestTextRange(visStart, visEnd - visStart))
                    {
                        context.FillRectangle(selectionBrush, new Rect(textX + rect.X, y, Math.Max(2, rect.Width), HeightPerRow));
                    }
                }
                else if (i < eRow && visibleText.Length == 0)
                {
                    context.FillRectangle(selectionBrush, new Rect(textX, y, 8, HeightPerRow));
                }
            }

            if (visibleText.Length > 0)
            {
                layout.Draw(context, new Point(textX, y + 1));
            }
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
        {
            _size = Math.Clamp(_size + Math.Sign(e.Delta.Y), 9, 28);
            if (_wordWrap) RebuildVisualRows(keepScrollPosition: true);
        }
        else if (!_wordWrap && (e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            _left = Math.Clamp(_left - 4 * Math.Sign(e.Delta.Y), 0, 1024);
        }
        else
        {
            Scroll(-3 * Math.Sign(e.Delta.Y));
        }

        e.Handled = true;
        InvalidateVisual();
    }

    private (int row, int col) HitTestPosition(Point p)
    {
        if (_rows.Length == 0) return (0, 0);
        var row = Math.Clamp(_top + (int)Math.Floor((p.Y - PadY) / HeightPerRow), 0, _rows.Length - 1);
        var rowText = _rows[row].Text;
        var visibleText = rowText.Length > _left ? rowText[_left..] : string.Empty;
        var localX = p.X - (GutterWidth + TextPadX);
        if (localX <= 0 || visibleText.Length == 0)
        {
            return (row, Math.Min(_left, rowText.Length));
        }

        using var layout = CreateRowLayout(visibleText, Foreground ?? Brushes.White);
        var hit = layout.HitTestPoint(new Point(localX, 1));
        var col = _left + hit.TextPosition + (hit.IsTrailing ? hit.CharacterHit.TrailingLength : 0);
        return (row, Math.Clamp(col, 0, rowText.Length));
    }

    private bool IsInsideSelection(int row, int col)
    {
        if (!HasSelection) return false;
        var (sRow, sCol, eRow, eCol) = GetNormalizedSelection();
        if (row < sRow || row > eRow) return false;
        if (row == sRow && col < sCol) return false;
        if (row == eRow && col > eCol) return false;
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var props = e.GetCurrentPoint(this).Properties;
        var pos = HitTestPosition(e.GetPosition(this));

        if (props.IsRightButtonPressed)
        {
            _contextRow = pos.row;
            // 右键点击在已有选区内时保留选区，方便直接右键复制
            if (!IsInsideSelection(pos.row, pos.col))
            {
                _anchorRow = _caretRow = pos.row;
                _anchorCol = _caretCol = pos.col;
                InvalidateVisual();
            }
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        if (e.ClickCount >= 3 && _rows.Length > 0)
        {
            _anchorRow = _caretRow = pos.row;
            _anchorCol = 0;
            _caretCol = _rows[pos.row].Text.Length;
            InvalidateVisual();
            return;
        }

        if (e.ClickCount == 2 && _rows.Length > 0)
        {
            SelectWordAt(pos.row, pos.col);
            InvalidateVisual();
            return;
        }

        if ((e.KeyModifiers & KeyModifiers.Shift) != 0 && _anchorRow >= 0)
        {
            _caretRow = pos.row;
            _caretCol = pos.col;
        }
        else
        {
            _anchorRow = _caretRow = pos.row;
            _anchorCol = _caretCol = pos.col;
        }

        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    private void SelectWordAt(int row, int col)
    {
        var text = _rows[row].Text;
        if (text.Length == 0) return;
        var idx = Math.Clamp(col, 0, text.Length - 1);
        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.';
        var isWord = IsWord(text[idx]);
        int start = idx, end = idx + 1;
        while (start > 0 && IsWord(text[start - 1]) == isWord) start--;
        while (end < text.Length && IsWord(text[end]) == isWord) end++;
        _anchorRow = _caretRow = row;
        _anchorCol = start;
        _caretCol = end;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer.Captured != this) return;
        var pos = HitTestPosition(e.GetPosition(this));
        _caretRow = pos.row;
        _caretCol = pos.col;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Captured == this)
        {
            e.Pointer.Capture(null);
        }
    }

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
            case Key.Left when !_wordWrap: _left = Math.Max(0, _left - 4); break;
            case Key.Right when !_wordWrap: _left = Math.Min(1024, _left + 4); break;
            case Key.A when mod && _rows.Length > 0:
                SelectAll();
                break;
            case Key.C when mod && HasSelection:
                await CopySelectionAsync();
                break;
            default: return;
        }

        e.Handled = true;
        InvalidateVisual();
    }
}
