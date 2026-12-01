using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using OctoDesk.Application.Services;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"octodesk-update-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("1.10.0", "1.2.0", 1)]
    [InlineData("v1.2.0", "1.2.0", 0)]
    [InlineData("0.9.9", "1.0.0", -1)]
    [InlineData("1.2.1", "1.2", 1)]
    public void CompareVersions_ShouldCompareNumerically(string left, string right, int expectedSign)
    {
        var cmp = AppUpdateService.CompareVersions(left, right);
        Assert.Equal(expectedSign, Math.Sign(cmp));
    }

    [Fact]
    public void SelectBestAssetUrl_ShouldMatchPlatformAndArchitecture()
    {
        var fallback = new Uri("https://github.com/puppy-ai-project/chu-launch/releases/tag/v1.5.0");
        var assets = new (string Name, Uri DownloadUrl)[]
        {
            ("App-1.5.0-mac-arm64.zip", new Uri("https://github.com/r/a/releases/download/v1.5.0/App-1.5.0-mac-arm64.zip")),
            ("App-1.5.0-mac-x64.zip", new Uri("https://github.com/r/a/releases/download/v1.5.0/App-1.5.0-mac-x64.zip")),
            ("App-1.5.0-win-x64.zip", new Uri("https://github.com/r/a/releases/download/v1.5.0/App-1.5.0-win-x64.zip"))
        };

        var macArm = AppUpdateService.SelectBestAssetUrl(assets, fallback, isMacOs: true, isWindows: false, Architecture.Arm64);
        Assert.EndsWith("mac-arm64.zip", macArm.AbsoluteUri);

        var macX64 = AppUpdateService.SelectBestAssetUrl(assets, fallback, isMacOs: true, isWindows: false, Architecture.X64);
        Assert.EndsWith("mac-x64.zip", macX64.AbsoluteUri);

        var winX64 = AppUpdateService.SelectBestAssetUrl(assets, fallback, isMacOs: false, isWindows: true, Architecture.X64);
        Assert.EndsWith("win-x64.zip", winX64.AbsoluteUri);
    }

    [Fact]
    public async Task CheckAndDownload_ShouldTransitionStatesAndSaveArchive()
    {
        var payload = Encoding.UTF8.GetBytes("FAKE-ZIP-PAYLOAD-FOR-UPDATE-TEST");
        var handler = new FakeHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/releases/latest", StringComparison.Ordinal))
            {
                const string json = """
                {
                  "tag_name": "v2.0.0",
                  "html_url": "https://github.com/puppy-ai-project/chu-launch/releases/tag/v2.0.0",
                  "body": "Bug fixes",
                  "assets": [
                    {
                      "name": "OctoDesk-2.0.0-mac-arm64.zip",
                      "browser_download_url": "https://github.com/puppy-ai-project/chu-launch/releases/download/v2.0.0/OctoDesk-2.0.0-mac-arm64.zip"
                    },
                    {
                      "name": "OctoDesk-2.0.0-win-x64.zip",
                      "browser_download_url": "https://github.com/puppy-ai-project/chu-launch/releases/download/v2.0.0/OctoDesk-2.0.0-win-x64.zip"
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(
            httpClient: http,
            currentVersion: "0.1.0",
            updatesDirectory: _tempDir);

        var checkState = await service.CheckForUpdatesAsync(force: true);
        Assert.Equal(AppUpdateStatus.Available, checkState.Status);
        Assert.Equal("2.0.0", checkState.TargetVersion);
        Assert.NotNull(checkState.DownloadUrl);

        var downloadState = await service.DownloadUpdateAsync();
        Assert.Equal(AppUpdateStatus.Downloaded, downloadState.Status);
        Assert.NotNull(downloadState.DownloadedFilePath);
        Assert.True(File.Exists(downloadState.DownloadedFilePath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(downloadState.DownloadedFilePath!));
    }

    [Fact]
    public async Task CheckForUpdates_WhenSameOrOlderVersion_ShouldReportUpToDate()
    {
        var handler = new FakeHttpHandler(_ =>
        {
            const string json = """
            {
              "tag_name": "v1.0.0",
              "html_url": "https://github.com/puppy-ai-project/chu-launch/releases/tag/v1.0.0",
              "assets": []
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(httpClient: http, currentVersion: "1.0.0", updatesDirectory: _tempDir);

        var state = await service.CheckForUpdatesAsync(force: true);
        Assert.Equal(AppUpdateStatus.UpToDate, state.Status);
    }

    [Fact]
    public async Task CheckForUpdates_When404_ShouldReportNoRelease()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(httpClient: http, currentVersion: "0.1.0", updatesDirectory: _tempDir);

        var state = await service.CheckForUpdatesAsync(force: true);
        Assert.Equal(AppUpdateStatus.NoRelease, state.Status);
    }

    [Fact]
    public async Task CheckForUpdates_ConcurrentCalls_ShouldDeduplicateIntoSingleRequest()
    {
        var requestCount = 0;
        var handler = new AsyncFakeHttpHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref requestCount);
            await Task.Delay(100, ct);
            const string json = """
            {
              "tag_name": "v2.5.0",
              "html_url": "https://github.com/puppy-ai-project/chu-launch/releases/tag/v2.5.0",
              "assets": []
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(httpClient: http, currentVersion: "0.1.0", updatesDirectory: _tempDir);

        var tasks = Enumerable.Range(0, 5)
            .Select(_ => service.CheckForUpdatesAsync(force: true))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref requestCount));
        Assert.All(results, r =>
        {
            Assert.Equal(AppUpdateStatus.Available, r.Status);
            Assert.Equal("2.5.0", r.TargetVersion);
        });
    }

    [Fact]
    public async Task StartPeriodicChecks_ShouldCheckOnStartupAndPeriodicallyWithoutOverlap()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), AppUpdateService.DefaultPeriodicCheckInterval);

        var requestCount = 0;
        var inFlight = 0;
        var maxConcurrent = 0;

        var handler = new AsyncFakeHttpHandler(async (_, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            maxConcurrent = Math.Max(maxConcurrent, current);
            try
            {
                Interlocked.Increment(ref requestCount);
                await Task.Delay(40, ct);
                const string json = """
                {
                  "tag_name": "v3.0.0",
                  "html_url": "https://github.com/puppy-ai-project/chu-launch/releases/tag/v3.0.0",
                  "assets": []
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(
            httpClient: http,
            currentVersion: "0.1.0",
            updatesDirectory: _tempDir,
            autoCheckCooldown: TimeSpan.FromMilliseconds(20));

        service.StartPeriodicChecks(TimeSpan.FromMilliseconds(50));
        // 并发叠加一次手动检查
        var manualTask = service.CheckForUpdatesAsync(force: true);
        await Task.Delay(220);
        await manualTask;

        Assert.True(Volatile.Read(ref requestCount) >= 2);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void UpdatesDirectory_ShouldDefaultToUserDownloadsAndSupportOverride()
    {
        var expectedDownloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        Assert.Equal(expectedDownloads, AppUpdateService.ResolveDefaultUpdatesDirectory());

        using var service = new AppUpdateService(currentVersion: "0.1.0");
        Assert.Equal(expectedDownloads, service.UpdatesDirectory);

        service.SetUpdatesDirectory(_tempDir);
        Assert.Equal(_tempDir, service.UpdatesDirectory);

        service.SetUpdatesDirectory(string.Empty);
        Assert.Equal(expectedDownloads, service.UpdatesDirectory);
    }

    [Fact]
    public async Task ManualRecheckWhenDownloaded_ShouldPreserveDownloadedIfSameVersionAndUpgradeIfNewer()
    {
        var remoteVersion = "v2.0.0";
        var checkCalls = 0;
        var handler = new FakeHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/releases/latest", StringComparison.Ordinal))
            {
                checkCalls++;
                var json = $$"""
                {
                  "tag_name": "{{remoteVersion}}",
                  "html_url": "https://github.com/puppy-ai-project/chu-launch/releases/tag/{{remoteVersion}}",
                  "assets": [
                    {
                      "name": "OctoDesk-{{remoteVersion}}-mac-arm64.zip",
                      "browser_download_url": "https://github.com/puppy-ai-project/chu-launch/releases/download/{{remoteVersion}}/OctoDesk-{{remoteVersion}}-mac-arm64.zip"
                    },
                    {
                      "name": "OctoDesk-{{remoteVersion}}-win-x64.zip",
                      "browser_download_url": "https://github.com/puppy-ai-project/chu-launch/releases/download/{{remoteVersion}}/OctoDesk-{{remoteVersion}}-win-x64.zip"
                    }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("ZIP-DATA"))
            };
        });

        using var http = new HttpClient(handler);
        using var service = new AppUpdateService(httpClient: http, currentVersion: "0.1.0", updatesDirectory: _tempDir);

        await service.CheckForUpdatesAsync(force: true);
        var downloaded = await service.DownloadUpdateAsync();
        Assert.Equal(AppUpdateStatus.Downloaded, downloaded.Status);
        var savedPath = downloaded.DownloadedFilePath!;

        // 1. 后台静默检查（force=false）不发请求，保持已下载
        var silent = await service.CheckForUpdatesAsync(force: false);
        Assert.Equal(1, checkCalls);
        Assert.Equal(AppUpdateStatus.Downloaded, silent.Status);

        // 2. 手动重新检查（force=true）且远端仍是 v2.0.0：保留已下载状态并附带提示
        var recheckSame = await service.CheckForUpdatesAsync(force: true);
        Assert.Equal(2, checkCalls);
        Assert.Equal(AppUpdateStatus.Downloaded, recheckSame.Status);
        Assert.Equal(savedPath, recheckSame.DownloadedFilePath);
        Assert.Contains("已是最新版本", recheckSame.StatusNote);

        // 3. 远端发布了 v2.1.0，手动重新检查切换到新版本可下载状态
        remoteVersion = "v2.1.0";
        var recheckNewer = await service.CheckForUpdatesAsync(force: true);
        Assert.Equal(3, checkCalls);
        Assert.Equal(AppUpdateStatus.Available, recheckNewer.Status);
        Assert.Equal("2.1.0", recheckNewer.TargetVersion);
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class AsyncFakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }
}
