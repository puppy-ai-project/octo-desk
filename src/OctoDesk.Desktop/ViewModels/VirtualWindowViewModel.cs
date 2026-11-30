using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.ViewModels;

/// <summary>
/// 虚拟应用窗口视图模型，负责位置、尺寸、ZIndex、焦点与最小化/最大化状态；
/// 文件管理器类型的每个窗口同时维护各自独立的目录路径、文件列表与前进/后退历史栈。
/// </summary>
public sealed partial class VirtualWindowViewModel : ObservableObject
{
    private readonly List<string> _pathHistory = [];
    private int _historyIndex = -1;

    public VirtualWindowViewModel(VirtualWindowModel model)
    {
        WindowKey = model.WindowKey;
        Kind = model.Kind;
        CategoryKey = model.Kind.ToString();
        Title = model.Title;
        Subtitle = model.Subtitle;
        Left = model.Left;
        Top = model.Top;
        Width = model.Width;
        Height = model.Height;
        ZIndex = model.ZIndex;
        IsOpen = model.IsOpen;
        IsMinimized = model.IsMinimized;
        IsMaximized = model.IsMaximized;
        IsFocused = model.IsFocused;
        Files = [];
        Breadcrumbs = [];
    }

    public System.Windows.Input.ICommand? RestoreApplicationCommand { get; set; }
    public System.Windows.Input.ICommand? TextIntentCommand { get; set; }
    public System.Windows.Input.ICommand? OpenSourceEntryCommand { get; set; }
    public OctoDesk.Applications.Abstractions.IAppInstance? ApplicationInstance { get; set; }
    public Avalonia.Controls.Control? ApplicationView { get; set; }
    public Avalonia.Controls.Control? ApplicationTitleBarContent { get; set; }
    public bool HasApplicationTitleBar => ApplicationTitleBarContent is not null;
    public bool ShowDefaultTitleBarText => ApplicationTitleBarContent is null;
    public bool IsApplication => Kind == VirtualWindowKind.Application;

    public string WindowKey { get; }
    public VirtualWindowKind Kind { get; }
    public string CategoryKey { get; set; }

    public double RestoreLeft { get; set; }
    public double RestoreTop { get; set; }
    public double RestoreWidth { get; set; }
    public double RestoreHeight { get; set; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _subtitle;

    [ObservableProperty]
    private double _left;

    [ObservableProperty]
    private double _top;

    [ObservableProperty]
    private double _width;

    [ObservableProperty]
    private double _height;

    [ObservableProperty]
    private int _zIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisibleOnDesktop))]
    [NotifyPropertyChangedFor(nameof(IsRenderedOnDesktop))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisibleOnDesktop))]
    [NotifyPropertyChangedFor(nameof(IsRenderedOnDesktop))]
    private bool _isMinimized;

    /// <summary>
    /// 最小化退场过渡动画进行中标志（仅用于视图层在动画完成前保持窗口可见，不影响业务状态 IsVisibleOnDesktop）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRenderedOnDesktop))]
    private bool _isMinimizeAnimating;

    [ObservableProperty]
    private bool _isMaximized;

    [ObservableProperty]
    private bool _isFocused;

    // ===== 文件管理器窗口独立状态 =====
    [ObservableProperty]
    private IReadOnlyList<RemoteFileEntry> _files;

    [ObservableProperty]
    private RemoteFileEntry? _selectedFile;

    [ObservableProperty]
    private string _currentPath = "/";

    [ObservableProperty]
    private string _currentDirectoryName = "/";

    [ObservableProperty]
    private string? _fileManagerMessage;

    [ObservableProperty]
    private bool _isInlineRenaming;

    public ObservableCollection<PathBreadcrumbSegment> Breadcrumbs { get; }

    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _pathHistory.Count - 1;

    public bool IsVisibleOnDesktop => IsOpen && !IsMinimized;
    public bool IsRenderedOnDesktop => IsVisibleOnDesktop || IsMinimizeAnimating;
    public bool IsFileManager => Kind == VirtualWindowKind.FileManager;
    public bool IsSecondaryFileManager => IsFileManager && WindowKey.StartsWith("files-", StringComparison.Ordinal);
    public bool IsTerminal => Kind == VirtualWindowKind.Terminal;
    public bool IsSystemMonitor => Kind == VirtualWindowKind.SystemMonitor;
    public bool IsServiceManager => Kind == VirtualWindowKind.ServiceManager;
    public bool IsEditTasks => Kind == VirtualWindowKind.EditTasks;
    public bool IsServerPreferences => Kind == VirtualWindowKind.ServerPreferences;

    public void RecordPathVisit(string path, string hostName, bool pushHistory = true)
    {
        var normalized = NormalizePath(path);
        CurrentPath = normalized;
        CurrentDirectoryName = normalized == "/"
            ? hostName
            : normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "/";

        if (pushHistory)
        {
            if (_historyIndex < _pathHistory.Count - 1)
            {
                _pathHistory.RemoveRange(_historyIndex + 1, _pathHistory.Count - _historyIndex - 1);
            }

            if (_pathHistory.Count == 0 || !string.Equals(_pathHistory[^1], normalized, StringComparison.Ordinal))
            {
                _pathHistory.Add(normalized);
                _historyIndex = _pathHistory.Count - 1;
            }
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        RebuildBreadcrumbs(normalized, hostName);
    }

    public string? TryMoveBack()
    {
        if (!CanGoBack) return null;
        _historyIndex--;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        return _pathHistory[_historyIndex];
    }

    public string? TryMoveForward()
    {
        if (!CanGoForward) return null;
        _historyIndex++;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        return _pathHistory[_historyIndex];
    }

    private void RebuildBreadcrumbs(string normalizedPath, string hostName)
    {
        Breadcrumbs.Clear();
        Breadcrumbs.Add(new PathBreadcrumbSegment(hostName, "/", true, normalizedPath == "/"));
        if (normalizedPath == "/") return;

        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var built = string.Empty;
        for (var i = 0; i < segments.Length; i++)
        {
            built += "/" + segments[i];
            Breadcrumbs.Add(new PathBreadcrumbSegment(segments[i], built, false, i == segments.Length - 1));
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var trimmed = path.Trim();
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }
}
