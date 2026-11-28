using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using OctoDesk.Applications.Abstractions;
using OctoDesk.Applications.Runtime;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.ViewModels;

public sealed partial class DesktopShellViewModel
{
    private readonly BundledApplication? _applications;

    public IReadOnlyList<VirtualWindowViewModel> RunningApplicationWindows =>
        ActiveWindows.Where(window => window.IsApplication).ToArray();

    public bool DefaultAppInstalled => _applications?.Installed == true;
    public string DefaultAppName => _applications?.Name ?? "默认应用";
    public string ManageDefaultAppLabel => DefaultAppInstalled ? "卸载默认应用" : "恢复默认应用";

    private void RefreshAppRegistration()
    {
        OnPropertyChanged(nameof(DefaultAppInstalled));
        OnPropertyChanged(nameof(DefaultAppName));
        OnPropertyChanged(nameof(ManageDefaultAppLabel));
    }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string _updatePackagePath = string.Empty;

    [RelayCommand]
    private async Task UpdateDefaultAppAsync()
    {
        if (_applications == null) return;
        try
        {
            if (!Path.IsPathFullyQualified(UpdatePackagePath) ||
                !string.Equals(Path.GetExtension(UpdatePackagePath), ".octoapp", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请输入本地 .octoapp 文件的绝对路径。");
            await _applications.UpdateAsync(UpdatePackagePath);
            RefreshAppRegistration();
            ShowDialog("应用更新完成", DefaultAppName);
        }
        catch (Exception ex) { ShowDialog("应用更新失败", ex.Message); }
    }

    [RelayCommand]
    private async Task ManageDefaultAppAsync()
    {
        if (_applications == null) return;
        try
        {
            if (DefaultAppInstalled)
            {
                if (_windowsByWorkspace.Values.SelectMany(w => w).Any(w => w.ApplicationInstance != null))
                {
                    ShowDialog("应用正在运行", "请关闭所有工作区中的应用窗口后再卸载。");
                    return;
                }
                await _applications.RemoveAsync();
            }
            else await _applications.RestoreAsync();
        }
        catch (Exception ex) { ShowDialog("应用管理失败", ex.Message); }
        finally { RefreshAppRegistration(); }
    }

    public async Task InitializeApplicationsAsync()
    {
        try { if (_applications != null) await _applications.InitializeAsync(); }
        catch (Exception ex) { ShowDialog("应用安装失败", ex.Message); }
        finally { RefreshAppRegistration(); }
    }

    private VirtualWindowViewModel CreateWorkspaceWindow(WorkspaceTabViewModel tab, VirtualWindowModel model)
    {
        var window = new VirtualWindowViewModel(model);
        window.OpenSourceEntryCommand = new AsyncRelayCommand<RemoteFileEntry>(async entry =>
        {
            if (entry == null || !tab.IsConnected) return;
            var path = window.CurrentPath.TrimEnd('/') + "/" + entry.Name;
            if (entry.IsDirectory)
                await LoadDirectoryForWindowAsync(tab, window, path, true, CancellationToken.None);
            else
                await LaunchApplicationAsync(tab, window, path);
        }, entry => entry != null);
        return window;
    }

    [RelayCommand]
    private async Task LaunchViewerAsync()
    {
        if (ActiveWorkspace is { IsConnected: true } tab)
            await LaunchApplicationAsync(tab, GetActiveFileManagerWindow(tab), null);
    }

    private async Task LaunchApplicationAsync(WorkspaceTabViewModel tab, VirtualWindowViewModel? source, string? path)
    {
        if (_applications == null) return;
        var session = tab.SessionId;
        var generation = tab.Generation;
        var directory = source?.CurrentPath ?? tab.CurrentPath;
        var paths = (source?.Files ?? tab.Files).Where(e => !e.IsDirectory)
            .Select(e => directory.TrimEnd('/') + "/" + e.Name).ToArray();
        try
        {
            await _applications.InitializeAsync();
            if (!_applications.Installed || path != null && !_applications.Handles(path))
            {
                if (source != null) source.FileManagerMessage = "没有已安装的应用可以打开此文件。";
                return;
            }
            if (!tab.IsConnected || tab.SessionId != session || tab.Generation != generation) return;
            var id = Guid.NewGuid();
            var window = new VirtualWindowViewModel(new VirtualWindowModel(id.ToString("N"), VirtualWindowKind.Application,
                path?.Split('/').Last() ?? DefaultAppName, tab.Name, 64, 48, 760, 490, ++_topZIndex, true, false, false, true));
            var panel = new Grid();
            var context = new InstanceContext(this, tab, session, generation, window, panel, paths);
            var instance = await _applications.CreateAsync(new(tab.Host.HostId, tab.WorkspaceId, session, id, path, paths),
                context, CancellationToken.None);
            window.RestoreApplicationCommand = new RelayCommand(() => OpenOrFocusWindow(window.WindowKey));
            window.ApplicationInstance = instance;
            window.ApplicationTitleBarContent = instance.CreateTitleBarContent();
            window.ApplicationView = panel;
            panel.Children.Insert(0, instance.CreateView());
            var windows = _windowsByWorkspace[tab.WorkspaceId];
            foreach (var other in windows) other.IsFocused = false;
            windows.Add(window);
            OnPropertyChanged(nameof(RunningApplicationWindows));
        }
        catch (Exception ex) { ShowDialog("无法启动应用", ex.Message); }
    }

    private async Task CloseApplicationAsync(VirtualWindowViewModel window, IAppInstance instance,
        ObservableCollection<VirtualWindowViewModel> windows)
    {
        if (!await instance.CanCloseAsync(CancellationToken.None)) return;
        windows.Remove(window);
        OnPropertyChanged(nameof(RunningApplicationWindows));
        window.ApplicationInstance = null;
        window.ApplicationTitleBarContent = null;
        window.ApplicationView = null;
        await instance.DisposeAsync();
    }

    private sealed class InstanceContext(DesktopShellViewModel shell, WorkspaceTabViewModel tab, Guid session,
        long generation, VirtualWindowViewModel window, Grid host, string[] paths) : IAppInstanceContext
    {
        private void CheckSession()
        {
            if (!tab.IsConnected || tab.SessionId != session || tab.Generation != generation)
                throw new IOException("原始服务器会话已断开，请重新打开文件。");
        }

        public Task<(long Length, DateTime ModifiedUtc)> StatAsync(string path, CancellationToken token)
        {
            CheckSession();
            return shell._sshSessionManager.StatRegularFileAsync(session, path, token);
        }

        public Task<Stream> OpenReadAsync(string path, long maximumBytes, CancellationToken token)
        {
            CheckSession();
            return shell._sshSessionManager.ReadRegularFileAsync(session, path, maximumBytes, token);
        }

        public async Task DownloadAsync(string path, CancellationToken token)
        {
            CheckSession();
            var folder = new TextBox { Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") };
            if (!await ConfirmAsync("下载到本地目录", folder, token)) return;
            CheckSession();
            if (!Path.IsPathFullyQualified(folder.Text ?? "") || !Directory.Exists(folder.Text))
                throw new IOException("请选择已存在的本地绝对目录。");
            var name = path.Split('/').Last();
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || name.Contains('\\'))
                throw new IOException("文件名不适用于本地系统。");
            if (!await shell.QueueDownloadAsync(tab, session, path, new(name, false, "", "", "", ""), folder.Text!, null))
                throw new IOException("下载失败，请查看传输任务。");
        }

        public async Task<string?> PickFileAsync(IReadOnlyList<string> extensions, CancellationToken token)
        {
            CheckSession();
            var list = new ComboBox { ItemsSource = paths.Where(path => extensions.Contains(Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase)).ToArray(), SelectedIndex = 0 };
            return await ConfirmAsync("选择当前远程目录中的图片", list, token) ? list.SelectedItem as string : null;
        }

        private async Task<bool> ConfirmAsync(string title, Control input, CancellationToken token)
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => result.TrySetCanceled(token));
            var ok = new Button { Content = "确认" };
            var cancel = new Button { Content = "取消" };
            ok.Click += (_, _) => result.TrySetResult(true);
            cancel.Click += (_, _) => result.TrySetResult(false);
            var prompt = new StackPanel { Spacing = 8, Margin = new Thickness(12),
                Children = { new TextBlock { Text = title }, input, new StackPanel { Orientation = Orientation.Horizontal,
                    Spacing = 8, Children = { ok, cancel } } } };
            var overlay = new Border { Child = prompt, VerticalAlignment = VerticalAlignment.Center };
            overlay[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceBrush");
            host.Children.Add(overlay);
            try { return await result.Task; }
            finally { host.Children.Remove(overlay); }
        }
        public void SetMaximized(bool maximized)
        {
            var desktop = host.GetVisualAncestors().OfType<ItemsControl>().FirstOrDefault(c => c.Name == "VirtualWindowsHost");
            if (desktop != null && window.IsMaximized != maximized)
                shell.ApplyVirtualWindowMaximize(window, desktop.Bounds.Width, desktop.Bounds.Height);
        }
    }
}
