using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OctoDesk.Desktop.Services.ExternalEditor;

public enum EditSyncStatus
{
    Downloading,
    Watching,
    Pending,
    Uploading,
    Synced,
    Offline,
    Conflict,
    Failed,
    CommitUnknown,
    LocalMissing,
    Ended
}

public sealed record EditorDescriptor(
    string Id,
    string DisplayName,
    string PathOrBundle,
    bool IsInstalled = true);

public sealed record ExternalEditorSettings(
    string EditorId = ExternalEditorRegistryAndLauncher.SystemDefaultId,
    string CustomEditorPath = "",
    bool AutoSyncEnabled = true,
    int MaxEditFileSizeMb = 50);

/// <summary>
/// 外部编辑会话任务的可观察状态模型（严格绑定不可变 ServerId 与 RemotePath，不依赖当前激活 Tab）。
/// </summary>
public sealed class EditSessionItem : INotifyPropertyChanged
{
    private EditSyncStatus _status = EditSyncStatus.Downloading;
    private string _lastError = string.Empty;
    private DateTimeOffset? _lastSyncedAt;
    private long _fileSizeBytes;
    private bool _isPaused;
    private long _generation;
    private string _baseRemoteHash = string.Empty;
    private string _lastSyncedHash = string.Empty;
    private string _currentLocalHash = string.Empty;
    private DateTime? _remoteModifiedUtc;
    private string _editorName;

    public EditSessionItem(
        Guid sessionId,
        Guid serverId,
        Guid workspaceId,
        Guid sshSessionId,
        string hostName,
        string remotePath,
        string localPath,
        string editorName,
        DateTimeOffset? createdAt = null)
    {
        SessionId = sessionId;
        ServerId = serverId;
        WorkspaceId = workspaceId;
        SshSessionId = sshSessionId;
        HostName = hostName;
        RemotePath = remotePath;
        LocalPath = localPath;
        _editorName = editorName;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid SessionId { get; }
    public Guid ServerId { get; }
    public Guid WorkspaceId { get; }
    public Guid SshSessionId { get; internal set; }
    public string HostName { get; }
    public string RemotePath { get; }
    public string LocalPath { get; }
    public DateTimeOffset CreatedAt { get; }
    public string CreatedAtDisplay => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string FileName => RemotePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? RemotePath;

    public long FileSizeBytes
    {
        get => _fileSizeBytes;
        internal set
        {
            if (!SetField(ref _fileSizeBytes, value)) return;
            OnPropertyChanged(nameof(FileSizeDisplay));
        }
    }

    public string FileSizeDisplay => FormatByteSize(_fileSizeBytes);

    public string EditorName
    {
        get => _editorName;
        internal set => SetField(ref _editorName, value);
    }

    public EditSyncStatus Status
    {
        get => _status;
        internal set
        {
            if (!SetField(ref _status, value)) return;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(CanForceOverwrite));
            OnPropertyChanged(nameof(CanSyncNow));
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(HasDifference));
            OnPropertyChanged(nameof(DiffStatusText));
        }
    }

    public string LastError
    {
        get => _lastError;
        internal set
        {
            if (!SetField(ref _lastError, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public DateTimeOffset? LastSyncedAt
    {
        get => _lastSyncedAt;
        internal set
        {
            if (!SetField(ref _lastSyncedAt, value)) return;
            OnPropertyChanged(nameof(LastSyncedDisplay));
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        internal set
        {
            if (!SetField(ref _isPaused, value)) return;
            OnPropertyChanged(nameof(PauseToggleLabel));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public long Generation
    {
        get => _generation;
        internal set => SetField(ref _generation, value);
    }

    public string BaseRemoteHash
    {
        get => _baseRemoteHash;
        internal set
        {
            if (!SetField(ref _baseRemoteHash, value)) return;
            OnPropertyChanged(nameof(HasDifference));
            OnPropertyChanged(nameof(DiffStatusText));
        }
    }

    public string LastSyncedHash
    {
        get => _lastSyncedHash;
        internal set
        {
            if (!SetField(ref _lastSyncedHash, value)) return;
            OnPropertyChanged(nameof(HasDifference));
            OnPropertyChanged(nameof(DiffStatusText));
        }
    }

    public string CurrentLocalHash
    {
        get => _currentLocalHash;
        internal set
        {
            if (!SetField(ref _currentLocalHash, value)) return;
            OnPropertyChanged(nameof(HasDifference));
            OnPropertyChanged(nameof(DiffStatusText));
        }
    }

    public bool HasDifference =>
        Status is EditSyncStatus.Pending or EditSyncStatus.Uploading or EditSyncStatus.Conflict or EditSyncStatus.Failed or EditSyncStatus.CommitUnknown or EditSyncStatus.LocalMissing
        || (!string.IsNullOrEmpty(_currentLocalHash)
            && !string.IsNullOrEmpty(_baseRemoteHash)
            && !string.Equals(_currentLocalHash, _baseRemoteHash, StringComparison.OrdinalIgnoreCase));

    public string DiffStatusText => Status switch
    {
        EditSyncStatus.LocalMissing => "本地缺失",
        EditSyncStatus.Conflict => "与远端有冲突差异",
        EditSyncStatus.CommitUnknown => "差异待核对",
        _ => HasDifference ? "有差异" : "无差异"
    };

    public DateTime? RemoteModifiedUtc
    {
        get => _remoteModifiedUtc;
        internal set => _remoteModifiedUtc = value;
    }

    public bool HasError => !string.IsNullOrWhiteSpace(LastError);
    public bool CanForceOverwrite => Status is EditSyncStatus.Conflict or EditSyncStatus.CommitUnknown;
    public bool CanSyncNow => Status is not (EditSyncStatus.Downloading or EditSyncStatus.Uploading or EditSyncStatus.Ended);
    public string PauseToggleLabel => IsPaused ? "恢复同步" : "暂停同步";
    public string LastSyncedDisplay => LastSyncedAt.HasValue ? LastSyncedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "尚未同步";

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0) return "未知";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    public string StatusText => IsPaused && Status is EditSyncStatus.Watching or EditSyncStatus.Synced or EditSyncStatus.Pending
        ? "已暂停自动同步"
        : Status switch
        {
            EditSyncStatus.Downloading => "下载工作副本…",
            EditSyncStatus.Watching => "监听内容变化中",
            EditSyncStatus.Pending => "待同步到服务器",
            EditSyncStatus.Uploading => "安全同步中…",
            EditSyncStatus.Synced => "已同步",
            EditSyncStatus.Offline => "服务器已断开（待重连）",
            EditSyncStatus.Conflict => "远端冲突（已暂停）",
            EditSyncStatus.Failed => "同步失败",
            EditSyncStatus.CommitUnknown => "提交状态未知（需核对）",
            EditSyncStatus.LocalMissing => "本地副本已删除（未删远端）",
            EditSyncStatus.Ended => "已结束",
            _ => Status.ToString()
        };

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
