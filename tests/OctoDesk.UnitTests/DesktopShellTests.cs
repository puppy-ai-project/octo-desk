using System.Text;
using OctoDesk.App.Controls;
using OctoDesk.Application.Services;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;
using OctoDesk.Desktop.ViewModels;
using OctoDesk.Infrastructure.Ssh;
using OctoDesk.Modules.Services;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed partial class DesktopShellTests
{
    private sealed class StubSshSessionManager : ISshSessionManager
    {
        public bool IsRealBackendAvailable => true;
        public byte[] FileContents { get; set; } = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        public bool IsSessionAlive { get; set; } = true;
        public bool AllowTrustedReconnect { get; set; }
        public int ConnectCallCount { get; private set; }
        public int FailNextReconnectCount { get; set; }

        public Task<bool> CheckSessionAliveAsync(Guid sessionId, CancellationToken cancellationToken)
            => Task.FromResult(IsSessionAlive);

        public List<(int Pid, string StartTime, bool ForceKill)> RecordedTerminations { get; } = [];

        public Task<OperationResult<string>> TerminateProcessAsync(
            Guid sessionId,
            int pid,
            string expectedStartTime,
            bool forceKill,
            CancellationToken cancellationToken)
        {
            RecordedTerminations.Add((pid, expectedStartTime, forceKill));
            return Task.FromResult(new OperationResult<string>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                $"已结束 PID {pid}",
                null,
                5));
        }

        public Task<(long, DateTime)> StatRegularFileAsync(Guid sessionId, string path, CancellationToken ct)
            => Task.FromResult(((long)FileContents.Length, DateTime.UnixEpoch));
        public Task<byte[]> ReadRangeAsync(Guid sessionId,string path,long offset,int count,CancellationToken token)
            => Task.FromResult(FileContents.Skip((int)offset).Take(count).ToArray());
        public Task<Stream> ReadRegularFileAsync(Guid sessionId, string path, long maximumBytes, CancellationToken ct)
            => Task.FromResult<Stream>(new MemoryStream(FileContents, false));

        public Task<OperationResult<SessionConnectResult>> ConnectHostAsync(
            HostProfile host,
            string? runtimeSecret,
            bool trustPresentedHostKey,
            CancellationToken cancellationToken)
        {
            ConnectCallCount++;
            if (!trustPresentedHostKey && !AllowTrustedReconnect)
            {
                return Task.FromResult(new OperationResult<SessionConnectResult>(
                    Guid.NewGuid(),
                    OperationStatus.Failed,
                    null,
                    new SessionConnectResult(false, Guid.Empty, 0, null, null, null, null, true, false, "ssh-ed25519", "SHA256:FirstSeenKey", null, "请核验指纹"),
                    "请核验指纹",
                    5));
            }

            if (FailNextReconnectCount > 0)
            {
                FailNextReconnectCount--;
                return Task.FromResult(new OperationResult<SessionConnectResult>(
                    Guid.NewGuid(),
                    OperationStatus.Failed,
                    null,
                    new SessionConnectResult(false, Guid.Empty, 0, null, null, null, null, false, false, null, null, null, "临时网络不可达"),
                    "临时网络不可达",
                    5));
            }

            IsSessionAlive = true;
            return Task.FromResult(new OperationResult<SessionConnectResult>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                new SessionConnectResult(true, Guid.NewGuid(), ConnectCallCount, 12, "/home/ubuntu", "Ubuntu 24.04", "6.8.0", false, false, "ssh-ed25519", "SHA256:FirstSeenKey", null, null),
                null,
                12));
        }

        public Task<OperationResult<ConnectionTestResult>> TestConnectionAsync(
            CreateHostRequest request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new OperationResult<ConnectionTestResult>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                new ConnectionTestResult(true, "连接与认证成功（耗时 12 ms）", "ssh-ed25519", "SHA256:TestFingerprint123", 12),
                null,
                12));
        }

        public IReadOnlyList<RemoteFileEntry> StubDirectoryEntries { get; set; } =
            [new RemoteFileEntry("app", true, "—", "2026-11-27 15:00", "drwxr-xr-x", "1000")];

        public Task<OperationResult<RemoteDirectoryListing>> ListDirectoryAsync(Guid sessionId, string? path, CancellationToken cancellationToken)
            => Task.FromResult(new OperationResult<RemoteDirectoryListing>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                new RemoteDirectoryListing(path ?? "/home/ubuntu", StubDirectoryEntries),
                null,
                4));

        public Task<OperationResult<string>> RenameEntryAsync(
            Guid sessionId,
            string directoryPath,
            string oldName,
            string newName,
            bool isDirectory,
            CancellationToken cancellationToken)
        {
            if (string.Equals(newName, "conflict", StringComparison.Ordinal))
            {
                return Task.FromResult(new OperationResult<string>(
                    Guid.NewGuid(),
                    OperationStatus.Failed,
                    1,
                    null,
                    "File exists",
                    5));
            }

            return Task.FromResult(new OperationResult<string>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                $"{directoryPath.TrimEnd('/')}/{newName}",
                null,
                5));
        }

        public Task<OperationResult<string>> CreateDirectoryAsync(
            Guid sessionId,
            string directoryPath,
            string folderName,
            CancellationToken cancellationToken)
        {
            var list = StubDirectoryEntries.ToList();
            list.Add(new RemoteFileEntry(folderName, true, "—", "2026-11-27 18:30", "drwxr-xr-x", "1000"));
            StubDirectoryEntries = list;
            return Task.FromResult(new OperationResult<string>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                $"{directoryPath.TrimEnd('/')}/{folderName}",
                null,
                5));
        }

        public Task<OperationResult<string>> CreateFileAsync(
            Guid sessionId,
            string directoryPath,
            string fileName,
            CancellationToken cancellationToken)
        {
            var list = StubDirectoryEntries.ToList();
            list.Add(new RemoteFileEntry(fileName, false, "0 B", "2026-11-27 18:30", "-rw-r--r--", "1000"));
            StubDirectoryEntries = list;
            return Task.FromResult(new OperationResult<string>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                $"{directoryPath.TrimEnd('/')}/{fileName}",
                null,
                5));
        }

        public int DeleteCallCount { get; private set; }

        public Task<OperationResult<string>> DeleteEntryAsync(
            Guid sessionId,
            string directoryPath,
            string entryName,
            CancellationToken cancellationToken)
        {
            DeleteCallCount++;
            StubDirectoryEntries = StubDirectoryEntries.Where(e => e.Name != entryName).ToArray();
            return Task.FromResult(new OperationResult<string>(Guid.NewGuid(), OperationStatus.Ok, 0, $"{directoryPath.TrimEnd('/')}/{entryName}", null, 5));
        }

        public IReadOnlyList<string>? LastCompressedTargets { get; private set; }

        public async Task<OperationResult<string>> CompressPathAsync(
            Guid sessionId,
            Guid taskId,
            string workingDirectory,
            IReadOnlyList<string>? targetEntryNames,
            string archiveName,
            IProgress<UploadProgressReport>? progress,
            CancellationToken cancellationToken)
        {
            LastCompressedTargets = targetEntryNames;
            progress?.Report(new UploadProgressReport(taskId, "压缩中", 0, 0, 0, 1, 2, archiveName));
            await Task.Delay(15, cancellationToken);
            progress?.Report(new UploadProgressReport(taskId, "已完成", 0, 0, 0, 2, 2, archiveName));
            return new OperationResult<string>(Guid.NewGuid(), OperationStatus.Ok, 0, $"{workingDirectory.TrimEnd('/')}/{archiveName}", null, 15);
        }

        public async Task<OperationResult<string>> ExtractArchiveAsync(
            Guid sessionId,
            Guid taskId,
            string directoryPath,
            string archiveName,
            string destinationFolderName,
            IProgress<UploadProgressReport>? progress,
            CancellationToken cancellationToken)
        {
            progress?.Report(new UploadProgressReport(taskId, "解压中", 0, 0, 0, 1, 2, destinationFolderName));
            await Task.Delay(15, cancellationToken);
            progress?.Report(new UploadProgressReport(taskId, "已完成", 0, 0, 0, 2, 2, destinationFolderName));
            return new OperationResult<string>(Guid.NewGuid(), OperationStatus.Ok, 0, $"{directoryPath.TrimEnd('/')}/{destinationFolderName}", null, 15);
        }

        public Task<OperationResult<SystemMetricsSnapshot>> SampleMetricsAsync(Guid sessionId, CancellationToken cancellationToken)
            => Task.FromResult(new OperationResult<SystemMetricsSnapshot>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                new SystemMetricsSnapshot("Ubuntu 24.04", "6.8.0", "1 天 2 小时", 4, 15.2, 40.0, "3.2 GB / 8 GB", 52.0, "26 GB / 50 GB", DateTimeOffset.Now),
                null,
                6));

        public Task<OperationResult<IReadOnlyList<RemoteServiceEntry>>> ListServicesAsync(Guid sessionId, CancellationToken cancellationToken)
            => Task.FromResult(new OperationResult<IReadOnlyList<RemoteServiceEntry>>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                [new RemoteServiceEntry("nginx.service", "active (running)", true, "loaded", "nginx", "—", "—")],
                null,
                5));

        public RemoteWorkspaceSettings StoredSettings { get; private set; } = new("1.0", "grid", false);
        public int SaveSettingsCallCount { get; private set; }

        public Task<OperationResult<string>> ExecuteServiceActionAsync(Guid sessionId, string unitName, string action, CancellationToken cancellationToken)
            => Task.FromResult(new OperationResult<string>(Guid.NewGuid(), OperationStatus.Ok, 0, "ok", null, 5));

        public Task<OperationResult<RemoteWorkspaceSettings>> LoadRemoteSettingsAsync(Guid sessionId, CancellationToken cancellationToken)
            => Task.FromResult(new OperationResult<RemoteWorkspaceSettings>(Guid.NewGuid(), OperationStatus.Ok, 0, StoredSettings, null, 3));

        public Task<OperationResult<string>> SaveRemoteSettingsAsync(Guid sessionId, RemoteWorkspaceSettings settings, CancellationToken cancellationToken)
        {
            StoredSettings = settings;
            SaveSettingsCallCount++;
            return Task.FromResult(new OperationResult<string>(Guid.NewGuid(), OperationStatus.Ok, 0, "/home/ubuntu/.octoDeskSSH/setting.json", null, 3));
        }

        public async Task<OperationResult<int>> UploadLocalPathAsync(
            Guid sessionId,
            Guid taskId,
            string localPath,
            string remoteDestinationDirectory,
            IProgress<UploadProgressReport>? progress,
            CancellationToken cancellationToken)
        {
            progress?.Report(new UploadProgressReport(taskId, "传输中", 512 * 1024, 1024 * 1024, 2 * 1024 * 1024, 0, 1, Path.GetFileName(localPath)));
            await Task.Delay(30, cancellationToken);
            progress?.Report(new UploadProgressReport(taskId, "已完成", 1024 * 1024, 1024 * 1024, 2 * 1024 * 1024, 1, 1, Path.GetFileName(localPath)));
            return new OperationResult<int>(Guid.NewGuid(), OperationStatus.Ok, 0, 1, null, 30);
        }

        public async Task<OperationResult<int>> DownloadRemotePathAsync(
            Guid sessionId,
            Guid taskId,
            string remoteSourcePath,
            bool isDirectory,
            string localDestinationDirectory,
            IProgress<UploadProgressReport>? progress,
            CancellationToken cancellationToken,
            string? preferredLocalName = null)
        {
            var itemName = !string.IsNullOrWhiteSpace(preferredLocalName)
                ? preferredLocalName
                : Path.GetFileName(remoteSourcePath.TrimEnd('/'));
            progress?.Report(new UploadProgressReport(taskId, "下载中", 512 * 1024, 1024 * 1024, 4 * 1024 * 1024, 0, 1, itemName));
            await Task.Delay(20, cancellationToken);
            progress?.Report(new UploadProgressReport(taskId, "已完成", 1024 * 1024, 1024 * 1024, 4 * 1024 * 1024, 1, 1, itemName));
            return new OperationResult<int>(Guid.NewGuid(), OperationStatus.Ok, 0, 1, null, 20);
        }

        public List<(string SourceDir, string EntryName, string DestDir, string DestName, bool IsMove)> RecordedMoves { get; } = [];

        public Task<OperationResult<string>> CopyOrMoveSameSessionAsync(
            Guid sessionId,
            string sourceDirectory,
            string entryName,
            string destinationDirectory,
            string destinationName,
            bool isMove,
            CancellationToken cancellationToken)
        {
            RecordedMoves.Add((sourceDirectory, entryName, destinationDirectory, destinationName, isMove));
            return Task.FromResult(new OperationResult<string>(
                Guid.NewGuid(),
                OperationStatus.Ok,
                0,
                $"{destinationDirectory.TrimEnd('/')}/{destinationName}",
                null,
                4));
        }

        public Task DisconnectAsync(Guid sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class InMemoryHostRepository : IHostRepository
    {
        private readonly List<HostProfile> _hosts;
        private readonly Dictionary<Guid, TrustedHostKey> _keys = [];

        public InMemoryHostRepository(params HostProfile[] initialHosts)
        {
            _hosts = [.. initialHosts];
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<HostProfile>> ListHostsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<HostProfile>>(_hosts.ToArray());
        public Task SaveHostAsync(HostProfile host, CancellationToken cancellationToken)
        {
            _hosts.Add(host);
            return Task.CompletedTask;
        }
        public Task DeleteHostAsync(Guid hostId, CancellationToken cancellationToken)
        {
            _hosts.RemoveAll(h => h.HostId == hostId);
            return Task.CompletedTask;
        }
        public Task<TrustedHostKey?> GetHostKeyAsync(Guid hostId, CancellationToken cancellationToken)
            => Task.FromResult(_keys.TryGetValue(hostId, out var k) ? k : null);
        public Task SaveHostKeyAsync(TrustedHostKey hostKey, CancellationToken cancellationToken)
        {
            _keys[hostKey.HostId] = hostKey;
            return Task.CompletedTask;
        }
    }

    private sealed class NoopCredentialStore : ICredentialStore
    {
        public string ProviderName => "Test Store";
        public Task SaveSecretAsync(string credentialRef, string secret, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<string?> GetSecretAsync(string credentialRef, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task DeleteSecretAsync(string credentialRef, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void ClampPosition_ShouldAllowDraggingOutLeftAndRightWhileKeepingRecoverableHandle()
    {
        var (left, top) = VirtualWindowCoordinator.ClampPosition(-120, -40, 1280, 720, windowWidth: 720);
        Assert.Equal(-120, left);
        Assert.Equal(-VirtualWindowCoordinator.WindowResizeOutset, top);

        var (farLeft, _) = VirtualWindowCoordinator.ClampPosition(-900, 10, 1280, 720, windowWidth: 720);
        Assert.Equal(-(720 - VirtualWindowCoordinator.VisibleHandleMargin), farLeft);

        var (rightClamped, bottomClamped) = VirtualWindowCoordinator.ClampPosition(2000, 1500, 1280, 720, windowWidth: 720);
        Assert.Equal(1280 - VirtualWindowCoordinator.VisibleHandleMargin, rightClamped);
        Assert.Equal(720 - 48, bottomClamped);
    }

    [Fact]
    public void ClampDesktopIconPosition_ShouldKeepIconStrictlyInsideDesktopBounds()
    {
        var (topLeftX, topLeftY) = VirtualWindowCoordinator.ClampDesktopIconPosition(-100, -50, 96, 82, 1280, 720);
        Assert.Equal(8, topLeftX);
        Assert.Equal(8, topLeftY);

        var (bottomRightX, bottomRightY) = VirtualWindowCoordinator.ClampDesktopIconPosition(2000, 1200, 96, 82, 1280, 720);
        Assert.Equal(1280 - 96 - 8, bottomRightX);
        Assert.Equal(720 - 82 - 8, bottomRightY);

        var (midX, midY) = VirtualWindowCoordinator.ClampDesktopIconPosition(320, 180, 96, 82, 1280, 720);
        Assert.Equal(320, midX);
        Assert.Equal(180, midY);
    }

    [Fact]
    public void ResolveNewWindowPosition_ShouldCenterAndCascadeLikeMacOs()
    {
        // 1280x760 视口，扣除 86px Dock 预留高度 -> 可用高 674
        // 760x490 窗口居中位置：(1280-760)/2 = 260, (674-490)/2 = 92
        var first = VirtualWindowCoordinator.ResolveNewWindowPosition(760, 490, 1280, 760, null, []);
        Assert.Equal((260, 92), first);

        // 第 2 个同类窗口：最近活动窗口在中心 -> 向右下偏移 +(26, 26)
        var second = VirtualWindowCoordinator.ResolveNewWindowPosition(760, 490, 1280, 760, first, [first]);
        Assert.Equal((286, 118), second);

        // 第 3 个同类窗口：最近活动窗口在级联链上且中心仍被占用 -> 继续向右下偏移 +(26, 26)
        var third = VirtualWindowCoordinator.ResolveNewWindowPosition(760, 490, 1280, 760, second, [second, first]);
        Assert.Equal((312, 144), third);

        // 若最近活动窗口已被用户拖离中心 -> 新窗口回到中心
        var moved = (40.0, 20.0);
        var backToCenter = VirtualWindowCoordinator.ResolveNewWindowPosition(760, 490, 1280, 760, moved, [moved]);
        Assert.Equal((260, 92), backToCenter);
    }

    [Fact]
    public void DesktopIconLayoutStore_ShouldPersistAndRestorePerHost()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"octodesk-icons-{Guid.NewGuid():N}.json");
        try
        {
            var hostA = Guid.NewGuid();
            var hostB = Guid.NewGuid();

            var store1 = new DesktopIconLayoutStore(tempFile);
            store1.Save(hostA, new Dictionary<string, DesktopIconPosition>
            {
                ["files"] = new(120.5, 44.0),
                ["terminal"] = new(240.0, 160.5)
            });
            store1.Save(hostB, new Dictionary<string, DesktopIconPosition>
            {
                ["files"] = new(500.0, 88.0)
            });

            // 模拟重新启动应用后创建新的 store 实例加载
            var store2 = new DesktopIconLayoutStore(tempFile);
            var restoredA = store2.Load(hostA);
            var restoredB = store2.Load(hostB);

            Assert.Equal(2, restoredA.Count);
            Assert.Equal(new DesktopIconPosition(120.5, 44.0), restoredA["files"]);
            Assert.Equal(new DesktopIconPosition(240.0, 160.5), restoredA["terminal"]);
            Assert.Single(restoredB);
            Assert.Equal(new DesktopIconPosition(500.0, 88.0), restoredB["files"]);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task LoadSavedHostsAsync_WhenEmpty_ShouldShowServerManagerWithoutDemoTabs()
    {
        var hostService = new HostManagementService(new InMemoryHostRepository(), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(new StubSshSessionManager(), hostService);

        await vm.LoadSavedHostsAsync();

        Assert.Empty(vm.Workspaces);
        Assert.True(vm.IsServerManagerOpen);
        Assert.True(vm.HasNoSavedHosts);
    }

    [Fact]
    public async Task ConnectAndTrustHostKey_ShouldLoadRealFilesMetricsAndServices()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "我的主机",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Production,
            "默认分组",
            "待探测",
            false,
            AuthType.Password,
            CredentialRef: "host:test");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();

        Assert.Single(vm.Workspaces);
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);

        // 首次连接应弹出主机指纹确认
        Assert.True(vm.IsHostKeyDialogOpen);
        Assert.Contains("SHA256:FirstSeenKey", vm.PendingHostKeyFingerprint);

        // 用户确认信任后连接成功并加载真实目录、监控、服务以及远端 setting.json
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        Assert.True(vm.ActiveWorkspace?.IsConnected);
        Assert.Single(vm.ActiveWorkspace!.Files);
        Assert.Equal("app", vm.ActiveWorkspace.Files[0].Name);
        // 活动监视器窗口未打开时不后台采样；打开活动监视器后立即触发采样
        Assert.Equal("未知", vm.ActiveWorkspace.CpuSummary);
        vm.OpenOrFocusWindow("monitor");
        await Task.Delay(50);
        Assert.Equal("15.2%", vm.ActiveWorkspace.CpuSummary);
        Assert.Single(vm.ActiveWorkspace.Services);
        Assert.True(vm.ActiveWorkspace.IsFileGridView);
        Assert.False(vm.ActiveWorkspace.ShowHiddenFiles);

        // 修改偏好后自动保存回对应服务器
        vm.ActiveWorkspace.IsFileGridView = false;
        vm.ActiveWorkspace.ShowHiddenFiles = true;
        await vm.SaveActiveWorkspaceSettingsAsync(CancellationToken.None);
        Assert.Equal(1, sshStub.SaveSettingsCallCount);
        Assert.Equal("list", sshStub.StoredSettings.FileManagerViewMode);
        Assert.True(sshStub.StoredSettings.ShowHiddenFiles);
    }

    [Fact]
    public async Task TestNewHostConnectionAsync_ShouldDisplaySuccessAndSha256Fingerprint()
    {
        var hostService = new HostManagementService(new InMemoryHostRepository(), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(new StubSshSessionManager(), hostService);

        vm.OpenAddHostDialog();
        vm.NewHostAddress = "10.24.0.88";
        vm.NewHostPortText = "22";
        vm.NewHostUsername = "ubuntu";
        vm.NewHostSecret = "secret";

        await vm.TestNewHostConnectionAsync();

        Assert.True(vm.IsTestConnectionSuccess);
        Assert.Contains("SHA256:TestFingerprint123", vm.TestConnectionFingerprint);
    }

    [Fact]
    public void UploadTransferItem_ShouldCalculateProgressSpeedAndCancelCleanly()
    {
        var item = new UploadTransferItem(Guid.NewGuid(), Guid.NewGuid(), "生产节点", "archive.tar.gz", "/var/www", false);
        item.ApplyProgress(new UploadProgressReport(item.TaskId, "传输中", 5 * 1024 * 1024, 10 * 1024 * 1024, 2.5 * 1024 * 1024, 0, 1, "archive.tar.gz"));

        Assert.Equal(50.0, item.ProgressPercent, 1);
        Assert.Contains("2.5 MB/s", item.SpeedText);
        Assert.Contains("5 MB / 10 MB", item.BytesText);
        Assert.True(item.IsActive);

        item.MarkCancelled();
        Assert.False(item.IsActive);
        Assert.Equal("已取消", item.StatusText);
        Assert.Equal("—", item.SpeedText);
    }

    [Fact]
    public async Task DownloadRemoteEntry_AndOpenTransferTarget_ShouldTrackSourceDestinationAndHighlightFile()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "生产 API 01",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Production,
            "默认分组",
            "Ubuntu 24.04",
            false,
            AuthType.Password,
            CredentialRef: "host:test");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        var entry = vm.ActiveWorkspace!.Files[0];
        vm.DownloadRemoteEntry(entry);

        Assert.Single(vm.Transfers);
        var downloadTask = vm.Transfers[0];
        Assert.True(downloadTask.IsDownload);
        Assert.Equal("生产 API 01", downloadTask.SourceHostName);
        Assert.Equal("/home/ubuntu/app", downloadTask.SourcePath);
        Assert.Equal("宿主机", downloadTask.DestinationHostName);
        Assert.EndsWith("app", downloadTask.DestinationPath, StringComparison.Ordinal);
        Assert.True(vm.ShowDesktopTransferOverlay);

        // 等待异步下载完成
        await Task.Delay(120);
        Assert.True(downloadTask.IsCompleted);

        // 验证已完成上传任务点击「打开目录」后能自动高亮目标文件
        var uploadItem = new UploadTransferItem(
            Guid.NewGuid(),
            vm.ActiveWorkspace.WorkspaceId,
            vm.ActiveWorkspace.Name,
            "app",
            "/home/ubuntu",
            true,
            TransferDirection.UploadToServer,
            "宿主机",
            "/tmp/app");
        uploadItem.MarkCompleted(1);

        await vm.OpenTransferTargetAsync(uploadItem);
        Assert.NotNull(vm.SelectedFile);
        Assert.Equal("app", vm.SelectedFile!.Name);
    }

    [Fact]
    public void FileNameConflictResolver_ShouldPreserveExtensionsAndAvoidOverwriting()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "report.pdf",
            "report (1).pdf",
            "backup.tar.gz",
            ".bashrc",
            ".env.local",
            "docs"
        };

        Assert.Equal("report (2).pdf", FileNameConflictResolver.ResolveUniqueName("report.pdf", false, existing.Contains));
        Assert.Equal("backup (1).tar.gz", FileNameConflictResolver.ResolveUniqueName("backup.tar.gz", false, existing.Contains));
        Assert.Equal(".bashrc (1)", FileNameConflictResolver.ResolveUniqueName(".bashrc", false, existing.Contains));
        Assert.Equal(".env (1).local", FileNameConflictResolver.ResolveUniqueName(".env.local", false, existing.Contains));
        Assert.Equal("docs (1)", FileNameConflictResolver.ResolveUniqueName("docs", true, existing.Contains));
        Assert.Equal("fresh.txt", FileNameConflictResolver.ResolveUniqueName("fresh.txt", false, existing.Contains));
    }

    [Fact]
    public void UploadTransferItem_ApplyProgress_ShouldUpdateResolvedNameAndDestinationPath()
    {
        var item = new UploadTransferItem(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "宿主机",
            "report.pdf",
            "/Users/test/Downloads/report.pdf",
            false,
            TransferDirection.DownloadToLocal,
            "生产节点",
            "/var/log/report.pdf");

        item.ApplyProgress(new UploadProgressReport(
            item.TaskId,
            "下载中",
            512,
            1024,
            1024,
            0,
            1,
            "report (1).pdf",
            ResolvedItemName: "report (1).pdf",
            ResolvedDestinationPath: "/Users/test/Downloads/report (1).pdf"));

        Assert.Equal("report (1).pdf", item.ItemName);
        Assert.Equal("/Users/test/Downloads/report (1).pdf", item.DestinationPath);
    }

    [Fact]
    public void WindowsNativeFileDragService_BuildDropFilesPayload_ShouldEncodeUnicodeDropFilesHeader()
    {
        const string samplePath = @"C:\Users\tester\Desktop\report.pdf";
        var payload = WindowsNativeFileDragService.BuildDropFilesPayload(samplePath);

        Assert.Equal(20, BitConverter.ToInt32(payload, 0)); // pFiles offset
        Assert.Equal(1, BitConverter.ToInt32(payload, 16)); // fWide = 1 (Unicode)

        var decoded = Encoding.Unicode.GetString(payload, 20, payload.Length - 20);
        Assert.Equal(samplePath + "\0\0", decoded);
    }

    [Fact]
    public void RemoteFileEntry_ShouldClassifyPopularFileTypesAndBadges()
    {
        static RemoteFileEntry Make(string name, bool isDir = false)
            => new(name, isDir, "1 KB", "2026-11-27 17:00", "-rw-r--r--", "1000");

        Assert.Equal(RemoteFileKind.Directory, Make("project", true).FileKind);
        Assert.Equal(RemoteFileKind.Image, Make("1.png").FileKind);
        Assert.Equal("PNG", Make("1.png").ExtensionBadge);
        Assert.Equal(RemoteFileKind.Code, Make("test.proto").FileKind);
        Assert.Equal("PROTO", Make("test.proto").ExtensionBadge);
        Assert.Equal(RemoteFileKind.Config, Make("setting.json").FileKind);
        Assert.Equal(RemoteFileKind.Config, Make("Dockerfile").FileKind);
        Assert.Equal(RemoteFileKind.Archive, Make("release.tar.gz").FileKind);
        Assert.Equal("TGZ", Make("release.tar.gz").ExtensionBadge);
        Assert.Equal(RemoteFileKind.Pdf, Make("spec.pdf").FileKind);
        Assert.Equal(RemoteFileKind.Video, Make("demo.mp4").FileKind);
        Assert.Equal(RemoteFileKind.Audio, Make("track.mp3").FileKind);
        Assert.Equal(RemoteFileKind.Database, Make("octodesk.db").FileKind);
        Assert.Equal(RemoteFileKind.Text, Make("README.md").FileKind);

        var symlinkDir = new RemoteFileEntry("current", true, "—", "2026-11-27 18:00", "lrwxrwxrwx", "1000", IsSymbolicLink: true);
        var hardlinkFile = new RemoteFileEntry("data.bin", false, "4 KB", "2026-11-27 18:00", "-rw-r--r--", "1000", IsHardLink: true);
        Assert.True(symlinkDir.IsLink);
        Assert.True(symlinkDir.IsSymbolicLink);
        Assert.False(symlinkDir.IsHardLink);
        Assert.True(hardlinkFile.IsLink);
        Assert.True(hardlinkFile.IsHardLink);
        Assert.False(hardlinkFile.IsSymbolicLink);
    }

    [Fact]
    public async Task RenameFileEntryAsync_WhenRemoteAtomicCommandReportsConflict_ShouldFailAndShowDialog()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "测试主机",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Development,
            "默认分组",
            "Ubuntu 24.04",
            false,
            AuthType.Password,
            CredentialRef: "host:rename");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        var entry = vm.ActiveWorkspace!.Files[0];
        var ok = await vm.RenameFileEntryAsync(entry, "conflict");

        Assert.False(ok);
        Assert.True(vm.IsDialogOpen);
        Assert.Contains("File exists", vm.DialogMessage);
        // 失败后必须回滚恢复原实际名称
        Assert.Equal("app", vm.ActiveWorkspace.Files[0].Name);
        Assert.Equal("app", vm.SelectedFile?.Name);
    }

    [Fact]
    public async Task NewFileManagerWindowAsync_ShouldOpenSecondWindowAtCurrentPathAndRemoveOnClose()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "多窗主机",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Development,
            "默认分组",
            "Ubuntu 24.04",
            false,
            AuthType.Password,
            CredentialRef: "host:multiwin");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        await vm.NavigateToPathAsync("/var/log");
        var initialWindowCount = vm.ActiveWindows.Count;

        await vm.NewFileManagerWindowAsync();

        Assert.Equal(initialWindowCount + 1, vm.ActiveWindows.Count);
        var newWin = vm.ActiveWindows.Last();
        Assert.True(newWin.IsSecondaryFileManager);
        Assert.Equal("/var/log", newWin.CurrentPath);
        Assert.True(newWin.IsFocused);

        // 关闭新建的副窗口应直接从窗口列表移除
        vm.CloseVirtualWindow(newWin);
        Assert.Equal(initialWindowCount, vm.ActiveWindows.Count);
    }

    [Fact]
    public async Task SilentRefreshOpenDirectoriesOnceAsync_ShouldSkipUnchangedPreserveSelectionAndRespectInlineRename()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "静默刷新主机",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Development,
            "默认分组",
            "Ubuntu 24.04",
            false,
            AuthType.Password,
            CredentialRef: "host:silent");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        var fileWin = vm.ActiveWindows.First(w => w.WindowKey == "files");
        var initialRef = fileWin.Files;

        // 1. 内容无变化时零替换（不闪烁）
        await vm.SilentRefreshOpenDirectoriesOnceAsync(vm.ActiveWorkspace!, CancellationToken.None);
        Assert.Same(initialRef, fileWin.Files);

        // 2. 正在内联重命名时跳过刷新（不打断输入）
        fileWin.IsInlineRenaming = true;
        sshStub.StubDirectoryEntries =
        [
            new RemoteFileEntry("app", true, "—", "2026-11-27 15:00", "drwxr-xr-x", "1000"),
            new RemoteFileEntry("new.log", false, "2 KB", "2026-11-27 17:55", "-rw-r--r--", "1000")
        ];
        await vm.SilentRefreshOpenDirectoriesOnceAsync(vm.ActiveWorkspace!, CancellationToken.None);
        Assert.Single(fileWin.Files);

        // 3. 退出重命名后静默刷新并保留当前选中项
        fileWin.IsInlineRenaming = false;
        await vm.SilentRefreshOpenDirectoriesOnceAsync(vm.ActiveWorkspace!, CancellationToken.None);
        Assert.Equal(2, fileWin.Files.Count);
        Assert.Equal("app", fileWin.SelectedFile?.Name);
    }

    [Fact]
    public async Task CreateNewEntryAsync_ShouldCreateFolderAndFileWithConflictSafeNames()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "新建测试主机",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Development,
            "默认分组",
            "Ubuntu 24.04",
            false,
            AuthType.Password,
            CredentialRef: "host:create");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        var dir1 = await vm.CreateNewEntryAsync(isDirectory: true);
        var dir2 = await vm.CreateNewEntryAsync(isDirectory: true);
        var file1 = await vm.CreateNewEntryAsync(isDirectory: false);

        Assert.NotNull(dir1);
        Assert.Equal("未命名文件夹", dir1!.Name);
        Assert.NotNull(dir2);
        Assert.Equal("未命名文件夹 (1)", dir2!.Name);
        Assert.NotNull(file1);
        Assert.Equal("未命名文件.txt", file1!.Name);
        Assert.Equal("未命名文件.txt", vm.SelectedFile?.Name);
    }

    [Fact]
    public async Task DeleteRequiresTypingOne_AndCompressExtractShouldTrackProgress()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "归档删除主机",
            "10.0.0.10",
            22,
            "ubuntu",
            ServerEnvironment.Development,
            "默认分组",
            "Ubuntu 24.04",
            false,
            AuthType.Password,
            CredentialRef: "host:del");

        var sshStub = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(sshStub, hostService);
        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        var entry = vm.ActiveWorkspace!.Files[0];
        vm.RequestDeleteEntry(entry);

        Assert.True(vm.IsDialogOpen);
        Assert.True(vm.IsDialogInputConfirmMode);
        Assert.Contains("不可恢复", vm.DialogMessage);
        Assert.False(vm.CanConfirmDialogAction);

        // 输入非 1 不可确认
        vm.DialogConfirmInput = "2";
        Assert.False(vm.CanConfirmDialogAction);
        await vm.ConfirmDialogActionAsync(CancellationToken.None);
        Assert.Equal(0, sshStub.DeleteCallCount);

        // 输入 1 允许删除并执行
        vm.DialogConfirmInput = "1";
        Assert.True(vm.CanConfirmDialogAction);
        await vm.ConfirmDialogActionAsync(CancellationToken.None);
        Assert.Equal(1, sshStub.DeleteCallCount);

        // 空白处压缩当前目录与解压归档均应生成桌面进度任务
        vm.CompressTarget(null);
        Assert.Single(vm.Transfers);
        Assert.Equal("压缩", vm.Transfers[0].DirectionTag);
        Assert.Equal("ubuntu.tar.gz", vm.Transfers[0].ItemName);

        var archive = new RemoteFileEntry("release.tar.gz", false, "1 MB", "2026-11-27 18:40", "-rw-r--r--", "1000");
        vm.ExtractArchive(archive);
        Assert.Equal(2, vm.Transfers.Count);
        Assert.Equal("解压", vm.Transfers[0].DirectionTag);
        Assert.Equal("release", vm.Transfers[0].ItemName);

        // 多选压缩：默认命名为 <当前目录名>-<选中数量>.tar.gz，连续压缩遇重名时自动避让
        var multi = new RemoteFileEntry[]
        {
            new("a.txt", false, "1 KB", "2026-11-27 18:40", "-rw-r--r--", "1000"),
            new("b.txt", false, "2 KB", "2026-11-27 18:40", "-rw-r--r--", "1000")
        };
        vm.CompressTarget(multi);
        Assert.Equal("ubuntu-2.tar.gz", vm.Transfers[0].ItemName);

        vm.CompressTarget(multi);
        Assert.Equal("ubuntu-2 (1).tar.gz", vm.Transfers[0].ItemName);
    }

    [Fact]
    public void FileSelectionHelper_ShouldSupportToggleRangeAndMarquee()
    {
        // 1. Command / Ctrl 多选切换（新增 & 取消）
        var toggled1 = FileSelectionHelper.ToggleIndex([1, 3], 5);
        Assert.Equal([1, 3, 5], toggled1);
        var toggled2 = FileSelectionHelper.ToggleIndex(toggled1, 3);
        Assert.Equal([1, 5], toggled2);

        // 2. Shift 正向与反向连续选中，以及与 Cmd/Ctrl 叠加
        var forwardRange = FileSelectionHelper.SelectRange([0], anchorIndex: 2, targetIndex: 5, itemCount: 8, additive: false);
        Assert.Equal([2, 3, 4, 5], forwardRange);

        var backwardRange = FileSelectionHelper.SelectRange(forwardRange, anchorIndex: 5, targetIndex: 2, itemCount: 8, additive: false);
        Assert.Equal([2, 3, 4, 5], backwardRange);

        var additiveRange = FileSelectionHelper.SelectRange([0], anchorIndex: 3, targetIndex: 5, itemCount: 8, additive: true);
        Assert.Equal([0, 3, 4, 5], additiveRange);

        // 3. 拖动范围框选：普通框选 / Shift 并集框选 / Cmd(Ctrl) 切换框选
        var plainMarquee = FileSelectionHelper.ApplyMarqueeSelection([0], [2, 3, 4], isToggleModifier: false, isAdditiveModifier: false);
        Assert.Equal([2, 3, 4], plainMarquee);

        var shiftMarquee = FileSelectionHelper.ApplyMarqueeSelection([0, 2], [2, 3, 4], isToggleModifier: false, isAdditiveModifier: true);
        Assert.Equal([0, 2, 3, 4], shiftMarquee);

        var cmdMarquee = FileSelectionHelper.ApplyMarqueeSelection([0, 2], [2, 3, 4], isToggleModifier: true, isAdditiveModifier: false);
        Assert.Equal([0, 3, 4], cmdMarquee);
    }

    [Fact]
    public void ServerPreferences_VirtualWindow_ShouldExistAndDefaultClosed()
    {
        var host = new HostProfile(Guid.NewGuid(), "srv-a", "10.0.0.1", 22, "root", ServerEnvironment.Production, "Default", "Linux", false);
        var windows = VirtualWindowFactory.CreateDefaultWindows(host);
        var pref = Assert.Single(windows, w => w.WindowKey == "server-preferences");
        Assert.Equal(VirtualWindowKind.ServerPreferences, pref.Kind);
        Assert.False(pref.IsOpen);
    }

    [Fact]
    public void WorkspaceTab_RemoteWallpaperPath_ShouldRoundTripAndStayIsolatedPerServer()
    {
        var ownerWindowId = Guid.NewGuid();
        var serverA = new HostProfile(Guid.NewGuid(), "srv-a", "10.0.0.1", 22, "root", ServerEnvironment.Production, "Default", "Linux", false);
        var serverB = new HostProfile(Guid.NewGuid(), "srv-b", "10.0.0.2", 22, "root", ServerEnvironment.Staging, "Default", "Linux", false);

        var tabA = new WorkspaceTabViewModel(serverA, ownerWindowId);
        var tabB = new WorkspaceTabViewModel(serverB, ownerWindowId);

        var remotePath = "/root/.octoDeskSSH/wallpaper.png";
        tabA.ApplyRemoteSettings(new RemoteWorkspaceSettings(
            FileManagerViewMode: "grid",
            ShowHiddenFiles: false,
            WallpaperRemotePath: remotePath));

        Assert.Equal(remotePath, tabA.RemoteWallpaperPath);
        Assert.Equal(remotePath, tabA.ToRemoteSettings().WallpaperRemotePath);

        // 服务器 B 不受服务器 A 的壁纸路径污染
        Assert.Null(tabB.RemoteWallpaperPath);
        Assert.Null(tabB.ToRemoteSettings().WallpaperRemotePath);
    }

    [Fact]
    public void VirtualWindowTransitionAnimator_ShouldComputeSmoothMinimizeAndRestoreFrames()
    {
        const double dx = -120.0;
        const double dy = 360.0;

        // 最小化首帧 -> 中间帧 -> 尾帧
        var minStart = VirtualWindowTransitionAnimator.ComputeFrame(0.0, isMinimizing: true, dx, dy);
        var minMid = VirtualWindowTransitionAnimator.ComputeFrame(0.5, isMinimizing: true, dx, dy);
        var minEnd = VirtualWindowTransitionAnimator.ComputeFrame(1.0, isMinimizing: true, dx, dy);

        Assert.Equal(0.0, minStart.TranslateX, 3);
        Assert.Equal(1.0, minStart.ScaleX, 3);
        Assert.Equal(1.0, minStart.Opacity, 3);
        Assert.True(minMid.ScaleX < 1.0 && minMid.ScaleX > VirtualWindowTransitionAnimator.MinScaleX);
        Assert.Equal(dx, minEnd.TranslateX, 3);
        Assert.Equal(dy, minEnd.TranslateY, 3);
        Assert.Equal(VirtualWindowTransitionAnimator.MinScaleX, minEnd.ScaleX, 3);
        Assert.Equal(0.0, minEnd.Opacity, 3);

        // 还原首帧 -> 尾帧
        var resStart = VirtualWindowTransitionAnimator.ComputeFrame(0.0, isMinimizing: false, dx, dy);
        var resEnd = VirtualWindowTransitionAnimator.ComputeFrame(1.0, isMinimizing: false, dx, dy);

        Assert.Equal(dx, resStart.TranslateX, 3);
        Assert.Equal(dy, resStart.TranslateY, 3);
        Assert.Equal(0.0, resStart.Opacity, 3);
        Assert.Equal(0.0, resEnd.TranslateX, 3);
        Assert.Equal(0.0, resEnd.TranslateY, 3);
        Assert.Equal(1.0, resEnd.ScaleX, 3);
        Assert.Equal(1.0, resEnd.ScaleY, 3);
        Assert.Equal(1.0, resEnd.Opacity, 3);
    }

    [Fact]
    public void VirtualWindowViewModel_IsMinimizeAnimating_ShouldKeepRenderedWithoutAffectingBusinessVisibility()
    {
        var model = new VirtualWindowModel("files", VirtualWindowKind.FileManager, "文件管理器", "srv", 40, 40, 720, 480, 10, true, false, false, true);
        var vm = new VirtualWindowViewModel(model);

        Assert.True(vm.IsVisibleOnDesktop);
        Assert.True(vm.IsRenderedOnDesktop);

        vm.IsMinimized = true;
        vm.IsMinimizeAnimating = true;
        Assert.False(vm.IsVisibleOnDesktop);
        Assert.True(vm.IsRenderedOnDesktop);

        vm.IsMinimizeAnimating = false;
        Assert.False(vm.IsRenderedOnDesktop);
        Assert.Equal("files", VirtualWindowTransitionAnimator.ResolveDockKey(vm));
    }

    [Fact]
    public async Task MoveFileEntriesToDirectory_ShouldMoveValidItemsAndSkipSelfOrFileTarget()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "移动测试主机",
            "10.0.0.20",
            22,
            "ubuntu",
            ServerEnvironment.Production,
            "默认分组",
            "Linux",
            false);

        var ssh = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService);

        await vm.LoadSavedHostsAsync();
        await vm.ConnectActiveWorkspaceAsync(CancellationToken.None);
        await vm.TrustHostKeyAndConnectAsync(CancellationToken.None);

        var targetDir = new RemoteFileEntry("archive", true, "—", "2026-11-30 07:00", "drwxr-xr-x", "1000");
        var fileA = new RemoteFileEntry("notes.txt", false, "1 KB", "2026-11-30 07:00", "-rw-r--r--", "1000");
        var dirB = new RemoteFileEntry("logs", true, "—", "2026-11-30 07:00", "drwxr-xr-x", "1000");

        // 1. 拖到普通文件上不允许移动
        var rejected = await vm.MoveFileEntriesToDirectoryAsync([fileA], fileA);
        Assert.False(rejected);
        Assert.Empty(ssh.RecordedMoves);

        // 2. 拖到目录上：自动跳过目标目录自身，只移动有效的文件与目录
        var moved = await vm.MoveFileEntriesToDirectoryAsync([fileA, dirB, targetDir], targetDir);
        Assert.True(moved);
        Assert.Equal(2, ssh.RecordedMoves.Count);
        Assert.All(ssh.RecordedMoves, m =>
        {
            Assert.True(m.IsMove);
            Assert.Equal("/home/ubuntu", m.SourceDir);
            Assert.Equal("/home/ubuntu/archive", m.DestDir);
        });
        Assert.Contains(ssh.RecordedMoves, m => m.EntryName == "notes.txt");
        Assert.Contains(ssh.RecordedMoves, m => m.EntryName == "logs");
    }

    [Fact]
    public async Task HeartbeatAutoReconnect_ShouldReconnectAfterUnexpectedDisconnect()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "自动重连测试主机",
            "10.0.0.21",
            22,
            "ubuntu",
            ServerEnvironment.Production,
            "默认分组",
            "Linux",
            false);

        var ssh = new StubSshSessionManager { AllowTrustedReconnect = true };
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService);

        // 验证默认自动重连间隔严格为 1 秒
        Assert.Equal(TimeSpan.FromSeconds(1), vm.AutoReconnectInterval);

        vm.HeartbeatInterval = TimeSpan.FromMilliseconds(30);
        vm.AutoReconnectInterval = TimeSpan.FromMilliseconds(30);

        await vm.LoadSavedHostsAsync();
        vm.RuntimePasswordInput = "test-secret";
        await vm.SubmitRuntimePasswordAsync(CancellationToken.None);

        var tab = Assert.IsType<WorkspaceTabViewModel>(vm.ActiveWorkspace);
        Assert.True(tab.IsConnected);
        var originalSessionId = tab.SessionId;
        var initialConnects = ssh.ConnectCallCount;

        // 模拟意外断线且第一次重连失败，第二次重连成功
        ssh.FailNextReconnectCount = 1;
        ssh.IsSessionAlive = false;

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && (tab.SessionId == originalSessionId || !tab.IsConnected))
        {
            await Task.Delay(25);
        }

        Assert.True(tab.IsConnected);
        Assert.False(tab.IsAutoReconnecting);
        Assert.NotEqual(originalSessionId, tab.SessionId);
        Assert.True(ssh.ConnectCallCount >= initialConnects + 2);
    }

    [Fact]
    public async Task HeartbeatAutoReconnect_ShouldNotReconnectWhenUserDisconnected()
    {
        var host = new HostProfile(
            Guid.NewGuid(),
            "主动断开测试主机",
            "10.0.0.22",
            22,
            "ubuntu",
            ServerEnvironment.Production,
            "默认分组",
            "Linux",
            false);

        var ssh = new StubSshSessionManager { AllowTrustedReconnect = true };
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(25),
            AutoReconnectInterval = TimeSpan.FromMilliseconds(25)
        };

        await vm.LoadSavedHostsAsync();
        vm.RuntimePasswordInput = "test-secret";
        await vm.SubmitRuntimePasswordAsync(CancellationToken.None);

        var tab = Assert.IsType<WorkspaceTabViewModel>(vm.ActiveWorkspace);
        Assert.True(tab.IsConnected);
        var connectsBeforeDisconnect = ssh.ConnectCallCount;

        // 用户主动点击断开后，即使底层会话不可用也不应触发自动重连
        await vm.DisconnectActiveWorkspaceAsync(CancellationToken.None);
        ssh.IsSessionAlive = false;
        await Task.Delay(150);

        Assert.True(tab.IsUserDisconnected);
        Assert.False(tab.IsConnected);
        Assert.False(tab.IsAutoReconnecting);
        Assert.Equal(connectsBeforeDisconnect, ssh.ConnectCallCount);
    }

    [Fact]
    public async Task ServerManager_FilterSearchFavoriteAndDuplicate_ShouldWork()
    {
        var hostA = new HostProfile(
            Guid.NewGuid(), "生产网关", "10.1.0.10", 22, "ops",
            ServerEnvironment.Production, "核心集群", "Ubuntu 24.04", IsFavorite: true);
        var hostB = new HostProfile(
            Guid.NewGuid(), "测试数据库", "10.2.0.20", 2222, "dbadmin",
            ServerEnvironment.Database, "数据层", "Debian 12", IsFavorite: false);

        var ssh = new StubSshSessionManager();
        var repo = new InMemoryHostRepository(hostA, hostB);
        var hostService = new HostManagementService(repo, new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService);

        await vm.LoadSavedHostsAsync();
        Assert.Equal(2, vm.FilteredWorkspaces.Count);
        Assert.Equal(2, vm.ServerManagerGroupNavItems.Count);
        // 收藏主机优先排在前面
        Assert.Equal("生产网关", vm.FilteredWorkspaces[0].Name);

        // 切换到「已收藏」筛选
        var favNav = vm.ServerManagerSystemNavItems.First(n => n.Key == "favorites");
        vm.SelectServerManagerNav(favNav);
        Assert.Single(vm.FilteredWorkspaces);
        Assert.Equal("生产网关", vm.FilteredWorkspaces[0].Name);

        // 切换到「数据层」分组
        var dbGroupNav = vm.ServerManagerGroupNavItems.First(n => n.Title == "数据层");
        vm.SelectServerManagerNav(dbGroupNav);
        Assert.Single(vm.FilteredWorkspaces);
        Assert.Equal("测试数据库", vm.FilteredWorkspaces[0].Name);

        // 重置并按关键字搜索地址
        vm.ClearServerManagerSearch();
        vm.ServerManagerSearchQuery = "10.2.0.20";
        Assert.Single(vm.FilteredWorkspaces);
        Assert.Equal("测试数据库", vm.FilteredWorkspaces[0].Name);

        // 一键收藏切换
        var dbTab = vm.FilteredWorkspaces[0];
        await vm.ToggleHostFavoriteAsync(dbTab, CancellationToken.None);
        Assert.True(dbTab.IsFavorite);
        Assert.Equal(2, vm.FavoriteHostCount);

        // 克隆配置：唯一序号命名（名称(1)、名称(2)）
        vm.DuplicateHost(dbTab);
        Assert.True(vm.IsAddHostDialogOpen);
        Assert.Equal("测试数据库(1)", vm.NewHostName);
        Assert.Equal("10.2.0.20", vm.NewHostAddress);
        Assert.Equal("2222", vm.NewHostPortText);
        Assert.Equal("数据层", vm.NewHostGroupName);

        Assert.Equal("本机(2)", DesktopShellViewModel.GenerateUniqueDuplicateHostName("本机(1)", ["本机", "本机(1)"]));
        Assert.Equal("本机(3)", DesktopShellViewModel.GenerateUniqueDuplicateHostName("本机", ["本机", "本机(1)", "本机(2)"]));

        // 删除服务器必须输入 1 确认，且删除后留在服务器管理页
        vm.CancelAddHostDialog();
        vm.IsServerManagerOpen = true;
        vm.RequestDeleteHost(vm.ActiveWorkspace);
        Assert.True(vm.IsDialogOpen);
        Assert.True(vm.IsDialogInputConfirmMode);
        Assert.False(vm.CanConfirmDialogAction);

        vm.DialogConfirmInput = "1";
        Assert.True(vm.CanConfirmDialogAction);
        await vm.ConfirmDialogActionAsync(CancellationToken.None);
        Assert.Single(vm.Workspaces);
        Assert.True(vm.IsServerManagerOpen);
    }

    [Fact]
    public async Task OpenWorkspaceTabs_ShouldPersistOrderCloseAndRestoreIndependently()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), $"octodesk-opentabs-{Guid.NewGuid():N}.json");
        try
        {
            var hostA = new HostProfile(Guid.NewGuid(), "节点 A", "10.0.1.1", 22, "ubuntu", ServerEnvironment.Production, "分组1", "Ubuntu", false);
            var hostB = new HostProfile(Guid.NewGuid(), "节点 B", "10.0.1.2", 22, "ubuntu", ServerEnvironment.Staging, "分组1", "Ubuntu", false);
            var hostC = new HostProfile(Guid.NewGuid(), "节点 C", "10.0.1.3", 22, "ubuntu", ServerEnvironment.Development, "分组1", "Ubuntu", false);

            var ssh = new StubSshSessionManager();
            var repo = new InMemoryHostRepository(hostA, hostB, hostC);
            var hostService = new HostManagementService(repo, new NoopCredentialStore());
            var store = new OctoDesk.Desktop.Services.OpenTabsStore(tempCache);

            using (var vm = new DesktopShellViewModel(ssh, hostService, openTabsStore: store))
            {
                await vm.LoadSavedHostsAsync();
                // 全部已保存 3 台，但首次无缓存只默认打开第 1 台
                Assert.Equal(3, vm.Workspaces.Count);
                Assert.Single(vm.OpenWorkspaceTabs);
                Assert.Equal(hostA.HostId, vm.OpenWorkspaceTabs[0].Host.HostId);

                // 再打开节点 B 和节点 C，并把节点 C 拖到最前面（顺序变为 C, A, B）
                vm.SelectWorkspace(vm.Workspaces.First(w => w.Host.HostId == hostB.HostId));
                vm.SelectWorkspace(vm.Workspaces.First(w => w.Host.HostId == hostC.HostId));
                Assert.Equal(3, vm.OpenWorkspaceTabs.Count);

                vm.MoveOpenWorkspaceTab(2, 0);
                Assert.Equal([hostC.HostId, hostA.HostId, hostB.HostId], vm.OpenWorkspaceTabs.Select(t => t.Host.HostId).ToArray());

                // 关闭节点 A：不删除服务器配置，剩余 [C, B]
                var tabA = vm.OpenWorkspaceTabs.First(t => t.Host.HostId == hostA.HostId);
                await vm.CloseWorkspaceTabAsync(tabA, CancellationToken.None);
                Assert.Equal(3, vm.Workspaces.Count);
                Assert.Equal([hostC.HostId, hostB.HostId], vm.OpenWorkspaceTabs.Select(t => t.Host.HostId).ToArray());
            }

            // 模拟重启：新 ViewModel 应从独立缓存精准还原 [C, B] 与激活项 C
            using (var vm2 = new DesktopShellViewModel(ssh, hostService, openTabsStore: store))
            {
                await vm2.LoadSavedHostsAsync();
                Assert.Equal(3, vm2.Workspaces.Count);
                Assert.Equal([hostC.HostId, hostB.HostId], vm2.OpenWorkspaceTabs.Select(t => t.Host.HostId).ToArray());
                Assert.Equal(hostC.HostId, vm2.ActiveWorkspace?.Host.HostId);

                // 关闭所有 Tab
                foreach (var tab in vm2.OpenWorkspaceTabs.ToList())
                {
                    await vm2.CloseWorkspaceTabAsync(tab, CancellationToken.None);
                }

                Assert.Empty(vm2.OpenWorkspaceTabs);
                Assert.Null(vm2.ActiveWorkspace);
                Assert.True(vm2.IsServerManagerOpen);
            }

            // 再次重启：应保持空 Tab 栏并直接显示服务器管理页
            using (var vm3 = new DesktopShellViewModel(ssh, hostService, openTabsStore: store))
            {
                await vm3.LoadSavedHostsAsync();
                Assert.Empty(vm3.OpenWorkspaceTabs);
                Assert.Null(vm3.ActiveWorkspace);
                Assert.True(vm3.IsServerManagerOpen);
            }
        }
        finally
        {
            if (File.Exists(tempCache)) File.Delete(tempCache);
        }
    }

    [Fact]
    public async Task ActivityMonitor_MetricsHistoryAndProcessTerminationConfirm_ShouldWork()
    {
        var host = new HostProfile(
            Guid.NewGuid(), "监控测试主机", "10.0.8.8", 22, "ubuntu",
            ServerEnvironment.Production, "默认分组", "Ubuntu 24.04", false);

        var ssh = new StubSshSessionManager { AllowTrustedReconnect = true };
        var hostService = new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService);

        await vm.LoadSavedHostsAsync();
        vm.RuntimePasswordInput = "pwd";
        await vm.SubmitRuntimePasswordAsync(CancellationToken.None);

        var tab = Assert.IsType<WorkspaceTabViewModel>(vm.ActiveWorkspace);
        var proc = new RemoteProcessEntry(
            Pid: 4321,
            User: "www-data",
            CpuPercent: 35.4,
            MemoryPercent: 8.2,
            RssBytes: 128 * 1024 * 1024,
            ElapsedTime: "01:15:20",
            State: "Sl",
            StartTime: "Tue Dec  1 10:00:00 2026",
            Command: "/usr/sbin/nginx -g daemon off;");

        tab.ApplyMetrics(new SystemMetricsSnapshot(
            OsPrettyName: "Ubuntu 24.04",
            KernelRelease: "6.8.0",
            UptimeDisplay: "2 天 3 小时",
            CpuCores: 8,
            CpuPercent: 42.5,
            MemoryPercent: 61.0,
            MemoryDetail: "9.8 GB / 16.0 GB",
            DiskRootPercent: 48.0,
            DiskRootDetail: "48 GB / 100 GB",
            SampledAt: DateTimeOffset.Now,
            LoadAverageDisplay: "0.85 / 0.72 / 0.60",
            NetworkRxBytesPerSec: 1_572_864,
            NetworkTxBytesPerSec: 524_288,
            DiskReadBytesPerSec: 2_097_152,
            DiskWriteBytesPerSec: 1_048_576,
            Processes: [proc]));

        Assert.True(tab.CpuHistory.Count >= 1);
        Assert.Equal(42.5, tab.CpuHistory[^1]);
        Assert.True(tab.MemoryHistory.Count >= 1);
        Assert.Equal(61.0, tab.MemoryHistory[^1]);
        Assert.Single(tab.NetworkRxHistory);
        Assert.Single(tab.DiskReadHistory);
        Assert.Contains("MB/s", tab.NetworkRxSummary);
        Assert.Contains("MB/s", tab.DiskReadSummary);

        // 1. 优雅结束 (TERM)：普通确认即可执行
        vm.RequestTerminateProcess(proc);
        Assert.True(vm.IsDialogOpen);
        Assert.False(vm.IsDialogInputConfirmMode);
        Assert.True(vm.CanConfirmDialogAction);
        await vm.ConfirmDialogActionAsync(CancellationToken.None);
        Assert.Single(ssh.RecordedTerminations);
        Assert.Equal((4321, proc.StartTime, false), ssh.RecordedTerminations[0]);

        // 2. 强制结束 (KILL)：必须输入 1 才能确认
        vm.RequestForceKillProcess(proc);
        Assert.True(vm.IsDialogOpen);
        Assert.True(vm.IsDialogInputConfirmMode);
        Assert.False(vm.CanConfirmDialogAction);
        vm.DialogConfirmInput = "1";
        Assert.True(vm.CanConfirmDialogAction);
        await vm.ConfirmDialogActionAsync(CancellationToken.None);
        Assert.Equal(2, ssh.RecordedTerminations.Count);
        Assert.Equal((4321, proc.StartTime, true), ssh.RecordedTerminations[1]);

        // 3. 采样间隔切换与暂停恢复
        vm.SetMonitorRefreshInterval("5");
        Assert.Equal(5, vm.MonitorRefreshIntervalSeconds);
        await vm.ToggleMonitorPauseAsync(CancellationToken.None);
        Assert.True(vm.IsMonitorPaused);
    }

    [Fact]
    public void ParseMetricsOutput_ShouldSupportBothLinuxAndMacOsTargets()
    {
        // 1. macOS (Darwin) 双次采样解析与速率差值验证
        var darwinState = new SshNetSessionManager.MetricsSamplingState();
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddSeconds(2);

        const string darwinSample1 = """
            ===PLATFORM===
            Darwin
            ===CORES===
            8
            ===CPU_PCT===
            160.00
            ===LOAD===
             3.88 4.40 4.88
            ===MEM_DARWIN===
            17179869184
            Mach Virtual Memory Statistics: (page size of 16384 bytes)
            Pages active: 200000.
            Pages wired down: 100000.
            Pages occupied by compressor: 100000.
            File-backed pages: 50000.
            ===SWAP_DARWIN===
            total = 8192.00M  used = 2048.00M  free = 6144.00M  (encrypted)
            ===UPTIME_DARWIN===
            { sec = 1796000000, usec = 0 } Tue Dec  1 00:00:00 2026
            1796090000
            ===NET_DARWIN===
            en0: 1000000 500000
            ===DISKIO_DARWIN===
            "Statistics" = {"Bytes (Read)"=10000000,"Bytes (Write)"=4000000}
            ===DISK_UNIT===
            K
            ===DISK===
            /dev/disk2s3s1 104857600 26214400 78643200 25% /
            ===MOUNTS===
            /dev/disk2s3s1 104857600 26214400 78643200 25% /
            /dev/disk2s1 104857600 52428800 52428800 50% /System/Volumes/Data
            ===PROCS===
             8447 ipuppy 45.7 0.4 66000 08:05:08 S Tue Dec 1 10:43:28 2026 /Applications/Demo.app/Demo --run
            """;

        const string darwinSample2 = """
            ===PLATFORM===
            Darwin
            ===CORES===
            8
            ===CPU_PCT===
            200.00
            ===LOAD===
             4.10 4.50 4.90
            ===MEM_DARWIN===
            17179869184
            Mach Virtual Memory Statistics: (page size of 16384 bytes)
            Pages active: 200000.
            Pages wired down: 100000.
            Pages occupied by compressor: 100000.
            File-backed pages: 50000.
            ===SWAP_DARWIN===
            total = 8192.00M  used = 2048.00M  free = 6144.00M  (encrypted)
            ===UPTIME_DARWIN===
            { sec = 1796000000, usec = 0 } Tue Dec  1 00:00:00 2026
            1796090002
            ===NET_DARWIN===
            en0: 1200000 600000
            ===DISKIO_DARWIN===
            "Statistics" = {"Bytes (Read)"=14000000,"Bytes (Write)"=6000000}
            ===DISK_UNIT===
            K
            ===DISK===
            /dev/disk2s3s1 104857600 26214400 78643200 25% /
            ===MOUNTS===
            /dev/disk2s3s1 104857600 26214400 78643200 25% /
            /dev/disk2s1 104857600 52428800 52428800 50% /System/Volumes/Data
            ===PROCS===
             8447 ipuppy 45.7 0.4 66000 08:05:08 S Tue Dec 1 10:43:28 2026 /Applications/Demo.app/Demo --run
            """;

        var d1 = SshNetSessionManager.ParseMetricsOutput(darwinState, "macOS 27.2.1", "27.2.0", darwinSample1, t0);
        Assert.Equal("macOS 27.2.1", d1.OsPrettyName);
        Assert.Equal(8, d1.CpuCores);
        Assert.Equal(20.0, d1.CpuPercent!.Value, 1);
        Assert.Equal("3.88 / 4.40 / 4.88", d1.LoadAverageDisplay);
        Assert.Equal("1 天 1 小时", d1.UptimeDisplay);
        Assert.NotNull(d1.MemoryPercent);
        Assert.Equal(25.0, d1.SwapPercent!.Value, 1);
        Assert.Equal(25.0, d1.DiskRootPercent!.Value, 1);
        Assert.Equal(2, d1.DiskMounts!.Count);
        Assert.Equal(50.0, d1.DiskTotalPercent!.Value, 1);
        Assert.Equal("107.4 GB", d1.DiskTotalCapacityDisplay);
        Assert.Equal("53.7 GB", d1.DiskTotalUsedDisplay);
        Assert.Equal("可用 53.7 GB", d1.DiskTotalAvailableDetail);
        Assert.Single(d1.Processes!);
        Assert.Null(d1.NetworkRxBytesPerSec);
        Assert.Null(d1.DiskReadBytesPerSec);

        var d2 = SshNetSessionManager.ParseMetricsOutput(darwinState, "macOS 27.2.1", "27.2.0", darwinSample2, t1);
        Assert.Equal(25.0, d2.CpuPercent!.Value, 1);
        Assert.Equal(100000.0, d2.NetworkRxBytesPerSec!.Value, 1);
        Assert.Equal(50000.0, d2.NetworkTxBytesPerSec!.Value, 1);
        Assert.Equal(2000000.0, d2.DiskReadBytesPerSec!.Value, 1);
        Assert.Equal(1000000.0, d2.DiskWriteBytesPerSec!.Value, 1);

        // 2. Linux 双次采样解析与速率差值验证
        var linuxState = new SshNetSessionManager.MetricsSamplingState();
        const string linuxSample1 = """
            ===PLATFORM===
            Linux
            ===CPU===
            cpu 1000 0 500 8500 0 0 0 0 0 0
            ===CORES===
            4
            ===LOAD===
            0.52 0.44 0.31 1/200 1234
            ===MEM===
            MemTotal: 16384000 kB
            MemAvailable: 8192000 kB
            Buffers: 512000 kB
            Cached: 1024000 kB
            SwapTotal: 4096000 kB
            SwapFree: 3072000 kB
            ===UPTIME===
            7260.50 14000.00
            ===NET===
            eth0: 100000 100 0 0 0 0 0 0 50000 50 0 0 0 0 0 0
            ===DISKIO===
            8 0 sda 10 0 2000 0 5 0 1000 0 0 0 0
            ===DISK_UNIT===
            B
            ===DISK===
            /dev/sda1 107374182400 53687091200 53687091200 50% /
            ===MOUNTS===
            /dev/sda1 107374182400 53687091200 53687091200 50% /
            ===PROCS===
            101 root 12.5 1.2 40960 02:01:00 S Tue Dec 1 08:00:00 2026 /usr/sbin/sshd -D
            """;

        const string linuxSample2 = """
            ===PLATFORM===
            Linux
            ===CPU===
            cpu 1300 0 700 9000 0 0 0 0 0 0
            ===CORES===
            4
            ===LOAD===
            0.60 0.48 0.33 1/200 1235
            ===MEM===
            MemTotal: 16384000 kB
            MemAvailable: 8192000 kB
            Buffers: 512000 kB
            Cached: 1024000 kB
            SwapTotal: 4096000 kB
            SwapFree: 3072000 kB
            ===UPTIME===
            7262.50 14002.00
            ===NET===
            eth0: 300000 200 0 0 0 0 0 0 150000 100 0 0 0 0 0 0
            ===DISKIO===
            8 0 sda 20 0 6000 0 10 0 3000 0 0 0 0
            ===DISK_UNIT===
            B
            ===DISK===
            /dev/sda1 107374182400 53687091200 53687091200 50% /
            ===MOUNTS===
            /dev/sda1 107374182400 53687091200 53687091200 50% /
            ===PROCS===
            101 root 12.5 1.2 40960 02:01:00 S Tue Dec 1 08:00:00 2026 /usr/sbin/sshd -D
            """;

        var l1 = SshNetSessionManager.ParseMetricsOutput(linuxState, "Ubuntu 24.04 LTS", "6.8.0", linuxSample1, t0);
        Assert.Equal(4, l1.CpuCores);
        Assert.Null(l1.CpuPercent);
        Assert.Equal(50.0, l1.MemoryPercent!.Value, 1);
        Assert.Equal(25.0, l1.SwapPercent!.Value, 1);
        Assert.Equal("2 小时 1 分钟", l1.UptimeDisplay);
        Assert.Equal(50.0, l1.DiskRootPercent!.Value, 1);
        Assert.Equal(50.0, l1.DiskTotalPercent!.Value, 1);
        Assert.Equal("100 GB", l1.DiskTotalCapacityDisplay);
        Assert.Equal("50 GB", l1.DiskTotalUsedDisplay);
        Assert.Equal("可用 50 GB", l1.DiskTotalAvailableDetail);
        Assert.Single(l1.Processes!);

        var l2 = SshNetSessionManager.ParseMetricsOutput(linuxState, "Ubuntu 24.04 LTS", "6.8.0", linuxSample2, t1);
        Assert.Equal(50.0, l2.CpuPercent!.Value, 1);
        Assert.Equal(100000.0, l2.NetworkRxBytesPerSec!.Value, 1);
        Assert.Equal(50000.0, l2.NetworkTxBytesPerSec!.Value, 1);
        Assert.Equal(1024000.0, l2.DiskReadBytesPerSec!.Value, 1);
        Assert.Equal(512000.0, l2.DiskWriteBytesPerSec!.Value, 1);
    }

    [Fact]
    public async Task VirtualWindowSize_ShouldUseLargerDefaultsAndRememberLastSize()
    {
        var host1 = new HostProfile(
            Guid.NewGuid(), "测试机A", "127.0.0.1", 22, "root",
            ServerEnvironment.Development, "开发", "Linux", false);
        var host2 = new HostProfile(
            Guid.NewGuid(), "测试机B", "127.0.0.2", 22, "root",
            ServerEnvironment.Development, "开发", "Linux", false);

        // 1. 验证默认虚拟窗口尺寸已调大
        var defaults = VirtualWindowFactory.CreateDefaultWindows(host1);
        var defaultMonitor = Assert.Single(defaults, w => w.WindowKey == "monitor");
        var defaultFiles = Assert.Single(defaults, w => w.WindowKey == "files");
        Assert.Equal(1020, defaultMonitor.Width);
        Assert.Equal(680, defaultMonitor.Height);
        Assert.Equal(1040, defaultFiles.Width);
        Assert.Equal(640, defaultFiles.Height);

        // 2. 验证拖拽缩放后，关闭再打开以及切换到另一台服务器打开同类窗口均自动恢复上次大小
        var ssh = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(host1, host2), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService);

        await vm.LoadSavedHostsAsync();
        vm.UpdateDesktopViewportSize(1600, 1000);
        vm.SelectWorkspace(vm.Workspaces[0]);

        vm.OpenOrFocusWindow("monitor");
        var monitor1 = Assert.Single(vm.ActiveWindows, w => w.WindowKey == "monitor");
        vm.ResizeVirtualWindow(monitor1, 80, 40, 1180, 740, 1600, 1000);
        vm.SaveVirtualWindowSize(monitor1);

        vm.CloseVirtualWindow(monitor1);
        vm.OpenOrFocusWindow("monitor");
        Assert.Equal(1180, monitor1.Width);
        Assert.Equal(740, monitor1.Height);

        vm.SelectWorkspace(vm.Workspaces[1]);
        vm.OpenOrFocusWindow("monitor");
        var monitor2 = Assert.Single(vm.ActiveWindows, w => w.WindowKey == "monitor");
        Assert.Equal(1180, monitor2.Width);
        Assert.Equal(740, monitor2.Height);
    }

    [Fact]
    public void ParseLaunchdServices_ShouldParseAndPrioritizeRunningServices()
    {
        const string sample = """
            PID	Status	Label
            -	0	com.apple.SafariHistoryServiceAgent
            -	1	com.example.broken.agent
            457	0	com.apple.Finder
            90602	-9	homebrew.mxcl.redis
            """;

        var services = SshNetSessionManager.ParseLaunchdServices(sample);
        Assert.Equal(4, services.Count);
        // 运行中的服务排在前面
        Assert.True(services[0].IsRunning);
        Assert.True(services[1].IsRunning);
        Assert.Equal("com.apple.Finder", services[0].UnitName);
        Assert.Equal("457", services[0].MainPidDisplay);
        Assert.Equal("homebrew.mxcl.redis", services[1].UnitName);
        Assert.Equal("90602", services[1].MainPidDisplay);

        var broken = Assert.Single(services, s => s.UnitName == "com.example.broken.agent");
        Assert.False(broken.IsRunning);
        Assert.Contains("failed", broken.ActiveState);
    }

    [Fact]
    public void BorderlessMode_ToggleCommand_ShouldUpdateStateAndDescription()
    {
        var ssh = new StubSshSessionManager();
        var hostService = new HostManagementService(new InMemoryHostRepository(), new NoopCredentialStore());
        using var vm = new DesktopShellViewModel(ssh, hostService);

        var initial = vm.IsBorderlessMode;
        vm.ToggleBorderlessModeCommand.Execute(null);
        Assert.Equal(!initial, vm.IsBorderlessMode);
        Assert.Contains(vm.IsBorderlessMode ? "退出无边框模式" : "开启无边框模式", vm.BorderlessModeToggleDescription);

        // 恢复原状态，避免污染本机偏好文件
        vm.ToggleBorderlessModeCommand.Execute(null);
        Assert.Equal(initial, vm.IsBorderlessMode);
    }
}
