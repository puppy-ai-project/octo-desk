using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OctoDesk.Application.Services;

public enum AppUpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    NoRelease,
    Available,
    Downloading,
    Downloaded,
    Installing,
    Failed
}

public sealed record AppUpdateDownloadProgress(
    long BytesWritten,
    long TotalBytes,
    double BytesPerSecond)
{
    /// <summary>0.0~1.0；服务端未提供 Content-Length 时为 null（不确定进度）。</summary>
    public double? Fraction => TotalBytes > 0
        ? Math.Clamp((double)BytesWritten / TotalBytes, 0.0, 1.0)
        : null;
}

public sealed record AppUpdateStateSnapshot(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? TargetVersion = null,
    Uri? DownloadUrl = null,
    Uri? ReleasePageUrl = null,
    string? ReleaseNotes = null,
    AppUpdateDownloadProgress? Progress = null,
    string? DownloadedFilePath = null,
    string? ErrorMessage = null,
    Uri? RetryUrl = null,
    string? RetryVersion = null,
    string? StatusNote = null);

public sealed record AppUpdateReleaseInfo(
    string Version,
    Uri DownloadUrl,
    Uri HtmlUrl,
    string? ReleaseNotes);

/// <summary>
/// 跨平台（macOS + Windows）应用内版本更新服务：检查更新 → 流式下载（含速率与进度） → 解压与原子重启安装。
/// </summary>
public sealed partial class AppUpdateService : IDisposable
{
    /// <summary>
    /// 临时复用 NovaLaunch 的 GitHub Releases 接口用于功能验证，后续替换为 OctoDesk 正式发布仓库地址。
    /// </summary>
    public const string DefaultReleaseApiUrl = "https://api.github.com/repos/puppy-ai-project/chu-launch/releases/latest";

    private static readonly TimeSpan AutoCheckCooldown = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static readonly TimeSpan DefaultPeriodicCheckInterval = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _releaseApiUrl;
    private readonly string _currentVersion;
    private string _updatesDirectory;
    private readonly TimeSpan _autoCheckCooldown;

    private readonly object _stateLock = new();
    private Task<AppUpdateStateSnapshot>? _inFlightCheckTask;
    private CancellationTokenSource? _periodicCheckCts;
    private CancellationTokenSource? _downloadCts;
    private DateTimeOffset? _lastCheckStartedAt;
    private AppUpdateStateSnapshot _state;
    private bool _disposed;

    public AppUpdateService(
        HttpClient? httpClient = null,
        string? releaseApiUrl = null,
        string? currentVersion = null,
        string? updatesDirectory = null,
        TimeSpan? autoCheckCooldown = null)
    {
        if (httpClient is null)
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        _releaseApiUrl = string.IsNullOrWhiteSpace(releaseApiUrl) ? DefaultReleaseApiUrl : releaseApiUrl;
        _currentVersion = NormalizeVersion(string.IsNullOrWhiteSpace(currentVersion)
            ? ResolveEntryAssemblyVersion()
            : currentVersion);
        _updatesDirectory = string.IsNullOrWhiteSpace(updatesDirectory)
            ? ResolveDefaultUpdatesDirectory()
            : updatesDirectory;
        _autoCheckCooldown = autoCheckCooldown ?? AutoCheckCooldown;
        _state = new AppUpdateStateSnapshot(AppUpdateStatus.Idle, _currentVersion);
    }

    public string CurrentVersion => _currentVersion;
    public string UpdatesDirectory { get { lock (_stateLock) return _updatesDirectory; } }
    public AppUpdateStateSnapshot CurrentState { get { lock (_stateLock) return _state; } }

    /// <summary>
    /// 设置更新包下载目录（为空时自动恢复为当前用户的下载目录 ~/Downloads）。
    /// </summary>
    public void SetUpdatesDirectory(string? directory)
    {
        var trimmed = directory?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            trimmed = ResolveDefaultUpdatesDirectory();
        }
        else if (trimmed == "~")
        {
            trimmed = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        else if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            trimmed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), trimmed[2..]);
        }

        lock (_stateLock)
        {
            _updatesDirectory = trimmed;
        }
    }

    public event Action<AppUpdateStateSnapshot>? StateChanged;

    /// <summary>
    /// 启动后台定时更新检查：应用启动时立即检查一次，之后每 10 分钟检查一次。
    /// 使用单飞锁与 PeriodicTimer 串行等待，彻底避免与用户手动检查并发堆积。
    /// </summary>
    public void StartPeriodicChecks(TimeSpan? interval = null)
    {
        var checkInterval = interval ?? DefaultPeriodicCheckInterval;
        if (checkInterval <= TimeSpan.Zero)
        {
            checkInterval = DefaultPeriodicCheckInterval;
        }

        CancellationToken token;
        lock (_stateLock)
        {
            if (_disposed || _periodicCheckCts is not null)
            {
                return;
            }

            _periodicCheckCts = new CancellationTokenSource();
            token = _periodicCheckCts.Token;
        }

        _ = RunPeriodicCheckLoopAsync(checkInterval, token);
    }

    private async Task RunPeriodicCheckLoopAsync(TimeSpan interval, CancellationToken token)
    {
        try
        {
            // 启动时先静默检查一次
            await CheckForUpdatesAsync(force: false, token).ConfigureAwait(false);

            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                await CheckForUpdatesAsync(force: false, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 应用退出时正常取消
        }
    }

    /// <summary>
    /// 检查是否有新版本。
    /// - 单飞防并发堆积：若已有检查任务在途，无论手动还是定时调用均直接复用同一在途任务，绝不重复发请求。
    /// - force=false 时遵循冷却窗口，避免短时间内重复触发。
    /// </summary>
    public Task<AppUpdateStateSnapshot> CheckForUpdatesAsync(bool force = true, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return Task.FromResult(_state);
            }

            if (_inFlightCheckTask is not null)
            {
                return _inFlightCheckTask;
            }

            if (_state.Status is AppUpdateStatus.Downloading or AppUpdateStatus.Installing)
            {
                return Task.FromResult(_state);
            }

            // 后台静默/定时检查不打扰已下载待安装的状态；用户手动点击检查（force=true）时允许重新检查
            if (!force && _state.Status == AppUpdateStatus.Downloaded)
            {
                return Task.FromResult(_state);
            }

            if (!force && _lastCheckStartedAt.HasValue &&
                DateTimeOffset.UtcNow - _lastCheckStartedAt.Value < _autoCheckCooldown)
            {
                return Task.FromResult(_state);
            }

            var previousDownloaded = _state.Status == AppUpdateStatus.Downloaded ? _state : null;
            _lastCheckStartedAt = DateTimeOffset.UtcNow;
            var task = ExecuteCheckForUpdatesAsync(previousDownloaded, cancellationToken);
            if (!task.IsCompleted)
            {
                _inFlightCheckTask = task;
            }
            return task;
        }
    }

    private async Task<AppUpdateStateSnapshot> ExecuteCheckForUpdatesAsync(
        AppUpdateStateSnapshot? previousDownloaded,
        CancellationToken cancellationToken)
    {
        SetState(new AppUpdateStateSnapshot(AppUpdateStatus.Checking, _currentVersion));

        try
        {
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkCts.CancelAfter(TimeSpan.FromSeconds(15));

            var release = await FetchLatestReleaseAsync(checkCts.Token).ConfigureAwait(false);
            if (release is null)
            {
                return SetState(new AppUpdateStateSnapshot(AppUpdateStatus.NoRelease, _currentVersion));
            }

            if (CompareVersions(release.Version, _currentVersion) > 0)
            {
                // 若远端最新版本与已下载版本一致且安装包文件仍在本地，则保留已下载状态并给出提示
                if (previousDownloaded is { TargetVersion: not null, DownloadedFilePath: not null } &&
                    CompareVersions(release.Version, previousDownloaded.TargetVersion) == 0 &&
                    File.Exists(previousDownloaded.DownloadedFilePath))
                {
                    return SetState(new AppUpdateStateSnapshot(
                        AppUpdateStatus.Downloaded,
                        _currentVersion,
                        TargetVersion: previousDownloaded.TargetVersion,
                        DownloadUrl: release.DownloadUrl,
                        ReleasePageUrl: release.HtmlUrl,
                        ReleaseNotes: release.ReleaseNotes,
                        DownloadedFilePath: previousDownloaded.DownloadedFilePath,
                        StatusNote: $"已重新检查：v{release.Version} 已是最新版本且已下载完成，可直接点击「重启安装」。"));
                }

                return SetState(new AppUpdateStateSnapshot(
                    AppUpdateStatus.Available,
                    _currentVersion,
                    TargetVersion: release.Version,
                    DownloadUrl: release.DownloadUrl,
                    ReleasePageUrl: release.HtmlUrl,
                    ReleaseNotes: release.ReleaseNotes));
            }

            return SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.UpToDate,
                _currentVersion,
                ReleasePageUrl: release.HtmlUrl));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SetState(previousDownloaded ?? new AppUpdateStateSnapshot(AppUpdateStatus.Idle, _currentVersion));
        }
        catch (Exception ex)
        {
            if (previousDownloaded is { DownloadedFilePath: not null } &&
                File.Exists(previousDownloaded.DownloadedFilePath))
            {
                return SetState(previousDownloaded with
                {
                    StatusNote = $"重新检查失败（{ex.Message}），已保留之前下载的 v{previousDownloaded.TargetVersion} 安装包。"
                });
            }

            return SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Failed,
                _currentVersion,
                ErrorMessage: $"检查更新失败：{ex.Message}"));
        }
        finally
        {
            lock (_stateLock)
            {
                _inFlightCheckTask = null;
            }
        }
    }

    /// <summary>
    /// 后台流式下载新版本安装包，每 250ms 采样进度与平滑下载速度，支持取消与失败重试。
    /// </summary>
    public async Task<AppUpdateStateSnapshot> DownloadUpdateAsync(CancellationToken externalToken = default)
    {
        string targetVersion;
        Uri downloadUrl;
        Uri? releasePageUrl;
        string? releaseNotes;

        lock (_stateLock)
        {
            if (_state.Status == AppUpdateStatus.Available &&
                _state.TargetVersion is not null &&
                _state.DownloadUrl is not null)
            {
                targetVersion = _state.TargetVersion;
                downloadUrl = _state.DownloadUrl;
                releasePageUrl = _state.ReleasePageUrl;
                releaseNotes = _state.ReleaseNotes;
            }
            else if (_state.Status == AppUpdateStatus.Failed &&
                     _state.RetryVersion is not null &&
                     _state.RetryUrl is not null)
            {
                targetVersion = _state.RetryVersion;
                downloadUrl = _state.RetryUrl;
                releasePageUrl = _state.ReleasePageUrl;
                releaseNotes = _state.ReleaseNotes;
            }
            else
            {
                return _state;
            }
        }

        // 若无直接可下载的二进制包（仅回退到 Release 网页），则直接用默认浏览器打开
        if (string.Equals(downloadUrl.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            !HasInstallableExtension(downloadUrl.AbsolutePath))
        {
            OpenUrlInBrowser(downloadUrl.AbsoluteUri);
            return CurrentState;
        }

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            CancelDownloadInternal();
            _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            linkedCts = _downloadCts;
        }

        var token = linkedCts.Token;
        var targetDirectory = UpdatesDirectory;
        var fileName = ExtractSafeFileName(downloadUrl, targetVersion);
        var destinationPath = Path.Combine(targetDirectory, fileName);
        var tempPartPath = destinationPath + ".part";

        SetState(new AppUpdateStateSnapshot(
            AppUpdateStatus.Downloading,
            _currentVersion,
            TargetVersion: targetVersion,
            DownloadUrl: downloadUrl,
            ReleasePageUrl: releasePageUrl,
            ReleaseNotes: releaseNotes,
            Progress: new AppUpdateDownloadProgress(0, -1, 0)));

        try
        {
            Directory.CreateDirectory(targetDirectory);
            if (File.Exists(tempPartPath))
            {
                File.Delete(tempPartPath);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("OctoDesk", _currentVersion));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            await using var sourceStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var fileStream = new FileStream(tempPartPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long totalWritten = 0;
                long lastSampleBytes = 0;
                double smoothedSpeed = 0;
                var stopwatch = Stopwatch.StartNew();
                var lastSampleSeconds = 0.0;

                while (true)
                {
                    var read = await sourceStream.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (read == 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    totalWritten += read;

                    var nowSeconds = stopwatch.Elapsed.TotalSeconds;
                    var elapsed = nowSeconds - lastSampleSeconds;
                    if (elapsed >= 0.25 || (totalBytes > 0 && totalWritten >= totalBytes))
                    {
                        if (elapsed > 0.01)
                        {
                            var delta = Math.Max(0, totalWritten - lastSampleBytes);
                            var instant = delta / elapsed;
                            smoothedSpeed = smoothedSpeed > 0
                                ? (smoothedSpeed * 0.55 + instant * 0.45)
                                : instant;
                        }

                        lastSampleSeconds = nowSeconds;
                        lastSampleBytes = totalWritten;

                        SetState(new AppUpdateStateSnapshot(
                            AppUpdateStatus.Downloading,
                            _currentVersion,
                            TargetVersion: targetVersion,
                            DownloadUrl: downloadUrl,
                            ReleasePageUrl: releasePageUrl,
                            ReleaseNotes: releaseNotes,
                            Progress: new AppUpdateDownloadProgress(totalWritten, totalBytes, smoothedSpeed)));
                    }
                }

                await fileStream.FlushAsync(token).ConfigureAwait(false);
            }

            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }

            File.Move(tempPartPath, destinationPath);

            return SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Downloaded,
                _currentVersion,
                TargetVersion: targetVersion,
                DownloadUrl: downloadUrl,
                ReleasePageUrl: releasePageUrl,
                ReleaseNotes: releaseNotes,
                DownloadedFilePath: destinationPath));
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPartPath);
            return SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Available,
                _currentVersion,
                TargetVersion: targetVersion,
                DownloadUrl: downloadUrl,
                ReleasePageUrl: releasePageUrl,
                ReleaseNotes: releaseNotes));
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPartPath);
            return SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Failed,
                _currentVersion,
                TargetVersion: targetVersion,
                ReleasePageUrl: releasePageUrl,
                ReleaseNotes: releaseNotes,
                ErrorMessage: $"下载失败：{ex.Message}",
                RetryUrl: downloadUrl,
                RetryVersion: targetVersion));
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_downloadCts, linkedCts))
                {
                    _downloadCts.Dispose();
                    _downloadCts = null;
                }
            }
        }
    }

    public void CancelDownload()
    {
        lock (_stateLock)
        {
            CancelDownloadInternal();
        }
    }

    /// <summary>
    /// 解压已下载的安装包并执行跨平台（macOS / Windows）原子替换与重启安装。
    /// 返回 (ShouldTerminateApp, InfoMessage)：若处于正式安装包模式则由宿主应用退出完成替换；
    /// 若处于本地 dotnet run 调试模式则解压/高亮展示安装包而不强退进程。
    /// </summary>
    public async Task<(bool ShouldTerminateApp, string? Message)> InstallAndRestartAsync(CancellationToken cancellationToken = default)
    {
        AppUpdateStateSnapshot snapshot;
        lock (_stateLock)
        {
            snapshot = _state;
        }

        if (snapshot.Status != AppUpdateStatus.Downloaded ||
            string.IsNullOrWhiteSpace(snapshot.DownloadedFilePath) ||
            string.IsNullOrWhiteSpace(snapshot.TargetVersion))
        {
            return (false, null);
        }

        var filePath = snapshot.DownloadedFilePath;
        var version = snapshot.TargetVersion;

        if (!File.Exists(filePath))
        {
            SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Failed,
                _currentVersion,
                ErrorMessage: "未找到已下载的安装包文件，请重新检查并下载。"));
            return (false, null);
        }

        SetState(new AppUpdateStateSnapshot(
            AppUpdateStatus.Installing,
            _currentVersion,
            TargetVersion: version,
            DownloadedFilePath: filePath,
            ReleasePageUrl: snapshot.ReleasePageUrl));

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return await InstallOnMacOsAsync(version, filePath, snapshot.ReleasePageUrl, cancellationToken).ConfigureAwait(false);
            }

            if (OperatingSystem.IsWindows())
            {
                return await InstallOnWindowsAsync(version, filePath, snapshot.ReleasePageUrl, cancellationToken).ConfigureAwait(false);
            }

            RevealDownloadedFile(filePath);
            SetState(snapshot);
            return (false, $"已打开安装包目录：{filePath}");
        }
        catch (Exception ex)
        {
            SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Failed,
                _currentVersion,
                TargetVersion: version,
                DownloadedFilePath: filePath,
                ErrorMessage: $"安装失败：{ex.Message}"));
            return (false, null);
        }
    }

    /// <summary>
    /// 在系统文件管理器（macOS Finder / Windows 资源管理器）中定位并高亮显示已下载的安装包。
    /// </summary>
    public static void RevealDownloadedFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || (!File.Exists(filePath) && !Directory.Exists(filePath)))
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "/usr/bin/open",
                    ArgumentList = { "-R", filePath },
                    UseShellExecute = false
                });
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // 忽略文件管理器唤起失败
        }
    }

    public static void OpenUrlInBrowser(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "/usr/bin/open",
                    ArgumentList = { uri.AbsoluteUri },
                    UseShellExecute = false
                });
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // 忽略浏览器唤起失败
        }
    }

    /// <summary>
    /// 按数值段比较版本号（如 1.10.0 > 1.2.0；支持自动剥离前缀 v）。
    /// </summary>
    public static int CompareVersions(string left, string right)
    {
        var a = ParseVersionSegments(left);
        var b = ParseVersionSegments(right);
        var max = Math.Max(a.Length, b.Length);
        for (var i = 0; i < max; i++)
        {
            var va = i < a.Length ? a[i] : 0;
            var vb = i < b.Length ? b[i] : 0;
            var cmp = va.CompareTo(vb);
            if (cmp != 0) return cmp;
        }

        return 0;
    }

    /// <summary>
    /// 按当前操作系统与 CPU 架构从 GitHub Release 资产中挑选最匹配的安装包 URL。
    /// </summary>
    public static Uri SelectBestAssetUrl(
        IReadOnlyList<(string Name, Uri DownloadUrl)> assets,
        Uri fallbackHtmlUrl,
        bool isMacOs,
        bool isWindows,
        Architecture architecture)
    {
        var httpsAssets = assets
            .Where(a => a.DownloadUrl.Scheme == Uri.UriSchemeHttps)
            .ToList();

        if (isMacOs)
        {
            var zipAssets = httpsAssets
                .Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .ToList();
            string[] archTokens = architecture == Architecture.Arm64
                ? ["mac-arm64", "osx-arm64", "darwin-arm64", "arm64"]
                : ["mac-x64", "osx-x64", "darwin-x64", "x64"];

            foreach (var token in archTokens)
            {
                var match = zipAssets.FirstOrDefault(a => a.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (match.DownloadUrl is not null) return match.DownloadUrl;
            }

            if (zipAssets.Count > 0) return zipAssets[0].DownloadUrl;
        }
        else if (isWindows)
        {
            var winAssets = httpsAssets
                .Where(a =>
                    a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                    a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .ToList();
            string[] archTokens = architecture == Architecture.Arm64
                ? ["win-arm64", "windows-arm64"]
                : ["win-x64", "windows-x64", "win64"];

            foreach (var token in archTokens)
            {
                var match = winAssets.FirstOrDefault(a => a.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (match.DownloadUrl is not null) return match.DownloadUrl;
            }

            var anyZip = httpsAssets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (anyZip.DownloadUrl is not null) return anyZip.DownloadUrl;
        }

        return fallbackHtmlUrl;
    }

    public static string FormatByteCount(long bytes)
    {
        var clamped = Math.Max(0L, bytes);
        var mb = clamped / 1_048_576.0;
        if (mb >= 1024.0) return $"{mb / 1024.0:F2} GB";
        if (mb >= 1.0) return $"{mb:F1} MB";
        if (clamped >= 1024) return $"{clamped / 1024.0:F0} KB";
        return $"{clamped} B";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        var clamped = Math.Max(0.0, bytesPerSecond);
        var mb = clamped / 1_048_576.0;
        if (mb >= 1.0) return $"{mb:F1} MB/s";
        if (clamped >= 1024.0) return $"{clamped / 1024.0:F0} KB/s";
        if (clamped > 0.0) return $"{clamped:F0} B/s";
        return "计算中…";
    }

    private async Task<AppUpdateReleaseInfo?> FetchLatestReleaseAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _releaseApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("OctoDesk", _currentVersion));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"更新服务器返回状态码 {(int)response.StatusCode}");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var dto = JsonSerializer.Deserialize<GitHubReleaseDto>(json, JsonOptions)
            ?? throw new InvalidDataException("更新响应格式无效。");

        var version = NormalizeVersion(dto.TagName);
        if (!NumericVersionRegex().IsMatch(version))
        {
            throw new InvalidDataException($"无法识别的版本号：{dto.TagName}");
        }

        if (!Uri.TryCreate(dto.HtmlUrl, UriKind.Absolute, out var htmlUrl) ||
            htmlUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("发布页链接格式无效。");
        }

        var assets = (dto.Assets ?? [])
            .Select(a => Uri.TryCreate(a.BrowserDownloadUrl, UriKind.Absolute, out var u)
                ? (a.Name ?? string.Empty, u)
                : default)
            .Where(a => a.u is not null)
            .ToList();

        var downloadUrl = SelectBestAssetUrl(
            assets,
            htmlUrl,
            OperatingSystem.IsMacOS(),
            OperatingSystem.IsWindows(),
            RuntimeInformation.ProcessArchitecture);

        return new AppUpdateReleaseInfo(version, downloadUrl, htmlUrl, dto.Body?.Trim());
    }

    private async Task<(bool ShouldTerminateApp, string? Message)> InstallOnMacOsAsync(
        string version,
        string zipPath,
        Uri? releasePageUrl,
        CancellationToken cancellationToken)
    {
        var extractDir = Path.Combine(Path.GetTempPath(), $"OctoDesk-Install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractDir);

        var extractedAppPath = await Task.Run(() => ExtractMacAppBundle(zipPath, extractDir), cancellationToken)
            .ConfigureAwait(false);

        var currentAppBundlePath = TryLocateCurrentMacAppBundle();
        if (currentAppBundlePath is null)
        {
            // 本地开发模式（dotnet run）：展示已解压结果并高亮安装包，避免误替换开发构建目录
            RevealDownloadedFile(extractedAppPath);
            SetState(new AppUpdateStateSnapshot(
                AppUpdateStatus.Downloaded,
                _currentVersion,
                TargetVersion: version,
                DownloadedFilePath: zipPath,
                ReleasePageUrl: releasePageUrl));
            return (false, $"已成功解压验证 v{version}（开发调试模式未运行在 .app 包内，已在访达中打开解压后的应用包）。");
        }

        LaunchMacInstallAndRelaunchScript(extractedAppPath, currentAppBundlePath, extractDir, Environment.ProcessId);
        await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        return (true, null);
    }

    private async Task<(bool ShouldTerminateApp, string? Message)> InstallOnWindowsAsync(
        string version,
        string filePath,
        Uri? releasePageUrl,
        CancellationToken cancellationToken)
    {
        if (filePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            return (true, null);
        }

        if (filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var extractDir = Path.Combine(Path.GetTempPath(), $"OctoDesk-Install-{Guid.NewGuid():N}");
            Directory.CreateDirectory(extractDir);
            await Task.Run(() => ZipFile.ExtractToDirectory(filePath, extractDir, overwriteFiles: true), cancellationToken)
                .ConfigureAwait(false);

            var currentExe = Environment.ProcessPath;
            var currentDir = string.IsNullOrWhiteSpace(currentExe) ? null : Path.GetDirectoryName(currentExe);
            var isDotnetRun = string.IsNullOrWhiteSpace(currentExe) ||
                              Path.GetFileName(currentExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                              (currentDir?.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ?? false);

            if (isDotnetRun || currentDir is null || currentExe is null)
            {
                RevealDownloadedFile(filePath);
                SetState(new AppUpdateStateSnapshot(
                    AppUpdateStatus.Downloaded,
                    _currentVersion,
                    TargetVersion: version,
                    DownloadedFilePath: filePath,
                    ReleasePageUrl: releasePageUrl));
                return (false, $"已成功解压验证 v{version}（开发调试模式，已在资源管理器中定位安装包）。");
            }

            LaunchWindowsInstallAndRelaunchScript(extractDir, currentDir, currentExe, Environment.ProcessId);
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            return (true, null);
        }

        RevealDownloadedFile(filePath);
        SetState(new AppUpdateStateSnapshot(
            AppUpdateStatus.Downloaded,
            _currentVersion,
            TargetVersion: version,
            DownloadedFilePath: filePath,
            ReleasePageUrl: releasePageUrl));
        return (false, $"已打开安装包位置：{filePath}");
    }

    private static string ExtractMacAppBundle(string zipPath, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/ditto",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-xk");
        psi.ArgumentList.Add(zipPath);
        psi.ArgumentList.Add(workingDirectory);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ditto 解压进程。");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"解压安装包失败（退出码 {process.ExitCode}）。");
        }

        return FindMacAppBundle(workingDirectory)
            ?? throw new InvalidOperationException("压缩包内未找到有效的 .app 应用程序。");
    }

    private static string? FindMacAppBundle(string directory)
    {
        foreach (var entry in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(entry);
            if (name == "__MACOSX") continue;
            if (IsValidMacAppBundle(entry)) return entry;
        }

        foreach (var entry in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(entry);
            if (name == "__MACOSX") continue;
            foreach (var nested in Directory.EnumerateDirectories(entry))
            {
                if (IsValidMacAppBundle(nested)) return nested;
            }
        }

        return null;
    }

    private static bool IsValidMacAppBundle(string dirPath)
        => dirPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
           File.Exists(Path.Combine(dirPath, "Contents", "Info.plist"));

    private static string? TryLocateCurrentMacAppBundle()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(dir.FullName, "Contents", "Info.plist")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static void LaunchMacInstallAndRelaunchScript(
        string extractedAppPath,
        string targetAppPath,
        string cleanupDirectory,
        int currentPid)
    {
        const string script = """
            PID="$1"
            NEW_APP="$2"
            TARGET_APP="$3"
            CLEANUP_DIR="$4"
            BACKUP_APP="${TARGET_APP}.octobackup-$$"

            i=0
            while kill -0 "$PID" 2>/dev/null && [ "$i" -lt 100 ]; do
                sleep 0.1
                i=$((i + 1))
            done

            xattr -dr com.apple.quarantine "$NEW_APP" 2>/dev/null || true

            if [ -d "$TARGET_APP" ]; then
                mv "$TARGET_APP" "$BACKUP_APP" || exit 1
            fi

            if /usr/bin/ditto "$NEW_APP" "$TARGET_APP"; then
                xattr -dr com.apple.quarantine "$TARGET_APP" 2>/dev/null || true
                rm -rf "$BACKUP_APP" "$CLEANUP_DIR" 2>/dev/null || true
                /usr/bin/open -n "$TARGET_APP"
            else
                if [ -d "$BACKUP_APP" ]; then
                    rm -rf "$TARGET_APP" 2>/dev/null || true
                    mv "$BACKUP_APP" "$TARGET_APP" 2>/dev/null || true
                fi
                exit 1
            fi
            """;

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("octodesk-updater");
        psi.ArgumentList.Add(currentPid.ToString());
        psi.ArgumentList.Add(extractedAppPath);
        psi.ArgumentList.Add(targetAppPath);
        psi.ArgumentList.Add(cleanupDirectory);
        Process.Start(psi);
    }

    private static void LaunchWindowsInstallAndRelaunchScript(
        string extractDir,
        string targetDir,
        string targetExe,
        int currentPid)
    {
        var psScript = $$"""
            $pidToWait = {{currentPid}}
            $source = '{{extractDir.Replace("'", "''")}}'
            $target = '{{targetDir.Replace("'", "''")}}'
            $exe = '{{targetExe.Replace("'", "''")}}'
            for ($i = 0; $i -lt 100; $i++) {
                if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 100
            }
            Copy-Item -Path (Join-Path $source '*') -Destination $target -Recurse -Force
            Remove-Item -Path $source -Recurse -Force -ErrorAction SilentlyContinue
            Start-Process -FilePath $exe
            """;

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(psScript);
        Process.Start(psi);
    }

    private AppUpdateStateSnapshot SetState(AppUpdateStateSnapshot next)
    {
        lock (_stateLock)
        {
            _state = next;
        }

        StateChanged?.Invoke(next);
        return next;
    }

    private void CancelDownloadInternal()
    {
        if (_downloadCts is not null)
        {
            try { _downloadCts.Cancel(); } catch { }
            _downloadCts.Dispose();
            _downloadCts = null;
        }
    }

    private static string ResolveEntryAssemblyVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            var clean = plusIdx > 0 ? info[..plusIdx] : info;
            return NormalizeVersion(clean);
        }

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "0.1.0";
    }

    /// <summary>
    /// 默认将更新包保存到当前用户的系统下载目录（macOS / Windows 均为 ~/Downloads）。
    /// </summary>
    public static string ResolveDefaultUpdatesDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        return string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : downloads;
    }

    private static string NormalizeVersion(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[1..];
        }

        return string.IsNullOrWhiteSpace(trimmed) ? "0.1.0" : trimmed;
    }

    private static int[] ParseVersionSegments(string version)
    {
        var normalized = NormalizeVersion(version);
        var parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var result = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            int.TryParse(parts[i], out result[i]);
        }

        return result;
    }

    private static bool HasInstallableExtension(string path)
        => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
           path.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase);

    private static string ExtractSafeFileName(Uri downloadUrl, string version)
    {
        var segment = Path.GetFileName(downloadUrl.AbsolutePath);
        if (string.IsNullOrWhiteSpace(segment) || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return $"OctoDesk-{version}.zip";
        }

        return segment;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略清理异常
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_stateLock)
        {
            if (_periodicCheckCts is not null)
            {
                try { _periodicCheckCts.Cancel(); } catch { }
                _periodicCheckCts.Dispose();
                _periodicCheckCts = null;
            }
            CancelDownloadInternal();
        }

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)*$")]
    private static partial Regex NumericVersionRegex();

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAssetDto>? Assets { get; set; }
    }

    private sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }
    }
}
