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

    private readonly BundledApplication? _editor;
    public bool EditorInstalled => _editor?.Installed == true;
    public string ManageEditorLabel => EditorInstalled ? "卸载文件查看器" : "恢复文件查看器";
    [RelayCommand]
    private async Task ManageEditorAsync()
    {
        if (_editor == null) return;
        try { if (EditorInstalled) await _editor.RemoveAsync(); else await _editor.RestoreAsync(); }
        catch (Exception ex) { ShowDialog("文件查看器", ex.Message); }
        finally { RefreshAppRegistration(); }
    }
    [RelayCommand]
    private async Task UpdateEditorAsync()
    {
        if (_editor == null) return;
        try { await _editor.UpdateAsync(UpdatePackagePath); RefreshAppRegistration(); }
        catch (Exception ex) { ShowDialog("文件查看器更新失败", ex.Message); }
    }
    [RelayCommand]
    private async Task LaunchEditorAsync()
    {
        if (ActiveWorkspace is { IsConnected: true } tab)
            await LaunchApplicationAsync(tab, GetActiveFileManagerWindow(tab), null, "view");
    }

    public IReadOnlyList<VirtualWindowViewModel> RunningApplicationWindows =>
        ActiveWindows.Where(window => window.IsApplication).ToArray();

    public bool DefaultAppInstalled => _applications?.Installed == true;
    public string DefaultAppName => _applications?.Name ?? "默认应用";
    public string ManageDefaultAppLabel => DefaultAppInstalled ? "卸载默认应用" : "恢复默认应用";

    private void RefreshAppRegistration()
    {
        OnPropertyChanged(nameof(EditorInstalled));
        OnPropertyChanged(nameof(ManageEditorLabel));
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
        try { if (_editor != null) await _editor.InitializeAsync(); }
        catch (Exception ex) { ShowDialog("文本编辑器安装失败", ex.Message); }
        finally { RefreshAppRegistration(); }
    }

    private VirtualWindowViewModel CreateWorkspaceWindow(WorkspaceTabViewModel tab, VirtualWindowModel model)
    {
        var window = new VirtualWindowViewModel(model);
        var (resolvedWidth, resolvedHeight) = ResolveVirtualWindowSize(window.CategoryKey, window.Width, window.Height);
        window.Width = resolvedWidth;
        window.Height = resolvedHeight;
        window.TextIntentCommand = new AsyncRelayCommand<object>(async parameter =>
        {
            if (parameter is not ValueTuple<RemoteFileEntry, string> selection || selection.Item1.IsDirectory) return;
            var fullPath = window.CurrentPath.TrimEnd('/') + "/" + selection.Item1.Name;
            if (string.Equals(selection.Item2, "edit", StringComparison.Ordinal))
            {
                // v2.0 §2：右键编辑 -> 走统一外部编辑服务（下载工作副本 + 监听内容 + 自动安全同步）
                try
                {
                    await _externalEditorService.OpenForEditAsync(
                        tab.Host.HostId,
                        tab.WorkspaceId,
                        tab.SessionId,
                        tab.Name,
                        fullPath,
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    ShowDialog("外部编辑启动失败", ex.Message);
                }
                return;
            }

            await LaunchApplicationAsync(tab, window, fullPath, selection.Item2);
        });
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

    private async Task LaunchApplicationAsync(WorkspaceTabViewModel tab, VirtualWindowViewModel? source, string? path, string intent = "open")
    {
        if (_applications == null) return;
        var session = tab.SessionId;
        var generation = tab.Generation;
        var directory = source?.CurrentPath ?? tab.CurrentPath;
        var paths = (source?.Files ?? tab.Files).Where(e => !e.IsDirectory)
            .Select(e => directory.TrimEnd('/') + "/" + e.Name).ToArray();
        try
        {
            if (path is not null && intent == "open")
            {
                var entry = (source?.Files ?? tab.Files).FirstOrDefault(file =>
                    string.Equals(file.Name, Path.GetFileName(path), StringComparison.Ordinal));
                if (entry is not null && entry.FileKind is not (RemoteFileKind.Code or RemoteFileKind.Config or RemoteFileKind.Text))
                {
                    if (_applications.Handles(path))
                        await LaunchAssociatedApplicationAsync(tab, source, path, paths, session, generation);
                    else if (source is not null)
                        source.FileManagerMessage = "此文件类型没有关联的应用。";
                    return;
                }
            }
            await _applications.InitializeAsync();
            var app = intent != "open" || path != null && !_applications.Handles(path) ? _editor : _applications;
            if (app != null) await app.InitializeAsync();
            if (app?.Installed != true)
            {
                if (source != null) source.FileManagerMessage = "没有已安装的应用可以打开此文件。";
                return;
            }
            if (!tab.IsConnected || tab.SessionId != session || tab.Generation != generation) return;
            var id = Guid.NewGuid();
            var windows = _windowsByWorkspace[tab.WorkspaceId];
            var categoryKey = $"app:{app.Name ?? "default"}";
            var (appWidth, appHeight) = ResolveVirtualWindowSize(categoryKey, 960, 640);
            var (left, top) = ComputeNewWindowPosition(windows, categoryKey, appWidth, appHeight);
            var window = new VirtualWindowViewModel(new VirtualWindowModel(id.ToString("N"), VirtualWindowKind.Application,
                path?.Split('/').Last() ?? app.Name!, tab.Name, left, top, appWidth, appHeight, ++_topZIndex, true, false, false, true))
            {
                CategoryKey = categoryKey
            };
            var panel = new Grid();
            var context = new InstanceContext(this, tab, session, generation, window, panel, paths, app.AllowsWriting);
            var instance = await app.CreateAsync(new(tab.Host.HostId, tab.WorkspaceId, session, id, path, paths) { Intent = intent },
                context, CancellationToken.None);
            window.RestoreApplicationCommand = new RelayCommand(() => OpenOrFocusWindow(window.WindowKey));
            window.ApplicationInstance = instance;
            window.ApplicationTitleBarContent = instance.CreateTitleBarContent();
            window.ApplicationView = panel;
            panel.Children.Insert(0, instance.CreateView());
            foreach (var other in windows) other.IsFocused = false;
            windows.Add(window);
            OnPropertyChanged(nameof(RunningApplicationWindows));
        }
        catch (Exception ex) { ShowDialog("无法启动应用", ex.Message); }
    }

    private async Task LaunchAssociatedApplicationAsync(WorkspaceTabViewModel tab, VirtualWindowViewModel? source,
        string path, string[] paths, Guid session, long generation)
    {
        if (!tab.IsConnected || tab.SessionId != session || tab.Generation != generation) return;
        var id = Guid.NewGuid();
        var windows = _windowsByWorkspace[tab.WorkspaceId];
        const string categoryKey = "app:图片查看器";
        var (appWidth, appHeight) = ResolveVirtualWindowSize(categoryKey, 960, 640);
        var (left, top) = ComputeNewWindowPosition(windows, categoryKey, appWidth, appHeight);
        var window = new VirtualWindowViewModel(new VirtualWindowModel(id.ToString("N"), VirtualWindowKind.Application,
            Path.GetFileName(path), tab.Name, left, top, appWidth, appHeight, ++_topZIndex, true, false, false, true))
        { CategoryKey = categoryKey };
        var panel = new Grid();
        var context = new InstanceContext(this, tab, session, generation, window, panel, paths, _applications!.AllowsWriting);
        var instance = await _applications.CreateAsync(new(tab.Host.HostId, tab.WorkspaceId, session, id, path, paths),
            context, CancellationToken.None);
        window.RestoreApplicationCommand = new RelayCommand(() => OpenOrFocusWindow(window.WindowKey));
        window.ApplicationInstance = instance;
        window.ApplicationTitleBarContent = instance.CreateTitleBarContent();
        window.ApplicationView = panel;
        panel.Children.Insert(0, instance.CreateView());
        foreach (var other in windows) other.IsFocused = false;
        windows.Add(window);
        OnPropertyChanged(nameof(RunningApplicationWindows));
    }

    public async Task<bool> CanCloseApplicationsAsync()
    {
        foreach (var tab in Workspaces.ToArray())
        {
            if (!_windowsByWorkspace.TryGetValue(tab.WorkspaceId,out var windows)) continue;
            foreach (var window in windows.ToArray())
            {
                if (window.ApplicationInstance is not { } instance) continue;
                var pending = instance.CanCloseAsync(CancellationToken.None);
                if (!pending.IsCompletedSuccessfully)
                {
                    SelectWorkspace(tab);
                    OpenOrFocusWindow(window.WindowKey);
                }
                if (!await pending) return false;
            }
        }
        return true;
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
        long generation, VirtualWindowViewModel window, Grid host, string[] paths, bool writable) : ITextFileContext
    {
        public Task<byte[]> ReadRangeAsync(string path, long offset, int count, CancellationToken token)
        {
            CheckSession();
            return shell._sshSessionManager.ReadRangeAsync(session, path, offset, count, token);
        }
        public Task SaveAsync(string path, byte[] content, string? hash, DateTime? expectedModifiedUtc, CancellationToken token)
        {
            CheckSession();
            if (!writable) throw new UnauthorizedAccessException("应用没有写入权限。");
            return shell._sshSessionManager.SaveTextAsync(session, path, content, hash, expectedModifiedUtc, token);
        }
        public Task<bool> ConfirmAsync(string message, CancellationToken token) => ConfirmAsync(message, new TextBlock(), token);
        public long MaxExternalEditBytes => Math.Clamp(shell.ExternalEditorMaxSizeMb, 1, 50) * 1024L * 1024L;
        public string ExternalEditorDisplayName => shell.ExternalEditorShortName;
        public async Task OpenInExternalEditorAsync(string path, CancellationToken token)
        {
            try
            {
                CheckSession();
                await shell._externalEditorService.OpenForEditAsync(
                    tab.Host.HostId,
                    tab.WorkspaceId,
                    session,
                    tab.Name,
                    path,
                    token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                PostToUi(() => shell.ShowDialog("无法外部编辑", ex.Message));
                throw;
            }
        }
        public Task<string> DownloadFileAsync(string path, CancellationToken token)
        {
            CheckSession();
            var destDir = shell.QueueRemoteFileDownload(tab, session, path);
            return Task.FromResult(destDir);
        }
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
            var list = new ComboBox { ItemsSource = paths.Where(path => extensions.Count == 0 || extensions.Contains(Path.GetExtension(path),
                StringComparer.OrdinalIgnoreCase)).ToArray(), SelectedIndex = 0 };
            return await ConfirmAsync("选择当前远程目录中的文件", list, token) ? list.SelectedItem as string : null;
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
