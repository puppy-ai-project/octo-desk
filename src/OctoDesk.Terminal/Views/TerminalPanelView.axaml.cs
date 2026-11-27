using Avalonia;
using Avalonia.Controls;

namespace OctoDesk.Terminal.Views;

public partial class TerminalPanelView : UserControl
{
    public static readonly StyledProperty<string> HostIdentityProperty =
        AvaloniaProperty.Register<TerminalPanelView, string>(nameof(HostIdentity), "未选择主机");

    public TerminalPanelView()
    {
        InitializeComponent();
    }

    public string HostIdentity
    {
        get => GetValue(HostIdentityProperty);
        set => SetValue(HostIdentityProperty, value);
    }
}
