using System.Diagnostics;
using Avalonia.Media.Imaging;

namespace OctoDesk.Desktop.Services;

/// <summary>
/// 双平台宿主机桌面壁纸与本地图片异步加载服务（macOS + Windows，绝不阻塞 UI 线程）。
/// </summary>
public static class HostWallpaperService
{
    public const string ModeHostDesktop = "host";
    public const string ModeCustomImage = "custom";
    public const string ModeDefaultGradient = "gradient";

    private const long MaxLocalWallpaperBytes = 32L * 1024 * 1024;

    public static async Task<string?> TryGetHostWallpaperPathAsync(CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            return await TryGetMacOsWallpaperPathAsync(cancellationToken).ConfigureAwait(false);
        }

        if (OperatingSystem.IsWindows())
        {
            return await TryGetWindowsWallpaperPathAsync(cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    public static async Task<Bitmap?> LoadHostDesktopWallpaperAsync(CancellationToken cancellationToken = default)
    {
        var path = await TryGetHostWallpaperPathAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(path)) return null;
        return await LoadLocalImageAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Bitmap?> LoadLocalImageAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        try
        {
            var resolvedPath = path;
            var fi = new FileInfo(path);
            if (fi.LinkTarget is not null && fi.ResolveLinkTarget(returnFinalTarget: true) is FileInfo targetInfo)
            {
                fi = targetInfo;
                resolvedPath = targetInfo.FullName;
            }

            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxLocalWallpaperBytes) return null;

            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var stream = File.OpenRead(resolvedPath);
                    return new Bitmap(stream);
                }
                catch when (OperatingSystem.IsMacOS() && IsMacHeicOrSystemWallpaper(resolvedPath))
                {
                    // macOS 系统自带壁纸常为 .heic，调用系统内置 sips 转为临时 JPEG 解码
                    return ConvertMacHeicViaSips(resolvedPath);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public static Bitmap? DecodeBitmapFromBytes(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsMacHeicOrSystemWallpaper(string path)
    {
        var ext = Path.GetExtension(path);
        return string.Equals(ext, ".heic", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".heif", StringComparison.OrdinalIgnoreCase);
    }

    private static Bitmap? ConvertMacHeicViaSips(string sourcePath)
    {
        var tempImg = Path.Combine(Path.GetTempPath(), $"octodesk-wp-{Guid.NewGuid():N}.jpg");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/sips",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("format");
            psi.ArgumentList.Add("jpeg");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("formatOptions");
            psi.ArgumentList.Add("90");
            psi.ArgumentList.Add("-Z");
            psi.ArgumentList.Add("2560");
            psi.ArgumentList.Add(sourcePath);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(tempImg);

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            if (!proc.WaitForExit(8000) || proc.ExitCode != 0 || !File.Exists(tempImg)) return null;

            using var fs = File.OpenRead(tempImg);
            return new Bitmap(fs);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempImg)) File.Delete(tempImg); } catch { }
        }
    }

    private static async Task<string?> TryGetMacOsWallpaperPathAsync(CancellationToken ct)
    {
        // 优先使用 AppKit NSWorkspace API（兼容 macOS Sonoma/Sequoia/Tahoe 默认壁纸且无需 System Events 自动化授权）
        var appKitPath = await RunOsascriptAsync(
            isJavaScript: true,
            script: "ObjC.import('AppKit'); var s = $.NSScreen.mainScreen || $.NSScreen.screens.objectAtIndex(0); var u = s ? $.NSWorkspace.sharedWorkspace.desktopImageURLForScreen(s) : null; u ? u.path.js : ''",
            ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(appKitPath) && File.Exists(appKitPath))
        {
            return appKitPath;
        }

        // 回退：旧版 macOS System Events
        var appleScriptPath = await RunOsascriptAsync(
            isJavaScript: false,
            script: "tell application \"System Events\" to get picture of current desktop",
            ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(appleScriptPath)
            && !string.Equals(appleScriptPath, "missing value", StringComparison.OrdinalIgnoreCase)
            && File.Exists(appleScriptPath))
        {
            return appleScriptPath;
        }

        // 兜底：系统默认桌面壁纸
        const string defaultMacWallpaper = "/System/Library/CoreServices/DefaultDesktop.heic";
        return File.Exists(defaultMacWallpaper) ? defaultMacWallpaper : null;
    }

    private static async Task<string?> RunOsascriptAsync(bool isJavaScript, string script, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/osascript",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (isJavaScript)
            {
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add("JavaScript");
            }
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(3000);
            var output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            return proc.ExitCode == 0 ? output.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryGetWindowsWallpaperPathAsync(CancellationToken ct)
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var transcoded = Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            if (File.Exists(transcoded))
            {
                return transcoded;
            }

            var psi = new ProcessStartInfo
            {
                FileName = "reg",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("query");
            psi.ArgumentList.Add(@"HKCU\Control Panel\Desktop");
            psi.ArgumentList.Add("/v");
            psi.ArgumentList.Add("WallPaper");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2000);
            var output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.Trim();
                var idx = line.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var candidate = line[(idx + 6)..].Trim();
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch
        {
            // 忽略回退
        }

        return null;
    }
}
