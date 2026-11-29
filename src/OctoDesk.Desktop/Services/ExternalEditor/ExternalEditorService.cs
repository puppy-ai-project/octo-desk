using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia.Threading;
using OctoDesk.Core.Abstractions;

namespace OctoDesk.Desktop.Services.ExternalEditor;

/// <summary>
/// 外部编辑核心服务（遵循《OctoDesk 文件查看与外部编辑技术方案 v2.0》§5-§9）：
/// 1. 专有工作副本下载与原子发布；
/// 2. 只监听内容变化（父目录 FileSystemWatcher + 500ms 防抖 + 200ms 稳定检查 + 5s 补偿扫描 + SHA256 判重），
///    本地删除/重命名/备份文件/仅改时间戳均不产生远端破坏；
/// 3. 不可变恢复快照 + 单目标串行/全局最多 3 并发同步队列 + A→B→A 代次协调；
/// 4. 通过 ISshSessionManager.SaveTextAsync 执行远端基线校验与 POSIX rename 原子替换，冲突暂停不静默覆盖。
/// </summary>
public sealed class ExternalEditorService : IDisposable
{
    private sealed class SessionRuntime
    {
        public required EditSessionItem Item { get; init; }
        public readonly SemaphoreSlim UploadLock = new(1, 1);
        public FileSystemWatcher? Watcher { get; set; }
        public Timer? DebounceTimer { get; set; }
        public long? InFlightGeneration { get; set; }
        public string? InFlightHash { get; set; }
        public long? PendingGeneration { get; set; }
        public string? PendingHash { get; set; }
        public string? PendingSnapshotPath { get; set; }
        public int ConsecutiveFailures { get; set; }
        public bool Ended { get; set; }
    }

    private readonly ISshSessionManager _sshSessionManager;
    private readonly EditWorkspaceManager _workspaceManager;
    private readonly SemaphoreSlim _globalUploadSlots = new(3, 3);
    private readonly ConcurrentDictionary<Guid, SessionRuntime> _sessions = new();
    private readonly Timer _compensationTimer;
    private ExternalEditorSettings _settings = new();
    private bool _disposed;

    public ExternalEditorService(
        ISshSessionManager sshSessionManager,
        EditWorkspaceManager? workspaceManager = null)
    {
        _sshSessionManager = sshSessionManager;
        _workspaceManager = workspaceManager ?? new EditWorkspaceManager();
        _compensationTimer = new Timer(_ => _ = RunCompensationScanAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public ObservableCollection<EditSessionItem> Sessions { get; } = [];

    public ExternalEditorSettings Settings
    {
        get => _settings;
        set => _settings = value ?? new ExternalEditorSettings();
    }

    public int ActiveSessionCount => Sessions.Count(s => s.Status != EditSyncStatus.Ended);
    public int UnsyncedSessionCount => Sessions.Count(s => s.Status is EditSyncStatus.Pending or EditSyncStatus.Uploading or EditSyncStatus.Conflict or EditSyncStatus.Failed or EditSyncStatus.CommitUnknown);

    public event Action? SessionsChanged;

    public void RestoreRecoverySessions()
    {
        var saved = _workspaceManager.LoadRecoveryManifest();
        foreach (var dto in saved)
        {
            if (dto.Status == EditSyncStatus.Ended) continue;
            var item = new EditSessionItem(
                dto.SessionId,
                dto.ServerId,
                dto.WorkspaceId,
                Guid.Empty,
                dto.HostName,
                dto.RemotePath,
                dto.LocalPath,
                dto.EditorName)
            {
                BaseRemoteHash = dto.BaseRemoteHash,
                LastSyncedHash = dto.LastSyncedHash,
                RemoteModifiedUtc = dto.RemoteModifiedUtc,
                Generation = dto.Generation,
                Status = EditSyncStatus.Offline,
                LastError = dto.LastError
            };

            var runtime = new SessionRuntime
            {
                Item = item,
                PendingGeneration = dto.PendingGeneration,
                PendingSnapshotPath = dto.PendingSnapshotPath
            };

            if (_sessions.TryAdd(item.SessionId, runtime))
            {
                RunOnUi(() =>
                {
                    Sessions.Add(item);
                    SessionsChanged?.Invoke();
                });
                StartWatching(runtime);
            }
        }
    }

    public async Task<EditSessionItem> OpenForEditAsync(
        Guid serverId,
        Guid workspaceId,
        Guid sshSessionId,
        string hostName,
        string remotePath,
        CancellationToken cancellationToken)
    {
        if (sshSessionId == Guid.Empty)
        {
            throw new IOException("请先连接服务器后再编辑文件。");
        }

        // 优先复用已有同服务器+同路径会话，绝不覆盖未同步工作副本（v2.0 §5）
        var existing = _sessions.Values.FirstOrDefault(r =>
            !r.Ended &&
            r.Item.ServerId == serverId &&
            string.Equals(r.Item.RemotePath, remotePath, StringComparison.Ordinal));

        if (existing is not null)
        {
            existing.Item.SshSessionId = sshSessionId;
            if (!File.Exists(existing.Item.LocalPath))
            {
                await DownloadBaselineAsync(existing, cancellationToken).ConfigureAwait(false);
            }

            var editorName = ExternalEditorRegistryAndLauncher.Launch(existing.Item.LocalPath, _settings);
            RunOnUi(() => existing.Item.EditorName = editorName);
            return existing.Item;
        }

        var maxBytes = Math.Clamp(_settings.MaxEditFileSizeMb, 1, 50) * 1024L * 1024L;
        var statBefore = await _sshSessionManager.StatRegularFileAsync(sshSessionId, remotePath, cancellationToken).ConfigureAwait(false);
        if (statBefore.Length > maxBytes)
        {
            throw new IOException($"文件大小 ({statBefore.Length / (1024.0 * 1024.0):F1} MB) 超过外部编辑上限 ({_settings.MaxEditFileSizeMb} MB)，请使用文件查看器只读浏览或在偏好设置中调整上限。");
        }

        var localPath = _workspaceManager.ResolveWorkFilePath(serverId, remotePath);
        var item = new EditSessionItem(
            Guid.NewGuid(),
            serverId,
            workspaceId,
            sshSessionId,
            hostName,
            remotePath,
            localPath,
            "外部编辑器");

        var runtime = new SessionRuntime { Item = item };
        _sessions[item.SessionId] = runtime;
        RunOnUi(() =>
        {
            Sessions.Insert(0, item);
            SessionsChanged?.Invoke();
        });

        try
        {
            await DownloadBaselineAsync(runtime, cancellationToken).ConfigureAwait(false);
            StartWatching(runtime);
            var editorName = ExternalEditorRegistryAndLauncher.Launch(localPath, _settings);
            RunOnUi(() =>
            {
                item.EditorName = editorName;
                item.Status = EditSyncStatus.Watching;
                SessionsChanged?.Invoke();
            });
            PersistManifest();
            return item;
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                item.Status = EditSyncStatus.Failed;
                item.LastError = ex.Message;
                SessionsChanged?.Invoke();
            });
            PersistManifest();
            throw;
        }
    }

    public void ReopenInEditor(EditSessionItem item)
    {
        if (!File.Exists(item.LocalPath))
        {
            throw new FileNotFoundException("本地工作副本不存在，可点击「重新下载」恢复。", item.LocalPath);
        }

        var editorName = ExternalEditorRegistryAndLauncher.Launch(item.LocalPath, _settings);
        RunOnUi(() => item.EditorName = editorName);
    }

    public void TogglePause(EditSessionItem item)
    {
        RunOnUi(() =>
        {
            item.IsPaused = !item.IsPaused;
            SessionsChanged?.Invoke();
        });
        if (!item.IsPaused && _sessions.TryGetValue(item.SessionId, out var runtime))
        {
            _ = CheckContentAsync(runtime, forceQueue: false);
        }
    }

    public async Task SyncNowAsync(EditSessionItem item, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(item.SessionId, out var runtime) || runtime.Ended) return;
        await CheckContentAsync(runtime, forceQueue: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task ForceOverwriteConflictAsync(EditSessionItem item, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(item.SessionId, out var runtime) || runtime.Ended) return;
        if (item.SshSessionId == Guid.Empty) throw new IOException("服务器未连接，无法强制覆盖。");

        // 明确授权覆盖前重新读取当前远端基线（v2.0 §9）
        var stat = await _sshSessionManager.StatRegularFileAsync(item.SshSessionId, item.RemotePath, cancellationToken).ConfigureAwait(false);
        await using var remoteStream = await _sshSessionManager.ReadRegularFileAsync(item.SshSessionId, item.RemotePath, 50L << 20, cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await remoteStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        item.BaseRemoteHash = ComputeSha256Hex(ms.ToArray());
        item.RemoteModifiedUtc = stat.ModifiedUtc;

        RunOnUi(() =>
        {
            item.LastError = string.Empty;
            item.Status = EditSyncStatus.Pending;
        });

        await CheckContentAsync(runtime, forceQueue: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task RedownloadRemoteAsync(EditSessionItem item, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(item.SessionId, out var runtime) || runtime.Ended) return;
        await DownloadBaselineAsync(runtime, cancellationToken).ConfigureAwait(false);
        RunOnUi(() =>
        {
            item.Status = EditSyncStatus.Watching;
            item.LastError = string.Empty;
            SessionsChanged?.Invoke();
        });
        PersistManifest();
    }

    public void EndSession(EditSessionItem item)
    {
        if (!_sessions.TryRemove(item.SessionId, out var runtime)) return;
        runtime.Ended = true;
        runtime.DebounceTimer?.Dispose();
        runtime.Watcher?.Dispose();

        // 仅清理已同步或明确结束的任务；未同步快照由用户明确结束时才清理
        _workspaceManager.DeleteRecoverySnapshots(item.SessionId);
        _workspaceManager.CleanupWorkFile(item.LocalPath);

        RunOnUi(() =>
        {
            item.Status = EditSyncStatus.Ended;
            Sessions.Remove(item);
            SessionsChanged?.Invoke();
        });
        PersistManifest();
    }

    public void NotifyWorkspaceDisconnected(Guid serverId)
    {
        foreach (var runtime in _sessions.Values)
        {
            if (runtime.Ended || runtime.Item.ServerId != serverId) continue;
            runtime.Item.SshSessionId = Guid.Empty;
            RunOnUi(() =>
            {
                if (runtime.Item.Status == EditSyncStatus.Uploading)
                {
                    runtime.Item.Status = EditSyncStatus.CommitUnknown;
                    runtime.Item.LastError = "提交期间断开连接，重连后需核对远端状态。";
                }
                else if (runtime.Item.Status != EditSyncStatus.Ended)
                {
                    runtime.Item.Status = EditSyncStatus.Offline;
                }
                SessionsChanged?.Invoke();
            });
        }
        PersistManifest();
    }

    public async Task NotifyWorkspaceReconnectedAsync(Guid serverId, Guid newSshSessionId)
    {
        foreach (var runtime in _sessions.Values)
        {
            if (runtime.Ended || runtime.Item.ServerId != serverId) continue;
            runtime.Item.SshSessionId = newSshSessionId;
            if (runtime.Item.Status == EditSyncStatus.Offline)
            {
                RunOnUi(() =>
                {
                    runtime.Item.Status = EditSyncStatus.Watching;
                    runtime.Item.LastError = string.Empty;
                    SessionsChanged?.Invoke();
                });
                await CheckContentAsync(runtime, forceQueue: false).ConfigureAwait(false);
            }
        }
        PersistManifest();
    }

    /// <summary>
    /// 可测试的内容变更协调核心：判断快照内容哈希是否需要入队（正确处理 A→B→A 代次竞争，v2.0 §7）。
    /// </summary>
    public static bool ShouldQueueSnapshot(
        string snapshotHash,
        string lastSyncedHash,
        string? inFlightHash,
        string? pendingHash,
        bool forceQueue)
    {
        if (forceQueue) return true;
        if (pendingHash is not null)
        {
            return !string.Equals(snapshotHash, pendingHash, StringComparison.OrdinalIgnoreCase);
        }

        if (inFlightHash is not null)
        {
            // B 正在上传，用户改回 A（即使 A == lastSyncedHash）也必须安排 A 在 B 之后同步
            return !string.Equals(snapshotHash, inFlightHash, StringComparison.OrdinalIgnoreCase);
        }

        return !string.Equals(snapshotHash, lastSyncedHash, StringComparison.OrdinalIgnoreCase);
    }

    private async Task DownloadBaselineAsync(SessionRuntime runtime, CancellationToken cancellationToken)
    {
        var item = runtime.Item;
        RunOnUi(() => item.Status = EditSyncStatus.Downloading);

        var maxBytes = Math.Clamp(_settings.MaxEditFileSizeMb, 1, 50) * 1024L * 1024L;
        var statBefore = await _sshSessionManager.StatRegularFileAsync(item.SshSessionId, item.RemotePath, cancellationToken).ConfigureAwait(false);
        await using var stream = await _sshSessionManager.ReadRegularFileAsync(item.SshSessionId, item.RemotePath, maxBytes, cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        var bytes = ms.ToArray();

        var statAfter = await _sshSessionManager.StatRegularFileAsync(item.SshSessionId, item.RemotePath, cancellationToken).ConfigureAwait(false);
        if (statAfter.Length != statBefore.Length || statAfter.ModifiedUtc != statBefore.ModifiedUtc)
        {
            throw new IOException("下载期间远端文件发生变化，请重试。");
        }

        _workspaceManager.WriteSecureFileAtomic(item.LocalPath, bytes);
        var hash = ComputeSha256Hex(bytes);
        item.BaseRemoteHash = hash;
        item.LastSyncedHash = hash;
        item.RemoteModifiedUtc = statAfter.ModifiedUtc;
    }

    private void StartWatching(SessionRuntime runtime)
    {
        var parentDir = Path.GetDirectoryName(runtime.Item.LocalPath);
        if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir)) return;

        runtime.Watcher?.Dispose();
        var watcher = new FileSystemWatcher(parentDir)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            EnableRaisingEvents = true
        };

        void Signal(object? sender, FileSystemEventArgs e)
        {
            if (runtime.Ended || _disposed) return;
            // 监听父目录以兼容原子替换，所有信号统一防抖 500ms 后仅按原路径内容 SHA256 判断
            ScheduleDebouncedCheck(runtime);
        }

        watcher.Changed += Signal;
        watcher.Created += Signal;
        watcher.Renamed += (s, e) => Signal(s, e);
        watcher.Deleted += Signal;
        watcher.Error += (_, _) => ScheduleDebouncedCheck(runtime);
        runtime.Watcher = watcher;
    }

    private void ScheduleDebouncedCheck(SessionRuntime runtime)
    {
        if (runtime.Ended || _disposed) return;
        runtime.DebounceTimer?.Dispose();
        runtime.DebounceTimer = new Timer(_ => _ = CheckContentAsync(runtime, forceQueue: false), null, 500, Timeout.Infinite);
    }

    private async Task RunCompensationScanAsync()
    {
        if (_disposed) return;
        foreach (var runtime in _sessions.Values)
        {
            if (runtime.Ended || runtime.Item.IsPaused || runtime.Item.Status is EditSyncStatus.Conflict or EditSyncStatus.CommitUnknown or EditSyncStatus.Offline)
            {
                continue;
            }

            await CheckContentAsync(runtime, forceQueue: false).ConfigureAwait(false);
        }
    }

    private async Task CheckContentAsync(SessionRuntime runtime, bool forceQueue, CancellationToken cancellationToken = default)
    {
        if (runtime.Ended || _disposed) return;
        var item = runtime.Item;

        // 本地删除：仅标记 LocalMissing，绝不删除/清空/重建远端文件（v2.0 §6）
        if (!File.Exists(item.LocalPath))
        {
            if (item.Status != EditSyncStatus.LocalMissing)
            {
                RunOnUi(() =>
                {
                    item.Status = EditSyncStatus.LocalMissing;
                    SessionsChanged?.Invoke();
                });
                PersistManifest();
            }
            return;
        }

        if (item.Status == EditSyncStatus.LocalMissing)
        {
            RunOnUi(() => item.Status = EditSyncStatus.Watching);
        }

        if (!forceQueue && (!_settings.AutoSyncEnabled || item.IsPaused || item.Status is EditSyncStatus.Conflict or EditSyncStatus.CommitUnknown))
        {
            return;
        }

        // 200ms 稳定读取检查（捕获不可变快照）
        var snapshotBytes = await CaptureStableBytesAsync(item.LocalPath, cancellationToken).ConfigureAwait(false);
        if (snapshotBytes is null) return;

        var hash = ComputeSha256Hex(snapshotBytes);
        if (!ShouldQueueSnapshot(hash, item.LastSyncedHash, runtime.InFlightHash, runtime.PendingHash, forceQueue))
        {
            return;
        }

        var nextGen = item.Generation + 1;
        var snapshotPath = _workspaceManager.SaveRecoverySnapshot(item.SessionId, nextGen, snapshotBytes);
        item.Generation = nextGen;
        runtime.PendingGeneration = nextGen;
        runtime.PendingHash = hash;
        runtime.PendingSnapshotPath = snapshotPath;

        RunOnUi(() =>
        {
            if (item.Status != EditSyncStatus.Uploading) item.Status = EditSyncStatus.Pending;
            item.LastError = string.Empty;
            SessionsChanged?.Invoke();
        });
        PersistManifest();

        _ = DrainUploadQueueAsync(runtime);
    }

    private static async Task<byte[]?> CaptureStableBytesAsync(string path, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var info1 = new FileInfo(path);
                if (!info1.Exists) return null;
                var len1 = info1.Length;
                var mtime1 = info1.LastWriteTimeUtc;

                await Task.Delay(200, ct).ConfigureAwait(false);

                var info2 = new FileInfo(path);
                if (!info2.Exists) return null;
                if (info2.Length != len1 || info2.LastWriteTimeUtc != mtime1) continue;

                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ms = new MemoryStream((int)Math.Min(info2.Length, 50L << 20));
                await fs.CopyToAsync(ms, ct).ConfigureAwait(false);
                return ms.ToArray();
            }
            catch (IOException)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return null;
    }

    private async Task DrainUploadQueueAsync(SessionRuntime runtime)
    {
        if (runtime.Ended || _disposed) return;
        if (!await runtime.UploadLock.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            while (!runtime.Ended && !_disposed && runtime.PendingGeneration is { } gen && runtime.PendingSnapshotPath is { } snapPath)
            {
                var item = runtime.Item;
                if (item.SshSessionId == Guid.Empty)
                {
                    RunOnUi(() => item.Status = EditSyncStatus.Offline);
                    return;
                }

                var hash = runtime.PendingHash ?? string.Empty;
                runtime.InFlightGeneration = gen;
                runtime.InFlightHash = hash;
                runtime.PendingGeneration = null;
                runtime.PendingHash = null;
                runtime.PendingSnapshotPath = null;

                if (!File.Exists(snapPath))
                {
                    runtime.InFlightGeneration = null;
                    runtime.InFlightHash = null;
                    continue;
                }

                var bytes = await File.ReadAllBytesAsync(snapPath).ConfigureAwait(false);
                await _globalUploadSlots.WaitAsync().ConfigureAwait(false);
                try
                {
                    RunOnUi(() =>
                    {
                        item.Status = EditSyncStatus.Uploading;
                        item.LastError = string.Empty;
                        SessionsChanged?.Invoke();
                    });

                    await _sshSessionManager.SaveTextAsync(
                        item.SshSessionId,
                        item.RemotePath,
                        bytes,
                        string.IsNullOrEmpty(item.BaseRemoteHash) ? null : item.BaseRemoteHash,
                        item.RemoteModifiedUtc,
                        CancellationToken.None).ConfigureAwait(false);

                    var newStat = await _sshSessionManager.StatRegularFileAsync(item.SshSessionId, item.RemotePath, CancellationToken.None).ConfigureAwait(false);
                    item.BaseRemoteHash = hash;
                    item.LastSyncedHash = hash;
                    item.RemoteModifiedUtc = newStat.ModifiedUtc;
                    runtime.ConsecutiveFailures = 0;

                    try { File.Delete(snapPath); } catch { }

                    RunOnUi(() =>
                    {
                        item.LastSyncedAt = DateTimeOffset.UtcNow;
                        item.Status = runtime.PendingGeneration.HasValue ? EditSyncStatus.Pending : EditSyncStatus.Synced;
                        item.LastError = string.Empty;
                        SessionsChanged?.Invoke();
                    });
                    PersistManifest();
                }
                catch (Exception ex)
                {
                    // 保留未提交快照，绝不丢失已捕获修改
                    runtime.PendingGeneration ??= gen;
                    runtime.PendingHash ??= hash;
                    runtime.PendingSnapshotPath ??= snapPath;

                    var isConflict = ex.Message.Contains("保存冲突", StringComparison.Ordinal);
                    var isUnknown = ex.Message.Contains("保存结果未知", StringComparison.Ordinal);
                    runtime.ConsecutiveFailures++;

                    RunOnUi(() =>
                    {
                        item.Status = isConflict ? EditSyncStatus.Conflict
                            : isUnknown ? EditSyncStatus.CommitUnknown
                            : EditSyncStatus.Failed;
                        item.LastError = ex.Message;
                        SessionsChanged?.Invoke();
                    });
                    PersistManifest();
                    return;
                }
                finally
                {
                    runtime.InFlightGeneration = null;
                    runtime.InFlightHash = null;
                    if (!_disposed) _globalUploadSlots.Release();
                }
            }
        }
        finally
        {
            runtime.UploadLock.Release();
        }
    }

    private void PersistManifest()
    {
        var list = _sessions.Values
            .Where(r => !r.Ended)
            .Select(r => new PersistedEditSessionDto(
                r.Item.SessionId,
                r.Item.ServerId,
                r.Item.WorkspaceId,
                r.Item.HostName,
                r.Item.RemotePath,
                r.Item.LocalPath,
                r.Item.EditorName,
                r.Item.BaseRemoteHash,
                r.Item.LastSyncedHash,
                r.Item.RemoteModifiedUtc,
                r.Item.Generation,
                r.PendingGeneration,
                r.PendingSnapshotPath,
                r.Item.Status,
                r.Item.LastError))
            .ToArray();
        _workspaceManager.SaveRecoveryManifest(list);
    }

    public static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _compensationTimer.Dispose();
        foreach (var runtime in _sessions.Values)
        {
            runtime.DebounceTimer?.Dispose();
            runtime.Watcher?.Dispose();
            runtime.UploadLock.Dispose();
        }
        _globalUploadSlots.Dispose();
    }
}
