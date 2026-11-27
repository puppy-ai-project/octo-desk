using Avalonia;
using Avalonia.Controls;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Views;

public partial class SystemMonitorView : UserControl
{
    public static readonly StyledProperty<SystemMetricsSnapshot?> MetricsProperty =
        AvaloniaProperty.Register<SystemMonitorView, SystemMetricsSnapshot?>(nameof(Metrics));

    public static readonly StyledProperty<string> CpuSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(CpuSummary), "未知");

    public static readonly StyledProperty<string> MemorySummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(MemorySummary), "未知");

    public static readonly StyledProperty<string> DiskSummaryProperty =
        AvaloniaProperty.Register<SystemMonitorView, string>(nameof(DiskSummary), "未知");

    public SystemMonitorView()
    {
        InitializeComponent();
    }

    public SystemMetricsSnapshot? Metrics { get => GetValue(MetricsProperty); set => SetValue(MetricsProperty, value); }
    public string CpuSummary { get => GetValue(CpuSummaryProperty); set => SetValue(CpuSummaryProperty, value); }
    public string MemorySummary { get => GetValue(MemorySummaryProperty); set => SetValue(MemorySummaryProperty, value); }
    public string DiskSummary { get => GetValue(DiskSummaryProperty); set => SetValue(DiskSummaryProperty, value); }
}
