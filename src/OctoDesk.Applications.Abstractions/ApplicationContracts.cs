using Avalonia.Controls;

namespace OctoDesk.Applications.Abstractions;

public sealed record AppLaunchRequest(Guid ServerId, Guid WorkspaceId, Guid SessionId,
    Guid InstanceId, string? RemotePath, IReadOnlyList<string> DirectorySnapshot);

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
