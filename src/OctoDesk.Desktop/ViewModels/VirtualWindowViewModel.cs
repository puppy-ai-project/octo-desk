using CommunityToolkit.Mvvm.ComponentModel;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.ViewModels;

/// <summary>
/// 虚拟应用窗口视图模型，负责位置、尺寸、ZIndex、焦点与最小化/最大化状态。
/// </summary>
public sealed partial class VirtualWindowViewModel : ObservableObject
{
    public VirtualWindowViewModel(VirtualWindowModel model)
    {
        WindowKey = model.WindowKey;
        Kind = model.Kind;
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
    }

    public string WindowKey { get; }
    public VirtualWindowKind Kind { get; }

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
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisibleOnDesktop))]
    private bool _isMinimized;

    [ObservableProperty]
    private bool _isMaximized;

    [ObservableProperty]
    private bool _isFocused;

    public bool IsVisibleOnDesktop => IsOpen && !IsMinimized;
    public bool IsFileManager => Kind == VirtualWindowKind.FileManager;
    public bool IsTerminal => Kind == VirtualWindowKind.Terminal;
    public bool IsSystemMonitor => Kind == VirtualWindowKind.SystemMonitor;
    public bool IsServiceManager => Kind == VirtualWindowKind.ServiceManager;
}
