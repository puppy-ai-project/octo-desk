using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using OctoDesk.Applications.Abstractions;

namespace OctoDesk.Apps.TextEditor;

/// <summary>
/// 纯只读文件查看器文档视图（遵循《OctoDesk 文件查看与外部编辑技术方案 v2.0》）：
/// 取消内置编辑器与 AvaloniaEdit；支持小文件全量只读、大文件 256 KiB 分块随机查看与实时日志追踪，
/// 并通过工具栏「外部编辑」按钮调用宿主统一外部编辑服务。
/// </summary>
internal sealed class Document : DockPanel, IDisposable
{
    private const int Page = 32 * 1024;
    private const long SmallFileLimit = 5L << 20; // 5 MiB 小文件完整只读阈值（v2.0 §3.2）
    private const int MaxFollowLines = 20000;
    private const int MaxFollowBytes = 16 << 20;

    private readonly ITextFileContext _context;
    private readonly Action<string, bool> _titleChanged;
    private readonly CancellationTokenSource _life = new();

    private readonly VirtualTextView _viewer = new();
    private readonly ComboBox _encoding = new()
    {
        ItemsSource = TextFormat.Names,
        SelectedIndex = 0,
        Height = 26,
        MinHeight = 26,
        MinWidth = 96,
        FontSize = 11.5,
        Padding = new Thickness(8, 0, 6, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly TextBox _find = new() { Width = 176, Height = 26, MinHeight = 26, FontSize = 12, Watermark = "查找文本 (Enter)" };
    private readonly TextBox _jump = new() { Width = 136, Height = 26, MinHeight = 26, FontSize = 12, Watermark = "行号 / 偏移 / %" };
    private readonly Slider _position = new() { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };

    private readonly Button _externalEditBtn;
    private readonly TextBlock _externalEditHint = new() { FontSize = 11, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refreshBtn;
    private readonly Button _stopBtn;
    private readonly Button _findToggleBtn;
    private readonly Button _jumpToggleBtn;
    private readonly Button _jumpExactLineBtn;

    private readonly Dictionary<string, Button> _modeButtons = new(StringComparer.Ordinal);
    private readonly Border _searchPanel;
    private readonly Border _pagingBar;
    private readonly TextBlock _pagingInfo = new() { FontSize = 11.5, FontFamily = FontFamily.Parse("SF Mono, Menlo, Consolas, monospace"), VerticalAlignment = VerticalAlignment.Center };

    private readonly TextBlock _statusPath = new() { FontSize = 11, FontFamily = FontFamily.Parse("SF Mono, Menlo, Consolas, monospace"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusMessage = new() { FontSize = 11, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusModeBadge = new() { FontSize = 10.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusEncoding = new() { FontSize = 11, FontFamily = FontFamily.Parse("SF Mono, Menlo, Consolas, monospace"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusNewline = new() { FontSize = 11, FontFamily = FontFamily.Parse("SF Mono, Menlo, Consolas, monospace"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusSize = new() { FontSize = 11, FontFamily = FontFamily.Parse("SF Mono, Menlo, Consolas, monospace"), VerticalAlignment = VerticalAlignment.Center };

    private string _path;
    private string _mode = "view";
    private long _size, _offset;
    private DateTime? _mtime;
    private readonly DocumentBudget _budget;
    private readonly Guid _documentId = Guid.NewGuid();
    private long _generation;
    private readonly SortedDictionary<long, long> _lines = new() { [1] = 0 };
    private CancellationTokenSource? _prefetch;
    private CancellationTokenSource? _pageLoadCts;
    private long _pageLoadSeq;
    private IDisposable? _reservation;
    private string _newline = "";
    private TextFormat _format = TextFormat.Detect([]);
    private bool _loading, _syncingEncoding, _syncingPosition, _isDraggingSlider;
    private CancellationTokenSource? _follow;
    private CancellationTokenSource? _search;
    public bool Suspended { get; set; }

    public Document(string path, ITextFileContext context, DocumentBudget budget, Action<string, bool> titleChanged)
    {
        _budget = budget;
        _path = path;
        _context = context;
        _titleChanged = titleChanged;

        _viewer.Bind(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, _viewer.GetResourceObservable("SurfaceBrush"));
        _viewer.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, _viewer.GetResourceObservable("TextBrush"));
        _find.Classes.Add("mac-search");
        _jump.Classes.Add("mac-search");

        // ===== 1. 顶部主工具栏（左：模式切换 + 外部编辑 + 刷新 + 停止；右：编码 + 查找/跳转） =====
        var modeStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        modeStrip.Children.Add(CreateModeButton("view", "文本"));
        modeStrip.Children.Add(CreateModeButton("large", "分页"));
        modeStrip.Children.Add(CreateModeButton("follow", "日志"));

        var modeCapsule = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = modeStrip
        };
        modeCapsule.Bind(Border.BackgroundProperty, modeCapsule.GetResourceObservable("SurfaceBrush"));
        modeCapsule.Bind(Border.BorderBrushProperty, modeCapsule.GetResourceObservable("BorderBrushToken"));

        _externalEditBtn = CreateActionButton("外部编辑", "使用宿主机外部编辑器编辑并自动同步", async () =>
        {
            UpdateStatus("正在启动外部编辑器…");
            await _context.OpenInExternalEditorAsync(_path, _life.Token);
            UpdateStatus("已交由外部编辑器打开（修改保存后将自动同步）");
        }, isPrimary: true);
        _externalEditHint.Text = $"({_context.ExternalEditorDisplayName})";
        _externalEditBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "外部编辑", VerticalAlignment = VerticalAlignment.Center },
                _externalEditHint
            }
        };

        var downloadBtn = CreateActionButton("下载", "下载当前文件到偏好设置中配置的存储路径", async () =>
        {
            var destDir = await _context.DownloadFileAsync(_path, _life.Token);
            UpdateStatus($"已开始下载至 {destDir}（可在任务中心查看进度）");
        });

        _refreshBtn = CreateIconActionButton("M20 12a8 8 0 1 1-2.4-5.7M17.6 3.2v3.6H14", "刷新内容", () => LoadAsync(_mode));
        _stopBtn = CreateActionButton("停止", "停止实时日志或流式搜索", () =>
        {
            if (_follow is not null || _search is not null)
            {
                var wasFollowing = _follow is not null;
                _follow?.Cancel();
                _follow = null;
                _search?.Cancel();
                UpdateStopButtonVisibility();
                if (wasFollowing) UpdateStatus("已停止实时日志监听");
            }
            else if (_mode == "follow")
            {
                StartFollow();
                UpdateStatus("已开启实时日志监听");
            }
            return Task.CompletedTask;
        }, isDanger: true);
        _stopBtn.IsVisible = false;

        var wordWrapBox = new CheckBox
        {
            Content = "自动换行",
            IsChecked = false,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        wordWrapBox.IsCheckedChanged += (_, _) => _viewer.WordWrap = wordWrapBox.IsChecked == true;

        var leftActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { modeCapsule, CreateDivider(), _externalEditBtn, downloadBtn, _refreshBtn, _stopBtn, wordWrapBox }
        };

        _encoding.SelectionChanged += async (_, _) =>
        {
            if (_syncingEncoding || _loading || _encoding.SelectedIndex < 0) return;
            try { await LoadAsync(_mode, explicitEncoding: true); }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };

        _findToggleBtn = CreateIconActionButton("M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM20 20l-4.2-4.2", "查找 (⌘F / Ctrl+F)", () =>
        {
            ToggleSearchPanel(focusFind: true);
            return Task.CompletedTask;
        });
        _jumpToggleBtn = CreateIconActionButton("M5 12h14M13 6l6 6-6 6", "跳转到行或偏移 (⌘G / Ctrl+G)", () =>
        {
            ToggleSearchPanel(focusFind: false);
            return Task.CompletedTask;
        });

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _encoding, CreateDivider(), _findToggleBtn, _jumpToggleBtn }
        };

        var toolbarGrid = new Grid();
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(leftActions, 0);
        Grid.SetColumn(rightActions, 2);
        toolbarGrid.Children.Add(leftActions);
        toolbarGrid.Children.Add(rightActions);

        var toolbarBorder = new Border
        {
            Height = 38,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0),
            Child = toolbarGrid
        };
        toolbarBorder.Bind(Border.BackgroundProperty, toolbarBorder.GetResourceObservable("SurfaceSecondaryBrush"));
        toolbarBorder.Bind(Border.BorderBrushProperty, toolbarBorder.GetResourceObservable("BorderBrushToken"));

        // ===== 2. 可折叠查找 / 跳转辅助栏 =====
        var searchBtn = CreateActionButton("查找", "查找下一个 (Enter)", SearchAsync);
        var jumpBtn = CreateActionButton("跳转", "跳转到行号/偏移/百分比", JumpAsync);
        _jumpExactLineBtn = CreateActionButton("精确跳行", "大文件流式扫描定位精确行号", JumpLineAsync);

        var closeSearchBtn = new Button
        {
            Classes = { "toolbar-icon" },
            Width = 24,
            Height = 24,
            Content = new TextBlock { Text = "✕", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        ToolTip.SetTip(closeSearchBtn, "关闭查找与跳转栏 (Esc)");
        closeSearchBtn.Click += (_, _) => HideSearchPanel();

        var searchRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 2, 12, 2), Children = { _find, searchBtn } },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 2, 0, 2), Children = { _jump, jumpBtn, _jumpExactLineBtn } }
            }
        };

        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(searchRow, 0);
        Grid.SetColumn(closeSearchBtn, 1);
        searchGrid.Children.Add(searchRow);
        searchGrid.Children.Add(closeSearchBtn);

        _searchPanel = new Border
        {
            IsVisible = false,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 5),
            Child = searchGrid
        };
        _searchPanel.Bind(Border.BackgroundProperty, _searchPanel.GetResourceObservable("SurfaceSecondaryBrush"));
        _searchPanel.Bind(Border.BorderBrushProperty, _searchPanel.GetResourceObservable("BorderBrushToken"));

        _find.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; try { await SearchAsync(); } catch (Exception ex) { UpdateStatus(ex.Message); } }
            else if (e.Key == Key.Escape) { e.Handled = true; HideSearchPanel(); }
        };
        _jump.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; try { await JumpAsync(); } catch (Exception ex) { UpdateStatus(ex.Message); } }
            else if (e.Key == Key.Escape) { e.Handled = true; HideSearchPanel(); }
        };

        // ===== 3. 大文件底部翻页滑条栏（支持首页/上一页/下一页/末页） =====
        var firstPageBtn = CreateActionButton("首页", "跳转到文件开头", () => MoveAsync(0));
        var prevPageBtn = CreateActionButton("上一页", "向前翻页 32 KB", () => MoveAsync(Math.Max(0, _offset - Page)));
        var nextPageBtn = CreateActionButton("下一页", "向后翻页 32 KB", () => MoveAsync(Math.Min(MaxPageOffset, _offset + Page)));
        var lastPageBtn = CreateActionButton("末页", "跳转到文件末尾", () => MoveAsync(MaxPageOffset, scrollToEnd: true));
        _pagingInfo.Bind(TextBlock.ForegroundProperty, _pagingInfo.GetResourceObservable("MutedBrush"));

        var pagingGrid = new Grid();
        pagingGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        pagingGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        pagingGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var navBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Margin = new Thickness(0, 0, 10, 0),
            Children = { firstPageBtn, prevPageBtn, nextPageBtn, lastPageBtn }
        };
        Grid.SetColumn(navBtns, 0);
        Grid.SetColumn(_position, 1);
        _pagingInfo.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(_pagingInfo, 2);
        pagingGrid.Children.Add(navBtns);
        pagingGrid.Children.Add(_position);
        pagingGrid.Children.Add(_pagingInfo);

        _pagingBar = new Border
        {
            IsVisible = false,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 4),
            Child = pagingGrid
        };
        _pagingBar.Bind(Border.BackgroundProperty, _pagingBar.GetResourceObservable("SurfaceSecondaryBrush"));
        _pagingBar.Bind(Border.BorderBrushProperty, _pagingBar.GetResourceObservable("BorderBrushToken"));

        // ===== 4. 底部只读状态栏 =====
        _statusPath.Bind(TextBlock.ForegroundProperty, _statusPath.GetResourceObservable("MutedBrush"));
        _statusMessage.Bind(TextBlock.ForegroundProperty, _statusMessage.GetResourceObservable("AccentBrush"));
        _statusEncoding.Bind(TextBlock.ForegroundProperty, _statusEncoding.GetResourceObservable("MutedBrush"));
        _statusNewline.Bind(TextBlock.ForegroundProperty, _statusNewline.GetResourceObservable("MutedBrush"));
        _statusSize.Bind(TextBlock.ForegroundProperty, _statusSize.GetResourceObservable("MutedBrush"));
        _statusModeBadge.Bind(TextBlock.ForegroundProperty, _statusModeBadge.GetResourceObservable("AccentBrush"));

        var modeBadgeBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _statusModeBadge
        };
        modeBadgeBorder.Bind(Border.BackgroundProperty, modeBadgeBorder.GetResourceObservable("AccentSoftBrush"));

        var statusLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _statusPath, _statusMessage }
        };

        var statusRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { modeBadgeBorder, _statusEncoding, _statusNewline, _statusSize }
        };

        var statusGrid = new Grid();
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        statusGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        Grid.SetColumn(statusLeft, 0);
        Grid.SetColumn(statusRight, 1);
        statusGrid.Children.Add(statusLeft);
        statusGrid.Children.Add(statusRight);

        var statusBar = new Border
        {
            Height = 28,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 0),
            Child = statusGrid
        };
        statusBar.Bind(Border.BackgroundProperty, statusBar.GetResourceObservable("SurfaceSecondaryBrush"));
        statusBar.Bind(Border.BorderBrushProperty, statusBar.GetResourceObservable("BorderBrushToken"));

        DockPanel.SetDock(toolbarBorder, Dock.Top);
        DockPanel.SetDock(_searchPanel, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        DockPanel.SetDock(_pagingBar, Dock.Bottom);

        _viewer.PageRequested += async step =>
        {
            if (_mode != "large") return;
            var target = Math.Clamp(_offset + step * Page, 0, MaxPageOffset);
            if (target == _offset) return;
            try { await MoveAsync(target, scrollToEnd: step < 0); }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };
        _position.AddHandler(PointerPressedEvent, (_, _) => _isDraggingSlider = true, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _position.AddHandler(PointerReleasedEvent, async (_, _) =>
        {
            if (!_isDraggingSlider) return;
            _isDraggingSlider = false;
            if (!_pagingBar.IsVisible) return;
            try { await MoveAsync((long)((decimal)_position.Value / 100 * MaxPageOffset), scrollToEnd: _position.Value >= 99.9); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _position.PointerCaptureLost += async (_, _) =>
        {
            if (!_isDraggingSlider) return;
            _isDraggingSlider = false;
            if (!_pagingBar.IsVisible) return;
            try { await MoveAsync((long)((decimal)_position.Value / 100 * MaxPageOffset), scrollToEnd: _position.Value >= 99.9); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };
        _position.PropertyChanged += async (_, e) =>
        {
            if (e.Property != Slider.ValueProperty || !_pagingBar.IsVisible || _syncingPosition) return;
            var targetOffset = (long)((decimal)_position.Value / 100 * MaxPageOffset);
            if (_isDraggingSlider)
            {
                // 拖拽过程中仅实时预览偏移量与百分比，松开鼠标后再发起远端读取
                _pagingInfo.Text = $"{targetOffset:N0} B · {_position.Value:0.0}%";
                return;
            }
            try { await MoveAsync(targetOffset, scrollToEnd: _position.Value >= 99.9); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };

        Children.Add(toolbarBorder);
        Children.Add(_searchPanel);
        Children.Add(statusBar);
        Children.Add(_pagingBar);
        Children.Add(_viewer);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _searchPanel.IsVisible)
            {
                e.Handled = true;
                HideSearchPanel();
                return;
            }

            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0) return;
            if (e.Key == Key.F) { e.Handled = true; ToggleSearchPanel(focusFind: true, forceOpen: true); }
            else if (e.Key == Key.G) { e.Handled = true; ToggleSearchPanel(focusFind: false, forceOpen: true); }
        };

        UpdateModeHighlights();
    }

    private Button CreateModeButton(string modeKey, string label)
    {
        var btn = new Button
        {
            Classes = { "flat" },
            Content = label,
            Height = 22,
            Padding = new Thickness(9, 0),
            CornerRadius = new CornerRadius(5),
            FontSize = 11.5,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Click += async (_, _) =>
        {
            try { await LoadAsync(modeKey); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };
        _modeButtons[modeKey] = btn;
        return btn;
    }

    private Button CreateActionButton(string label, string tip, Func<Task> action, bool isPrimary = false, bool isDanger = false)
    {
        var btn = new Button
        {
            Content = label,
            Height = 26,
            Padding = new Thickness(10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        if (isPrimary) btn.Classes.Add("primary");
        if (isDanger) btn.Classes.Add("danger");
        ToolTip.SetTip(btn, tip);
        btn.Click += async (_, _) =>
        {
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };
        return btn;
    }

    private Button CreateIconActionButton(string pathData, string tip, Func<Task> action)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, path.GetResourceObservable("TextBrush"));

        var btn = new Button
        {
            Classes = { "toolbar-icon" },
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new Viewbox { Width = 14, Height = 14, Child = path }
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += async (_, _) =>
        {
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { UpdateStatus(ex.Message); }
        };
        return btn;
    }

    private static Border CreateDivider()
    {
        var sep = new Border
        {
            Width = 1,
            Height = 16,
            Margin = new Thickness(2, 0),
            Opacity = 0.65,
            VerticalAlignment = VerticalAlignment.Center
        };
        sep.Bind(Border.BackgroundProperty, sep.GetResourceObservable("BorderBrushToken"));
        return sep;
    }

    private void ToggleSearchPanel(bool focusFind, bool forceOpen = false)
    {
        _searchPanel.IsVisible = forceOpen || !_searchPanel.IsVisible;
        if (_searchPanel.IsVisible)
        {
            (focusFind ? _find : _jump).Focus();
        }
    }

    private void HideSearchPanel()
    {
        _searchPanel.IsVisible = false;
        _viewer.Focus();
    }

    private void UpdateModeHighlights()
    {
        var exceedsTextLimit = _size > SmallFileLimit;
        foreach (var (key, btn) in _modeButtons)
        {
            if (string.Equals(key, "view", StringComparison.Ordinal))
            {
                btn.IsEnabled = !exceedsTextLimit;
                btn.Opacity = exceedsTextLimit ? 0.45 : 1.0;
                ToolTip.SetShowOnDisabled(btn, true);
                ToolTip.SetTip(btn, exceedsTextLimit
                    ? $"文件大小 ({FormatSize(_size)}) 超过文本全量查看上限 ({FormatSize(SmallFileLimit)})，请使用「分页」或「日志」模式查看"
                    : "完整文本只读查看");
            }

            var active = string.Equals(key, _mode, StringComparison.Ordinal);
            if (active)
            {
                btn.Bind(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, btn.GetResourceObservable("PrimaryButtonBrush"));
                btn.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, btn.GetResourceObservable("OnPrimaryBrush"));
                btn.FontWeight = FontWeight.SemiBold;
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, btn.GetResourceObservable("MutedBrush"));
                btn.FontWeight = FontWeight.Normal;
            }
        }

        var maxEditBytes = _context.MaxExternalEditBytes;
        var exceedsEditLimit = _size > maxEditBytes;
        _externalEditHint.Text = $"({_context.ExternalEditorDisplayName})";
        _externalEditBtn.IsEnabled = !exceedsEditLimit;
        _externalEditBtn.Opacity = exceedsEditLimit ? 0.45 : 1.0;
        ToolTip.SetShowOnDisabled(_externalEditBtn, true);
        ToolTip.SetTip(_externalEditBtn, exceedsEditLimit
            ? $"文件大小 ({FormatSize(_size)}) 超过外部编辑上限 ({FormatSize(maxEditBytes)})，请使用只读浏览或在偏好设置中调整上限"
            : "使用宿主机外部编辑器编辑并自动同步");

        _jumpExactLineBtn.IsVisible = _mode == "large";
        UpdateStopButtonVisibility();
    }

    private void UpdateStopButtonVisibility()
    {
        var isRunning = _follow is not null || _search is not null;
        _stopBtn.IsVisible = isRunning || _mode == "follow";
        if (isRunning)
        {
            _stopBtn.Content = "停止";
            ToolTip.SetTip(_stopBtn, "停止实时日志或流式搜索");
            _stopBtn.Classes.Set("danger", true);
            _stopBtn.Classes.Set("primary", false);
        }
        else if (_mode == "follow")
        {
            _stopBtn.Content = "开启监听";
            ToolTip.SetTip(_stopBtn, "开启实时日志监听");
            _stopBtn.Classes.Set("danger", false);
            _stopBtn.Classes.Set("primary", true);
        }
    }

    private void UpdateStatus(string? message = null)
    {
        var fileName = _path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? _path;
        _titleChanged(fileName, false);

        _statusPath.Text = _path;
        ToolTip.SetTip(_statusPath, _path);
        _statusMessage.Text = message ?? string.Empty;
        _statusMessage.IsVisible = !string.IsNullOrWhiteSpace(message);

        _statusModeBadge.Text = _mode switch
        {
            "large" => "只读 · 大文件分页",
            "follow" => "只读 · 实时日志",
            _ => "只读"
        };
        _statusEncoding.Text = _format.Encoding.WebName.ToUpperInvariant();
        _statusNewline.Text = string.IsNullOrEmpty(_newline) ? "" : _newline;
        _statusNewline.IsVisible = !string.IsNullOrEmpty(_newline);
        _statusSize.Text = FormatSize(_size);
        var exceedsTextLimit = _size > SmallFileLimit;
        var exceedsEditLimit = _size > _context.MaxExternalEditBytes;
        if ((_modeButtons.TryGetValue("view", out var viewBtn) && viewBtn.IsEnabled == exceedsTextLimit)
            || _externalEditBtn.IsEnabled == exceedsEditLimit)
        {
            UpdateModeHighlights();
        }

        if (_pagingBar.IsVisible)
        {
            var pct = MaxPageOffset <= 0 ? 100.0 : 100.0 * _offset / MaxPageOffset;
            _pagingInfo.Text = $"{_offset:N0} B · {pct:0.0}%";
        }
    }

    private static string FormatSize(long bytes)
        => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):F2} MB"
        : bytes >= 1024 ? $"{bytes / 1024.0:F1} KB"
        : $"{bytes:N0} B";

    public async Task LoadAsync(string intent, bool explicitEncoding = false)
    {
        if (_loading) return;
        IDisposable? newReservation = null;
        _loading = true;
        _pageLoadCts?.Cancel();
        _follow?.Cancel();
        _search?.Cancel();
        UpdateStatus("读取中…");
        try
        {
            var stat = await _context.StatAsync(_path, _life.Token);
            byte[] head = await _context.ReadRangeAsync(_path, 0, (int)Math.Min(stat.Length, Page), _life.Token);
            var format = TextFormat.Detect(head, explicitEncoding ? _encoding.SelectedItem as string : null);
            var mode = intent == "follow" ? "follow"
                : intent == "large" || stat.Length > SmallFileLimit ? "large"
                : "view";

            string? fullText = null;
            if (mode == "view")
            {
                newReservation = _budget.Reserve(checked(stat.Length * 4 + 65536));
                using var input = await _context.OpenReadAsync(_path, SmallFileLimit, _life.Token);
                fullText = await Task.Run(() =>
                {
                    byte[] bytes = new byte[(int)input.Length];
                    input.ReadExactly(bytes);
                    return format.Encoding.GetString(bytes, format.Bom, bytes.Length - format.Bom);
                }, _life.Token);
            }

            _reservation?.Dispose();
            _reservation = newReservation;
            newReservation = null;
            InvalidatePages();
            _mtime = stat.ModifiedUtc;
            _newline = fullText == null ? "" : LineEndings(fullText);
            _size = stat.Length;
            _offset = 0;
            _format = format;
            _mode = mode;

            _syncingEncoding = true;
            try
            {
                _encoding.SelectedIndex = Array.FindIndex(TextFormat.Names, n => TextFormat.Strict(n).CodePage == format.Encoding.CodePage);
            }
            finally
            {
                _syncingEncoding = false;
            }

            _pagingBar.IsVisible = mode == "large";
            if (fullText != null) _viewer.Display(fullText, showLineNumbers: true, baseLineNumber: 1);
            else if (mode == "follow") { _viewer.Display(string.Empty, showLineNumbers: false); StartFollow(); }
            else await ShowPageAsync(0);

            UpdateModeHighlights();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            UpdateStatus(ex.Message);
        }
        finally
        {
            newReservation?.Dispose();
            _loading = false;
            UpdateStopButtonVisibility();
        }
    }

    private static string LineEndings(string text)
    {
        bool lf = false, cr = false, crlf = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { crlf = true; i++; }
            else if (text[i] == '\r') cr = true;
            else if (text[i] == '\n') lf = true;
        }
        if ((lf && crlf) || (cr && (lf || crlf))) return "混合换行";
        return crlf ? "CRLF" : cr ? "CR" : lf ? "LF" : "无换行";
    }

    private long MaxPageOffset => Math.Max(0, _size - Page);

    private async Task MoveAsync(long offset, bool scrollToEnd = false)
    {
        if (_loading || _mode != "large") return;

        // 频繁拖动/翻页防堆积：立即取消前一次未完成的远端分页读取，仅保留最新一次目标生效
        _pageLoadCts?.Cancel();
        _prefetch?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _pageLoadCts = cts;
        var seq = ++_pageLoadSeq;

        UpdateStatus("读取分页中…");
        try
        {
            await ShowPageAsync(offset, scrollToEnd, cts.Token, seq);
            if (seq == _pageLoadSeq && !cts.IsCancellationRequested)
            {
                UpdateStatus();
            }
        }
        catch (OperationCanceledException)
        {
            // 被更新的拖动/翻页请求取代，静默忽略
        }
        finally
        {
            if (_pageLoadCts == cts) _pageLoadCts = null;
            cts.Dispose();
        }
    }

    private async Task ShowPageAsync(long offset, bool scrollToEnd = false, CancellationToken token = default, long? expectedSeq = null)
    {
        var effectiveToken = token == default ? _life.Token : token;
        _prefetch?.Cancel();
        var stat = await _context.StatAsync(_path, effectiveToken);
        effectiveToken.ThrowIfCancellationRequested();
        if (stat.Length != _size || stat.ModifiedUtc != _mtime) { InvalidatePages(); _size = stat.Length; _mtime = stat.ModifiedUtc; }
        offset = Math.Clamp(offset, 0, MaxPageOffset);
        var count = (int)Math.Min(Page, _size - offset);
        var extra = (int)Math.Min(4, _size - offset - count);
        var data = await CachedRangeAsync(offset, count + extra, effectiveToken);
        effectiveToken.ThrowIfCancellationRequested();
        if (extra > 0)
        {
            int end = count;
            if (_format.Encoding.CodePage == 65001)
                while (end < data.Length && (data[end] & 0xc0) == 0x80) end++;
            else if (_format.Encoding.CodePage is 1200 or 1201 && ((offset + end) & 1) != 0) end++;
            data = data[..Math.Min(end, data.Length)];
        }

        var text = await Task.Run(() => _format.DecodePage(data, offset, offset + data.Length >= _size), effectiveToken);
        effectiveToken.ThrowIfCancellationRequested();
        if (expectedSeq.HasValue && expectedSeq.Value != _pageLoadSeq) return;

        _offset = offset;
        // 大文件未索引位置不伪造绝对行号（v2.0 §3.3）
        _viewer.Display(text, showLineNumbers: false, scrollToEnd: scrollToEnd);
        _ = PrefetchAsync(offset);
        _syncingPosition = true;
        try { _position.Value = MaxPageOffset <= 0 ? 100 : 100d * offset / MaxPageOffset; }
        finally { _syncingPosition = false; }
    }

    private Task<byte[]> CachedRangeAsync(long offset, int count, CancellationToken token) =>
        _budget.Blocks.ReadAsync(_documentId, _generation, _context, _path, offset, count, _life.Token, token);

    private void InvalidatePages()
    {
        _prefetch?.Cancel();
        _generation++;
        _budget.Blocks.Drop(_documentId);
        _lines.Clear();
        _lines[1] = 0;
    }

    private async Task PrefetchAsync(long offset)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _prefetch = work;
        try
        {
            await Task.Delay(250, work.Token);
            // v2.0 §3.2 预读：前 2 块、后 1 块（256 KiB）
            foreach (var distance in new[] { 262144L, 524288L, -262144L })
            {
                long next = offset + distance;
                if (Suspended || next < 0 || next >= _size) continue;
                await CachedRangeAsync(next, 1, work.Token);
            }
        }
        catch (Exception) { }
        finally { if (_prefetch == work) _prefetch = null; }
    }

    private async Task JumpLineAsync()
    {
        if (_mode != "large") { await JumpAsync(); return; }
        if (!long.TryParse(_jump.Text, out var target) || target < 1) throw new ArgumentException("请输入从 1 开始的行号。");
        if (!await _context.ConfirmAsync("从已知行号扫描至目标行？可点击停止取消。", _life.Token)) return;
        _search?.Cancel();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _search = work;
        UpdateStopButtonVisibility();
        try
        {
            var anchor = _lines.Last(pair => pair.Key <= target);
            long line = anchor.Key, pos = anchor.Value;
            int unit = _format.Encoding.CodePage is 1200 or 1201 ? 2 : 1;
            bool previousCr = false;
            while (pos < _size && line < target)
            {
                var bytes = await CachedRangeAsync(pos, 262144, work.Token);
                if (bytes.Length < unit) break;
                int n = 0;
                for (; n + unit <= bytes.Length; n += unit)
                {
                    int ch = unit == 1 ? bytes[n] : _format.Encoding.CodePage == 1200
                        ? bytes[n] | bytes[n + 1] << 8 : bytes[n] << 8 | bytes[n + 1];
                    if (previousCr && ch != 10)
                    {
                        line++;
                        if (line == target) break;
                    }
                    previousCr = ch == 13;
                    if (ch != 10) continue;
                    line++;
                    long start = pos + n + unit;
                    if ((line - 1) % 1024 == 0 && _lines.Count < 16384) _lines[line] = start;
                    if (line == target) { n += unit; break; }
                }
                pos += n;
                UpdateStatus($"索引至第 {line:N0} 行");
            }
            if (previousCr && pos == _size && line < target) line++;
            if (line < target) { UpdateStatus("已到文件末尾"); return; }
            await MoveAsync(pos);
        }
        finally
        {
            if (_search == work) _search = null;
            UpdateStopButtonVisibility();
        }
    }

    private Task JumpAsync()
    {
        var v = _jump.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(v)) return Task.CompletedTask;
        if (_mode is "view" or "follow")
        {
            if (int.TryParse(v, out var line) && line >= 1) _viewer.ScrollToRow(line - 1);
            return Task.CompletedTask;
        }
        long offset = v.EndsWith('%') ? (long)(decimal.Parse(v[..^1], CultureInfo.InvariantCulture) / 100 * _size)
            : v.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(v[2..], 16) : long.Parse(v);
        return MoveAsync(Math.Clamp(offset, 0, Math.Max(0, _size - 1)));
    }

    private async Task SearchAsync()
    {
        var needle = _find.Text;
        if (string.IsNullOrEmpty(needle) || _loading) return;
        if (_mode is "view" or "follow")
        {
            var foundRow = _viewer.FindNextRow(needle, _viewer.SelectedRow + 1);
            if (foundRow >= 0) { _viewer.ScrollToRow(foundRow); UpdateStatus($"命中第 {foundRow + 1} 行"); }
            else UpdateStatus("未找到匹配项");
            return;
        }

        if (!await _context.ConfirmAsync("从当前位置流式搜索至文件末尾？这将产生远程读取流量。", _life.Token)) return;
        _search?.Cancel();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _search = work;
        UpdateStopButtonVisibility();
        try
        {
            var pattern = _format.Encoding.GetBytes(needle);
            if (pattern.Length is 0 or > 4096) throw new ArgumentException("搜索模式须为 1–4096 字节。");
            byte[] tail = [];
            for (long pos = _offset; pos < _size;)
            {
                var chunk = await _context.ReadRangeAsync(_path, pos, 262144, work.Token);
                work.Token.ThrowIfCancellationRequested();
                if (chunk.Length == 0) break;
                byte[] combined = [.. tail, .. chunk];
                int at = combined.AsSpan().IndexOf(pattern);
                if (at >= 0) { await MoveAsync(pos - tail.Length + at); return; }
                tail = combined[^Math.Min(pattern.Length - 1, combined.Length)..];
                pos += chunk.Length;
                UpdateStatus($"搜索至 {pos:N0} B");
            }
            UpdateStatus("未找到匹配项");
        }
        finally
        {
            if (_search == work) _search = null;
            UpdateStopButtonVisibility();
        }
    }

    private void StartFollow()
    {
        var work = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _follow = work;
        UpdateStopButtonVisibility();
        _ = FollowAsync(work);
    }

    private async Task FollowAsync(CancellationTokenSource work)
    {
        long next = Math.Max(0, _size - Page);
        DateTime? lastTime = null;
        var decoder = _format.Encoding.GetDecoder();
        var ringLines = new Queue<string>();
        var totalChars = 0;
        var partial = new StringBuilder();

        try
        {
            while (!work.IsCancellationRequested)
            {
                var retryDelayMs = 1000;
                if (!Suspended)
                {
                    try
                    {
                        var stat = await _context.StatAsync(_path, work.Token);
                        if (stat.Length < next || (stat.Length == next && lastTime != null && stat.ModifiedUtc != lastTime))
                        {
                            next = 0;
                            decoder.Reset();
                            ringLines.Clear();
                            partial.Clear();
                            totalChars = 0;
                            ringLines.Enqueue("〔文件截断或替换，日志可能有缺口〕");
                        }

                        var toRead = (int)Math.Min(Page, Math.Max(0, stat.Length - next));
                        if (toRead > 0)
                        {
                            var chunk = await _context.ReadRangeAsync(_path, next, toRead, work.Token);
                            work.Token.ThrowIfCancellationRequested();
                            if (chunk.Length > 0)
                            {
                                var charCount = decoder.GetCharCount(chunk, 0, chunk.Length, false);
                                var chars = new char[Math.Max(charCount, _format.Encoding.GetMaxCharCount(chunk.Length))];
                                decoder.Convert(chunk, chars, false, out _, out int used, out _);
                                partial.Append(chars, 0, used);
                                var text = partial.ToString().Replace("\r\n", "\n").Replace('\r', '\n');
                                var maxFollowChars = MaxFollowBytes / 2;
                                var parts = text.Split('\n');
                                partial.Clear();
                                var tailPart = parts[^1];
                                if (tailPart.Length > maxFollowChars)
                                {
                                    tailPart = tailPart[^maxFollowChars..];
                                }
                                partial.Append(tailPart);
                                for (int i = 0; i < parts.Length - 1; i++)
                                {
                                    var line = parts[i].Length > maxFollowChars ? parts[i][^maxFollowChars..] : parts[i];
                                    ringLines.Enqueue(line);
                                    totalChars += line.Length + 1;
                                }
                                while (ringLines.Count > MaxFollowLines || (ringLines.Count > 0 && totalChars + partial.Length > maxFollowChars))
                                {
                                    totalChars -= ringLines.Dequeue().Length + 1;
                                }

                                var display = partial.Length > 0
                                    ? string.Join('\n', ringLines.Append(partial.ToString()))
                                    : string.Join('\n', ringLines);
                                _viewer.Display(display, showLineNumbers: false, scrollToEnd: true);
                                next += chunk.Length;
                            }
                        }

                        _size = stat.Length;
                        lastTime = stat.ModifiedUtc;
                        UpdateStatus();
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        // 瞬时网络/SFTP 异常不自动终止监听，3 秒后自动重试
                        UpdateStatus($"监听异常，3 秒后重试：{ex.Message}");
                        retryDelayMs = 3000;
                    }
                }

                await Task.Delay(retryDelayMs, work.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_follow == work) _follow = null;
            work.Dispose();
            UpdateStopButtonVisibility();
        }
    }

    public Task<bool> CanCloseAsync() => Task.FromResult(true);

    public void Dispose()
    {
        _reservation?.Dispose();
        _life.Cancel();
        _budget.Blocks.Drop(_documentId);
        _life.Dispose();
    }
}
