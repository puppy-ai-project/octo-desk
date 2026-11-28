using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OctoDesk.Applications.Abstractions;
using SkiaSharp;
using Path = System.IO.Path;

namespace ImageViewer;

public sealed class Application : IOctoApplication
{
    private readonly SemaphoreSlim _slots = new(2);
    private readonly DecodeBudget _budget = new();
    private readonly ImageCache _cache = new();

    public ValueTask<IAppInstance> CreateAsync(AppLaunchRequest request, IAppInstanceContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IAppInstance>(new Viewer(request, context, _slots, _budget, _cache));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class DecodeBudget
{
    private long _reserved;
    public void Reserve(long bytes)
    {
        if (Interlocked.Add(ref _reserved, bytes) <= 256L << 20) return;
        Release(bytes);
        throw new IOException("图片内存预算已用尽，请关闭其他图片窗口。");
    }
    public void Release(long bytes) => Interlocked.Add(ref _reserved, -bytes);
}

internal sealed class Viewer : IAppInstance
{
    private static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".heic", ".heif"];

    private static readonly IBrush ActiveToggleBg = new SolidColorBrush(Color.Parse("#A8D1FF"));
    private static readonly IBrush FabBg = new SolidColorBrush(Color.Parse("#8C1C2029"));

    private readonly AppLaunchRequest _request;
    private readonly IAppInstanceContext _context;
    private readonly SemaphoreSlim _slots;
    private readonly DecodeBudget _budget;
    private readonly ImageCache _cache;
    private readonly string[] _files;
    private readonly CancellationTokenSource _lifetime = new();

    private CancellationTokenSource? _prefetch;
    private CancellationTokenSource? _loading;
    private bool _prefetchEnabled = true;
    private bool _suspended;
    private long _reservation;
    private string? _path;
    private bool _started;
    private bool _fullscreen;

    private readonly Grid _root = new() { Focusable = true };
    private readonly Grid _titleBarContent = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ImageViewport _viewport = new();
    private readonly TextBlock _headerFileName = new()
    {
        FontSize = 12.5,
        FontWeight = FontWeight.Medium,
        TextTrimming = TextTrimming.CharacterEllipsis,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button _prevTitleBtn;
    private readonly Button _nextTitleBtn;
    private readonly Button _galleryToggleBtn;
    private readonly Button _checkerToggleBtn;
    private readonly Button _infoToggleBtn;
    private readonly RotationSlider _rotateSlider;
    private readonly Button _rotateAngleBtn;
    private bool _syncingRotateSlider;
    private readonly Button _prevFab;
    private readonly Button _nextFab;
    private readonly Border _galleryBorder;
    private readonly StackPanel _galleryPanel = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _infoCard;
    private readonly TextBlock _infoName = new() { FontSize = 11.5, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _infoDim = new() { FontSize = 11.5, Foreground = Brushes.White };
    private readonly TextBlock _infoFormat = new() { FontSize = 11.5, Foreground = Brushes.White };
    private readonly TextBlock _infoSize = new() { FontSize = 11.5, Foreground = Brushes.White };
    private readonly TextBlock _infoPath = new() { FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#CBD5E1")), TextWrapping = TextWrapping.Wrap };
    private readonly Border _loadingOverlay;
    private readonly TextBlock _loadingSubtext = new() { FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#94A3B8")), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border _errorOverlay;
    private readonly TextBlock _errorText = new() { FontSize = 12.5, Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _status = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _zoomText = new() { Text = "100%", Width = 48, TextAlignment = TextAlignment.Center, FontSize = 11.5, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };

    public Viewer(AppLaunchRequest request, IAppInstanceContext context, SemaphoreSlim slots, DecodeBudget budget, ImageCache cache)
    {
        _request = request;
        _context = context;
        _slots = slots;
        _budget = budget;
        _cache = cache;
        _path = request.RemotePath;
        _files = request.DirectorySnapshot
            .Where(path => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .ToArray();

        // 1. 构建与红绿灯同行的单层一体化标题栏工具栏（完全参考 chu-image 原图风格）
        _titleBarContent.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        _titleBarContent.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };

        // 组 1：信息 / 导出下载（已按要求移除“选择并打开远程图片”按钮）
        _infoToggleBtn = CreateIconButton(
            "M4 6a2 2 0 0 1 2-2h12a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6zm4 3.5a1.5 1.5 0 1 0 0 .01M4 16l4.5-4.5 3.5 3.5 2.5-2.5L20 17",
            "#0EA5E9", "图片信息 (I)", () =>
            {
                if (_infoCard is not null) _infoCard.IsVisible = !_infoCard.IsVisible;
                UpdateToggleHighlights();
            });
        toolbar.Children.Add(_infoToggleBtn);
        toolbar.Children.Add(CreateIconButton(
            "M12 4v11m0 0l-4-4m4 4l4-4M4 19h16",
            "#0284C7", "下载原图到宿主机", () => _ = DownloadAsync()));

        toolbar.Children.Add(CreateTitleSeparator());

        // 组 2：上一张 / 下一张（跟随主题前景色，深浅色模式均保持高对比度）
        _prevTitleBtn = CreateIconButton("M15 18l-6-6 6-6", "TextBrush", "上一张 (←)", () => Navigate(-1));
        _nextTitleBtn = CreateIconButton("M9 18l6-6-6-6", "TextBrush", "下一张 (→)", () => Navigate(1));
        toolbar.Children.Add(_prevTitleBtn);
        toolbar.Children.Add(_nextTitleBtn);

        toolbar.Children.Add(CreateTitleSeparator());

        // 组 3：逆时针旋转 / 顺时针旋转 / 水平翻转 / 垂直翻转
        toolbar.Children.Add(CreateIconButton(
            "M3 12a9 9 0 1 0 3-6.7L3 8M3 3v5h5",
            "#0284C7", "逆时针旋转 90°", _viewport.RotateLeft));
        toolbar.Children.Add(CreateIconButton(
            "M21 12a9 9 0 1 1-3-6.7L21 8M21 3v5h-5",
            "#0284C7", "顺时针旋转 90° (R)", _viewport.Rotate));
        toolbar.Children.Add(CreateIconButton(
            "M12 4v16M8 7l-4 5 4 5V7zm8 0l4 5-4 5V7z",
            "#7C3AED", "水平翻转", _viewport.ToggleFlipHorizontal));
        toolbar.Children.Add(CreateIconButton(
            "M4 12h16M7 8l5-4 5 4H7zm0 8l5 4 5-4H7z",
            "#7C3AED", "垂直翻转", _viewport.ToggleFlipVertical));

        toolbar.Children.Add(CreateTitleSeparator());

        // 组 4：刷新 / 胶片栏 / 棋盘格
        toolbar.Children.Add(CreateIconButton(
            "M21 12a9 9 0 1 1-2.6-6.4L21 8M21 3v5h-5",
            "#0284C7", "刷新原图", () => _ = LoadAsync(refresh: true)));
        _galleryToggleBtn = CreateIconButton(
            "M3 5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5zm0 10h18M9 15v6M15 15v6",
            "#0284C7", "显示/隐藏底部胶片栏 (G)", () =>
            {
                if (_galleryBorder is not null) _galleryBorder.IsVisible = !_galleryBorder.IsVisible;
                UpdateToggleHighlights();
            });
        toolbar.Children.Add(_galleryToggleBtn);
        _checkerToggleBtn = CreateIconButton(
            "M4 4h16v16H4zM4 12h16M12 4v16",
            "#0284C7", "切换透明棋盘格背景", () =>
            {
                _viewport.ToggleCheckerboard();
                UpdateToggleHighlights();
            });
        toolbar.Children.Add(_checkerToggleBtn);

        Grid.SetColumn(toolbar, 0);
        _titleBarContent.Children.Add(toolbar);

        // 右侧文件名（跟随主题前景色，留白区域自然可拖动虚拟窗口）
        _headerFileName.Bind(TextBlock.ForegroundProperty, _headerFileName.GetResourceObservable("TextBrush"));
        _headerFileName.Margin = new Thickness(12, 0, 4, 0);
        Grid.SetColumn(_headerFileName, 1);
        _titleBarContent.Children.Add(_headerFileName);

        // 2. 主内容区（跟随宿主主题背景 + 画布 + 悬浮翻页 + 自由旋转滑条 + 胶片栏 + 底栏）
        _root.Bind(Panel.BackgroundProperty, _root.GetResourceObservable("DesktopBrush"));
        _root.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star));
        _root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        _root.RowDefinitions.Add(new RowDefinition(34, GridUnitType.Pixel));

        var stage = new Grid();
        stage.Children.Add(_viewport);

        _prevFab = CreateNavFab("M15 18l-6-6 6-6", "上一张 (←)", HorizontalAlignment.Left, new Thickness(14, 0, 0, 0), () => Navigate(-1));
        _nextFab = CreateNavFab("M9 18l6-6-6-6", "下一张 (→)", HorizontalAlignment.Right, new Thickness(0, 0, 14, 0), () => Navigate(1));
        stage.Children.Add(_prevFab);
        stage.Children.Add(_nextFab);

        _infoCard = BuildInfoCard();
        stage.Children.Add(_infoCard);

        _loadingOverlay = BuildLoadingOverlay();
        stage.Children.Add(_loadingOverlay);

        _errorOverlay = BuildErrorOverlay();
        stage.Children.Add(_errorOverlay);

        Grid.SetRow(stage, 0);
        _root.Children.Add(stage);

        // 3. 可折叠底部胶片导航栏
        _galleryBorder = new Border
        {
            IsVisible = false,
            Height = 42,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(8, 4),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _galleryPanel
            }
        };
        _galleryBorder.Bind(Border.BackgroundProperty, _galleryBorder.GetResourceObservable("SurfaceSecondaryBrush"));
        _galleryBorder.Bind(Border.BorderBrushProperty, _galleryBorder.GetResourceObservable("BorderBrushToken"));
        Grid.SetRow(_galleryBorder, 1);
        _root.Children.Add(_galleryBorder);
        BuildGalleryStrip();

        // 4. 底部 32px 高精密状态、常驻旋转滑条与缩放控制栏（跟随宿主浅/深主题）
        (_rotateSlider, _rotateAngleBtn) = CreateBottomRotateControls();
        var bottomBar = BuildBottomBar();
        Grid.SetRow(bottomBar, 2);
        _root.Children.Add(bottomBar);

        _viewport.ViewStateChanged += () =>
        {
            _zoomText.Text = $"{_viewport.CurrentZoomPercent}%";
            var deg = Math.Round(_viewport.RotationDegrees);
            _rotateAngleBtn.Content = $"{deg:0}°";
            if (!_syncingRotateSlider && Math.Abs(_rotateSlider.Value - deg) > 0.1)
            {
                _syncingRotateSlider = true;
                _rotateSlider.Value = Math.Clamp(deg, -180, 180);
                _syncingRotateSlider = false;
            }
        };
        UpdateNavChrome();
        UpdateToggleHighlights();

        _root.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _viewport.Focus());
        _root.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || e.Source is TextBox) return;
            switch (e.Key)
            {
                case Key.Left: Navigate(-1); break;
                case Key.Right: Navigate(1); break;
                case Key.Up: case Key.Add: case Key.OemPlus: _viewport.Zoom(1.25); break;
                case Key.Down: case Key.Subtract: case Key.OemMinus: _viewport.Zoom(0.8); break;
                case Key.D0: case Key.NumPad0: _viewport.Fit(); break;
                case Key.D1: case Key.NumPad1: _viewport.ActualSize(); break;
                case Key.R: _viewport.Rotate(); break;
                case Key.I: _infoCard.IsVisible = !_infoCard.IsVisible; UpdateToggleHighlights(); break;
                case Key.G: _galleryBorder.IsVisible = !_galleryBorder.IsVisible; UpdateToggleHighlights(); break;
                case Key.Escape when _infoCard.IsVisible: _infoCard.IsVisible = false; UpdateToggleHighlights(); break;
                case Key.Escape when _fullscreen: _context.SetMaximized(_fullscreen = false); break;
                default: return;
            }
            e.Handled = true;
        };
    }

    public Guid InstanceId => _request.InstanceId;

    public Control? CreateTitleBarContent() => _titleBarContent;

    public Control CreateView()
    {
        if (!_started) { _started = true; _ = LoadAsync(); }
        return _root;
    }

    private Border BuildBottomBar()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        _status.Bind(TextBlock.ForegroundProperty, _status.GetResourceObservable("MutedBrush"));
        Grid.SetColumn(_status, 0);
        grid.Children.Add(_status);

        // 底部居中常驻自由旋转滑条（水平 + 垂直居中，点击角度值一键归零 0°）
        var rotateGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        rotateGroup.Children.Add(_rotateSlider);
        rotateGroup.Children.Add(_rotateAngleBtn);
        Grid.SetColumn(rotateGroup, 1);
        grid.Children.Add(rotateGroup);

        _zoomText.Bind(TextBlock.ForegroundProperty, _zoomText.GetResourceObservable("TextBrush"));

        var zoomGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        zoomGroup.Children.Add(CreateSubtleBottomButton("−", "缩小 (-)", () => _viewport.Zoom(0.8)));
        zoomGroup.Children.Add(_zoomText);
        zoomGroup.Children.Add(CreateSubtleBottomButton("+", "放大 (+)", () => _viewport.Zoom(1.25)));
        zoomGroup.Children.Add(CreateTitleSeparator());
        zoomGroup.Children.Add(CreateSubtleBottomButton("适应", "适应窗口 (0)", _viewport.Fit));
        zoomGroup.Children.Add(CreateSubtleBottomButton("1:1", "原始像素 (1)", _viewport.ActualSize));
        Grid.SetColumn(zoomGroup, 2);
        grid.Children.Add(zoomGroup);

        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 0),
            Child = grid
        };
        bar.Bind(Border.BackgroundProperty, bar.GetResourceObservable("SurfaceSecondaryBrush"));
        bar.Bind(Border.BorderBrushProperty, bar.GetResourceObservable("BorderBrushToken"));
        return bar;
    }

    private (RotationSlider Slider, Button AngleBtn) CreateBottomRotateControls()
    {
        var slider = new RotationSlider
        {
            Width = 156,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(slider, "拖动滑动条自由旋转图片角度 (-180° ~ 180°)");

        var angleBtn = CreateSubtleBottomButton("0°", "点击重置旋转角度为 0°", () => _viewport.SetRotationDegrees(0));
        angleBtn.Width = 42;
        angleBtn.HorizontalContentAlignment = HorizontalAlignment.Center;

        slider.ValueChanged += value =>
        {
            if (_syncingRotateSlider) return;
            _syncingRotateSlider = true;
            _viewport.SetRotationDegrees(value);
            angleBtn.Content = $"{Math.Round(value):0}°";
            _syncingRotateSlider = false;
        };

        return (slider, angleBtn);
    }

    private Border BuildInfoCard()
    {
        var muted = new SolidColorBrush(Color.Parse("#94A3B8"));
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        header.Children.Add(new TextBlock { Text = "图片信息", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
        var closeBtn = new Button
        {
            Content = "✕",
            Background = Brushes.Transparent,
            Foreground = muted,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 1),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        closeBtn.Click += (_, _) => { _infoCard.IsVisible = false; UpdateToggleHighlights(); };
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);

        var rows = new Grid();
        rows.ColumnDefinitions.Add(new ColumnDefinition(56, GridUnitType.Pixel));
        rows.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        void AddRow(int r, string label, TextBlock value)
        {
            rows.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var lbl = new TextBlock { Text = label, FontSize = 11.5, Foreground = muted, Margin = new Thickness(0, 2, 8, 2) };
            value.Margin = new Thickness(0, 2, 0, 2);
            Grid.SetRow(lbl, r); Grid.SetColumn(lbl, 0);
            Grid.SetRow(value, r); Grid.SetColumn(value, 1);
            rows.Children.Add(lbl);
            rows.Children.Add(value);
        }
        AddRow(0, "文件名", _infoName);
        AddRow(1, "尺寸", _infoDim);
        AddRow(2, "格式", _infoFormat);
        AddRow(3, "大小", _infoSize);
        AddRow(4, "路径", _infoPath);

        var copyBtn = new Button
        {
            Content = "复制远程路径",
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Color.Parse("#24FFFFFF")),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4),
            FontSize = 11.5,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        copyBtn.Click += (_, _) => _ = CopyCurrentPathAsync();

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(header);
        stack.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#22FFFFFF")) });
        stack.Children.Add(rows);
        stack.Children.Add(copyBtn);

        return new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 14, 0),
            Width = 300,
            Background = new SolidColorBrush(Color.Parse("#EB222630")),
            BorderBrush = new SolidColorBrush(Color.Parse("#36FFFFFF")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14),
            Child = stack
        };
    }

    private Border BuildLoadingOverlay()
    {
        var title = new TextBlock { Text = "正在加载图片…", FontSize = 12.5, FontWeight = FontWeight.Medium, HorizontalAlignment = HorizontalAlignment.Center };
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("TextBrush"));
        _loadingSubtext.Bind(TextBlock.ForegroundProperty, _loadingSubtext.GetResourceObservable("MutedBrush"));

        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(title);
        stack.Children.Add(_loadingSubtext);

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 12),
            Child = stack
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("SurfaceBrush"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("BorderBrushToken"));

        return new Border
        {
            IsVisible = false,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Child = card
        };
    }

    private Border BuildErrorOverlay()
    {
        var title = new TextBlock { Text = "无法显示图片", FontSize = 14, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("DangerTextBrush"));
        _errorText.Bind(TextBlock.ForegroundProperty, _errorText.GetResourceObservable("TextBrush"));

        var stack = new StackPanel { Spacing = 10, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(title);
        stack.Children.Add(_errorText);
        var retry = new Button
        {
            Content = "重试加载",
            Background = new SolidColorBrush(Color.Parse("#2563EB")),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(14, 6),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        retry.Click += (_, _) => _ = LoadAsync(refresh: true);
        stack.Children.Add(retry);

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(24, 18),
            Child = stack
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("SurfaceBrush"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("BorderBrushToken"));

        return new Border
        {
            IsVisible = false,
            Background = Brushes.Transparent,
            Padding = new Thickness(24),
            Child = card
        };
    }

    private void BuildGalleryStrip()
    {
        _galleryPanel.Children.Clear();
        foreach (var file in _files)
        {
            var capturedPath = file;
            var name = capturedPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? capturedPath;
            var btn = new Button
            {
                Tag = capturedPath,
                Content = name,
                Padding = new Thickness(10, 3.5),
                CornerRadius = new CornerRadius(6),
                FontSize = 11.5,
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Click += (_, _) => { _path = capturedPath; _ = LoadAsync(); };
            _galleryPanel.Children.Add(btn);
        }
    }

    private void UpdateToggleHighlights()
    {
        _galleryToggleBtn.Background = _galleryBorder.IsVisible ? ActiveToggleBg : Brushes.Transparent;
        _checkerToggleBtn.Background = _viewport.ShowCheckerboard ? ActiveToggleBg : Brushes.Transparent;
        _infoToggleBtn.Background = _infoCard.IsVisible ? ActiveToggleBg : Brushes.Transparent;
    }

    private void UpdateNavChrome()
    {
        var index = Array.IndexOf(_files, _path);
        var fileName = string.IsNullOrEmpty(_path)
            ? "图片查看器"
            : _path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? _path;

        _headerFileName.Text = _files.Length > 1 && index >= 0
            ? $"{fileName}  ({index + 1}/{_files.Length})"
            : fileName;

        var canPrev = index > 0;
        var canNext = index >= 0 && index < _files.Length - 1;
        _prevTitleBtn.IsEnabled = canPrev;
        _nextTitleBtn.IsEnabled = canNext;
        _prevTitleBtn.Opacity = canPrev ? 1.0 : 0.35;
        _nextTitleBtn.Opacity = canNext ? 1.0 : 0.35;
        _prevFab.IsVisible = canPrev;
        _nextFab.IsVisible = canNext;

        foreach (var child in _galleryPanel.Children)
        {
            if (child is Button { Tag: string p } btn)
            {
                var active = string.Equals(p, _path, StringComparison.Ordinal);
                btn.Background = active ? new SolidColorBrush(Color.Parse("#2563EB")) : Brushes.Transparent;
                if (active)
                {
                    btn.Foreground = Brushes.White;
                    btn.BorderBrush = new SolidColorBrush(Color.Parse("#2563EB"));
                }
                else
                {
                    btn.Bind(Button.ForegroundProperty, btn.GetResourceObservable("TextBrush"));
                    btn.Bind(Button.BorderBrushProperty, btn.GetResourceObservable("BorderBrushToken"));
                }
            }
        }
    }

    private static Button CreateIconButton(string pathData, string strokeHexOrResource, string tip, Action onClick)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            StrokeThickness = 1.9,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        if (strokeHexOrResource.StartsWith('#'))
        {
            path.Stroke = new SolidColorBrush(Color.Parse(strokeHexOrResource));
        }
        else
        {
            path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, path.GetResourceObservable(strokeHexOrResource));
        }
        var btn = new Button
        {
            Classes = { "toolbar-icon" },
            Width = 28,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new Viewbox { Width = 15, Height = 15, Child = path }
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateSubtleBottomButton(string text, string tip, Action onClick)
    {
        var btn = new Button
        {
            Classes = { "flat" },
            Content = text,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2),
            MinHeight = 22,
            FontSize = 11.5,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Bind(Button.ForegroundProperty, btn.GetResourceObservable("TextBrush"));
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateNavFab(string pathData, string tip, HorizontalAlignment alignment, Thickness margin, Action onClick)
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = Brushes.White,
            StrokeThickness = 2.2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        var btn = new Button
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            Background = FabBg,
            BorderBrush = new SolidColorBrush(Color.Parse("#33FFFFFF")),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin,
            Padding = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new Viewbox { Width = 15, Height = 15, Child = icon }
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border CreateTitleSeparator()
    {
        var sep = new Border
        {
            Width = 1,
            Height = 14,
            Margin = new Thickness(4, 0),
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center
        };
        sep.Bind(Border.BackgroundProperty, sep.GetResourceObservable("BorderBrushToken"));
        return sep;
    }

    private async Task PickAndOpenAsync()
    {
        try
        {
            var picked = await _context.PickFileAsync(Extensions, _lifetime.Token);
            if (!string.IsNullOrEmpty(picked))
            {
                _path = picked;
                await LoadAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task CopyCurrentPathAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(_root)?.Clipboard;
            if (clipboard is not null && !string.IsNullOrEmpty(_path))
            {
                await clipboard.SetTextAsync(_path);
            }
        }
        catch { }
    }

    private void Navigate(int step)
    {
        var index = Array.IndexOf(_files, _path);
        if (index < 0 || index + step < 0 || index + step >= _files.Length) return;
        _path = _files[index + step];
        _ = LoadAsync();
    }

    private async Task DownloadAsync()
    {
        try { if (_path != null) await _context.DownloadAsync(_path, _lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task LoadAsync(bool refresh = false)
    {
        _prefetch?.Cancel();
        _loading?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _loading = request;
        var token = request.Token;
        _viewport.Replace(null);
        _budget.Release(Interlocked.Exchange(ref _reservation, 0));

        UpdateNavChrome();
        _loadingSubtext.Text = _path ?? string.Empty;
        _loadingOverlay.IsVisible = true;
        _errorOverlay.IsVisible = false;
        _status.Text = "正在加载…";

        try
        {
            var path = _path ?? await _context.PickFileAsync(Extensions, token);
            token.ThrowIfCancellationRequested();
            if (path is null)
            {
                _loadingOverlay.IsVisible = false;
                _status.Text = "未选择图片";
                return;
            }

            _path = path;
            UpdateNavChrome();
            _loadingSubtext.Text = path;

            await _slots.WaitAsync(token);
            try
            {
                await using var stream = await _cache.ReadAsync(_request, _context, path, refresh, false, token);
                var fileSize = stream.Length;
                var decoded = await Task.Run(() => Decode(stream), token);
                if (token.IsCancellationRequested)
                {
                    decoded.Image.Dispose();
                    _budget.Release(decoded.Bytes);
                    return;
                }

                _reservation = decoded.Bytes;
                var bitmap = decoded.Image;
                _viewport.Replace(bitmap, decoded.Origin, decoded.OriginalWidth);

                var fileName = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
                var sizeText = FormatSize(fileSize);
                var preview = bitmap.PixelSize.Width != decoded.OriginalWidth ? " · 降采样预览" : "";

                _loadingOverlay.IsVisible = false;
                _errorOverlay.IsVisible = false;
                _status.Text = $"{decoded.OriginalWidth} × {decoded.OriginalHeight}  ·  {decoded.Format}  ·  {sizeText}{preview}";
                _zoomText.Text = $"{_viewport.CurrentZoomPercent}%";

                _infoName.Text = fileName;
                _infoDim.Text = $"{decoded.OriginalWidth} × {decoded.OriginalHeight} px{preview}";
                _infoFormat.Text = decoded.Format.ToString();
                _infoSize.Text = sizeText;
                _infoPath.Text = path;
            }
            finally { _slots.Release(); }

            if (!token.IsCancellationRequested && !_suspended && _prefetchEnabled) _ = PrefetchAsync(path);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _loadingOverlay.IsVisible = false;
                _errorText.Text = ex.Message;
                _errorOverlay.IsVisible = true;
                _status.Text = $"加载失败：{ex.Message}";
            }
        }
        finally { if (ReferenceEquals(_loading, request)) _loading = null; }
    }

    private async Task PrefetchAsync(string path)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _prefetch = work;
        try
        {
            await Task.Delay(350, work.Token);
            var index = Array.IndexOf(_files, path);
            if (index < 0) return;
            foreach (var neighbor in new[] { index + 1, index - 1 })
            {
                if (neighbor < 0 || neighbor >= _files.Length) continue;
                if (!await _slots.WaitAsync(0, work.Token)) return;
                try
                {
                    await using var data = await _cache.ReadAsync(_request, _context, _files[neighbor], false, true, work.Token);
                }
                finally { _slots.Release(); }
            }
        }
        catch (Exception) { }
        finally { if (ReferenceEquals(_prefetch, work)) _prefetch = null; }
    }

    private (Bitmap Image, long Bytes, SKEncodedOrigin Origin, int OriginalWidth, int OriginalHeight, SKEncodedImageFormat Format) Decode(Stream stream)
    {
        using var decoded = ImageDecoder.Decode(stream, _budget);
        var pixels = decoded.Pixels;
        var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, pixels.GetPixels(),
            new PixelSize(pixels.Width, pixels.Height), new Vector(96, 96), pixels.RowBytes);
        return (bitmap, decoded.TransferReservation(), decoded.Origin, decoded.Original.Width, decoded.Original.Height, decoded.Format);
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):F2} MB"
        : bytes >= 1024 ? $"{bytes / 1024.0:F1} KB"
        : $"{bytes} B";

    public ValueTask<bool> CanCloseAsync(CancellationToken ct) => ValueTask.FromResult(true);

    public ValueTask SetVisualSuspendedAsync(bool suspended, CancellationToken ct)
    {
        _suspended = suspended;
        if (suspended) _prefetch?.Cancel();
        _viewport.IsVisible = !suspended;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _viewport.Replace(null);
        _budget.Release(Interlocked.Exchange(ref _reservation, 0));
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 像素级垂直居中的自绘自由旋转滑条（-180° ~ +180°，带中心 0° 刻度与柔和蓝圆点）。
/// </summary>
internal sealed class RotationSlider : Control
{
    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#4494A3B8"));
    private static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#3478F6"));
    private static readonly IBrush ThumbBorderBrush = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IPen ThumbPen = new Pen(ThumbBorderBrush, 1.5);

    private double _value;
    private bool _dragging;

    public RotationSlider()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ClipToBounds = false;
    }

    public event Action<double>? ValueChanged;

    public double Value
    {
        get => _value;
        set
        {
            var clamped = Math.Clamp(value, -180, 180);
            if (Math.Abs(clamped - _value) < 0.01) return;
            _value = clamped;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 16 || h <= 0) return;

        const double pad = 7;
        const double trackH = 3.5;
        var cy = h * 0.5;
        var trackLeft = pad;
        var trackRight = w - pad;
        var trackW = Math.Max(1, trackRight - trackLeft);
        var centerX = trackLeft + trackW * 0.5;

        // 完整背景轨道
        context.DrawRectangle(TrackBrush, null, new RoundedRect(new Rect(trackLeft, cy - trackH * 0.5, trackW, trackH), trackH * 0.5));

        // 中心 0° 微刻度
        context.DrawRectangle(TrackBrush, null, new Rect(centerX - 0.75, cy - 5, 1.5, 10));

        // 从中心 0° 到当前角度的高亮段
        var norm = (_value + 180.0) / 360.0;
        var thumbX = trackLeft + norm * trackW;
        var fillLeft = Math.Min(centerX, thumbX);
        var fillW = Math.Abs(thumbX - centerX);
        if (fillW > 0.5)
        {
            context.DrawRectangle(ActiveBrush, null, new RoundedRect(new Rect(fillLeft, cy - trackH * 0.5, fillW, trackH), trackH * 0.5));
        }

        // 完整垂直居中圆点
        context.DrawEllipse(ActiveBrush, ThumbPen, new Point(thumbX, cy), 6, 6);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        e.Pointer.Capture(this);
        UpdateFromPointer(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!_dragging) return;
        UpdateFromPointer(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => _dragging = false;

    private void UpdateFromPointer(double x)
    {
        const double pad = 7;
        var trackW = Math.Max(1, Bounds.Width - pad * 2);
        var t = Math.Clamp((x - pad) / trackW, 0, 1);
        var deg = Math.Round(t * 360.0 - 180.0);
        // 靠近 0° 时轻微磁吸（±2° 内吸附到 0°）
        if (Math.Abs(deg) <= 2) deg = 0;
        if (Math.Abs(deg - _value) < 0.01) return;
        _value = deg;
        InvalidateVisual();
        ValueChanged?.Invoke(_value);
    }
}
