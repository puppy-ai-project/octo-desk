using OctoDesk.Core.Models;

namespace OctoDesk.Application.Services;

/// <summary>
/// 为真实服务器工作区创建标准初始虚拟应用窗口布局（无任何演示/假数据）。
/// </summary>
public static class VirtualWindowFactory
{
    public static IReadOnlyList<VirtualWindowModel> CreateDefaultWindows(HostProfile host)
    {
        var hostLabel = $"{host.Username}@{host.Address}";
        return
        [
            new VirtualWindowModel(
                "files",
                VirtualWindowKind.FileManager,
                "文件管理器",
                host.Name,
                Left: 28,
                Top: 22,
                Width: 1040,
                Height: 640,
                ZIndex: 20,
                IsOpen: true,
                IsMinimized: false,
                IsMaximized: false,
                IsFocused: true),
            new VirtualWindowModel(
                "monitor",
                VirtualWindowKind.SystemMonitor,
                "活动监视器",
                hostLabel,
                Left: 120,
                Top: 32,
                Width: 1020,
                Height: 680,
                ZIndex: 18,
                IsOpen: false,
                IsMinimized: false,
                IsMaximized: false,
                IsFocused: false),
            new VirtualWindowModel(
                "services",
                VirtualWindowKind.ServiceManager,
                "服务管理",
                $"systemd · {host.Name}",
                Left: 120,
                Top: 48,
                Width: 960,
                Height: 620,
                ZIndex: 16,
                IsOpen: false,
                IsMinimized: false,
                IsMaximized: false,
                IsFocused: false),
            new VirtualWindowModel(
                "edit-tasks",
                VirtualWindowKind.EditTasks,
                "文件编辑任务",
                host.Name,
                Left: 100,
                Top: 48,
                Width: 960,
                Height: 580,
                ZIndex: 17,
                IsOpen: false,
                IsMinimized: false,
                IsMaximized: false,
                IsFocused: false),
            new VirtualWindowModel(
                "server-preferences",
                VirtualWindowKind.ServerPreferences,
                "偏好设置",
                host.Name,
                Left: 140,
                Top: 56,
                Width: 820,
                Height: 560,
                ZIndex: 17,
                IsOpen: false,
                IsMinimized: false,
                IsMaximized: false,
                IsFocused: false),
            new VirtualWindowModel(
                "terminal",
                VirtualWindowKind.Terminal,
                "终端",
                hostLabel,
                Left: 220,
                Top: 88,
                Width: 900,
                Height: 560,
                ZIndex: 15,
                IsOpen: false,
                IsMinimized: false,
                IsMaximized: false,
                IsFocused: false)
        ];
    }
}
