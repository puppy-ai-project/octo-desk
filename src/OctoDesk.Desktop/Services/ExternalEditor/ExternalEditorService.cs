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
        public long? LastObservedLength { get; set; }
        public DateTime? LastObservedWriteUtc { get; set; }
        public DateTimeOffset LastRemoteProbeUtc { get; set; } = DateTimeOffset.MinValue;
        public int ConsecutiveFailures { get; set; }
        public bool Ended { get; set; }
    }

    private readonly ISshSessionManager _sshSessionManager;
    private readonly EditWorkspaceManager _workspaceManager;
    private readonly Action<Action>? _uiDispatcher;
    private readonly SemaphoreSlim _globalUploadSlots = new(3, 3);
    private readonly ConcurrentDictionary<Guid, SessionRuntime> _sessions = new();
    private readonly Timer _compensationTimer;
    private ExternalEditorSettings _settings = new();
    private bool _disposed;

    public ExternalEditorService(
        ISshSessionManager sshSessionManager,
        EditWorkspaceManager? workspaceManager = null,
        Action<Action>? uiDispatcher = null)
    {
        _sshSessionManager = sshSessionManager;
        _workspaceManager = workspaceManager ?? new EditWorkspaceManager();
        _uiDispatcher = uiDispatcher;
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

    public bool HasSessionsForServer(Guid serverId)
        => _sessions.Values.Any(r => !r.Ended && r.Item.ServerId == serverId);

    public IReadOnlyList<EditSessionItem> GetSessionsForServer(Guid serverId)
        => _sessions.Values
            .Where(r => !r.Ended && r.Item.ServerId == serverId)
            .Select(r => r.Item)
            .OrderByDescending(i => i.CreatedAt)
            .ToArray();

    public event Action? SessionsChanged;

    public void RestoreRecoverySessions()
    {
        var saved = _workspaceManager.LoadRecoveryManifest();
        var skippedMissing = false;
        foreach (var dto in saved)
        {
            if (dto.Status == EditSyncStatus.Ended) continue;
            var hasLocalFile = File.Exists(dto.LocalPath);
            var hasPendingSnap = !string.IsNullOrWhiteSpace(dto.PendingSnapshotPath) && File.Exists(dto.PendingSnapshotPath);
            if (!hasLocalFile && !hasPendingSnap)
            {
                // 启动时本地工作副本已不存在且无待上传快照：自动清除任务与缓存
                _workspaceManager.DeleteRecoverySnapshots(dto.SessionId);
                _workspaceManager.CleanupWorkFile(dto.LocalPath);
                skippedMissing = true;
                continue;
            }

            string? pendingHash = null;
            if (hasPendingSnap)
            {
                try
                {
                    pendingHash = ComputeSha256Hex(File.ReadAllBytes(dto.PendingSnapshotPath!));
                }
                catch
                {
                    // 忽略瞬时读取错误，上传前会再次校验
                }
            }

            var fileSize = dto.FileSizeBytes;
            var currentLocalHash = string.Empty;
            if (File.Exists(dto.LocalPath))
            {
                try
                {
                    var fi = new FileInfo(dto.LocalPath);
                    if (fileSize <= 0) fileSize = fi.Length;
                    if (fi.Length <= 50L * 1024 * 1024)
                    {
                        currentLocalHash = ComputeSha256Hex(File.ReadAllBytes(dto.LocalPath));
                    }
                }
                catch { }
            }

            var item = new EditSessionItem(
                dto.SessionId,
                dto.ServerId,
                dto.WorkspaceId,
                Guid.Empty,
                dto.HostName,
                dto.RemotePath,
                dto.LocalPath,
                dto.EditorName,
                dto.CreatedAt)
            {
                BaseRemoteHash = dto.BaseRemoteHash,
                LastSyncedHash = dto.LastSyncedHash,
                CurrentLocalHash = currentLocalHash,
                RemoteModifiedUtc = dto.RemoteModifiedUtc,
                LastSyncedAt = dto.LastSyncedAt,
                FileSizeBytes = fileSize,
                Generation = dto.Generation,
                Status = dto.Status == EditSyncStatus.CommitUnknown ? EditSyncStatus.CommitUnknown : EditSyncStatus.Offline,
                LastError = dto.LastError
            };

            var runtime = new SessionRuntime
            {
                Item = item,
                PendingGeneration = dto.PendingGeneration,
                PendingHash = pendingHash,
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

        // 启动时清扫不在活跃任务清单中的孤儿缓存与孤儿恢复快照
        var activeIds = _sessions.Values.Where(r => !r.Ended).Select(r => r.Item.SessionId).ToHashSet();
        var activePaths = _sessions.Values.Where(r => !r.Ended).Select(r => r.Item.LocalPath).ToHashSet();
        _workspaceManager.CleanupOrphanedFiles(activeIds, activePaths);
        if (skippedMissing)
        {
            PersistManifest();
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

    public void RevealLocalFile(EditSessionItem item)
    {
        ExternalEditorRegistryAndLauncher.RevealInFileManager(item.LocalPath);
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
        var remoteHash = ComputeSha256Hex(ms.ToArray());
        item.RemoteModifiedUtc = stat.ModifiedUtc;

        await RunOnUiAsync(() =>
        {
            item.BaseRemoteHash = remoteHash;
            item.LastError = string.Empty;
            item.Status = EditSyncStatus.Pending;
            SessionsChanged?.Invoke();
        }).ConfigureAwait(false);

        await CheckContentAsync(runtime, forceQueue: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task RedownloadRemoteAsync(EditSessionItem item, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(item.SessionId, out var runtime) || runtime.Ended) return;
        if (item.SshSessionId == Guid.Empty) throw new IOException("服务器未连接，无法使用服务器版本覆盖。");

        // 清理冲突遗留的待上传快照，使用远端最新版本覆盖本地工作副本
        _workspaceManager.DeleteRecoverySnapshots(item.SessionId);
        runtime.PendingGeneration = null;
        runtime.PendingHash = null;
        runtime.PendingSnapshotPath = null;

        await DownloadBaselineAsync(runtime, cancellationToken).ConfigureAwait(false);
        await RunOnUiAsync(() =>
        {
            item.LastSyncedAt = DateTimeOffset.UtcNow;
            item.Status = EditSyncStatus.Synced;
            item.LastError = string.Empty;
            SessionsChanged?.Invoke();
        }).ConfigureAwait(false);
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

    public void EndAllSessionsForServer(Guid serverId)
    {
        var targets = _sessions.Values
            .Where(r => !r.Ended && r.Item.ServerId == serverId)
            .Select(r => r.Item)
            .ToArray();

        foreach (var item in targets)
        {
            EndSession(item);
        }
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

    public void NotifyRemotePathDeleted(Guid serverId, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return;
        var normalized = remotePath.TrimEnd('/');
        foreach (var runtime in _sessions.Values.ToArray())
        {
            if (runtime.Ended || runtime.Item.ServerId != serverId) continue;
            var itemPath = runtime.Item.RemotePath;
            if (string.Equals(itemPath, remotePath, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(normalized) && itemPath.StartsWith(normalized + "/", StringComparison.Ordinal)))
            {
                EndSession(runtime.Item);
            }
        }
    }

    public async Task NotifyWorkspaceReconnectedAsync(Guid serverId, Guid newSshSessionId)
    {
        if (newSshSessionId == Guid.Empty || _disposed) return;

        foreach (var runtime in _sessions.Values.ToArray())
        {
            if (runtime.Ended || runtime.Item.ServerId != serverId) continue;

            // 1. 本地文件不存在（且无待上传快照）时，自动清除任务并清除缓存
            var hasPendingSnap = runtime.PendingGeneration.HasValue
                && !string.IsNullOrWhiteSpace(runtime.PendingSnapshotPath)
                && File.Exists(runtime.PendingSnapshotPath);
            if (!File.Exists(runtime.Item.LocalPath) && !hasPendingSnap)
            {
                EndSession(runtime.Item);
                continue;
            }

            runtime.Item.SshSessionId = newSshSessionId;

            // 2. 重连时核查服务器文件是否存在：若远端文件已不存在，自动清除任务与本地缓存
            try
            {
                await _sshSessionManager.StatRegularFileAsync(newSshSessionId, runtime.Item.RemotePath, CancellationToken.None).ConfigureAwait(false);
                runtime.LastRemoteProbeUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (IsRemoteFileNotFoundException(ex))
            {
                EndSession(runtime.Item);
                continue;
            }
            catch
            {
                // 网络瞬断等非“文件不存在”错误，交由后续流程正常处理
            }

            if (runtime.Watcher is null)
            {
                StartWatching(runtime);
            }

            if (runtime.Item.Status == EditSyncStatus.CommitUnknown)
            {
                await ReconcileCommitUnknownAsync(runtime).ConfigureAwait(false);
                continue;
            }

            if (runtime.Item.Status == EditSyncStatus.Conflict
                && !string.IsNullOrEmpty(runtime.Item.CurrentLocalHash))
            {
                if (await TryReconcileIdenticalRemoteAsync(runtime, runtime.Item.CurrentLocalHash, runtime.PendingSnapshotPath ?? string.Empty).ConfigureAwait(false))
                {
                    runtime.PendingGeneration = null;
                    runtime.PendingHash = null;
                    runtime.PendingSnapshotPath = null;
                    continue;
                }
            }

            if (runtime.Item.Status is EditSyncStatus.Offline or EditSyncStatus.Failed)
            {
                RunOnUi(() =>
                {
                    runtime.Item.Status = hasPendingSnap ? EditSyncStatus.Pending : EditSyncStatus.Watching;
                    runtime.Item.LastError = string.Empty;
                    SessionsChanged?.Invoke();
                });

                await CheckContentAsync(runtime, forceQueue: false).ConfigureAwait(false);
                if (!runtime.Ended && runtime.PendingGeneration.HasValue)
                {
                    await DrainUploadQueueAsync(runtime).ConfigureAwait(false);
                }
            }
        }
        PersistManifest();
    }

    private async Task ReconcileCommitUnknownAsync(SessionRuntime runtime)
    {
        var item = runtime.Item;
        try
        {
            var maxBytes = Math.Clamp(_settings.MaxEditFileSizeMb, 1, 50) * 1024L * 1024L;
            var remoteStat = await _sshSessionManager.StatRegularFileAsync(item.SshSessionId, item.RemotePath, CancellationToken.None).ConfigureAwait(false);
            await using var stream = await _sshSessionManager.ReadRegularFileAsync(item.SshSessionId, item.RemotePath, maxBytes, CancellationToken.None).ConfigureAwait(false);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, CancellationToken.None).ConfigureAwait(false);
            var remoteHash = ComputeSha256Hex(ms.ToArray());

            var pendingHash = runtime.PendingHash;
            if (string.IsNullOrEmpty(pendingHash) && !string.IsNullOrWhiteSpace(runtime.PendingSnapshotPath) && File.Exists(runtime.PendingSnapshotPath))
            {
                pendingHash = ComputeSha256Hex(await File.ReadAllBytesAsync(runtime.PendingSnapshotPath).ConfigureAwait(false));
                runtime.PendingHash = pendingHash;
            }

            if (!string.IsNullOrEmpty(pendingHash) && string.Equals(remoteHash, pendingHash, StringComparison.OrdinalIgnoreCase))
            {
                item.BaseRemoteHash = remoteHash;
                item.LastSyncedHash = remoteHash;
                item.RemoteModifiedUtc = remoteStat.ModifiedUtc;
                if (!string.IsNullOrWhiteSpace(runtime.PendingSnapshotPath))
                {
                    try { File.Delete(runtime.PendingSnapshotPath); } catch { }
                }
                runtime.PendingGeneration = null;
                runtime.PendingHash = null;
                runtime.PendingSnapshotPath = null;

                RunOnUi(() =>
                {
                    item.LastSyncedAt = DateTimeOffset.UtcNow;
                    item.Status = EditSyncStatus.Synced;
                    item.LastError = string.Empty;
                    SessionsChanged?.Invoke();
                });

                await CheckContentAsync(runtime, forceQueue: false).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrEmpty(item.BaseRemoteHash) && string.Equals(remoteHash, item.BaseRemoteHash, StringComparison.OrdinalIgnoreCase))
            {
                item.RemoteModifiedUtc = remoteStat.ModifiedUtc;
                RunOnUi(() =>
                {
                    item.Status = runtime.PendingGeneration.HasValue ? EditSyncStatus.Pending : EditSyncStatus.Watching;
                    item.LastError = string.Empty;
                    SessionsChanged?.Invoke();
                });

                await CheckContentAsync(runtime, forceQueue: false).ConfigureAwait(false);
                if (runtime.PendingGeneration.HasValue)
                {
                    await DrainUploadQueueAsync(runtime).ConfigureAwait(false);
                }
                return;
            }

            RunOnUi(() =>
            {
                item.Status = EditSyncStatus.Conflict;
                item.LastError = "重连核对发现远端内容已变化，请手动处理冲突（重载远端或强制覆盖）。";
                SessionsChanged?.Invoke();
            });
        }
        catch (Exception ex) when (IsRemoteFileNotFoundException(ex))
        {
            EndSession(item);
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                item.LastError = $"重连核对远端状态失败：{ex.Message}";
                SessionsChanged?.Invoke();
            });
        }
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
        item.RemoteModifiedUtc = statAfter.ModifiedUtc;
        await RunOnUiAsync(() =>
        {
            item.BaseRemoteHash = hash;
            item.LastSyncedHash = hash;
            item.CurrentLocalHash = hash;
            item.FileSizeBytes = bytes.Length;
        }).ConfigureAwait(false);
        try
        {
            var localInfo = new FileInfo(item.LocalPath);
            if (localInfo.Exists)
            {
                runtime.LastObservedLength = localInfo.Length;
                runtime.LastObservedWriteUtc = localInfo.LastWriteTimeUtc;
            }
        }
        catch { }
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
        var now = DateTimeOffset.UtcNow;
        foreach (var runtime in _sessions.Values.ToArray())
        {
            if (runtime.Ended) continue;

            // 本地文件不存在时自动清除任务（即使处于 Pause/Conflict/Offline 也做检查）
            if (!File.Exists(runtime.Item.LocalPath))
            {
                await CheckContentAsync(runtime, forceQueue: false, isCompensationScan: true).ConfigureAwait(false);
                if (runtime.Ended) continue;
            }

            // 远端文件存在性定期探活（每 30 秒一次），远端已删除则自动清除任务与本地缓存
            if (runtime.Item.SshSessionId != Guid.Empty
                && runtime.Item.Status is not (EditSyncStatus.Downloading or EditSyncStatus.Uploading or EditSyncStatus.Offline)
                && now - runtime.LastRemoteProbeUtc >= TimeSpan.FromSeconds(30))
            {
                runtime.LastRemoteProbeUtc = now;
                try
                {
                    await _sshSessionManager.StatRegularFileAsync(runtime.Item.SshSessionId, runtime.Item.RemotePath, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRemoteFileNotFoundException(ex))
                {
                    EndSession(runtime.Item);
                    continue;
                }
                catch
                {
                    // 忽略非“文件不存在”的瞬时网络错误
                }
            }

            if (runtime.Ended || runtime.Item.IsPaused || runtime.Item.Status is EditSyncStatus.Conflict or EditSyncStatus.CommitUnknown or EditSyncStatus.Offline)
            {
                continue;
            }

            await CheckContentAsync(runtime, forceQueue: false, isCompensationScan: true).ConfigureAwait(false);
        }
    }

    private async Task CheckContentAsync(SessionRuntime runtime, bool forceQueue, CancellationToken cancellationToken = default, bool isCompensationScan = false)
    {
        if (runtime.Ended || _disposed) return;
        var item = runtime.Item;

        // 本地工作副本不存在：延迟 300ms 二次确认（避免外部编辑器原子重命名替换瞬间误判），确认缺失则自动清除任务与缓存（绝不删除远端文件）
        if (!File.Exists(item.LocalPath))
        {
            if (item.Status is EditSyncStatus.Downloading or EditSyncStatus.Uploading)
            {
                return;
            }

            try { await Task.Delay(300, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            if (!runtime.Ended && !_disposed && !File.Exists(item.LocalPath))
            {
                EndSession(item);
            }
            return;
        }

        if (item.Status == EditSyncStatus.LocalMissing)
        {
            RunOnUi(() => item.Status = EditSyncStatus.Watching);
        }

        // 5 秒补偿扫描零开销预检：若文件大小与修改时间均未变化，则跳过磁盘读取与 SHA256 计算
        try
        {
            var probe = new FileInfo(item.LocalPath);
            if (probe.Exists)
            {
                if (isCompensationScan
                    && !forceQueue
                    && runtime.LastObservedLength == probe.Length
                    && runtime.LastObservedWriteUtc == probe.LastWriteTimeUtc)
                {
                    return;
                }
            }
        }
        catch { }

        // 200ms 稳定读取检查（捕获不可变快照）
        var snapshotBytes = await CaptureStableBytesAsync(item.LocalPath, cancellationToken).ConfigureAwait(false);
        if (snapshotBytes is null) return;

        try
        {
            var updatedInfo = new FileInfo(item.LocalPath);
            if (updatedInfo.Exists)
            {
                runtime.LastObservedLength = updatedInfo.Length;
                runtime.LastObservedWriteUtc = updatedInfo.LastWriteTimeUtc;
            }
        }
        catch { }

        var hash = ComputeSha256Hex(snapshotBytes);
        var newSize = snapshotBytes.Length;
        RunOnUi(() =>
        {
            if (item.FileSizeBytes != newSize) item.FileSizeBytes = newSize;
            item.CurrentLocalHash = hash;
        });

        if (!forceQueue && (!_settings.AutoSyncEnabled || item.IsPaused || item.Status is EditSyncStatus.Conflict or EditSyncStatus.CommitUnknown))
        {
            return;
        }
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
                if (string.IsNullOrEmpty(hash))
                {
                    hash = ComputeSha256Hex(bytes);
                    runtime.InFlightHash = hash;
                }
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
                    item.RemoteModifiedUtc = newStat.ModifiedUtc;
                    runtime.ConsecutiveFailures = 0;

                    try { File.Delete(snapPath); } catch { }

                    await RunOnUiAsync(() =>
                    {
                        item.BaseRemoteHash = hash;
                        item.LastSyncedHash = hash;
                        item.LastSyncedAt = DateTimeOffset.UtcNow;
                        item.Status = runtime.PendingGeneration.HasValue ? EditSyncStatus.Pending : EditSyncStatus.Synced;
                        item.LastError = string.Empty;
                        SessionsChanged?.Invoke();
                    }).ConfigureAwait(false);
                    PersistManifest();
                }
                catch (Exception ex) when (IsRemoteFileNotFoundException(ex))
                {
                    EndSession(item);
                    return;
                }
                catch (Exception ex)
                {
                    var isConflict = ex.Message.Contains("保存冲突", StringComparison.Ordinal);
                    if (isConflict && await TryReconcileIdenticalRemoteAsync(runtime, hash, snapPath).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // 保留未提交快照，绝不丢失已捕获修改
                    runtime.PendingGeneration ??= gen;
                    runtime.PendingHash ??= hash;
                    runtime.PendingSnapshotPath ??= snapPath;

                    var isUnknown = ex.Message.Contains("保存结果未知", StringComparison.Ordinal);
                    runtime.ConsecutiveFailures++;

                    await RunOnUiAsync(() =>
                    {
                        item.Status = isConflict ? EditSyncStatus.Conflict
                            : isUnknown ? EditSyncStatus.CommitUnknown
                            : EditSyncStatus.Failed;
                        item.LastError = ex.Message;
                        SessionsChanged?.Invoke();
                    }).ConfigureAwait(false);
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
                r.Item.LastError,
                r.Item.CreatedAt,
                r.Item.LastSyncedAt,
                r.Item.FileSizeBytes))
            .ToArray();
        _workspaceManager.SaveRecoveryManifest(list);
    }

    public static bool IsRemoteFileNotFoundException(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is FileNotFoundException) return true;
            if (string.Equals(ex.GetType().Name, "SftpPathNotFoundException", StringComparison.Ordinal)) return true;
            if (ex.Message.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("文件不存在", StringComparison.Ordinal))
            {
                return true;
            }
            ex = ex.InnerException;
        }
        return false;
    }

    public static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private async Task<bool> TryReconcileIdenticalRemoteAsync(SessionRuntime runtime, string intendedHash, string snapPath)
    {
        var item = runtime.Item;
        if (item.SshSessionId == Guid.Empty || string.IsNullOrEmpty(intendedHash)) return false;

        try
        {
            var maxBytes = Math.Clamp(_settings.MaxEditFileSizeMb, 1, 50) * 1024L * 1024L;
            var remoteStat = await _sshSessionManager.StatRegularFileAsync(item.SshSessionId, item.RemotePath, CancellationToken.None).ConfigureAwait(false);
            await using var stream = await _sshSessionManager.ReadRegularFileAsync(item.SshSessionId, item.RemotePath, maxBytes, CancellationToken.None).ConfigureAwait(false);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, CancellationToken.None).ConfigureAwait(false);
            var remoteHash = ComputeSha256Hex(ms.ToArray());

            if (!string.Equals(remoteHash, intendedHash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            item.RemoteModifiedUtc = remoteStat.ModifiedUtc;
            runtime.ConsecutiveFailures = 0;
            try { File.Delete(snapPath); } catch { }

            await RunOnUiAsync(() =>
            {
                item.BaseRemoteHash = remoteHash;
                item.LastSyncedHash = remoteHash;
                item.CurrentLocalHash = remoteHash;
                item.LastSyncedAt = DateTimeOffset.UtcNow;
                item.Status = runtime.PendingGeneration.HasValue ? EditSyncStatus.Pending : EditSyncStatus.Synced;
                item.LastError = string.Empty;
                SessionsChanged?.Invoke();
            }).ConfigureAwait(false);
            PersistManifest();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RunOnUi(Action action)
    {
        if (_uiDispatcher is not null)
        {
            _uiDispatcher(action);
            return;
        }

        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_uiDispatcher is not null)
        {
            _uiDispatcher(action);
            return Task.CompletedTask;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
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
