using OctoDesk.Applications.Runtime;
using OctoDesk.Applications.Abstractions;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class DefaultApplicationTests
{
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task DistributionInstallsOfflineAndRespectsRemovalAcrossRestarts()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            var host = typeof(OctoDesk.App.App).Assembly;
            await using (var first = new BundledApplication(host, parent.FullName))
            {
                await first.InitializeAsync();
                Assert.True(first.Handles("/photos/IMAGE.JPEG"));
                Assert.False(first.Handles("/photos/script.sh"));
                Assert.True(File.Exists(Path.Combine(parent.FullName, "com.withqq.octodesk.imageviewer", "1.1.10",
                    "lib", "ImageViewer.dll")));
                var id = Guid.NewGuid();
                var instance = await first.CreateAsync(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), id, null, []),
                    new EmptyDirectoryContext(), CancellationToken.None);
                Assert.Equal(id, instance.InstanceId);
                Assert.NotNull(instance.CreateView());
                Assert.NotNull(instance.CreateTitleBarContent());
                await Assert.ThrowsAsync<InvalidOperationException>(first.RemoveAsync);
                await instance.DisposeAsync();
                await first.RemoveAsync();
                Assert.False(first.Installed);
            }
            await using var next = new BundledApplication(host, parent.FullName);
            await next.InitializeAsync();
            Assert.False(next.Installed);
            await next.RestoreAsync();
            Assert.True(next.Installed);
        }
        finally { parent.Delete(true); }
    }

    private sealed class EmptyDirectoryContext : IAppInstanceContext
    {
        public Task<string?> PickFileAsync(IReadOnlyList<string> extensions, CancellationToken ct)
            => Task.FromResult<string?>(null);
        public Task<(long, DateTime)> StatAsync(string path, CancellationToken ct) => throw new InvalidOperationException();
        public Task<Stream> OpenReadAsync(string path, long maximumBytes, CancellationToken ct)
            => throw new InvalidOperationException("未选择文件时不应读取");
        public Task DownloadAsync(string path, CancellationToken ct) => throw new InvalidOperationException();
        public void SetMaximized(bool maximized) => throw new InvalidOperationException();
    }
}
