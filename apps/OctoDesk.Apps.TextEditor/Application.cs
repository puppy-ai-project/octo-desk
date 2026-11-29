using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;
using OctoDesk.Applications.Abstractions;

namespace OctoDesk.Apps.TextEditor;

public sealed class Application : IOctoApplication
{
    private readonly DocumentBudget _budget = new();

    public ValueTask<IAppInstance> CreateAsync(AppLaunchRequest request, IAppInstanceContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IAppInstance>(new Workspace(request, (ITextFileContext)context, _budget));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class Workspace : IAppInstance
{
    private sealed class DocTab
    {
        public required Document Document { get; init; }
        public required Border TabPill { get; init; }
        public required TextBlock TitleText { get; init; }
        public required Border DirtyDot { get; init; }
    }

    private readonly DocumentBudget _budget;
    private readonly AppLaunchRequest _request;
    private readonly ITextFileContext _context;
    private readonly List<DocTab> _tabs = [];
    private DocTab? _activeTab;

    private readonly Grid _titleBarContent = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _root = new();
    private readonly ContentControl _docHost = new();
    private readonly Border _emptyState;
    private readonly CancellationTokenSource _life = new();
    private bool _started;

    public Workspace(AppLaunchRequest request, ITextFileContext context, DocumentBudget budget)
    {
        _budget = budget;
        _request = request;
        _context = context;

        _root.Bind(Panel.BackgroundProperty, _root.GetResourceObservable("SurfaceBrush"));

        // 1. 一体化标题栏：多文档标签页 + 新建打开按钮
        _titleBarContent.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        _titleBarContent.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var tabScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _tabStrip,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(tabScroll, 0);
        _titleBarContent.Children.Add(tabScroll);

        var openBtn = new Button
        {
            Classes = { "toolbar-icon" },
            Width = 26,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(6, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new Viewbox
            {
                Width = 13,
                Height = 13,
                Child = CreatePath("M12 5v14M5 12h14", "TextBrush", 2.0)
            }
        };
        ToolTip.SetTip(openBtn, "打开远程文件");
        openBtn.Click += async (_, _) => await OpenAsync(null, "open");
        Grid.SetColumn(openBtn, 1);
        _titleBarContent.Children.Add(openBtn);

        // 2. 空状态引导页
        var emptyOpenBtn = new Button
        {
            Classes = { "primary" },
            Content = "打开远程文件",
            Height = 32,
            Padding = new Thickness(16, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        emptyOpenBtn.Click += async (_, _) => await OpenAsync(null, "open");

        var emptyTitle = new TextBlock
        {
            Text = "未打开任何文档",
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        emptyTitle.Bind(TextBlock.ForegroundProperty, emptyTitle.GetResourceObservable("TextBrush"));

        var emptySub = new TextBlock
        {
            Text = "支持查看/编辑代码与配置、大文件分页浏览、HEX 十六进制查看与实时日志跟随",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };
        emptySub.Bind(TextBlock.ForegroundProperty, emptySub.GetResourceObservable("MutedBrush"));

        _emptyState = new Border
        {
            IsVisible = false,
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 10,
                Children =
                {
                    new Viewbox { Width = 36, Height = 36, HorizontalAlignment = HorizontalAlignment.Center, Child = CreatePath("M6 2.5L14.2 2.5L19.5 7.8L19.5 19.5C19.5 20.6 18.6 21.5 17.5 21.5L6 21.5C4.9 21.5 4 20.6 4 19.5L4 4.5C4 3.4 4.9 2.5 6 2.5ZM14 2.5L14 8L19.5 8M7.5 12.5L16 12.5M7.5 16L13.5 16", "AccentBrush", 1.7) },
                    emptyTitle,
                    emptySub,
                    emptyOpenBtn
                }
            }
        };

        _root.Children.Add(_docHost);
        _root.Children.Add(_emptyState);
    }

    public Guid InstanceId => _request.InstanceId;

    public Control? CreateTitleBarContent() => _titleBarContent;

    public Control CreateView()
    {
        if (!_started)
        {
            _started = true;
            _ = OpenAsync(_request.RemotePath, _request.Intent);
        }

        return _root;
    }

    private async Task OpenAsync(string? path, string intent)
    {
        try
        {
            path ??= await _context.PickFileAsync([], _life.Token);
            if (path == null || _life.IsCancellationRequested)
            {
                UpdateEmptyState();
                return;
            }

            var fileName = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
            var dirtyDot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                IsVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            dirtyDot.Bind(Border.BackgroundProperty, dirtyDot.GetResourceObservable("AccentBrush"));

            var titleText = new TextBlock
            {
                Text = fileName,
                FontSize = 12,
                MaxWidth = 170,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };

            var closeBtn = new Button
            {
                Classes = { "toolbar-icon" },
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = new TextBlock
                {
                    Text = "×",
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            ToolTip.SetTip(closeBtn, "关闭此文档");

            var tabContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { dirtyDot, titleText, closeBtn }
            };

            var tabPill = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 3, 5, 3),
                Height = 25,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = tabContent
            };
            ToolTip.SetTip(tabPill, path);

            DocTab? docTab = null;
            var doc = new Document(path, _context, _budget, (displayName, isDirty) =>
            {
                titleText.Text = displayName;
                dirtyDot.IsVisible = isDirty;
            });

            docTab = new DocTab
            {
                Document = doc,
                TabPill = tabPill,
                TitleText = titleText,
                DirtyDot = dirtyDot
            };

            tabPill.PointerPressed += (_, e) =>
            {
                if (e.Source is Control c && FindAncestor<Button>(c) is not null) return;
                SelectTab(docTab);
                e.Handled = true;
            };

            closeBtn.Click += async (_, _) => await CloseTabAsync(docTab);

            _tabs.Add(docTab);
            _tabStrip.Children.Add(tabPill);
            SelectTab(docTab);
            await doc.LoadAsync(intent);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var errText = new TextBlock
            {
                Text = $"打开文件失败：{ex.Message}",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(24)
            };
            errText.Bind(TextBlock.ForegroundProperty, errText.GetResourceObservable("DangerTextBrush"));
            _docHost.Content = errText;
            _emptyState.IsVisible = false;
        }
    }

    private void SelectTab(DocTab? target)
    {
        _activeTab = target;
        foreach (var tab in _tabs)
        {
            var active = ReferenceEquals(tab, target);
            if (active)
            {
                tab.TabPill.Bind(Border.BackgroundProperty, tab.TabPill.GetResourceObservable("SurfaceBrush"));
                tab.TabPill.Bind(Border.BorderBrushProperty, tab.TabPill.GetResourceObservable("BorderBrushToken"));
                tab.TitleText.Bind(TextBlock.ForegroundProperty, tab.TitleText.GetResourceObservable("TextBrush"));
                tab.TitleText.FontWeight = FontWeight.SemiBold;
            }
            else
            {
                tab.TabPill.Background = Brushes.Transparent;
                tab.TabPill.BorderBrush = Brushes.Transparent;
                tab.TitleText.Bind(TextBlock.ForegroundProperty, tab.TitleText.GetResourceObservable("MutedBrush"));
                tab.TitleText.FontWeight = FontWeight.Normal;
            }
        }

        _docHost.Content = target?.Document;
        UpdateEmptyState();
    }

    private async Task CloseTabAsync(DocTab tab)
    {
        if (!await tab.Document.CanCloseAsync()) return;
        var idx = _tabs.IndexOf(tab);
        tab.Document.Dispose();
        _tabs.Remove(tab);
        _tabStrip.Children.Remove(tab.TabPill);

        if (ReferenceEquals(_activeTab, tab))
        {
            var next = _tabs.Count == 0 ? null : _tabs[Math.Clamp(idx - 1, 0, _tabs.Count - 1)];
            SelectTab(next);
        }
        else
        {
            UpdateEmptyState();
        }
    }

    private void UpdateEmptyState()
    {
        _emptyState.IsVisible = _tabs.Count == 0;
        _docHost.IsVisible = _tabs.Count > 0;
    }

    public async ValueTask<bool> CanCloseAsync(CancellationToken ct)
    {
        foreach (var tab in _tabs.ToArray())
        {
            if (!await tab.Document.CanCloseAsync()) return false;
        }
        return true;
    }

    public ValueTask SetVisualSuspendedAsync(bool suspended, CancellationToken ct)
    {
        foreach (var tab in _tabs) tab.Document.Suspended = suspended;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _life.Cancel();
        foreach (var tab in _tabs) tab.Document.Dispose();
        _tabs.Clear();
        _life.Dispose();
        return ValueTask.CompletedTask;
    }

    private static Avalonia.Controls.Shapes.Path CreatePath(string data, string resourceKey, double thickness)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            StrokeThickness = thickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, path.GetResourceObservable(resourceKey));
        return path;
    }

    private static T? FindAncestor<T>(Visual? visual) where T : Visual
    {
        var cur = visual;
        while (cur is not null)
        {
            if (cur is T hit) return hit;
            cur = cur.GetVisualParent();
        }
        return null;
    }
}
