using System.Text;
using System.Text.Json;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;
using OctoDesk.Desktop.Services.ExternalEditor;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class ExternalEditorServiceTests
{
    [Fact]
    public void EditWorkspaceManager_ComputeFileId_IsDeterministicAndServerIsolated()
    {
        var serverA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var serverB = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var idA1 = EditWorkspaceManager.ComputeFileId(serverA, "/etc/nginx/nginx.conf");
        var idA2 = EditWorkspaceManager.ComputeFileId(serverA, "/etc/nginx/nginx.conf");
        var idB = EditWorkspaceManager.ComputeFileId(serverB, "/etc/nginx/nginx.conf");

        Assert.Equal(idA1, idA2);
        Assert.NotEqual(idA1, idB);
        Assert.Equal(16, idA1.Length);
    }

    [Fact]
    public void EditWorkspaceManager_SanitizeFileName_BlocksTraversalAndWindowsReservedNames()
    {
        Assert.Equal("nginx.conf", EditWorkspaceManager.SanitizeFileName("/etc/nginx/nginx.conf"));
        Assert.Equal("_CON.txt", EditWorkspaceManager.SanitizeFileName("/tmp/CON.txt"));
        Assert.Equal("_nul", EditWorkspaceManager.SanitizeFileName("/tmp/nul"));
        Assert.Equal("file.txt", EditWorkspaceManager.SanitizeFileName("/tmp/.."));
        Assert.DoesNotContain(":", EditWorkspaceManager.SanitizeFileName("/tmp/a:b*c?.txt"));
    }

    [Fact]
    public void ShouldQueueSnapshot_HandlesAtoBtoAGenerationReconciliation()
    {
        const string hashA = "aaaa";
        const string hashB = "bbbb";

        // 1. A 已同步，无在途任务，内容仍为 A -> 忽略（元数据/时间戳变化不触发同步）
        Assert.False(ExternalEditorService.ShouldQueueSnapshot(hashA, hashA, inFlightHash: null, pendingHash: null, forceQueue: false));

        // 2. A 已同步，B 正在上传，用户改回 A -> 必须安排 A 在 B 后同步（v2.0 §7）
        Assert.True(ExternalEditorService.ShouldQueueSnapshot(hashA, hashA, inFlightHash: hashB, pendingHash: null, forceQueue: false));

        // 3. B 正在上传，A 已在待提交队列中，再次触发重复事件为 A -> 去重忽略
        Assert.False(ExternalEditorService.ShouldQueueSnapshot(hashA, hashA, inFlightHash: hashB, pendingHash: hashA, forceQueue: false));
    }

    [Fact]
    public void ExternalEditorLauncher_BuildsSafeArgumentListForMacAndWindows()
    {
        var macSettings = new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.SystemDefaultId, "", true, 50);
        var (macPsi, _) = ExternalEditorRegistryAndLauncher.BuildLaunchStartInfo(
            "/Users/test/Library/Caches/OctoDesk/edit-workspace/srv/id/-leading-dash.conf",
            macSettings,
            isMacOs: true,
            isWindows: false,
            discovered: []);

        Assert.Equal("/usr/bin/open", macPsi.FileName);
        Assert.Contains("--", macPsi.ArgumentList);
        Assert.Contains("/Users/test/Library/Caches/OctoDesk/edit-workspace/srv/id/-leading-dash.conf", macPsi.ArgumentList);

        var winSettings = new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.CustomEditorId, @"C:\Tools\Code.exe", true, 50);
        var (winPsi, _) = ExternalEditorRegistryAndLauncher.BuildLaunchStartInfo(
            @"C:\Users\test\AppData\Local\OctoDesk\cache\edit-workspace\srv\id\app.conf",
            winSettings,
            isMacOs: false,
            isWindows: true,
            discovered: []);

        Assert.Equal(@"C:\Tools\Code.exe", winPsi.FileName);
        Assert.Single(winPsi.ArgumentList);
        Assert.False(winPsi.UseShellExecute);
    }

    [Fact]
    public void DiscoverEditorsForPlatform_DistinguishesMacOsAndWindows()
    {
        var macEditors = ExternalEditorRegistryAndLauncher.DiscoverEditorsForPlatform(
            isMacOs: true, isWindows: false, p => p.Contains("Visual Studio Code"));
        var winEditors = ExternalEditorRegistryAndLauncher.DiscoverEditorsForPlatform(
            isMacOs: false, isWindows: true, p => p.Contains("notepad++.exe"));

        Assert.Contains(macEditors, e => e.Id == "vscode");
        Assert.DoesNotContain(macEditors, e => e.Id == "notepadpp");

        Assert.Contains(winEditors, e => e.Id == "notepadpp");
        Assert.DoesNotContain(winEditors, e => e.Id == "coteditor");
    }

    [Fact]
    public void ResolveShortDisplayName_StripsPathAndExtension()
    {
        Assert.Equal("Sublime Text", ExternalEditorRegistryAndLauncher.ResolveShortDisplayName(
            new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.CustomEditorId, "/Applications/Sublime Text.app/", true, 50),
            []));

        Assert.Equal("Code", ExternalEditorRegistryAndLauncher.ResolveShortDisplayName(
            new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.CustomEditorId, @"C:\Users\dev\AppData\Local\Programs\Microsoft VS Code\Code.exe", true, 50),
            []));

        Assert.Equal("系统默认", ExternalEditorRegistryAndLauncher.ResolveShortDisplayName(
            new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.SystemDefaultId, "", true, 50),
            []));
    }

    [Fact]
    public async Task RestoreRecoverySessions_AndReconnect_ResumesPendingSnapshotUpload()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octodesk-ext-edit-test-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(tempRoot, "workspace");
        var recoveryRoot = Path.Combine(tempRoot, "recovery");
        try
        {
            var workspaceManager = new EditWorkspaceManager(workspaceRoot, recoveryRoot);
            var serverId = Guid.NewGuid();
            var workspaceId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var remotePath = "/etc/nginx/nginx.conf";
            var localPath = workspaceManager.ResolveWorkFilePath(serverId, remotePath);

            var baselineBytes = Encoding.UTF8.GetBytes("worker_processes 1;\n");
            var editedBytes = Encoding.UTF8.GetBytes("worker_processes auto;\n");
            var baselineHash = ExternalEditorService.ComputeSha256Hex(baselineBytes);
            var editedHash = ExternalEditorService.ComputeSha256Hex(editedBytes);

            workspaceManager.WriteSecureFileAtomic(localPath, editedBytes);
            var snapPath = workspaceManager.SaveRecoverySnapshot(sessionId, generation: 2, editedBytes);

            // 模拟重启前的 sessions.json 恢复清单
            var manifest = new[]
            {
                new
                {
                    SessionId = sessionId,
                    ServerId = serverId,
                    WorkspaceId = workspaceId,
                    HostName = "prod-01",
                    RemotePath = remotePath,
                    LocalPath = localPath,
                    EditorName = "VS Code",
                    BaseRemoteHash = baselineHash,
                    LastSyncedHash = baselineHash,
                    RemoteModifiedUtc = (DateTime?)new DateTime(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc),
                    Generation = 2L,
                    PendingGeneration = (long?)2L,
                    PendingSnapshotPath = snapPath,
                    Status = EditSyncStatus.Offline,
                    LastError = string.Empty
                }
            };
            Directory.CreateDirectory(recoveryRoot);
            File.WriteAllText(workspaceManager.RecoveryDbPath, JsonSerializer.Serialize(manifest));

            var fakeSsh = new FakeExternalEditSshManager(baselineBytes);
            using var service = new ExternalEditorService(fakeSsh, workspaceManager, uiDispatcher: action => action());

            // 1. 重启后加载恢复清单：应处于 Offline 且未绑定 SSH 会话，且本地已修改所以 HasDifference 为 true
            service.RestoreRecoverySessions();
            var restored = Assert.Single(service.Sessions);
            Assert.Equal(EditSyncStatus.Offline, restored.Status);
            Assert.Equal(Guid.Empty, restored.SshSessionId);
            Assert.True(restored.HasDifference);
            Assert.Equal("有差异", restored.DiffStatusText);

            // 2. 服务器重新连接：应自动重绑 SSH SessionId 并上传持久化快照，同步完成后无差异
            var newSshSessionId = Guid.NewGuid();
            await service.NotifyWorkspaceReconnectedAsync(serverId, newSshSessionId);

            Assert.Equal(newSshSessionId, restored.SshSessionId);
            Assert.Equal(EditSyncStatus.Synced, restored.Status);
            Assert.False(restored.HasDifference);
            Assert.Equal("无差异", restored.DiffStatusText);
            Assert.Equal(editedHash, restored.LastSyncedHash);
            Assert.Equal(1, fakeSsh.SaveCount);
            Assert.Equal(newSshSessionId, fakeSsh.LastSavedSessionId);
            Assert.Equal(editedBytes, fakeSsh.RemoteBytes);
            Assert.False(File.Exists(snapPath));

            // 3. 服务器再次断开：应自动切换为 Offline 并解绑 SSH SessionId
            service.NotifyWorkspaceDisconnected(serverId);
            Assert.Equal(Guid.Empty, restored.SshSessionId);
            Assert.Equal(EditSyncStatus.Offline, restored.Status);
            Assert.True(service.HasSessionsForServer(serverId));
            Assert.Equal(editedBytes.Length, restored.FileSizeBytes);
            Assert.NotEqual("尚未同步", restored.LastSyncedDisplay);

            // 4. 清除任务：移除任务并清除本地工作副本缓存
            service.EndSession(restored);
            Assert.Empty(service.Sessions);
            Assert.False(service.HasSessionsForServer(serverId));
            Assert.False(File.Exists(localPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void EditWorkspaceManager_CleanupOrphanedFiles_RemovesOnlyOrphans()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octodesk-orphan-test-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(tempRoot, "workspace");
        var recoveryRoot = Path.Combine(tempRoot, "recovery");
        try
        {
            var manager = new EditWorkspaceManager(workspaceRoot, recoveryRoot);
            var activeServer = Guid.NewGuid();
            var activeSession = Guid.NewGuid();
            var orphanSession = Guid.NewGuid();

            var activeWork = manager.ResolveWorkFilePath(activeServer, "/etc/hosts");
            var orphanWork = manager.ResolveWorkFilePath(activeServer, "/etc/old.conf");
            manager.WriteSecureFileAtomic(activeWork, Encoding.UTF8.GetBytes("keep"));
            manager.WriteSecureFileAtomic(orphanWork, Encoding.UTF8.GetBytes("drop"));

            var activeSnap = manager.SaveRecoverySnapshot(activeSession, 1, Encoding.UTF8.GetBytes("snap-keep"));
            var orphanSnap = manager.SaveRecoverySnapshot(orphanSession, 1, Encoding.UTF8.GetBytes("snap-drop"));

            manager.CleanupOrphanedFiles(
                new HashSet<Guid> { activeSession },
                new HashSet<string> { activeWork });

            Assert.True(File.Exists(activeWork));
            Assert.False(File.Exists(orphanWork));
            Assert.True(File.Exists(activeSnap));
            Assert.False(File.Exists(orphanSnap));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void BuildRevealInFileManagerStartInfo_UsesNativeSelectOnMacAndWindows()
    {
        var macPsi = ExternalEditorRegistryAndLauncher.BuildRevealInFileManagerStartInfo(
            "/Users/test/Library/Caches/OctoDesk/edit-workspace/srv/id/nginx.conf",
            fileExists: true,
            isMacOs: true,
            isWindows: false);

        Assert.Equal("/usr/bin/open", macPsi.FileName);
        Assert.Equal(["-R", "/Users/test/Library/Caches/OctoDesk/edit-workspace/srv/id/nginx.conf"], macPsi.ArgumentList);

        var winPsi = ExternalEditorRegistryAndLauncher.BuildRevealInFileManagerStartInfo(
            @"C:\Users\test\AppData\Local\OctoDesk\cache\edit-workspace\srv\id\nginx.conf",
            fileExists: true,
            isMacOs: false,
            isWindows: true);

        Assert.Equal("explorer.exe", winPsi.FileName);
        Assert.Equal("/select,\"C:\\Users\\test\\AppData\\Local\\OctoDesk\\cache\\edit-workspace\\srv\\id\\nginx.conf\"", winPsi.Arguments);
    }

    [Fact]
    public async Task AutoClearsTaskAndCache_WhenRemoteOrLocalFileDoesNotExist()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octodesk-missing-test-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(tempRoot, "workspace");
        var recoveryRoot = Path.Combine(tempRoot, "recovery");
        try
        {
            var manager = new EditWorkspaceManager(workspaceRoot, recoveryRoot);
            var serverId = Guid.NewGuid();
            var workspaceId = Guid.NewGuid();
            var sessionRemoteMissing = Guid.NewGuid();
            var sessionLocalMissing = Guid.NewGuid();

            var localPathRemoteMissing = manager.ResolveWorkFilePath(serverId, "/etc/deleted-on-server.conf");
            var localPathLocalMissing = manager.ResolveWorkFilePath(serverId, "/etc/deleted-locally.conf");
            var bytes = Encoding.UTF8.GetBytes("hello");
            var hash = ExternalEditorService.ComputeSha256Hex(bytes);

            // sessionRemoteMissing 本地存在，但服务器已删除
            manager.WriteSecureFileAtomic(localPathRemoteMissing, bytes);
            // sessionLocalMissing 本地不存在且无待上传快照
            var manifest = new[]
            {
                new
                {
                    SessionId = sessionRemoteMissing,
                    ServerId = serverId,
                    WorkspaceId = workspaceId,
                    HostName = "prod-01",
                    RemotePath = "/etc/deleted-on-server.conf",
                    LocalPath = localPathRemoteMissing,
                    EditorName = "VS Code",
                    BaseRemoteHash = hash,
                    LastSyncedHash = hash,
                    RemoteModifiedUtc = (DateTime?)DateTime.UtcNow,
                    Generation = 1L,
                    PendingGeneration = (long?)null,
                    PendingSnapshotPath = (string?)null,
                    Status = EditSyncStatus.Offline,
                    LastError = string.Empty
                },
                new
                {
                    SessionId = sessionLocalMissing,
                    ServerId = serverId,
                    WorkspaceId = workspaceId,
                    HostName = "prod-01",
                    RemotePath = "/etc/deleted-locally.conf",
                    LocalPath = localPathLocalMissing,
                    EditorName = "VS Code",
                    BaseRemoteHash = hash,
                    LastSyncedHash = hash,
                    RemoteModifiedUtc = (DateTime?)DateTime.UtcNow,
                    Generation = 1L,
                    PendingGeneration = (long?)null,
                    PendingSnapshotPath = (string?)null,
                    Status = EditSyncStatus.Offline,
                    LastError = string.Empty
                }
            };
            Directory.CreateDirectory(recoveryRoot);
            File.WriteAllText(manager.RecoveryDbPath, JsonSerializer.Serialize(manifest));

            var fakeSsh = new FakeExternalEditSshManager(bytes) { SimulateRemoteMissing = true };
            using var service = new ExternalEditorService(fakeSsh, manager, uiDispatcher: action => action());

            // 1. 启动恢复时：本地文件不存在的 sessionLocalMissing 自动被清除
            service.RestoreRecoverySessions();
            var remaining = Assert.Single(service.Sessions);
            Assert.Equal(sessionRemoteMissing, remaining.SessionId);

            // 2. 重连探测时：服务器文件不存在的 sessionRemoteMissing 自动被清除，且本地工作副本及空父目录被递归删除（截止到 workspaceRoot）
            await service.NotifyWorkspaceReconnectedAsync(serverId, Guid.NewGuid());
            Assert.Empty(service.Sessions);
            Assert.False(File.Exists(localPathRemoteMissing));
            Assert.True(Directory.Exists(workspaceRoot));
            Assert.Empty(Directory.EnumerateFileSystemEntries(workspaceRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void CleanupWorkFile_RecursivelyPrunesEmptyParentsUpToWorkspaceRoot_IgnoringDsStore()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octodesk-prune-test-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(tempRoot, "edit-workspace");
        var recoveryRoot = Path.Combine(tempRoot, "edit-recovery");
        try
        {
            var manager = new EditWorkspaceManager(workspaceRoot, recoveryRoot);
            var serverId = Guid.NewGuid();
            var workFile = manager.ResolveWorkFilePath(serverId, "/etc/nginx/nginx.conf");
            manager.WriteSecureFileAtomic(workFile, Encoding.UTF8.GetBytes("test"));

            // 模拟 Finder 打开目录后生成的 .DS_Store
            var fileDir = Path.GetDirectoryName(workFile)!;
            var serverDir = Path.GetDirectoryName(fileDir)!;
            File.WriteAllText(Path.Combine(fileDir, ".DS_Store"), "finder-meta");
            File.WriteAllText(Path.Combine(serverDir, ".DS_Store"), "finder-meta");

            manager.CleanupWorkFile(workFile);

            Assert.False(File.Exists(workFile));
            Assert.False(Directory.Exists(fileDir));
            Assert.False(Directory.Exists(serverDir));
            // 截止到 edit-workspace 根目录，不能删除 edit-workspace 本身
            Assert.True(Directory.Exists(workspaceRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void EndAllSessionsForServer_ClearsOnlyTargetServerTasksAndCache()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octodesk-clearall-test-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(tempRoot, "edit-workspace");
        var recoveryRoot = Path.Combine(tempRoot, "edit-recovery");
        try
        {
            var manager = new EditWorkspaceManager(workspaceRoot, recoveryRoot);
            var serverA = Guid.NewGuid();
            var serverB = Guid.NewGuid();
            var bytes = Encoding.UTF8.GetBytes("data");
            var hash = ExternalEditorService.ComputeSha256Hex(bytes);

            var pathA1 = manager.ResolveWorkFilePath(serverA, "/etc/a1.conf");
            var pathA2 = manager.ResolveWorkFilePath(serverA, "/etc/a2.conf");
            var pathB1 = manager.ResolveWorkFilePath(serverB, "/etc/b1.conf");
            manager.WriteSecureFileAtomic(pathA1, bytes);
            manager.WriteSecureFileAtomic(pathA2, bytes);
            manager.WriteSecureFileAtomic(pathB1, bytes);

            var manifest = new[]
            {
                new { SessionId = Guid.NewGuid(), ServerId = serverA, WorkspaceId = Guid.NewGuid(), HostName = "srv-a", RemotePath = "/etc/a1.conf", LocalPath = pathA1, EditorName = "VS Code", BaseRemoteHash = hash, LastSyncedHash = hash, RemoteModifiedUtc = (DateTime?)DateTime.UtcNow, Generation = 1L, PendingGeneration = (long?)null, PendingSnapshotPath = (string?)null, Status = EditSyncStatus.Offline, LastError = string.Empty },
                new { SessionId = Guid.NewGuid(), ServerId = serverA, WorkspaceId = Guid.NewGuid(), HostName = "srv-a", RemotePath = "/etc/a2.conf", LocalPath = pathA2, EditorName = "VS Code", BaseRemoteHash = hash, LastSyncedHash = hash, RemoteModifiedUtc = (DateTime?)DateTime.UtcNow, Generation = 1L, PendingGeneration = (long?)null, PendingSnapshotPath = (string?)null, Status = EditSyncStatus.Offline, LastError = string.Empty },
                new { SessionId = Guid.NewGuid(), ServerId = serverB, WorkspaceId = Guid.NewGuid(), HostName = "srv-b", RemotePath = "/etc/b1.conf", LocalPath = pathB1, EditorName = "VS Code", BaseRemoteHash = hash, LastSyncedHash = hash, RemoteModifiedUtc = (DateTime?)DateTime.UtcNow, Generation = 1L, PendingGeneration = (long?)null, PendingSnapshotPath = (string?)null, Status = EditSyncStatus.Offline, LastError = string.Empty }
            };
            Directory.CreateDirectory(recoveryRoot);
            File.WriteAllText(manager.RecoveryDbPath, JsonSerializer.Serialize(manifest));

            var fakeSsh = new FakeExternalEditSshManager(bytes);
            using var service = new ExternalEditorService(fakeSsh, manager, uiDispatcher: a => a());
            service.RestoreRecoverySessions();
            Assert.Equal(3, service.Sessions.Count);

            service.EndAllSessionsForServer(serverA);

            Assert.False(service.HasSessionsForServer(serverA));
            Assert.True(service.HasSessionsForServer(serverB));
            Assert.Single(service.Sessions);
            Assert.False(File.Exists(pathA1));
            Assert.False(File.Exists(pathA2));
            Assert.True(File.Exists(pathB1));
            Assert.True(Directory.Exists(workspaceRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Reconnect_AutoReconcilesFalseConflict_WhenRemoteContentAlreadyMatchesLocal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "octodesk-reconcile-test-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(tempRoot, "edit-workspace");
        var recoveryRoot = Path.Combine(tempRoot, "edit-recovery");
        try
        {
            var manager = new EditWorkspaceManager(workspaceRoot, recoveryRoot);
            var serverId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var oldBytes = Encoding.UTF8.GetBytes("v1");
            var newBytes = Encoding.UTF8.GetBytes("v2-identical-on-both");
            var oldHash = ExternalEditorService.ComputeSha256Hex(oldBytes);
            var newHash = ExternalEditorService.ComputeSha256Hex(newBytes);

            var localPath = manager.ResolveWorkFilePath(serverId, "/var/log/app.log");
            manager.WriteSecureFileAtomic(localPath, newBytes);
            var snapPath = manager.SaveRecoverySnapshot(sessionId, 2, newBytes);

            // 模拟重启前 manifest 基线停留在旧哈希，但远端和本地实际都已是 v2
            var manifest = new[]
            {
                new
                {
                    SessionId = sessionId,
                    ServerId = serverId,
                    WorkspaceId = Guid.NewGuid(),
                    HostName = "prod",
                    RemotePath = "/var/log/app.log",
                    LocalPath = localPath,
                    EditorName = "Sublime Text",
                    BaseRemoteHash = oldHash,
                    LastSyncedHash = oldHash,
                    RemoteModifiedUtc = (DateTime?)DateTime.UtcNow,
                    Generation = 2L,
                    PendingGeneration = (long?)2L,
                    PendingSnapshotPath = snapPath,
                    Status = EditSyncStatus.Offline,
                    LastError = string.Empty
                }
            };
            Directory.CreateDirectory(recoveryRoot);
            File.WriteAllText(manager.RecoveryDbPath, JsonSerializer.Serialize(manifest));

            // 远端已经是 newBytes，所以 SaveTextAsync 拿 oldHash 去校验会抛“保存冲突”
            var fakeSsh = new FakeExternalEditSshManager(newBytes) { ThrowConflictOnExpectedMismatch = true };
            using var service = new ExternalEditorService(fakeSsh, manager, uiDispatcher: a => a());
            service.RestoreRecoverySessions();

            await service.NotifyWorkspaceReconnectedAsync(serverId, Guid.NewGuid());

            var item = Assert.Single(service.Sessions);
            Assert.Equal(EditSyncStatus.Synced, item.Status);
            Assert.False(item.HasDifference);
            Assert.Equal("无差异", item.DiffStatusText);
            Assert.Equal(newHash, item.BaseRemoteHash);
            Assert.False(File.Exists(snapPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class FakeExternalEditSshManager : ISshSessionManager
    {
        public byte[] RemoteBytes { get; private set; }
        public int SaveCount { get; private set; }
        public Guid LastSavedSessionId { get; private set; }
        public bool SimulateRemoteMissing { get; set; }
        public bool ThrowConflictOnExpectedMismatch { get; set; }
        public DateTime ModifiedUtc { get; private set; } = new(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc);

        public FakeExternalEditSshManager(byte[] initialBytes)
        {
            RemoteBytes = initialBytes;
        }

        public bool IsRealBackendAvailable => true;

        public Task<(long Length, DateTime ModifiedUtc)> StatRegularFileAsync(Guid sessionId, string path, CancellationToken token)
            => SimulateRemoteMissing
                ? Task.FromException<(long, DateTime)>(new FileNotFoundException("No such file"))
                : Task.FromResult(((long)RemoteBytes.Length, ModifiedUtc));

        public Task<Stream> ReadRegularFileAsync(Guid sessionId, string path, long maximumBytes, CancellationToken token)
            => Task.FromResult<Stream>(new MemoryStream(RemoteBytes, writable: false));

        public Task SaveTextAsync(Guid sessionId, string path, byte[] content, string? expectedHash, DateTime? expectedModifiedUtc, CancellationToken token)
        {
            if (ThrowConflictOnExpectedMismatch)
            {
                var remoteHash = ExternalEditorService.ComputeSha256Hex(RemoteBytes);
                if (!string.Equals(remoteHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromException(new IOException("保存冲突：远程文件已变化或目标已存在。"));
                }
            }

            SaveCount++;
            LastSavedSessionId = sessionId;
            RemoteBytes = content.ToArray();
            ModifiedUtc = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        public Task<OperationResult<SessionConnectResult>> ConnectHostAsync(HostProfile host, string? runtimeSecret, bool trustPresentedHostKey, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<ConnectionTestResult>> TestConnectionAsync(CreateHostRequest request, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<RemoteDirectoryListing>> ListDirectoryAsync(Guid sessionId, string? path, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> RenameEntryAsync(Guid sessionId, string directoryPath, string oldName, string newName, bool isDirectory, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> CreateDirectoryAsync(Guid sessionId, string directoryPath, string folderName, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> CreateFileAsync(Guid sessionId, string directoryPath, string fileName, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> DeleteEntryAsync(Guid sessionId, string directoryPath, string entryName, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> CompressPathAsync(Guid sessionId, Guid taskId, string workingDirectory, IReadOnlyList<string>? targetEntryNames, string archiveName, IProgress<UploadProgressReport>? progress, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> ExtractArchiveAsync(Guid sessionId, Guid taskId, string directoryPath, string archiveName, string destinationFolderName, IProgress<UploadProgressReport>? progress, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<SystemMetricsSnapshot>> SampleMetricsAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> TerminateProcessAsync(Guid sessionId, int pid, string expectedStartTime, bool forceKill, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<IReadOnlyList<RemoteServiceEntry>>> ListServicesAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> ExecuteServiceActionAsync(Guid sessionId, string unitName, string action, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<RemoteWorkspaceSettings>> LoadRemoteSettingsAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<string>> SaveRemoteSettingsAsync(Guid sessionId, RemoteWorkspaceSettings settings, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<int>> UploadLocalPathAsync(Guid sessionId, Guid taskId, string localPath, string remoteDestinationDirectory, IProgress<UploadProgressReport>? progress, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<OperationResult<int>> DownloadRemotePathAsync(Guid sessionId, Guid taskId, string remoteSourcePath, bool isDirectory, string localDestinationDirectory, IProgress<UploadProgressReport>? progress, CancellationToken cancellationToken, string? preferredLocalName = null) => throw new NotImplementedException();
        public Task DisconnectAsync(Guid sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> CheckSessionAliveAsync(Guid sessionId, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
