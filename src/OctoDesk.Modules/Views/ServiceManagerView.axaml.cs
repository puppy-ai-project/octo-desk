using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Views;

public partial class ServiceManagerView : UserControl
{
    public static readonly StyledProperty<IEnumerable<RemoteServiceEntry>?> ServicesProperty =
        AvaloniaProperty.Register<ServiceManagerView, IEnumerable<RemoteServiceEntry>?>(nameof(Services));

    public static readonly StyledProperty<RemoteServiceEntry?> SelectedServiceProperty =
        AvaloniaProperty.Register<ServiceManagerView, RemoteServiceEntry?>(nameof(SelectedService));

    public static readonly StyledProperty<string?> StatusMessageProperty =
        AvaloniaProperty.Register<ServiceManagerView, string?>(nameof(StatusMessage));

    public static readonly StyledProperty<ICommand?> ActionCommandProperty =
        AvaloniaProperty.Register<ServiceManagerView, ICommand?>(nameof(ActionCommand));

    public static readonly StyledProperty<ICommand?> RefreshCommandProperty =
        AvaloniaProperty.Register<ServiceManagerView, ICommand?>(nameof(RefreshCommand));

    public ServiceManagerView()
    {
        InitializeComponent();
    }

    public IEnumerable<RemoteServiceEntry>? Services { get => GetValue(ServicesProperty); set => SetValue(ServicesProperty, value); }
    public RemoteServiceEntry? SelectedService { get => GetValue(SelectedServiceProperty); set => SetValue(SelectedServiceProperty, value); }
    public string? StatusMessage { get => GetValue(StatusMessageProperty); set => SetValue(StatusMessageProperty, value); }
    public ICommand? ActionCommand { get => GetValue(ActionCommandProperty); set => SetValue(ActionCommandProperty, value); }
    public ICommand? RefreshCommand { get => GetValue(RefreshCommandProperty); set => SetValue(RefreshCommandProperty, value); }
}
