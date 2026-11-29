using Avalonia.Controls;

namespace OctoDesk.Applications.Abstractions;

public sealed record AppLaunchRequest(Guid ServerId, Guid WorkspaceId, Guid SessionId,
    Guid InstanceId, string? RemotePath, IReadOnlyList<string> DirectorySnapshot)
{
    public string Intent { get; init; } = "open";
}

/// <summary>Services bound by the host to the launching workspace and authenticated session.</summary>
public interface IAppInstanceContext
{
    Task<(long Length, DateTime ModifiedUtc)> StatAsync(string remotePath, CancellationToken cancellationToken);
    Task<Stream> OpenReadAsync(string remotePath, long maximumBytes, CancellationToken cancellationToken);
    Task DownloadAsync(string remotePath, CancellationToken cancellationToken);
    Task<string?> PickFileAsync(IReadOnlyList<string> extensions, CancellationToken cancellationToken);
    void SetMaximized(bool maximized);
}

public interface IOctoApplication : IAsyncDisposable
{
    ValueTask<IAppInstance> CreateAsync(AppLaunchRequest request, IAppInstanceContext context,
        CancellationToken cancellationToken);
}

public interface IAppInstance : IAsyncDisposable
{
    Guid InstanceId { get; }
    Control CreateView();
    Control? CreateTitleBarContent() => null;
    ValueTask<bool> CanCloseAsync(CancellationToken cancellationToken);
    ValueTask SetVisualSuspendedAsync(bool suspended, CancellationToken cancellationToken);
}

public interface ITextFileContext : IAppInstanceContext
{
    Task<byte[]> ReadRangeAsync(string path, long offset, int count, CancellationToken token);
    Task SaveAsync(string path, byte[] content, string? originalSha256, DateTime? expectedModifiedUtc, CancellationToken token);
    Task<bool> ConfirmAsync(string message, CancellationToken token);
    long MaxExternalEditBytes => 50L << 20;
    string ExternalEditorDisplayName => "系统默认";
    Task OpenInExternalEditorAsync(string path, CancellationToken token)
        => throw new NotSupportedException("当前宿主不支持外部编辑器。");
    Task<string> DownloadFileAsync(string path, CancellationToken token)
        => throw new NotSupportedException("当前宿主不支持下载文件。");
}
