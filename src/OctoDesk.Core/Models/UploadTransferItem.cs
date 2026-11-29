using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OctoDesk.Core.Models;

/// <summary>
/// 后台文件任务方向/类型。
/// </summary>
public enum TransferDirection
{
    UploadToServer,
    DownloadToLocal,
    Compress,
    Extract,
    CrossServerCopy,
    CrossServerMove
}

/// <summary>
/// 双向文件/目录传输任务的实时可观察状态模型（零 UI 框架依赖，供 Desktop、Modules、App 共享）。
/// </summary>
public sealed class UploadTransferItem : INotifyPropertyChanged
{
    private string _itemName;
    private string _destinationPath;
    private double _progressPercent;
    private string _statusText = "等待中";
    private string _speedText = "—";
    private string _bytesText = "计算中…";
    private bool _isActive = true;
    private bool _isCompleted;
    private bool _isFailedOrCancelled;

    public UploadTransferItem(
        Guid taskId,
        Guid workspaceId,
        string destinationHostName,
        string itemName,
        string destinationPath,
        bool isDirectory,
        TransferDirection direction = TransferDirection.UploadToServer,
        string sourceHostName = "宿主机",
        string sourcePath = "")
    {
        TaskId = taskId;
        WorkspaceId = workspaceId;
        Direction = direction;
        SourceHostName = sourceHostName;
        DestinationHostName = destinationHostName;
        _itemName = itemName;
        SourcePath = string.IsNullOrWhiteSpace(sourcePath) ? itemName : sourcePath;
        _destinationPath = destinationPath;
        IsDirectory = isDirectory;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid TaskId { get; }
    public Guid WorkspaceId { get; }
    public TransferDirection Direction { get; }
    public string SourceHostName { get; }
    public string DestinationHostName { get; }
    public string SourcePath { get; }
    public bool IsDirectory { get; }

    public string ItemName
    {
        get => _itemName;
        private set => SetField(ref _itemName, value);
    }

    public string DestinationPath
    {
        get => _destinationPath;
        private set => SetField(ref _destinationPath, value);
    }

    public bool IsDownload => Direction == TransferDirection.DownloadToLocal;
    public bool IsUpload => Direction == TransferDirection.UploadToServer;
    public bool IsRemoteArchiveOp => Direction is TransferDirection.Compress or TransferDirection.Extract;
    public string RouteSummary => IsRemoteArchiveOp
        ? DestinationHostName
        : $"{SourceHostName} → {DestinationHostName}";
    public string DirectionTag => Direction switch
    {
        TransferDirection.DownloadToLocal => "下载",
        TransferDirection.Compress => "压缩",
        TransferDirection.Extract => "解压",
        TransferDirection.CrossServerCopy => "跨机复制",
        TransferDirection.CrossServerMove => "跨机移动",
        _ => "上传"
    };

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetField(ref _progressPercent, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public string SpeedText
    {
        get => _speedText;
        private set => SetField(ref _speedText, value);
    }

    public string BytesText
    {
        get => _bytesText;
        private set => SetField(ref _bytesText, value);
    }

    public bool IsActive
    {
        get => _isActive;
        private set => SetField(ref _isActive, value);
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        private set => SetField(ref _isCompleted, value);
    }

    public bool IsFailedOrCancelled
    {
        get => _isFailedOrCancelled;
        private set => SetField(ref _isFailedOrCancelled, value);
    }

    public void ApplyProgress(UploadProgressReport report)
    {
        if (!IsActive) return;

        if (!string.IsNullOrWhiteSpace(report.ResolvedItemName))
        {
            ItemName = report.ResolvedItemName;
        }

        if (!string.IsNullOrWhiteSpace(report.ResolvedDestinationPath))
        {
            DestinationPath = report.ResolvedDestinationPath;
        }

        var pct = report.TotalBytes > 0
            ? Math.Clamp(report.BytesTransferred * 100.0 / report.TotalBytes, 0, 100)
            : (report.TotalFiles > 0 ? Math.Clamp(report.CompletedFiles * 100.0 / report.TotalFiles, 0, 100) : 0);

        ProgressPercent = pct;
        StatusText = report.TotalFiles > 1
            ? $"{report.StateText} ({report.CompletedFiles}/{report.TotalFiles}) · {pct:0}%"
            : $"{report.StateText} · {pct:0}%";
        SpeedText = report.BytesPerSecond > 1 ? $"{FormatSize(report.BytesPerSecond)}/s" : "—";
        BytesText = report.TotalBytes > 0
            ? $"{FormatSize(report.BytesTransferred)} / {FormatSize(report.TotalBytes)}"
            : report.StateText;
    }

    public void MarkCompleted(int fileCount)
    {
        ProgressPercent = 100;
        IsActive = false;
        IsCompleted = true;
        IsFailedOrCancelled = false;
        SpeedText = "完成";
        StatusText = fileCount > 1 ? $"已完成（{fileCount} 个文件）" : "已完成";
    }

    public void MarkCancelled()
    {
        IsActive = false;
        IsCompleted = false;
        IsFailedOrCancelled = true;
        SpeedText = "—";
        StatusText = "已取消";
    }

    public void MarkFailed(string error)
    {
        IsActive = false;
        IsCompleted = false;
        IsFailedOrCancelled = true;
        SpeedText = "—";
        StatusText = error;
    }

    private static string FormatSize(double bytes)
    {
        if (bytes < 1024) return $"{bytes:0} B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var idx = 0;
        while (bytes >= 1024 && idx < units.Length - 1)
        {
            bytes /= 1024;
            idx++;
        }

        return $"{bytes:0.#} {units[idx]}";
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
